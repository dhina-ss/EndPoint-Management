using EMS.Agent.Helpers;

namespace EMS.Agent.Services;

/// <inheritdoc cref="IActivationGate"/>
public class ActivationGate : IActivationGate
{
    private readonly IActivationStore _activationStore;
    private readonly ILoginPolicyStore _loginPolicyStore;

    public ActivationGate(IActivationStore activationStore, ILoginPolicyStore loginPolicyStore)
    {
        _activationStore = activationStore;
        _loginPolicyStore = loginPolicyStore;
    }

    public bool IsMonitoringActive()
    {
        if (!_activationStore.IsActivated())
        {
            return false;
        }

        if (!_loginPolicyStore.RequireLoginEachStartup())
        {
            return true; // One-time activation: enrolled is enough.
        }

        return SignedInThisSession();
    }

    // Internet/login enforcement is driven by the policy alone, NOT by prior
    // enrollment: a freshly-installed device whose tenant requires sign-in on
    // startup must sign in (activate) before it can browse. The policy is
    // learned from the bundled license before the first activation, and from
    // the heartbeat afterwards.
    public bool NeedsSessionLogin()
        => _loginPolicyStore.RequireLoginEachStartup()
            && !SignedInThisSession();

    /// <summary>
    /// True when the recorded sign-in belongs to the current power-on session.
    /// An explicitly cleared boot id (from shutdown or policy enablement) always
    /// requires a fresh sign-in. If the OS boot id can't be read while a boot id
    /// is recorded, fail safe by treating the session as signed-in.
    /// </summary>
    private bool SignedInThisSession()
    {
        var sessionBootId = _activationStore.SessionBootId();
        if (string.IsNullOrEmpty(sessionBootId))
        {
            return false;
        }

        var currentBootId = SystemInfoHelper.GetBootId();
        if (currentBootId is null)
        {
            return true;
        }

        return string.Equals(sessionBootId, currentBootId, StringComparison.Ordinal);
    }
}
