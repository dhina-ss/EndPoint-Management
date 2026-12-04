using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using EMS.Agent.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace EMS.Agent.Services;

[SupportedOSPlatform("windows")]
public class AutoUpdateService : IAutoUpdateService
{
    private static readonly string CurrentVersion =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    private static readonly TimeSpan RetryCooldown = TimeSpan.FromMinutes(10);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AutoUpdateService> _logger;

    private int _isUpdating = 0;
    private DateTime _lastAttemptUtc = DateTime.MinValue;

    public AutoUpdateService(
        IServiceScopeFactory scopeFactory,
        ILogger<AutoUpdateService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        CleanupOldInstallers();
    }

    private void CleanupOldInstallers()
    {
        try
        {
            var updatesDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "EMS.Agent", "updates");
            if (!Directory.Exists(updatesDir))
            {
                return;
            }

            foreach (var file in Directory.GetFiles(updatesDir, "TheLanceEMSSetup-*.exe"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.StartsWith("TheLanceEMSSetup-pushed-", StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(file); } catch { /* locked by running setup */ }
                    continue;
                }

                // Keep anything newer than CurrentVersion in case an install is pending.
                var verPart = name.StartsWith("TheLanceEMSSetup-", StringComparison.OrdinalIgnoreCase)
                    ? name["TheLanceEMSSetup-".Length..]
                    : null;
                if (!IsNewerVersion(verPart, CurrentVersion))
                {
                    try { File.Delete(file); } catch { /* locked by running setup */ }
                }
            }

            foreach (var stale in new[] { "apply-update.cmd", "update-task.xml" })
            {
                var p = Path.Combine(updatesDir, stale);
                if (File.Exists(p))
                {
                    try { File.Delete(p); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not clean up old update installers.");
        }
    }

    public void CheckAndTriggerUpdate(string? latestVersion, string? downloadUrl, string? expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(latestVersion) || string.IsNullOrWhiteSpace(downloadUrl))
        {
            return;
        }

        if (!IsNewerVersion(latestVersion, CurrentVersion))
        {
            return;
        }

        // Only run one update attempt at a time
        if (Interlocked.CompareExchange(ref _isUpdating, 1, 0) != 0)
        {
            _logger.LogDebug("Auto-update already in progress; skipping trigger.");
            return;
        }

        // Prevent hammering the server if an update attempt failed recently
        if (DateTime.UtcNow - _lastAttemptUtc < RetryCooldown)
        {
            _logger.LogDebug("Auto-update in cooldown period until {Time}.", _lastAttemptUtc + RetryCooldown);
            Interlocked.Exchange(ref _isUpdating, 0);
            return;
        }

        _logger.LogInformation(
            "New agent version {LatestVersion} available (current: {CurrentVersion}). Initiating auto-update...",
            latestVersion, CurrentVersion);

        _lastAttemptUtc = DateTime.UtcNow;

        _ = Task.Run(async () =>
        {
            try
            {
                await RunUpdateAsync(latestVersion, downloadUrl, expectedSha256);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error occurred during auto-update to version {LatestVersion}.", latestVersion);
            }
            finally
            {
                Interlocked.Exchange(ref _isUpdating, 0);
            }
        });
    }

    private async Task RunUpdateAsync(string latestVersion, string downloadUrl, string? expectedSha256)
    {
        var updatesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "EMS.Agent", "updates");

        if (!Directory.Exists(updatesDir))
        {
            Directory.CreateDirectory(updatesDir);
        }

        var installerPath = Path.Combine(updatesDir, $"TheLanceEMSSetup-{latestVersion}.exe");

        var ready = await IsExistingInstallerValidAsync(installerPath, expectedSha256);
        if (ready)
        {
            _logger.LogInformation("Reusing verified cached auto-update installer at {Path}.", installerPath);
        }
        else
        {
            _logger.LogInformation("Downloading auto-update installer from {Url} to {Path}...", downloadUrl, installerPath);
            using var scope = _scopeFactory.CreateScope();
            var apiClient = scope.ServiceProvider.GetRequiredService<IApiClientService>();
            ready = await apiClient.DownloadFileAsync(
                downloadUrl, installerPath, expectedSha256, CancellationToken.None);
        }

        if (!ready)
        {
            _logger.LogWarning("Auto-update download failed for version {LatestVersion}.", latestVersion);
            return;
        }

        _logger.LogInformation("Auto-update installer ready. Launching detached installer...");
        if (!AutoUpdateLauncher.Launch(installerPath, _logger))
        {
            _logger.LogError("Auto-update installer failed to launch for version {LatestVersion}.", latestVersion);
        }
    }

    private static async Task<bool> IsExistingInstallerValidAsync(string path, string? expectedSha256)
    {
        if (!File.Exists(path) || string.IsNullOrWhiteSpace(expectedSha256))
        {
            return false;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
            return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsNewerVersion(string? latestStr, string currentStr)
    {
        if (string.IsNullOrWhiteSpace(latestStr))
        {
            return false;
        }

        var cleanedLatest = latestStr.Trim().TrimStart('v', 'V');
        var cleanedCurrent = currentStr.Trim().TrimStart('v', 'V');

        if (Version.TryParse(cleanedLatest, out var latest) && Version.TryParse(cleanedCurrent, out var current))
        {
            return latest > current;
        }

        return !string.Equals(cleanedLatest, cleanedCurrent, StringComparison.OrdinalIgnoreCase);
    }
}
