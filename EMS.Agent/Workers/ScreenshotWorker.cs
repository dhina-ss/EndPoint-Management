using System.Diagnostics;
using System.Runtime.Versioning;
using EMS.Agent.Configuration;
using EMS.Agent.Helpers;
using EMS.Agent.Services;
using Microsoft.Extensions.Options;

namespace EMS.Agent.Workers;

/// <summary>
/// Periodically captures a medium-quality screenshot from the interactive user
/// session and uploads it to the EMS server when screenshot monitoring is
/// enabled for this device/user. Runs in the per-user tracker process because
/// the Windows Service runs in Session 0 and cannot access the user's desktop.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScreenshotWorker : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RemoteConfigSyncInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILoginPolicyStore _policyStore;
    private readonly ISessionStateService _sessionState;
    private readonly IActivationGate _gate;
    private readonly ApiSettings _apiSettings;
    private readonly ILogger<ScreenshotWorker> _logger;

    private int? _effectiveIntervalMinutes;
    private DateTime? _lastPolicyUpdatedAtUtc;
    private DateTime _lastRemoteConfigPollUtc = DateTime.MinValue;
    private DateTime? _lastCaptureUtc;
    private DateTime? _nextRetryUtc;

    public ScreenshotWorker(
        IServiceScopeFactory scopeFactory,
        ILoginPolicyStore policyStore,
        ISessionStateService sessionState,
        IActivationGate gate,
        IOptions<ApiSettings> apiSettings,
        ILogger<ScreenshotWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _policyStore = policyStore;
        _sessionState = sessionState;
        _gate = gate;
        _apiSettings = apiSettings.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Screenshot worker started (poll {Seconds}s).", PollInterval.TotalSeconds);

        try
        {
            // Give the session and heartbeat a brief head start after logon.
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Screenshot worker tick failed.");
                }

                await Task.Delay(PollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        finally
        {
            _logger.LogInformation("Screenshot worker stopped.");
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        if (!MonitoringActive())
        {
            _lastCaptureUtc = null;
            _nextRetryUtc = null;
            return;
        }

        var intervalMinutes = await ResolveIntervalMinutesAsync(cancellationToken);
        if (intervalMinutes is null or <= 0)
        {
            _lastCaptureUtc = null;
            _nextRetryUtc = null;
            return;
        }

        var sessionId = Process.GetCurrentProcess().SessionId;
        var isLocked = WtsSessionHelper.IsSessionLocked(sessionId) ?? _sessionState.IsLocked;
        if (isLocked)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (_nextRetryUtc is not null && now < _nextRetryUtc.Value)
        {
            return;
        }

        var interval = TimeSpan.FromMinutes(intervalMinutes.Value);
        if (_lastCaptureUtc is not null && now - _lastCaptureUtc.Value < interval)
        {
            return;
        }

        var shot = ScreenshotHelper.CaptureScreen(
            _apiSettings.ScreenshotQuality,
            _apiSettings.ScreenshotMaxWidth,
            _logger);
        if (shot is null)
        {
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var apiClient = scope.ServiceProvider.GetRequiredService<IApiClientService>();
        if (await apiClient.SendScreenshotAsync(shot.ImageB64, shot.Width, shot.Height, shot.FileSize, cancellationToken))
        {
            _lastCaptureUtc = DateTime.UtcNow;
            _nextRetryUtc = null;
        }
        else
        {
            _nextRetryUtc = DateTime.UtcNow.Add(FailureRetryDelay);
        }
    }

    private async Task<int?> ResolveIntervalMinutesAsync(CancellationToken cancellationToken)
    {
        var policyUpdatedAt = _policyStore.UpdatedAtUtc();
        var policyInterval = _policyStore.ScreenshotIntervalMinutes();

        if (policyUpdatedAt is not null && policyUpdatedAt != _lastPolicyUpdatedAtUtc)
        {
            _lastPolicyUpdatedAtUtc = policyUpdatedAt;
            ApplyIntervalChange(policyInterval);
        }

        // Also poll /api/devices/screenshot-config if the service heartbeat hasn't
        // refreshed login-policy.json recently (or on initial startup).
        var now = DateTime.UtcNow;
        var policyStale = policyUpdatedAt is null || now - policyUpdatedAt.Value > RemoteConfigSyncInterval;
        if ((_lastRemoteConfigPollUtc == DateTime.MinValue || policyStale)
            && now - _lastRemoteConfigPollUtc >= RemoteConfigSyncInterval)
        {
            _lastRemoteConfigPollUtc = now;
            using var scope = _scopeFactory.CreateScope();
            var apiClient = scope.ServiceProvider.GetRequiredService<IApiClientService>();
            var outcome = await apiClient.GetScreenshotConfigAsync(cancellationToken);
            if (outcome.Success)
            {
                ApplyIntervalChange(outcome.IntervalMinutes);
            }
        }

        return _effectiveIntervalMinutes;
    }

    private void ApplyIntervalChange(int? newIntervalMinutes)
    {
        if (_effectiveIntervalMinutes == newIntervalMinutes)
        {
            return;
        }

        _logger.LogInformation(
            "Screenshot interval updated: {Previous} -> {Current}.",
            _effectiveIntervalMinutes?.ToString() ?? "disabled",
            newIntervalMinutes?.ToString() ?? "disabled");

        if (newIntervalMinutes is null or <= 0)
        {
            _lastCaptureUtc = null;
            _nextRetryUtc = null;
        }
        else if (_effectiveIntervalMinutes is null or <= 0)
        {
            // Newly enabled: capture promptly on this tick.
            _lastCaptureUtc = null;
            _nextRetryUtc = null;
        }

        _effectiveIntervalMinutes = newIntervalMinutes;
    }

    private bool MonitoringActive()
    {
        try { return _gate.IsMonitoringActive(); }
        catch { return false; }
    }
}
