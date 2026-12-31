namespace Pilot.Node.Flights;

/// <summary>An account at GitHub.</summary>
/// <param name="Number">Its number, which is the one to compare: it stays when the account is renamed, and its name may then go to somebody else.</param>
/// <param name="Name">What it is called now, for a person to read.</param>
public sealed record GitHubAccount(string Number, string Name)
{
    /// <summary>Reads gh's answer, the number and then the name on lines of their own; null when it is something else.</summary>
    public static GitHubAccount? Parse(string answer) =>
        answer.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is [var number, var name] && number.All(char.IsAsciiDigit) ? new GitHubAccount(number, name) : null;
}
