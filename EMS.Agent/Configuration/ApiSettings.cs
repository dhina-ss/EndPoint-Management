namespace EMS.Agent.Configuration;

/// <summary>
/// EMS server connection options bound from the "ApiSettings" configuration section.
/// </summary>
public class ApiSettings
{
    public const string SectionName = "ApiSettings";

    /// <summary>Base URL of the EMS.API server, e.g. https://localhost:7299.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Relative path of the device registration endpoint.</summary>
    public string RegisterEndpoint { get; set; } = "/api/devices/register";

    /// <summary>Called on uninstall so the server removes this device's record.</summary>
    public string UnregisterEndpoint { get; set; } = "/api/devices/unregister";

    /// <summary>Relative path of the user login endpoint (agent activation and Store unlock).</summary>
    public string LoginEndpoint { get; set; } = "/api/auth/login";

    /// <summary>Validates a tenant license key during activation (step 1).</summary>
    public string LicenseValidateEndpoint { get; set; } = "/api/licenses/validate";

    /// <summary>How long a Microsoft Store unlock lasts, in minutes.</summary>
    public int StoreUnlockMinutes { get; set; } = 15;

    /// <summary>Relative path of the heartbeat endpoint.</summary>
    public string HeartbeatEndpoint { get; set; } = "/api/devices/heartbeat";

    /// <summary>How often the agent sends a liveness heartbeat, in seconds.
    /// Short (5s) so online/offline and shutdown-duration are detected promptly.</summary>
    public int HeartbeatIntervalSeconds { get; set; } = 5;

    /// <summary>HTTP request timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Total attempts per registration, including the first one.</summary>
    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>Base delay between attempts; grows linearly with each attempt.</summary>
    public int RetryDelaySeconds { get; set; } = 5;

    /// <summary>How often the agent collects and reports inventory, in minutes.</summary>
    public int PollingIntervalMinutes { get; set; } = 10;

    /// <summary>
    /// While the device has not yet registered this run (e.g. dormant waiting for
    /// sign-in, or just activated), the inventory loop polls on this short
    /// interval instead of the full PollingIntervalMinutes, so the device appears
    /// within seconds of activation rather than up to a poll-interval later. Once
    /// the first registration succeeds it switches to the normal cadence.
    /// </summary>
    public int PendingRegistrationIntervalSeconds { get; set; } = 20;

    /// <summary>
    /// How often the agent re-scans and reports the installed-application list,
    /// in minutes. Installed software changes rarely, so this runs on a slower
    /// cadence than the hardware inventory cycle.
    /// </summary>
    public int InstalledAppsIntervalMinutes { get; set; } = 60;

    /// <summary>
    /// How often the agent reads and reports Microsoft Defender status + threat
    /// history, in minutes. Protection state changes rarely, so this runs on its
    /// own slow cadence (default every 2 hours) rather than every inventory cycle.
    /// It still reports on the first cycle after activation so the dashboard is
    /// populated promptly, and retries every cycle until the first success.
    /// </summary>
    public int DefenderStatusIntervalMinutes { get; set; } = 120;

    /// <summary>Relative path of the app-usage report endpoint.</summary>
    public string AppUsageEndpoint { get; set; } = "/api/devices/app-usage";

    /// <summary>Relative path of the installed-applications report endpoint.</summary>
    public string InstalledAppsEndpoint { get; set; } = "/api/devices/installed-apps";

    /// <summary>Relative path of the antivirus (Defender) status report endpoint.</summary>
    public string SecurityStatusEndpoint { get; set; } = "/api/devices/security-status";

    /// <summary>Relative path of the working-time report endpoint.</summary>
    public string WorkTimeEndpoint { get; set; } = "/api/devices/work-time";

    /// <summary>Relative path of the power-state (sleep) beacon endpoint.</summary>
    public string PowerStateEndpoint { get; set; } = "/api/devices/power-state";

    /// <summary>Relative path of the session lifecycle event endpoint (login/logoff/lock/unlock).</summary>
    public string SessionEventEndpoint { get; set; } = "/api/devices/session-event";

    /// <summary>Relative path of the inactivity auto-lock beacon endpoint.</summary>
    public string IdleLockEndpoint { get; set; } = "/api/devices/idle-lock";

    /// <summary>Relative path of the prolonged-inactivity manager-alert endpoint.</summary>
    public string IdleAlertEndpoint { get; set; } = "/api/devices/idle-alert";

    /// <summary>Relative path of the GPS location report endpoint.</summary>
    public string LocationEndpoint { get; set; } = "/api/devices/location";

    /// <summary>How often the agent reports a GPS location fix, in minutes.</summary>
    public int LocationIntervalMinutes { get; set; } = 60;

    /// <summary>How often the agent samples the foreground application, in seconds.</summary>
    public int AppUsageSampleIntervalSeconds { get; set; } = 20;

    /// <summary>How often accumulated app usage is uploaded, in minutes.</summary>
    public int AppUsageUploadIntervalMinutes { get; set; } = 5;

    /// <summary>Relative path the agent polls for pending software-management commands.</summary>
    public string PendingCommandsEndpoint { get; set; } = "/api/devices/commands/pending";

    /// <summary>Relative path the agent posts a command result to (append "/{id}/result").</summary>
    public string CommandResultEndpoint { get; set; } = "/api/devices/commands";

    /// <summary>Relative path the agent downloads an installer package from (append "/{id}/content").</summary>
    public string PackageContentEndpoint { get; set; } = "/api/packages";

    /// <summary>Relative path the agent reads a single command's status from (append "/{id}/status").</summary>
    public string CommandStatusEndpoint { get; set; } = "/api/devices/commands";

    /// <summary>How often the agent polls for pending commands, in seconds.</summary>
    public int CommandPollIntervalSeconds { get; set; } = 30;

    /// <summary>How often the agent re-checks whether a running command was cancelled, in seconds.</summary>
    public int CommandCancelPollSeconds { get; set; } = 5;

    /// <summary>Hard timeout for a single install/uninstall process, in minutes.</summary>
    public int CommandTimeoutMinutes { get; set; } = 10;

    /// <summary>Relative path the agent posts periodic screenshots to.</summary>
    public string ScreenshotEndpoint { get; set; } = "/api/devices/screenshot";

    /// <summary>Relative path the agent polls for screenshot interval configuration.</summary>
    public string ScreenshotConfigEndpoint { get; set; } = "/api/devices/screenshot-config";

    /// <summary>JPEG compression quality (1-100) for periodic screenshots ("medium" = 60).</summary>
    public int ScreenshotQuality { get; set; } = 60;

    /// <summary>Maximum pixel width for captured screenshots (scales down proportionally if larger).</summary>
    public int ScreenshotMaxWidth { get; set; } = 1920;

    /// <summary>HTTP timeout in minutes for large binary downloads (agent auto-updates and packages).</summary>
    public int DownloadTimeoutMinutes { get; set; } = 10;
}
