using System.Runtime.CompilerServices;
using Pilot.Commands;
using Pilot.Contracts;

namespace Pilot.Node.Tests;

/// <summary>
/// No test process binds beyond loopback (#1104): a bind on every interface makes Windows Firewall ask. Installed at module load,
/// the guard refuses the real transport and the node's every-address listen through <see cref="NetworkBinds"/>, and discovery
/// runs on a transport that hears nothing and opens no socket. A test that needs peers sets <see cref="LanTransports.Factory"/>.
/// </summary>
internal static class LanBindGuard
{
    [ModuleInitializer]
    internal static void Install()
    {
        NetworkBinds.Guard = what => throw new InvalidOperationException(NetworkBinds.Refusal(what));
        LanTransports.Factory = _ => new LanTransports.Silent();
        // Nor does one read, make or replace the key or the sign-in of whoever runs the tests: a test's client and node have folders of their own for them.
        UserSecrets.Guard = () => throw new InvalidOperationException("A test reached for this user's own secrets (the device key, the sign-in): give it a grants file (PILOT_CLIENT_GRANTS) or a data folder of its own");
    }
}
