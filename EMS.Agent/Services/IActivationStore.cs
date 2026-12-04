namespace EMS.Agent.Services;

/// <summary>
/// Records whether this endpoint has been activated by an EMS user sign-in.
/// The service workers read this gate; the login window writes it. Until it
/// is activated the agent does nothing (no registration, inventory,
/// heartbeat, or policy enforcement).
/// </summary>
public interface IActivationStore
{
    /// <summary>
    /// True once this device has ever been activated (enrolled). Independent of
    /// the per-startup sign-in policy; the heartbeat uses this so an enrolled
    /// device stays manageable and keeps receiving policy.
    /// </summary>
    bool IsActivated();

    /// <summary>Records a successful activation by the given EMS username and tenant license key.</summary>
    void Activate(string activatedBy, string? licenseKey = null);

    /// <summary>The tenant license key this device was activated with, if any.</summary>
    string? LicenseKey();

    /// <summary>The EMS username that activated this device, if any.</summary>
    string? ActivatedBy();

    /// <summary>
    /// The boot session in which the last sign-in happened (OS boot id). Used
    /// with the require-login-each-startup policy to detect a new power-on.
    /// </summary>
    string? SessionBootId();

    /// <summary>
    /// Clears the recorded session sign-in (without un-enrolling the device)
    /// so the next check under "require sign-in every startup" demands a fresh
    /// sign-in. Called on Windows shutdown (including Fast Startup) and when
    /// the policy is switched on.
    /// </summary>
    void ClearSessionSignIn();
}
