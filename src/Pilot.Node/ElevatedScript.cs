using System.Security.Cryptography;
using System.Text;

namespace Pilot.Node;

/// <summary>
/// A PowerShell script that setup has Windows run as administrator (the firewall's rules, Defender's exclusions, the crash-dump setting), once the person agrees. The command line that Windows asks about holds the
/// script itself, so what runs is what they were asked about, whatever has become of any file meanwhile.
/// </summary>
/// <remarks>
/// One too long for a command line stands in a file, and the command line holds a short loader with that file's SHA-256: it reads the file once, runs nothing when the hash is another one, and runs the text it has read.
/// Either way <see cref="SystemModulesOnly"/> comes first.
/// </remarks>
internal static class ElevatedScript
{
    /// <summary>
    /// The longest arguments that are handed over as they are. <c>ShellExecuteEx</c>, which asks for the elevation, passes on some 32,700 characters and refuses a longer line whole (tried on Windows 11, 2026-12-27).
    /// </summary>
    internal const int LongestArguments = 30_000;

    /// <summary>
    /// What every script begins with: PowerShell looks for the modules that its commands come from in its own folder, in those of Program Files and in the system's, which only an administrator writes to. It would look in the person's own folder first,
    /// which any program of theirs writes to. No command stands in it, as that one would still be looked for there.
    /// </summary>
    internal const string SystemModulesOnly =
        "$env:PSModulePath = [string]::Join(';', @([IO.Path]::Combine($PSHOME, 'Modules'), "
        + "[IO.Path]::Combine([Environment]::GetFolderPath('ProgramFiles'), 'PowerShell', 'Modules'), "
        + "[IO.Path]::Combine([Environment]::GetFolderPath('ProgramFiles'), 'WindowsPowerShell', 'Modules'), "
        + "[IO.Path]::Combine([Environment]::GetFolderPath('System'), 'WindowsPowerShell', 'v1.0', 'Modules')))\n";

    /// <summary>Has <paramref name="elevate"/> (<see cref="NodeSetup.RunElevated"/>) run <paramref name="script"/> and wait for it; false when the prompt was refused or did not open.</summary>
    public static bool Run(string script, Func<string, string, bool> elevate)
    {
        // A console of its own with no window, so the person sees the prompt and nothing else.
        var host = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe");
        if (Arguments(script) is { Length: <= LongestArguments } whole)
        {
            return elevate(host, whole);
        }
        var bytes = Encoding.UTF8.GetBytes(script);
        var file = Path.Combine(Path.GetTempPath(), $"pilot-{Guid.NewGuid():N}.ps1");
        try
        {
            File.WriteAllBytes(file, bytes);
            return elevate(host, Arguments(Loader(file, bytes)));
        }
        finally
        {
            Flights.ShellScript.Delete(file);
        }
    }

    /// <summary>The script that runs what <paramref name="file"/> holds when that is <paramref name="bytes"/>, and nothing otherwise.</summary>
    internal static string Loader(string file, byte[] bytes) =>
        $"$read = [IO.File]::ReadAllBytes({Quoted(file)})\n"
        + $"if ([BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($read)) -ne '{BitConverter.ToString(SHA256.HashData(bytes))}') {{ exit 1 }}\n"
        + "& ([scriptblock]::Create([Text.Encoding]::UTF8.GetString($read)))";

    private static string Arguments(string script) =>
        $"--headless {Shell()} -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(SystemModulesOnly + script))}";

    // Where PowerShell's installer puts it, which only an administrator writes to; a pwsh installed another way is found by its name.
    private static string Shell() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe") is var installed && File.Exists(installed) ? $"\"{installed}\"" : "pwsh";

    /// <summary><paramref name="text"/> as a string that PowerShell takes as it stands: in single quotes, each one in it doubled, the typographic ones too, which PowerShell reads as quotes.</summary>
    internal static string Quoted(string text) => $"'{string.Concat(text.Select(c => Flights.ShellLine.SingleQuote(c) ? $"{c}{c}" : $"{c}"))}'";
}
