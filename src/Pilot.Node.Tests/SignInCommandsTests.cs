using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The sign-in with GitHub as a window and the command line have it from a node: its key among the settings, its row in the setup checklist, and the commands that start and end it.</summary>
public sealed class SignInCommandsTests : IAsyncLifetime
{
    private const string Key = "AIza-the-key";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // What the sign-in waits on, which only the test moves; the node has the computer's.
    private readonly TimerTime _time = new(DateTimeOffset.UtcNow);
    private readonly FakeSignInServers _servers = new();
    private readonly MemoryCredentialStore _store = new();
    private readonly GitHubSignIn _signIn;
    private NodeHarness? _nodeOrNull;

    public SignInCommandsTests() => _signIn = FakeSignIn.With(_store, _servers, _time);

    private NodeHarness Node => _nodeOrNull.ShouldNotBeNull();

    // The other checks of the list ask Windows by programs of its own, which no unit test starts.
    public async ValueTask InitializeAsync() => _nodeOrNull = await NodeHarness.StartAsync(Ct, services: services => services.AddSingleton(_signIn)
        .AddSingleton(made => new NodeSetup(made.GetRequiredService<NodeOptions>(), "/opt/pilot/pilot-node", made.GetRequiredService<NodeOptions>().DataFolder) { Run = (_, _, _) => (1, "") }));

    public async ValueTask DisposeAsync()
    {
        if (_nodeOrNull is { } node)
        {
            await node.DisposeAsync();
        }
        _signIn.Dispose();
    }

    private async Task<CommandResult> SendAsync(string verb, string[] args, bool agent = false) =>
        (await Node.Client.SendAsync(new CommandRequest { Verb = verb, Target = Verbs.NodeTarget, Args = args, Who = agent ? "helper" : "tests", Agent = agent }, Ct)).Response.ShouldNotBeNull();

    private async Task<SettingRow> KeyRowAsync(NodeHarness? of = null) =>
        (await (of ?? Node).Client.GetSettingsAsync(Ct)).Response.ShouldNotBeNull().Settings.Single(s => s.Key == SignInKeys.Setting);

    /// <summary>The sign-in's row, asked for alone, as a window does that waits for its person.</summary>
    private async Task<SetupCheck> RowAsync() =>
        (await Node.Client.GetSetupChecksAsync(Ct, only: SignInKeys.Check)).Response.ShouldNotBeNull().Checks.ShouldHaveSingleItem();

    /// <summary>Lets time pass for the sign-in, and for whoever waits by <paramref name="other"/>, until <paramref name="done"/>.</summary>
    private async Task PassUntilAsync(Func<Task<bool>> done, TimerTime? other = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        while (!await done())
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            other?.Advance(TimeSpan.FromSeconds(2));
            await Task.Delay(5, limit.Token);
        }
    }

    [Fact]
    public async Task TheKeyIsKeptWithTheUsersSecretsAndTheSettingsSayOnlyThatItIsThere()
    {
        var before = await KeyRowAsync();
        (before.Value, before.Saved, before.Secret, before.Source).ShouldBe(("", null, true, SettingSources.Default));

        var saved = await SendAsync(Verbs.Set, [SignInKeys.Setting, $"  {Key} "]);

        (saved.Error, saved.Way).ShouldBe((null, "sign-in-key saved, and in force now"));
        _store.Kept[GitHubSignIn.KeyEntry].ShouldBe(Key);
        var row = await KeyRowAsync();
        (row.Value, row.Saved, row.Source, row.Pending).ShouldBe(("set", "set", SettingSources.File, false));
        saved.Setting.ShouldBe(row);
        if (File.Exists(Node.Options.SettingsFile))
        {
            (await File.ReadAllTextAsync(Node.Options.SettingsFile, Ct)).ShouldNotContain(Key);
        }

        (await SendAsync(Verbs.Set, [SignInKeys.Setting, "default"])).Way.ShouldBe("sign-in-key removed, and in force now");
        _store.Kept.ShouldBeEmpty();
    }

    [Fact]
    public async Task AKeyOfTwoWordsIsNoneAndOneThatCannotBeKeptIsNotSaidToBe()
    {
        (await SendAsync(Verbs.Set, [SignInKeys.Setting, "two", "words"])).Error.ShouldNotBeNull().ShouldContain("one word");

        _store.Refuses = new IOException("the disk is full");
        (await SendAsync(Verbs.Set, [SignInKeys.Setting, Key])).Error.ShouldBe("the test's store (sign-in-key) did not take it: the disk is full");

        _store.Kept.ShouldBeEmpty();
    }

    [Fact]
    public async Task AKeyThatIsBuiltInIsTheDefaultAndNoneThatWasSaved()
    {
        using var signIn = FakeSignIn.With(_store, _servers, _time, builtIn: "AIza-built-in");
        await using var node = await NodeHarness.StartAsync(Ct, services: services => services.AddSingleton(signIn));

        var row = await KeyRowAsync(node);
        (row.Value, row.Saved, row.Source, row.Differs, row.Secret).ShouldBe(("built in", null, SettingSources.Default, false, true));

        signIn.KeepKey(Key).ShouldBeNull();
        row = await KeyRowAsync(node);
        (row.Value, row.Saved, row.Source, row.Differs).ShouldBe(("set", "set", SettingSources.File, true));
    }

    [Theory]
    [InlineData(Key)]
    [InlineData("", Key)]
    [InlineData("default", Key)]
    public async Task AnAssistantDoesNotHandInTheKey(params string[] values)
    {
        (await SendAsync(Verbs.Set, [SignInKeys.Setting, .. values], agent: true)).Error.ShouldNotBeNull().ShouldContain("is the person's to enter");

        _store.Kept.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheChecklistFollowsASignInFromItsCodeToItsEnd()
    {
        _store.Kept[GitHubSignIn.KeyEntry] = Key;

        var started = await SendAsync(Verbs.Setup, [SignInKeys.Check]);

        started.Error.ShouldBeNull();
        started.Way.ShouldNotBeNull().ShouldStartWith($"enter {FakeSignInServers.UserCode} at github.com/login/device until ");
        (await RowAsync()).Code.ShouldNotBeNull().Address.ShouldBe("https://github.com/login/device");
        var whole = (await Node.Client.GetSetupChecksAsync(Ct)).Response.ShouldNotBeNull().Checks;
        whole.ShouldContain(c => c.Key == NodeSetup.AutostartKey);
        whole[0].ShouldBe(await RowAsync(), "its button is the one that a person looks for");
        (await Node.Client.GetHeldSetupChecksAsync(Ct)).Response.ShouldNotBeNull().Checks[0].ShouldBe(await RowAsync(), "as it stands now there too");

        _servers.Person = "yes";
        await PassUntilAsync(async () => (await RowAsync()).Code is null);

        // The other checks are of a measurement some seconds old; this one is as it stands now.
        (await Node.Client.GetSetupChecksAsync(Ct)).Response.ShouldNotBeNull().Checks.Single(c => c.Key == SignInKeys.Check).Ok.ShouldBeTrue();
        (await SendAsync(Verbs.Setup, [SignInKeys.Check])).Error.ShouldNotBeNull().ShouldContain("signed in already, as ada");
        (await SendAsync(Verbs.Setup, [SignInKeys.End])).Error.ShouldBeNull();
        (await RowAsync()).ShouldSatisfyAllConditions(c => c.Ok.ShouldBeFalse(), c => c.Fix.ShouldBe("Sign in with GitHub"));
    }

    [Theory]
    [InlineData("yes", 0, "signed in as ada, since ")]
    [InlineData("access_denied", 1, "not signed in: it was cancelled at GitHub")]
    public async Task APersonAtATerminalHasTheCodeAndThenWhatCameOfIt(string person, int exit, string said)
    {
        _store.Kept[GitHubSignIn.KeyEntry] = Key;
        var (output, clock) = (new StringWriter(), new TimerTime(DateTimeOffset.UtcNow));

        var run = PilotCommand.InvokeCoreAsync(["--node-socket", Node.SocketPath, "settings", "setup", SignInKeys.Check], Node.Folder, output, output, "cli", bySession: false, console: false, Ct,
            agent: false, nodeClock: clock, prompt: TextReader.Null);
        await PassUntilAsync(() => Task.FromResult(_signIn.Check().Code is not null || run.IsCompleted), clock);
        _servers.Person = person;
        await PassUntilAsync(() => Task.FromResult(run.IsCompleted), clock);

        (await run).ShouldBe(exit, output.ToString());
        var lines = output.ToString();
        lines.ShouldContain($"enter {FakeSignInServers.UserCode} at github.com/login/device until ");
        lines.ShouldContain(said);
    }

    [Fact]
    public async Task ATerminalStopsWaitingWhenTheNodeShowsTheCodeForLongerThanItLasts()
    {
        _store.Kept[GitHubSignIn.KeyEntry] = Key;
        var (output, clock) = (new StringWriter(), new TimerTime(DateTimeOffset.UtcNow));

        var run = PilotCommand.InvokeCoreAsync(["--node-socket", Node.SocketPath, "settings", "setup", SignInKeys.Check], Node.Folder, output, output, "cli", bySession: false, console: false, Ct,
            agent: false, nodeClock: clock, prompt: TextReader.Null);
        // Only the terminal's clock moves: the node's code never runs out.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        while (!run.IsCompleted)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(5, limit.Token);
        }

        (await run).ShouldBe(1, output.ToString());
        output.ToString().ShouldContain("stopped waiting");
    }

    [Fact]
    public async Task WhereNobodyIsAtTheTerminalTheCommandSaysTheCodeAndDoesNotWait()
    {
        _store.Kept[GitHubSignIn.KeyEntry] = Key;
        var output = new StringWriter();

        (await PilotCommand.RunAsync(["--node-socket", Node.SocketPath, "settings", "setup", SignInKeys.Check], Node.Folder, output, output, Ct)).ShouldBe(0, output.ToString());

        output.ToString().ShouldContain($"enter {FakeSignInServers.UserCode} at github.com/login/device until ");
        (await RowAsync()).Code.ShouldNotBeNull();
    }
}
