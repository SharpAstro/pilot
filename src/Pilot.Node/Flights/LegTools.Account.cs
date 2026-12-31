namespace Pilot.Node.Flights;

// The account gh is signed in as, asked once for both its number and its name.
public sealed partial class GhCli
{
    public async Task<string?> LoginAsync(CancellationToken cancellationToken) => (await AccountAsync(cancellationToken))?.Name;

    public async Task<GitHubAccount?> AccountAsync(CancellationToken cancellationToken)
    {
        var (exit, output, _) = await RunAsync(["api", "user", "-q", ".id,.login"], Path.GetTempPath(), cancellationToken);
        return exit == 0 ? GitHubAccount.Parse(output) : null;
    }
}
