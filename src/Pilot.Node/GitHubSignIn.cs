using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Pilot.Node.Flights;
using SharpAstro.Firebase;

namespace Pilot.Node;

/// <summary>
/// This machine's sign-in with GitHub (#774). The relay, over which a machine is reached from outside the LAN, takes only who is signed in at pilot's own Firebase project. The person enters a code at github.com, on any device
/// they like, and neither a password nor a secret of the app passes through here (<see cref="FirebaseAuth"/>).
/// <para><b>It lets nobody in.</b> Who may command this node is a pairing's to say, as ever (<see cref="NodeLan"/>).</para>
/// <para><b>Whose it is.</b> Only the account that this machine's gh uses, told by its number. Who is signed in at github.com as somebody else would otherwise sign this machine in as them.</para>
/// <para><b>Where it is kept.</b> The login, and the key it is asked for with, are among the user's secrets (<see cref="UserSecrets"/>), in no settings file, and never in a line or a log. Whoever has the login is that account
/// at Firebase until it is disabled there.</para>
/// </summary>
/// <param name="builtIn">The key that this pilot carries (<see cref="KeyIn"/>), which one that the person entered goes before; null for a pilot that was built without.</param>
/// <param name="owner">The account that this machine's gh uses; null when gh cannot say.</param>
/// <param name="http">Asks GitHub and Google. Its own timeout is endless: every question has a limit of its own.</param>
public sealed class GitHubSignIn(UserSecrets secrets, string? builtIn, Func<CancellationToken, Task<GitHubAccount?>> owner, HttpClient http, TimeProvider time, ILogger<GitHubSignIn>? logger = null) : IDisposable
{
    // pilot's Firebase project and its app at GitHub. Neither is a secret: the one is in every login, the other in what a browser shows of a sign-in.
    internal const string Project = "sharpastro-pilot";
    private const string App = "Ov23liC5GMFrCOjiz68r";

    // Their names among the user's secrets.
    internal const string KeyEntry = "sign-in-key";
    internal const string LoginEntry = "sign-in";

    private const string For = "Only for remote connections";
    private const string KeySetting = $"enter it under Sign-in key on the Settings page, or with pilot settings set {SignInKeys.Setting} <key>";

    /// <summary>How long what Google said of the login stands before a look at the checklist asks again, and how long it does after no answer.</summary>
    private static readonly TimeSpan LookFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LookAgain = TimeSpan.FromMinutes(1);

    /// <summary>How long the checklist waits for that answer. The row says what is known without it, and the next look has it.</summary>
    private static readonly TimeSpan LookLimit = TimeSpan.FromSeconds(4);

    /// <summary>How long after no answer of Google's the last step of a sign-in is tried again: the person has done their part by then.</summary>
    private static readonly TimeSpan TryAgain = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _starting = new(1, 1);
    private Waiting? _waiting;
    private string? _said;
    private Task? _looking;
    private DateTimeOffset _lookedAt;
    private SignInProblem _found;
    private readonly SemaphoreSlim _renewing = new(1, 1);
    private (string Login, string Key, FirebaseSession Session)? _session;
    private string _foundDetail = "";

    private sealed class Waiting(GitHubLogin login, GitHubAccount owner, string? session)
    {
        public GitHubLogin Login => login;

        public GitHubAccount Owner => owner;

        /// <summary>The session that asked for the code; null for the person.</summary>
        public string? Session => session;

        public CancellationTokenSource Stop { get; } = new();
    }

    // Not a record: what it holds is not to be printed by accident.
    private sealed class Login(string token, GitHubAccount account, DateTimeOffset since)
    {
        public string Token => token;

        public GitHubAccount Account => account;

        public DateTimeOffset Since => since;
    }

    /// <summary>The key that a build of pilot carries: what <c>PILOT_SIGN_IN_KEY</c> was when it was built (Pilot.Node.csproj), as GitHub's builds have it. Null for one built without.</summary>
    internal static string? KeyIn(Assembly build) =>
        build.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(static about => about.Key == "SignInKey")?.Value?.Trim() is { Length: > 0 } key ? key : null;

    /// <summary>Where the key is from, which is all that is ever said of it: <c>set</c> when the person entered it, <c>built in</c>, or nothing when there is none.</summary>
    public string KeySaid => Read(KeyEntry) is not null ? "set" : builtIn is not null ? "built in" : "";

    private bool HasKey => ReadKey() is not null;

    // What to do about a refusal, for one that is about the key by Google's own words ("API key not valid. ..."). Any other, such as GitHub's of pilot's app there, is not put right by another key.
    private string AboutKey(string refusal) => !refusal.Replace('_', ' ').Contains("API key", StringComparison.OrdinalIgnoreCase) ? ""
        : Read(KeyEntry) is null ? ". An update of pilot may bring a newer key" : ". Is the setting Sign-in key the right one?";

    /// <summary>The number of the account at GitHub that this machine is signed in as; null when it is not signed in.</summary>
    public string? AccountNumber => ReadLogin()?.Account.Number;

    /// <summary>What that account is called; null when it is not signed in.</summary>
    public string? AccountName => ReadLogin()?.Account.Name;

    /// <summary>Called when this machine was signed in, or is signed in no more.</summary>
    internal event Action<SignInChange>? Changed;

    /// <summary>A token that shows this machine's login to the relay, good for some minutes at least. Null when there is none: with why, for something that the person has to put right, and without when Google did not answer.</summary>
    public async Task<(string? Token, string? Refused)> TokenAsync(CancellationToken cancellationToken)
    {
        await _renewing.WaitAsync(cancellationToken);
        try
        {
            if (ReadLogin() is not { } login || ReadKey() is not { } key)
            {
                return (null, "This computer is not signed in with GitHub");
            }
            if (_session is not { } held || held.Login != login.Token || held.Key != key)
            {
                var answer = await With(key).ResumeAsync(login.Token, cancellationToken);
                if (!answer.Ok)
                {
                    return Failed(login, answer.Problem, answer.Detail);
                }
                held = (Kept(login, answer.Value), key, answer.Value);
                _session = held;
            }
            var token = await held.Session.TokenAsync(cancellationToken);
            if (held.Session.Ended)
            {
                _session = null;
                return Failed(login, SignInProblem.Ended, "it was renewed no more");
            }
            _session = held with { Login = Kept(login, held.Session) };
            // The one before, when Google could not be asked for another: it is no use once it is over, and whoever it is shown to would take it for a login that does not count.
            return Remote.LoginCheck.EndOf(token) <= time.GetUtcNow() ? (null, null) : (token, null);
        }
        finally
        {
            _renewing.Release();
        }
    }

    // The login as it is after Google renewed it, which may have brought another one.
    private string Kept(Login login, FirebaseSession session)
    {
        lock (_gate)
        {
            if (session.RefreshToken != login.Token && ReadLogin()?.Token == login.Token)
            {
                Keep(new Login(session.RefreshToken, login.Account, login.Since));
            }
            return session.RefreshToken;
        }
    }

    private (string? Token, string? Refused) Failed(Login login, SignInProblem problem, string detail)
    {
        SignInChange? over = null;
        lock (_gate)
        {
            (_lookedAt, _found, _foundDetail) = (time.GetUtcNow(), problem, detail);
            if (problem == SignInProblem.Ended && ReadLogin()?.Token == login.Token)
            {
                over = EndedByGoogle(login, detail);
            }
        }
        Say(over);
        return (null, problem == SignInProblem.Unreachable ? null : $"Google refuses this computer's login ({detail}): sign in with GitHub again");
    }

    // Under the gate: that login is no use any more, so it is forgotten, and the row says why. What to say of it once the gate is open: nothing where it could not be forgotten, as it counts on then.
    private SignInChange? EndedByGoogle(Login login, string detail)
    {
        var kept = Keep(LoginEntry, null);
        (_found, _said) = (SignInProblem.None, $"Google ended the login of {login.Account.Name} ({detail}): sign in again");
        logger?.LogWarning("sign-in: the login of {Account} is over ({Detail})", login.Account.Name, detail);
        return kept is null ? new SignInChange(login.Account.Name, IsIn: false, Why: $"Google ended the login: {detail}") : null;
    }

    private void Say(SignInChange? change)
    {
        if (change is { } said)
        {
            Changed?.Invoke(said);
        }
    }

    /// <summary>The row of the setup checklist, once Google was asked about the login where that is due.</summary>
    public async Task<SetupCheck> CheckAsync(CancellationToken cancellationToken)
    {
        if (Look() is { } looking)
        {
            await Task.WhenAny(looking, Task.Delay(LookLimit, time, cancellationToken));
        }
        return Check();
    }

    /// <summary>The row of the setup checklist, as far as is known without asking anybody.</summary>
    public SetupCheck Check()
    {
        lock (_gate)
        {
            var row = new SetupCheck { Key = SignInKeys.Check, Title = "pilot signed in with GitHub", Ok = false, Optional = true, Line = "", Runs = "asks Google", Said = _said };
            if (_waiting is { Login: var code })
            {
                return row with
                {
                    Line = $"enter {code.UserCode} at {Shown(code.Address)} until {code.ExpiresAt.ToLocalTime():HH:mm}",
                    Code = new SetupCode { Code = code.UserCode, Address = code.Address.ToString() },
                    Also = new SetupAction { Label = "Stop signing in", Key = SignInKeys.End },
                };
            }
            if (ReadLogin() is { } login)
            {
                var signedOut = new SetupAction { Label = "Sign out", Key = SignInKeys.End };
                var who = $"as {login.Account.Name}, since {login.Since.ToLocalTime().ToString("d MMMM yyyy", CultureInfo.InvariantCulture)}";
                return _found switch
                {
                    _ when !HasKey => row with { Line = $"{who}, but its key is gone: {KeySetting}", Also = signedOut },
                    SignInProblem.Refused => row with { Line = $"{who}, and Google refuses it now ({_foundDetail}){AboutKey(_foundDetail)}", Also = signedOut },
                    SignInProblem.Unreachable => row with { Ok = true, Line = $"{who}. Google did not answer just now", Also = signedOut },
                    _ => row with { Ok = true, Line = who, Also = signedOut },
                };
            }
            return HasKey
                ? row with { Line = $"not signed in. {For}", Fix = "Sign in with GitHub" }
                : row with { Line = $"needs its key first, as this pilot was built without one: {KeySetting}. {For}" };
        }
    }

    /// <summary>Asks GitHub for a code, which <see cref="Check"/> then shows, and waits for the person to enter it. Null once there is a code; else why there is none.</summary>
    /// <param name="session">The session that does it for the person; null for the person.</param>
    public async Task<string?> StartAsync(string? session, CancellationToken cancellationToken)
    {
        await _starting.WaitAsync(cancellationToken);
        try
        {
            lock (_gate)
            {
                if (_waiting is not null)
                {
                    return null;
                }
            }
            if (ReadLogin() is { Account.Name: var already })
            {
                return $"signed in already, as {already}: sign out first (pilot settings setup {SignInKeys.End})";
            }
            if (ReadKey() is not { } key)
            {
                return $"its key is missing: {KeySetting}";
            }
            if (await OwnerAsync(cancellationToken) is not { } account)
            {
                return "gh does not say whose account it uses here, and no other may sign in: see that gh is installed and signed in (gh auth login)";
            }
            var asked = await With(key).StartGitHubLoginAsync(App, cancellationToken);
            if (!asked.Ok)
            {
                return asked.Problem == SignInProblem.Unreachable ? "GitHub did not answer: try again later" : $"GitHub refused it ({asked.Detail})";
            }
            var waiting = new Waiting(asked.Value, account, session);
            lock (_gate)
            {
                (_waiting, _said) = (waiting, null);
            }
            _ = WaitAsync(waiting);
            return null;
        }
        finally
        {
            _starting.Release();
        }
    }

    private async Task<GitHubAccount?> OwnerAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await owner(cancellationToken);
        }
        // There is no gh here, or it hangs.
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning("sign-in: gh did not say whose account it uses: {Why}", ex.Message);
            return null;
        }
    }

    /// <summary>Stops a sign-in that waits for its person, or forgets the login. Null when that is done; else why it is not.</summary>
    /// <param name="session">The session that does it for the person; null for the person.</param>
    public string? End(string? session)
    {
        SignInChange over;
        lock (_gate)
        {
            if (_waiting is { } waiting)
            {
                (_waiting, _said) = (null, null);
                waiting.Stop.Cancel();
                return null;
            }
            if (ReadLogin() is not { } login)
            {
                return "pilot is not signed in here";
            }
            _said = null;
            if (Keep(LoginEntry, null) is { } why)
            {
                return why;
            }
            over = new SignInChange(login.Account.Name, IsIn: false, session);
        }
        Say(over);
        return null;
    }

    /// <summary>Keeps the key that a sign-in needs, or forgets it (null), and then the built-in one counts again. Null when that is done; else why it is not.</summary>
    public string? KeepKey(string? key)
    {
        lock (_gate)
        {
            // What was found with the one before says nothing of this one.
            _lookedAt = default;
            _found = SignInProblem.None;
            return Keep(KeyEntry, key);
        }
    }

    // Waits for the person until they entered the code, said no or let it run out, or until it is stopped.
    private async Task WaitAsync(Waiting waiting)
    {
        try
        {
            var signedIn = await waiting.Login.WaitAsync(waiting.Stop.Token);
            while (signedIn.Problem == SignInProblem.Unreachable && time.GetUtcNow() < waiting.Login.ExpiresAt)
            {
                await Task.Delay(TryAgain, time, waiting.Stop.Token);
                signedIn = await waiting.Login.WaitAsync(waiting.Stop.Token);
            }
            var said = signedIn.Problem switch
            {
                SignInProblem.None => null,
                SignInProblem.Declined => "it was cancelled at GitHub",
                SignInProblem.Expired => "nobody entered the code in time",
                SignInProblem.Unreachable => "GitHub said yes, and Google did not answer in time: sign in again",
                _ => $"it was refused ({signedIn.Detail}){AboutKey(signedIn.Detail)}",
            };
            SignInChange? done;
            lock (_gate)
            {
                if (_waiting != waiting)
                {
                    return;
                }
                _waiting = null;
                _said = signedIn.Ok ? Take(signedIn.Value, waiting.Owner) : said;
                done = _said is null ? new SignInChange(waiting.Owner.Name, IsIn: true, waiting.Session) : null;
                logger?.LogInformation("sign-in: {Outcome}", _said ?? $"signed in as {waiting.Owner.Name}");
            }
            Say(done);
        }
        catch (OperationCanceledException) when (waiting.Stop.IsCancellationRequested)
        {
            // Stopped: whoever did that has taken it off the row.
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "sign-in: it failed");
            lock (_gate)
            {
                if (_waiting == waiting)
                {
                    (_waiting, _said) = (null, $"it failed: {ex.Message}");
                }
            }
        }
    }

    // Keeps the login of the account that is asked for, and of no other. Null when it is kept; else why it is not.
    private string? Take(FirebaseSession session, GitHubAccount account)
    {
        if (session.GitHubId != account.Number)
        {
            return $"that was another account than {account.Name}, which gh uses here, so nothing was kept: sign in at github.com as {account.Name} first";
        }
        (_found, _lookedAt) = (SignInProblem.None, time.GetUtcNow());
        return Keep(new Login(session.RefreshToken, account, time.GetUtcNow()));
    }

    // Asks Google whether the login still stands, when that was not done lately. It is asked for a new token, which is how it says so.
    private Task? Look()
    {
        lock (_gate)
        {
            if (_looking is not null)
            {
                return _looking;
            }
            if (time.GetUtcNow() - _lookedAt < (_found == SignInProblem.Unreachable ? LookAgain : LookFor) || ReadKey() is not { } key || ReadLogin() is not { } login)
            {
                return null;
            }
            return _looking = LookAsync(key, login);
        }
    }

    private async Task LookAsync(string key, Login login)
    {
        // Off the lock it is started under.
        await Task.Yield();
        SignInResult<FirebaseSession> answer;
        SignInChange? over = null;
        try
        {
            answer = await With(key).ResumeAsync(login.Token);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "sign-in: the login could not be looked at");
            answer = new(null, SignInProblem.Unreachable, ex.Message);
        }
        lock (_gate)
        {
            _looking = null;
            // Another key meanwhile: what the one before got says nothing of this one, which the next look asks with.
            if (ReadKey() != key)
            {
                return;
            }
            _lookedAt = time.GetUtcNow();
            // Signed out meanwhile, or in anew.
            if (ReadLogin()?.Token != login.Token)
            {
                return;
            }
            (_found, _foundDetail) = (answer.Problem, answer.Detail);
            if (answer.Problem == SignInProblem.Ended)
            {
                over = EndedByGoogle(login, answer.Detail);
            }
            else if (answer.Ok && answer.Value.RefreshToken != login.Token)
            {
                Keep(new Login(answer.Value.RefreshToken, login.Account, login.Since));
            }
        }
        Say(over);
    }

    private FirebaseAuth With(string key) => new(new FirebaseConfig(key, Project, DatabaseUrl: ""), http, time);

    private string? ReadKey() => Read(KeyEntry) ?? builtIn;

    private Login? ReadLogin()
    {
        using var kept = CloudJson.TryParse(Read(LoginEntry));
        var root = kept?.RootElement ?? default;
        var (token, number, name) = (CloudJson.StringOr(root, "token"), CloudJson.StringOr(root, "number"), CloudJson.StringOr(root, "name"));
        return token.Length > 0 && number.Length > 0 && DateTimeOffset.TryParse(CloudJson.StringOr(root, "since"), CultureInfo.InvariantCulture, out var since)
            ? new Login(token, new GitHubAccount(number, name), since)
            : null;
    }

    private string? Keep(Login login) => Keep(LoginEntry,
        $$"""{"token":{{CloudJson.Quote(login.Token)}},"number":{{CloudJson.Quote(login.Account.Number)}},"name":{{CloudJson.Quote(login.Account.Name)}},"since":{{CloudJson.Quote(login.Since.ToString("O", CultureInfo.InvariantCulture))}}}""");

    private string? Read(string entry)
    {
        try
        {
            return secrets.Store.Get(entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            logger?.LogWarning("sign-in: {Place} cannot be read: {Why}", secrets.Where(entry), ex.Message);
            return null;
        }
    }

    private string? Keep(string entry, string? value)
    {
        try
        {
            secrets.Store.Set(entry, value);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return $"{secrets.Where(entry)} did not take it: {ex.Message}";
        }
    }

    // As a person types it: https is understood, and the page needs no more.
    private static string Shown(Uri address) => address.Host + address.AbsolutePath;

    public void Dispose()
    {
        lock (_gate)
        {
            _waiting?.Stop.Cancel();
            _waiting = null;
        }
        http.Dispose();
    }
}

/// <summary>This machine was signed in with GitHub, or is signed in no more.</summary>
/// <param name="Account">What the account is called.</param>
/// <param name="IsIn">Whether it is signed in as that now; else it was until now.</param>
/// <param name="Session">The session that did it for this machine's person; null for the person, and where <paramref name="Why"/> says how it came.</param>
/// <param name="Why">Why it is over though nobody here signed out; null otherwise.</param>
internal readonly record struct SignInChange(string Account, bool IsIn, string? Session = null, string? Why = null);
