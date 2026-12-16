using System.Diagnostics;

namespace Pilot.Ui;

/// <summary>The platform an editor is chosen for.</summary>
internal enum EditorPlatform
{
    Windows,
    MacOs,
    Linux,
}

/// <summary>The program and arguments that open a file in an editor, or why none does.</summary>
internal sealed record EditorChoice(string? Program, IReadOnlyList<string> Arguments, string? Refused)
{
    public static EditorChoice Run(string program, params string[] arguments) => new(program, arguments, null);
    public static EditorChoice Refuse(string why) => new(null, [], why);
}

/// <summary>
/// How a file the watchtower named is opened (PIL1860): in an editor, at its line, and never run. <see cref="Command"/> is a pure choice (VS Code's
/// <c>code --goto path:line</c> where <c>code</c> is on the PATH, else the platform's text editor: <c>notepad.exe</c> on Windows, <c>open -t</c> on macOS,
/// <c>VISUAL</c> or <c>EDITOR</c> elsewhere); <see cref="Start"/> starts it with <c>UseShellExecute</c> false. The file itself is never the program and
/// never handed to the shell, so a <c>.ps1</c>, <c>.cmd</c>, <c>.bat</c>, <c>.exe</c> or <c>.sh</c> is opened as text, never run. A session's words are
/// no reason to run a file on this machine.
/// </summary>
internal static class EditorOpen
{
    // What a Windows batch file's command line reads as more than a name: VS Code's <c>code.cmd</c> is one, and cmd.exe would run what follows these.
    private static readonly char[] CmdMeta = ['&', '|', '<', '>', '^', '%', '"', '!', '(', ')', '\r', '\n'];

    private static readonly HashSet<string> TerminalEditors = new(StringComparer.OrdinalIgnoreCase)
    {
        "vim", "vi", "nvim", "view", "nano", "pico", "emacs", "micro", "ed", "ex", "joe", "ne", "hx", "helix", "kak", "less", "more", "mcedit", "jed", "mg",
    };

    /// <summary>The platform this process runs on.</summary>
    public static EditorPlatform Current => OperatingSystem.IsWindows() ? EditorPlatform.Windows : OperatingSystem.IsMacOS() ? EditorPlatform.MacOs : EditorPlatform.Linux;

    /// <summary>
    /// The command that opens <paramref name="path"/> (at <paramref name="line"/> where the editor takes one), or the reason none does.
    /// </summary>
    /// <param name="findOnPath">The full path of a program on the PATH by its name, or null where it is not there.</param>
    /// <param name="env">An environment variable's value, or null.</param>
    public static EditorChoice Command(string path, int? line, Func<string, string?> findOnPath, EditorPlatform platform, Func<string, string?> env)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return EditorChoice.Refuse("There is no file name to open.");
        }
        if (path.Any(char.IsControl))
        {
            return EditorChoice.Refuse("The file name holds a control character, so it is not opened.");
        }
        // An editor reads a leading dash as one of its options, never as a file.
        if (path[0] == '-')
        {
            return EditorChoice.Refuse("The file name starts with a dash, which an editor would read as an option.");
        }
        var target = line is > 0 ? $"{path}:{line}" : path;
        if (findOnPath("code") is { Length: > 0 } code && (platform != EditorPlatform.Windows || !IsBatch(code) || path.IndexOfAny(CmdMeta) < 0))
        {
            return EditorChoice.Run(code, "--goto", target);
        }
        switch (platform)
        {
            case EditorPlatform.Windows:
                return EditorChoice.Run("notepad.exe", path);
            case EditorPlatform.MacOs:
                return EditorChoice.Run("open", "-t", path);
            default:
                var named = env("VISUAL") is { Length: > 0 } visual ? visual : env("EDITOR");
                var words = named?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
                if (words.Length == 0)
                {
                    return EditorChoice.Refuse("No editor is set: put VS Code's code on the PATH, or set VISUAL or EDITOR.");
                }
                // A terminal editor started from here has no terminal of its own (or fights the TUI for the one it has).
                if (TerminalEditors.Contains(System.IO.Path.GetFileNameWithoutExtension(words[0])))
                {
                    return EditorChoice.Refuse($"{words[0]} needs a terminal of its own. Put VS Code's code on the PATH, or set VISUAL to an editor with a window.");
                }
                return EditorChoice.Run(words[0], [.. words[1..], path]);
        }
    }

    private static bool IsBatch(string program) =>
        program.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || program.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    /// <summary>The full path of <paramref name="name"/> on this process's PATH (with the PATHEXT of Windows), or null.</summary>
    public static string? FindOnPath(string name)
    {
        var extensions = OperatingSystem.IsWindows() ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries) : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                try
                {
                    var candidate = System.IO.Path.Combine(dir.Trim('"'), name + extension);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // A PATH entry that is not a path.
                }
            }
        }
        return null;
    }

    /// <summary>This machine's choice for <paramref name="path"/>: <see cref="Command"/> on its PATH, platform and environment.</summary>
    public static EditorChoice Choose(string path, int? line) => Command(path, line, FindOnPath, Current, Environment.GetEnvironmentVariable);

    /// <summary>
    /// Starts <paramref name="choice"/> with <c>UseShellExecute</c> false, one argument at a time, and does not wait for it. Null when it started, else
    /// the sentence to say. Never the shell's own open.
    /// </summary>
    public static string? Start(EditorChoice choice)
    {
        if (choice is not { Program: { } program })
        {
            return choice.Refused ?? "No editor opens this file.";
        }
        var info = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in choice.Arguments)
        {
            info.ArgumentList.Add(argument);
        }
        try
        {
            // The editor runs on its own; the handle is not needed.
            Process.Start(info)?.Dispose();
            return null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return $"The editor {program} did not start: {e.Message}";
        }
    }
}
