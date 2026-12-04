using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using EMS.Agent.Configuration;
using EMS.Agent.Models;
using EMS.Shared.Constants;
using Microsoft.Extensions.Options;

namespace EMS.Agent.Services;

/// <summary>
/// REST client for EMS.API. Registration retries transient failures (network
/// errors, timeouts, 5xx) with a linearly growing delay; heartbeats are
/// single-shot because the next scheduled heartbeat is the natural retry.
/// The token returned by each registration is stored via
/// <see cref="IDeviceTokenService"/> and attached to authenticated calls.
/// </summary>
public class ApiClientService : IApiClientService
{
    private readonly HttpClient _httpClient;
    private readonly ApiSettings _settings;
    private readonly IDeviceTokenService _tokenService;
    private readonly IDeviceIdService _deviceIdService;
    private readonly ILogger<ApiClientService> _logger;
    private readonly IHttpClientFactory? _httpClientFactory;

    public ApiClientService(
        HttpClient httpClient,
        IOptions<ApiSettings> settings,
        IDeviceTokenService tokenService,
        IDeviceIdService deviceIdService,
        ILogger<ApiClientService> logger,
        IHttpClientFactory? httpClientFactory = null)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _tokenService = tokenService;
        _deviceIdService = deviceIdService;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
    }

    private HttpClient GetDownloadClient()
        => _httpClientFactory?.CreateClient("InstallerDownload") ?? _httpClient;

    public async Task<bool> RegisterDeviceAsync(DeviceInventoryModel inventory, CancellationToken cancellationToken = default)
    {
        var maxAttempts = Math.Max(1, _settings.MaxRetryAttempts);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var outcome = await TrySendRegistrationAsync(inventory, attempt, maxAttempts, cancellationToken);
                if (outcome is not null)
                {
                    return outcome.Value;
                }
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex,
                    "Attempt {Attempt}/{MaxAttempts}: could not reach the EMS server at {BaseUrl}.",
                    attempt, maxAttempts, _httpClient.BaseAddress);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // HttpClient signals its timeout as a cancellation.
                _logger.LogWarning(
                    "Attempt {Attempt}/{MaxAttempts}: request timed out after {TimeoutSeconds}s.",
                    attempt, maxAttempts, _settings.TimeoutSeconds);
            }

            if (attempt < maxAttempts)
            {
                var delay = TimeSpan.FromSeconds((double)_settings.RetryDelaySeconds * attempt);
                await Task.Delay(delay, cancellationToken);
            }
        }

        _logger.LogError("Device registration failed after {MaxAttempts} attempts.", maxAttempts);
        return false;
    }

    public async Task<bool> ReportUninstallAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);
            var token = await _tokenService.GetTokenAsync(cancellationToken);

            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.UnregisterEndpoint);
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            if (!string.IsNullOrWhiteSpace(token))
            {
                request.Headers.Add(DeviceAuthHeaders.Token, token);
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogInformation("Uninstall reported to server: {StatusCode}.", (int)response.StatusCode);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not report uninstall to the server.");
            return false;
        }
    }

    public async Task<HeartbeatOutcome> SendHeartbeatAsync(HeartbeatModel heartbeat, CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            _logger.LogDebug("Heartbeat skipped: agent has not registered yet.");
            return HeartbeatOutcome.Failed;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.HeartbeatEndpoint)
            {
                Content = JsonContent.Create(heartbeat)
            };
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<HeartbeatResult>(cancellationToken);
                _logger.LogDebug("Heartbeat acknowledged. Server time: {ServerTime}", result?.ServerTime);
                return new HeartbeatOutcome(
                    true,
                    result?.UsbBlockingEnabled ?? false,
                    result?.StoreGatingEnabled ?? false,
                    result?.BlockedWebsites ?? Array.Empty<string>(),
                    result?.RequireLoginEachStartup ?? false,
                    result?.InactivityLockSeconds ?? 0,
                    result?.InactivityAlertSeconds ?? 0,
                    result?.LatestAgentVersion,
                    result?.UpdateDownloadUrl,
                    result?.UpdateSha256,
                    result?.ScreenshotIntervalMinutes);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                // Token rotated away (e.g. another registration raced us);
                // the next registration cycle stores a fresh one.
                _logger.LogWarning("Heartbeat rejected as unauthorized; waiting for the next registration to refresh the token.");
                return HeartbeatOutcome.Failed;
            }

            _logger.LogWarning("Heartbeat failed with status {StatusCode}.", (int)response.StatusCode);
            return HeartbeatOutcome.Failed;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Heartbeat could not reach the EMS server at {BaseUrl}.", _httpClient.BaseAddress);
            return HeartbeatOutcome.Failed;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Heartbeat timed out after {TimeoutSeconds}s.", _settings.TimeoutSeconds);
            return HeartbeatOutcome.Failed;
        }
    }

    public async Task<bool> SendAppUsageAsync(IReadOnlyList<AppUsageModel> usage, CancellationToken cancellationToken = default)
    {
        if (usage.Count == 0)
        {
            return true;
        }

        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            _logger.LogDebug("App usage upload skipped: agent has not registered yet.");
            return false;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.AppUsageEndpoint)
            {
                Content = JsonContent.Create(new AppUsageReportPayload { UsageRecords = usage.ToList() })
            };
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                _logger.LogWarning("App usage upload rejected as unauthorized; waiting for the next registration to refresh the token.");
                return false;
            }

            _logger.LogWarning("App usage upload failed with status {StatusCode}.", (int)response.StatusCode);
            return false;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "App usage upload could not reach the EMS server at {BaseUrl}.", _httpClient.BaseAddress);
            return false;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("App usage upload timed out after {TimeoutSeconds}s.", _settings.TimeoutSeconds);
            return false;
        }
    }

    public async Task<bool> SendWorkTimeAsync(
        IReadOnlyList<WorkTimeModel> sessions, CancellationToken cancellationToken = default)
    {
        if (sessions.Count == 0)
        {
            return true;
        }

        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            _logger.LogDebug("Work-time upload skipped: agent has not registered yet.");
            return false;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.WorkTimeEndpoint)
            {
                Content = JsonContent.Create(new WorkTimeReportPayload { Sessions = sessions.ToList() })
            };
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            _logger.LogWarning("Work-time upload failed with status {StatusCode}.", (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Work-time upload could not reach the EMS server.");
            return false;
        }
    }

    public async Task SendPowerStateAsync(bool suspended, CancellationToken cancellationToken = default) =>
        await TrySendPowerStateAsync(suspended, cancellationToken);

    public async Task<bool> TrySendPowerStateAsync(bool suspended, CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            return false;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.PowerStateEndpoint)
            {
                Content = JsonContent.Create(new { suspended })
            };
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogDebug("Power-state beacon sent (suspended={Suspended}): {Status}.",
                suspended, (int)response.StatusCode);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            // Best-effort: the machine may suspend mid-request.
            _logger.LogDebug(ex, "Power-state beacon could not be delivered.");
            return false;
        }
    }

    public Task SendIdleLockAsync(CancellationToken cancellationToken = default) =>
        SendDeviceBeaconAsync(_settings.IdleLockEndpoint, "idle-lock", cancellationToken);

    public Task SendIdleAlertAsync(CancellationToken cancellationToken = default) =>
        SendDeviceBeaconAsync(_settings.IdleAlertEndpoint, "idle-alert", cancellationToken);

    public async Task SendSessionEventAsync(
        string eventType, string? detail = null, CancellationToken cancellationToken = default) =>
        await TrySendSessionEventAsync(eventType, detail, cancellationToken);

    public async Task<bool> TrySendSessionEventAsync(
        string eventType, string? detail = null, CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            return false;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.SessionEventEndpoint)
            {
                Content = JsonContent.Create(new { type = eventType, detail })
            };
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogDebug("Session-event beacon sent ({EventType}): {Status}.",
                eventType, (int)response.StatusCode);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Session-event beacon ({EventType}) could not be delivered.", eventType);
            return false;
        }
    }

    /// <summary>Shared plumbing for the fire-and-forget device-token beacons.</summary>
    private async Task SendDeviceBeaconAsync(string endpoint, string label, CancellationToken cancellationToken)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            return;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = JsonContent.Create(new { })
            };
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogDebug("{Label} beacon sent: {Status}.", label, (int)response.StatusCode);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{Label} beacon could not be delivered.", label);
        }
    }

    public async Task<bool> SendSecurityStatusAsync(
        SecurityStatusModel status, CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            return false;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.SecurityStatusEndpoint)
            {
                Content = JsonContent.Create(status)
            };
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            _logger.LogWarning("Security-status report failed with status {StatusCode}.", (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Security-status report could not reach the EMS server.");
            return false;
        }
    }

    public async Task<bool> SendLocationAsync(
        double latitude, double longitude, double accuracyMeters, CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            _logger.LogInformation("Location report skipped: device token is not available yet.");
            return false;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.LocationEndpoint)
            {
                Content = JsonContent.Create(new { latitude, longitude, accuracyMeters })
            };
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Location report failed with status {StatusCode}.", (int)response.StatusCode);
                return false;
            }

            _logger.LogInformation("Location uploaded ({Lat}, {Lon}, ±{Accuracy}m).", latitude, longitude, Math.Round(accuracyMeters));
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Location report could not reach the EMS server.");
            return false;
        }
    }

    public async Task<bool> SendInstalledAppsAsync(
        IReadOnlyList<InstalledAppModel> applications, CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            _logger.LogDebug("Installed-apps report skipped: agent has not registered yet.");
            return false;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.InstalledAppsEndpoint)
            {
                Content = JsonContent.Create(new InstalledAppsPayload { Applications = applications.ToList() })
            };
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            _logger.LogWarning(
                "Installed-apps report failed with status {StatusCode}.", (int)response.StatusCode);
            return false;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex,
                "Installed-apps report could not reach the EMS server at {BaseUrl}.", _httpClient.BaseAddress);
            return false;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Installed-apps report timed out after {TimeoutSeconds}s.", _settings.TimeoutSeconds);
            return false;
        }
    }

    public async Task<IReadOnlyList<PendingCommandModel>> GetPendingCommandsAsync(
        CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            return Array.Empty<PendingCommandModel>();
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _settings.PendingCommandsEndpoint);
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Command poll failed with status {StatusCode}.", (int)response.StatusCode);
                return Array.Empty<PendingCommandModel>();
            }

            var commands = await response.Content.ReadFromJsonAsync<List<PendingCommandModel>>(cancellationToken);
            return commands ?? (IReadOnlyList<PendingCommandModel>)Array.Empty<PendingCommandModel>();
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Command poll could not reach the EMS server.");
            return Array.Empty<PendingCommandModel>();
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Command poll timed out after {TimeoutSeconds}s.", _settings.TimeoutSeconds);
            return Array.Empty<PendingCommandModel>();
        }
    }

    public async Task<bool> ReportCommandResultAsync(
        Guid commandId, CommandResultModel result, CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            return false;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);
        var endpoint = $"{_settings.CommandResultEndpoint.TrimEnd('/')}/{commandId}/result";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = JsonContent.Create(result)
            };
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            _logger.LogWarning("Command result report failed with status {StatusCode}.", (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Command result report could not reach the EMS server.");
            return false;
        }
    }

    public async Task<string?> GetCommandStatusAsync(
        Guid commandId, CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            return null;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);
        var endpoint = $"{_settings.CommandStatusEndpoint.TrimEnd('/')}/{commandId}/status";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var payload = await response.Content.ReadFromJsonAsync<CommandStatusResponse>(cancellationToken);
            return payload?.Status;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Command status check could not reach the EMS server.");
            return null;
        }
    }

    private sealed class CommandStatusResponse
    {
        public string? Status { get; set; }
    }

    public async Task<string?> DownloadPackageAsync(
        Guid packageId, string? expectedSha256, CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            return null;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);
        var endpoint = $"{_settings.PackageContentEndpoint.TrimEnd('/')}/{packageId}/content";
        var tempPath = Path.Combine(Path.GetTempPath(), $"ems-pkg-{packageId:N}.tmp");

        try
        {
            var downloadClient = GetDownloadClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await downloadClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Package download failed with status {StatusCode}.", (int)response.StatusCode);
                return null;
            }

            await using (var httpStream = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var fileStream = File.Create(tempPath))
            {
                await httpStream.CopyToAsync(fileStream, cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                await using var verifyStream = File.OpenRead(tempPath);
                var actual = Convert.ToHexString(
                    await SHA256.HashDataAsync(verifyStream, cancellationToken)).ToLowerInvariant();

                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "Package {PackageId} SHA-256 mismatch (expected {Expected}, got {Actual}).",
                        packageId, expectedSha256, actual);
                    TryDelete(tempPath);
                    return null;
                }
            }

            return tempPath;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            _logger.LogWarning(ex, "Package download failed for {PackageId}.", packageId);
            TryDelete(tempPath);
            return null;
        }
    }

    public async Task<bool> DownloadFileAsync(
        string downloadUrl, string destinationPath, string? expectedSha256 = null, CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            var downloadClient = GetDownloadClient();
            var uri = Uri.IsWellFormedUriString(downloadUrl, UriKind.Absolute)
                ? new Uri(downloadUrl)
                : new Uri(downloadClient.BaseAddress ?? _httpClient.BaseAddress ?? new Uri("http://localhost"), downloadUrl);

            bool ok;
            try
            {
                ok = await TryDownloadWithClientAsync(
                    downloadClient, uri, deviceId, token, destinationPath, downloadUrl, cancellationToken);
            }
            catch (HttpRequestException) when (_httpClientFactory is not null)
            {
                // Domain/server environments sometimes require the corporate system proxy.
                using var proxyHandler = new HttpClientHandler { UseProxy = true };
                using var proxyClient = new HttpClient(proxyHandler)
                {
                    BaseAddress = downloadClient.BaseAddress,
                    Timeout = downloadClient.Timeout
                };
                ok = await TryDownloadWithClientAsync(
                    proxyClient, uri, deviceId, token, destinationPath, downloadUrl, cancellationToken);
            }

            if (!ok)
            {
                TryDelete(destinationPath);
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                await using var verifyStream = File.OpenRead(destinationPath);
                var actual = Convert.ToHexString(
                    await SHA256.HashDataAsync(verifyStream, cancellationToken)).ToLowerInvariant();

                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "Downloaded file SHA-256 mismatch (expected {Expected}, got {Actual}).",
                        expectedSha256, actual);
                    TryDelete(destinationPath);
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            _logger.LogWarning(ex, "Failed to download update from {Url}.", downloadUrl);
            TryDelete(destinationPath);
            return false;
        }
    }

    private async Task<bool> TryDownloadWithClientAsync(
        HttpClient client, Uri uri, string? deviceId, string? token,
        string destinationPath, string downloadUrl, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrEmpty(deviceId))
        {
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
        }
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Add(DeviceAuthHeaders.Token, token);
        }

        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Download failed with status {StatusCode} from {Url}.", (int)response.StatusCode, downloadUrl);
            return false;
        }

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await using var httpStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var fileStream = File.Create(destinationPath);
        await httpStream.CopyToAsync(fileStream, cancellationToken);
        return true;
    }

    public async Task<ScreenshotConfigOutcome> GetScreenshotConfigAsync(CancellationToken cancellationToken = default)
    {
        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            return ScreenshotConfigOutcome.Failed;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _settings.ScreenshotConfigEndpoint);
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("Screenshot config poll failed with status {StatusCode}.", (int)response.StatusCode);
                return ScreenshotConfigOutcome.Failed;
            }

            var payload = await response.Content.ReadFromJsonAsync<ScreenshotConfigResponse>(cancellationToken);
            return new ScreenshotConfigOutcome(true, payload?.IntervalMinutes);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Screenshot config poll could not reach the EMS server.");
            return ScreenshotConfigOutcome.Failed;
        }
    }

    public async Task<bool> SendScreenshotAsync(
        string imageB64, int width, int height, int fileSize, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(imageB64))
        {
            return false;
        }

        var token = await _tokenService.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            _logger.LogDebug("Screenshot upload skipped: agent has not registered yet.");
            return false;
        }

        var deviceId = await _deviceIdService.GetDeviceIdAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.ScreenshotEndpoint)
            {
                Content = JsonContent.Create(new { imageB64, width, height, fileSize })
            };
            request.Headers.Add(DeviceAuthHeaders.DeviceId, deviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, token);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Uploaded screenshot ({Width}x{Height}, {FileSize} bytes).", width, height, fileSize);
                return true;
            }

            _logger.LogWarning("Screenshot upload failed with status {StatusCode}.", (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Screenshot upload could not reach the EMS server.");
            return false;
        }
    }

    private sealed class ScreenshotConfigResponse
    {
        public int? IntervalMinutes { get; set; }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Temp file; ignored.
        }
    }

    /// <summary>
    /// Sends one registration request. Returns the final result, or null when
    /// the failure is transient and the attempt should be retried.
    /// </summary>
    private async Task<bool?> TrySendRegistrationAsync(
        DeviceInventoryModel inventory, int attempt, int maxAttempts, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Registering device {DeviceId} with the EMS server (attempt {Attempt}/{MaxAttempts}).",
            inventory.DeviceId, attempt, maxAttempts);

        using var request = new HttpRequestMessage(HttpMethod.Post, _settings.RegisterEndpoint)
        {
            Content = JsonContent.Create(inventory)
        };

        // Send credentials when we already have them so every request after
        // first contact is authenticated; the very first registration is
        // necessarily anonymous - it is the call that issues the token.
        var existingToken = await _tokenService.GetTokenAsync(cancellationToken);
        if (existingToken is not null)
        {
            request.Headers.Add(DeviceAuthHeaders.DeviceId, inventory.DeviceId);
            request.Headers.Add(DeviceAuthHeaders.Token, existingToken);
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            var result = await response.Content.ReadFromJsonAsync<RegistrationResult>(cancellationToken);

            if (result?.Success == true)
            {
                if (!string.IsNullOrWhiteSpace(result.Token))
                {
                    await _tokenService.SaveTokenAsync(
                        result.DeviceId ?? inventory.DeviceId, result.Token, cancellationToken);
                }

                _logger.LogInformation("Device registered successfully. Server message: {Message}", result.Message);
                return true;
            }

            _logger.LogError("EMS server rejected the registration: {Message}", result?.Message ?? "(no message)");
            return false;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (IsTransient(response.StatusCode))
        {
            _logger.LogWarning(
                "Attempt {Attempt}/{MaxAttempts}: server returned {StatusCode}. Response: {Body}",
                attempt, maxAttempts, (int)response.StatusCode, body);
            return null;
        }

        _logger.LogError(
            "Device registration failed with {StatusCode}. Response: {Body}",
            (int)response.StatusCode, body);
        return false;
    }

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (int)statusCode >= 500;
    }

    /// <summary>Shape of the EMS.API registration response.</summary>
    private sealed record RegistrationResult(bool Success, string? Message, string? DeviceId, string? Token);

    /// <summary>Shape of the EMS.API heartbeat response.</summary>
    private sealed record HeartbeatResult(
        bool Success, string? Message, DateTime? ServerTime, bool UsbBlockingEnabled,
        bool StoreGatingEnabled, IReadOnlyList<string>? BlockedWebsites, bool RequireLoginEachStartup,
        int InactivityLockSeconds, int InactivityAlertSeconds,
        string? LatestAgentVersion, string? UpdateDownloadUrl, string? UpdateSha256,
        int? ScreenshotIntervalMinutes);
}
