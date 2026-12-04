using System.Runtime.Versioning;
using EMS.Agent.Models;
using EMS.Agent.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EMS.Agent.Tests;

[SupportedOSPlatform("windows")]
public class StartupLoginTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(), $"ems-startup-login-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void ClearSessionSignIn_ClearsBootId_WhilePreservingEnrollment()
    {
        var activationPath = Path.Combine(_tempDir, "activation.json");
        var policyPath = Path.Combine(_tempDir, "login-policy.json");

        var activation = new ActivationStore(NullLogger<ActivationStore>.Instance, activationPath);
        var policy = new LoginPolicyStore(NullLogger<LoginPolicyStore>.Instance, policyPath);
        var gate = new ActivationGate(activation, policy);

        activation.Activate("EMP001", "LANCE-1234-ABCD");
        policy.Set(requireLoginEachStartup: true, inactivityLockSeconds: 0, inactivityAlertSeconds: 0, screenshotIntervalMinutes: null);

        Assert.True(activation.IsActivated());
        Assert.NotNull(activation.SessionBootId());
        Assert.False(gate.NeedsSessionLogin());
        Assert.True(gate.IsMonitoringActive());

        // Simulates Windows shutdown (including Fast Startup) or policy enablement.
        activation.ClearSessionSignIn();

        var reloaded = new ActivationStore(NullLogger<ActivationStore>.Instance, activationPath);
        var reloadedGate = new ActivationGate(reloaded, policy);

        Assert.True(reloaded.IsActivated());
        Assert.Equal("LANCE-1234-ABCD", reloaded.LicenseKey());
        Assert.Null(reloaded.SessionBootId());
        Assert.True(reloadedGate.NeedsSessionLogin());
        Assert.False(reloadedGate.IsMonitoringActive());
    }

    [Fact]
    public async Task HeartbeatService_RequireLoginTurnedOn_ClearsSessionSignInImmediately()
    {
        var activationPath = Path.Combine(_tempDir, "activation.json");
        var policyPath = Path.Combine(_tempDir, "login-policy.json");

        var activation = new ActivationStore(NullLogger<ActivationStore>.Instance, activationPath);
        var policy = new LoginPolicyStore(NullLogger<LoginPolicyStore>.Instance, policyPath);

        activation.Activate("EMP001", "LANCE-1234-ABCD");
        policy.Set(requireLoginEachStartup: false, inactivityLockSeconds: 0, inactivityAlertSeconds: 0, screenshotIntervalMinutes: null);

        var apiClient = new StubApiClient(requireLoginEachStartup: true);
        var service = new HeartbeatService(
            apiClient,
            new StubMetricsService(),
            new StoreUnlockStore(NullLogger<StoreUnlockStore>.Instance, Path.Combine(_tempDir, "unlock.json")),
            policy,
            activation,
            new StubAutoUpdateService(),
            NullLogger<HeartbeatService>.Instance);

        await service.SendHeartbeatAsync();

        // Transition false -> true cleared session sign-in immediately.
        Assert.True(policy.RequireLoginEachStartup());
        Assert.Null(activation.SessionBootId());

        // Subsequent heartbeat while policy is already true does NOT clear a new sign-in.
        activation.Activate("EMP001", "LANCE-1234-ABCD");
        Assert.NotNull(activation.SessionBootId());
        await service.SendHeartbeatAsync();
        Assert.NotNull(activation.SessionBootId());
    }

    [Fact]
    public async Task BlockPageServer_ServesLanceLoginPage_AndAcceptsFormLogin()
    {
        var activationPath = Path.Combine(_tempDir, "activation.json");
        var activation = new ActivationStore(NullLogger<ActivationStore>.Instance, activationPath);
        activation.Activate("EMP001", "LANCE-1234-ABCD");
        activation.ClearSessionSignIn();

        var services = new ServiceCollection();
        services.AddSingleton<IActivationStore>(activation);
        services.AddSingleton<IActivationLoginService>(new FakeLoginService(activation));
        await using var provider = services.BuildServiceProvider();

        var server = new BlockPageServer(
            NullLogger.Instance,
            activation,
            provider.GetRequiredService<IServiceScopeFactory>(),
            port: 0);
        server.Start();

        try
        {
            using var http = new HttpClient();
            var page = await http.GetStringAsync($"http://127.0.0.1:{server.ListeningPort}/");
            Assert.Contains("Sign in to The Lance Endpoint", page);
            Assert.Contains("action=\"/__login\"", page);

            using var formContent = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["identifier"] = "EMP001",
                ["password"] = "Secret123!"
            });
            var resp = await http.PostAsync($"http://127.0.0.1:{server.ListeningPort}/__login", formContent);
            resp.EnsureSuccessStatusCode();
            var html = await resp.Content.ReadAsStringAsync();

            Assert.Contains("Sign-in successful", html);
            Assert.NotNull(activation.SessionBootId());
        }
        finally
        {
            server.Stop();
        }
    }

    private sealed class FakeLoginService : IActivationLoginService
    {
        private readonly IActivationStore _activation;

        public FakeLoginService(IActivationStore activation) => _activation = activation;

        public Task<ActivationLoginResult> LoginAndActivateAsync(
            string employeeCode, string password, string licenseKey, CancellationToken cancellationToken = default)
        {
            _activation.Activate(employeeCode, licenseKey);
            return Task.FromResult(new ActivationLoginResult(true, "OK"));
        }
    }

    private sealed class StubApiClient : IApiClientService
    {
        private readonly bool _requireLogin;
        public StubApiClient(bool requireLoginEachStartup) => _requireLogin = requireLoginEachStartup;

        public Task<HeartbeatOutcome> SendHeartbeatAsync(HeartbeatModel heartbeat, CancellationToken cancellationToken = default)
            => Task.FromResult(new HeartbeatOutcome(true, false, false, Array.Empty<string>(), _requireLogin, 0, 0));

        public Task<bool> RegisterDeviceAsync(DeviceInventoryModel inventory, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> ReportUninstallAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SendAppUsageAsync(IReadOnlyList<AppUsageModel> usage, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SendWorkTimeAsync(IReadOnlyList<WorkTimeModel> sessions, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SendSecurityStatusAsync(SecurityStatusModel status, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task SendPowerStateAsync(bool suspended, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> TrySendPowerStateAsync(bool suspended, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task SendSessionEventAsync(string eventType, string? detail = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> TrySendSessionEventAsync(string eventType, string? detail = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task SendIdleLockAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendIdleAlertAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> SendLocationAsync(double latitude, double longitude, double accuracyMeters, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SendInstalledAppsAsync(IReadOnlyList<InstalledAppModel> applications, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyList<PendingCommandModel>> GetPendingCommandsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PendingCommandModel>>(Array.Empty<PendingCommandModel>());
        public Task<bool> ReportCommandResultAsync(Guid commandId, CommandResultModel result, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<string?> GetCommandStatusAsync(Guid commandId, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> DownloadPackageAsync(Guid packageId, string? expectedSha256, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<bool> DownloadFileAsync(string downloadUrl, string destinationPath, string? expectedSha256 = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<ScreenshotConfigOutcome> GetScreenshotConfigAsync(CancellationToken cancellationToken = default) => Task.FromResult(ScreenshotConfigOutcome.Failed);
        public Task<bool> SendScreenshotAsync(string imageB64, int width, int height, int fileSize, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class StubMetricsService : ISystemMetricsService
    {
        public SystemMetricsModel Collect() => new();
    }

    private sealed class StubAutoUpdateService : IAutoUpdateService
    {
        public void CheckAndTriggerUpdate(string? latestVersion, string? downloadUrl, string? expectedSha256) { }
    }
}
