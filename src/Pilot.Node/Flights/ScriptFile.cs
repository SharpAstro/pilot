using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Word = Pilot.Node.MergeGuard.ShellWord;

namespace Pilot.Node.Flights;

/// <summary>Which program a script-file line names to run its file.</summary>
public enum ScriptRunner
{
    Pwsh,
    Bash,
    Sh,
    Python,

    /// <summary>The path alone, or <c>&amp;</c>-called: the file's extension (on Windows) or its shebang says what runs it.</summary>
    Bare,
}

/// <summary>A line that is one command running one script file (<see cref="ScriptFile.Recognise"/>).</summary>
/// <param name="Runner">What runs the file.</param>
/// <param name="File">The word that names it.</param>
/// <param name="Command">The whole line, as it stands.</param>
/// <param name="Program">The word that names the program; the file's own word for a bare path.</param>
/// <param name="MovesFolder">Whether a switch of pwsh changes the folder a relative file is read from.</param>
internal sealed record ScriptLine(ScriptRunner Runner, Word File, string Command, string Program, bool MovesFolder = false);

/// <summary>The file a review read, kept on the request and on the card.</summary>
/// <param name="Path">Its full path.</param>
/// <param name="Command">The line that runs it.</param>
/// <param name="Sha256">SHA-256 of the bytes read; null for a request read back from a card.</param>
public sealed record ScriptFileRef(string Path, string Command, string? Sha256);

/// <summary>What <see cref="ScriptFile.Of"/> made of a script-file line: the file's text in its language, or why it cannot be shown.</summary>
public sealed record ScriptFileRead(ScriptFileRef? File, string? Text, string? Shell, string? Refused);

/// <summary>
/// The script review reads the file (#2128): a job or check line that is one command running one script file is reviewed on the file's own text.
/// <see cref="Recognise"/> says which lines those are, from the line and its shell alone; <see cref="Of"/> then finds and reads the file, or says in
/// words why it cannot be shown. A line that is not such a command is reviewed as it always was.
/// </summary>
public static partial class ScriptFile
{
    /// <summary>The shell name a review gives a <c>.py</c> file: no shell parser reads it.</summary>
    public const string PythonShell = "python";

    private const string WayOut = "Fix that, or hand the script's text over inline.";

    private static readonly string[] Extensions = [".ps1", ".sh", ".py"];
    private static readonly SearchValues<char> AsciiLetters = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ");

    /// <summary>
    /// The script file <paramref name="script"/> (the text a review would read, in <paramref name="shell"/>) runs, when it is one command of a known shape:
    /// <c>pwsh [switches] -File X</c>, <c>pwsh X</c>, <c>bash|sh [switches] X</c>, <c>python|python3|py [switches] X</c>, or, in pwsh, a bare or
    /// <c>&amp;</c>-called path to a <c>.ps1</c> (a path to a <c>.sh</c> or <c>.py</c> is taken too, so it can be refused on Windows or read off it).
    /// Redirections are allowed; a chain, a pipe, a substitution or a second statement is not. Null for anything else.
    /// </summary>
    /// <param name="windows">Whether pwsh takes <c>/</c> switches; this machine's answer when left out.</param>
    internal static ScriptLine? Recognise(string script, string shell, bool? windows = null)
    {
        var command = script.Trim();
        if (command.Length == 0 || command.AsSpan().IndexOfAny('\n', '\r') >= 0)
        {
            return null;
        }
        var powershell = shell.StartsWith("pwsh", StringComparison.OrdinalIgnoreCase);
        var parts = MergeGuard.Trace(command, powershell, n => n);
        if (parts is not [var part] || part.Piped || part.Background || part.Defines || part.AfterGroup || part.Element || part.Pattern || part.And || part.Or
            || part.Heredocs.Count > 0 || part.Scopes.Count > 0)
        {
            return null;
        }
        var words = new List<Word>();
        for (var i = 0; i < part.Words.Count; i++)
        {
            if (part.Words[i].Operator is null)
            {
                words.Add(part.Words[i]);
            }
            else if (i + 1 < part.Words.Count && part.Words[i + 1].Operator is null)
            {
                // The redirection's file.
                if (part.Words[++i].Subs.Count > 0)
                {
                    return null;
                }
            }
        }
        if (words.Count == 0)
        {
            return null;
        }
        var program = words[0].Subs.Count == 0 ? MergeGuard.Name(words[0].Text).ToLowerInvariant() : "";
        var args = words[1..];
        var movesFolder = false;
        var (runner, file) = program switch
        {
            "pwsh" => (ScriptRunner.Pwsh, PwshFile(args, windows ?? OperatingSystem.IsWindows(), out movesFolder)),
            "bash" => (ScriptRunner.Bash, ShFile(args)),
            "sh" => (ScriptRunner.Sh, ShFile(args)),
            "python" or "python3" or "py" => (ScriptRunner.Python, PythonFile(args)),
            _ => (ScriptRunner.Bare, BareFile(words[0], part.Called, powershell)),
        };
        if (file is not { } named || named.Text.Length == 0 || named.Text == "-"
            || Path.GetExtension(named.Text).ToLowerInvariant() is ".cmd" or ".bat"
            // Python also runs a zip or compiled code, which is no one script file.
            || runner == ScriptRunner.Python && Path.GetExtension(named.Text).ToLowerInvariant() is ".pyz" or ".zip" or ".pyc"
            // A substitution among the other words is no script-file line; one that names the file is refused by Of.
            || words.Exists(w => !ReferenceEquals(w, named) && w.Subs.Count > 0))
        {
            return null;
        }
        return new ScriptLine(runner, named, command, words[0].Text, movesFolder);
    }

    // pwsh's switches, walked once up to the word that names the file: the words after it are the script's own.
    private static Word? PwshFile(List<Word> args, bool windows, out bool movesFolder)
    {
        movesFolder = false;
        for (var i = 0; i < args.Count; i++)
        {
            var word = args[i].Text;
            // pwsh takes one or two dashes, and on Windows a /, where /tmp/x.ps1 is a path.
            var switched = word.StartsWith("--", StringComparison.Ordinal) ? word[2..]
                : word.StartsWith('-') ? word[1..]
                : windows && word.Length > 1 && word[0] == '/' && word.AsSpan(1).IndexOfAnyExcept(AsciiLetters) < 0 ? word[1..]
                : null;
            if (switched is null)
            {
                return args[i];
            }
            var flag = switched.ToLowerInvariant();
            // A lone dash, -EncodedCommand, -Command and -CommandWithArgs take stdin or a text that is no file.
            if (flag.Length == 0 || flag is "ec" or "cwa" || "encodedcommand".StartsWith(flag, StringComparison.Ordinal) || "command".StartsWith(flag, StringComparison.Ordinal)
                || flag.Length > 7 && "commandwithargs".StartsWith(flag, StringComparison.Ordinal))
            {
                return null;
            }
            if ("file".StartsWith(flag, StringComparison.Ordinal))
            {
                return i + 1 < args.Count ? args[i + 1] : null;
            }
            movesFolder |= flag == "wd" || flag.Length > 1 && "workingdirectory".StartsWith(flag, StringComparison.Ordinal);
            i += OpaqueScan.PowerShellSwitchTakesValue(flag) ? 1 : 0;
        }
        return null;
    }

    private static Word? ShFile(List<Word> args)
    {
        var (file, _, _) = OpaqueScan.ShellArguments(args);
        return file is { } at ? args[at] : null;
    }

    private static Word? PythonFile(List<Word> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var word = args[i].Text;
            if (word == "--")
            {
                return i + 1 < args.Count ? args[i + 1] : null;
            }
            if (word.Length == 0 || word[0] != '-')
            {
                return args[i];
            }
            if (word == "-" || word.StartsWith("-V", StringComparison.Ordinal) || word is "--version" or "--help")
            {
                return null;
            }
            if (word.StartsWith("--", StringComparison.Ordinal))
            {
                i += word == "--check-hash-based-pycs" ? 1 : 0;
                continue;
            }
            for (var c = 1; c < word.Length; c++)
            {
                if (word[c] is 'c' or 'm' or 'h' or '?')
                {
                    return null;
                }
                if (word[c] is 'W' or 'X')
                {
                    // Its value is the rest of the word, else the next word.
                    i += c == word.Length - 1 ? 1 : 0;
                    break;
                }
            }
        }
        return null;
    }

    private static Word? BareFile(Word first, bool called, bool powershell)
    {
        // A quoted path with no & is a string to pwsh, not a command.
        if (powershell && !called && first.Code.Length == 0)
        {
            return null;
        }
        var text = first.Text;
        return text.AsSpan().IndexOfAny('/', '\\') >= 0 && Extensions.Contains(Path.GetExtension(text).ToLowerInvariant()) ? first : null;
    }

    /// <summary>
    /// The file <paramref name="script"/> runs, read from <paramref name="cwd"/>: null when the line is not a script-file line. The bytes are read once,
    /// and the SHA-256 and the text are both made from them. A file that cannot be shown gives <see cref="ScriptFileRead.Refused"/>, in words.
    /// </summary>
    /// <param name="gitBashOf">Finds Git Bash for a pwsh line that names bash; <see cref="GitBash.Resolve()"/> when left out.</param>
    public static ScriptFileRead? Of(string script, string shell, string cwd, bool windows, Func<string?>? gitBashOf = null)
    {
        if (Recognise(script, shell, windows) is not { } line)
        {
            return null;
        }
        var gitBash = shell.StartsWith("git-bash ", StringComparison.OrdinalIgnoreCase);
        var written = line.File.Text;
        var extension = Path.GetExtension(written).ToLowerInvariant();
        if (line.Runner == ScriptRunner.Bare && windows && extension is ".sh" or ".py")
        {
            return Refuse($"{written} is run as a bare path, which pwsh on Windows would open in a window of its own. Put {(extension == ".sh" ? "bash" : "python")} before it, or hand the script's text over inline.");
        }
        if (Unresolvable(line.File, gitBash && windows) is { } why)
        {
            return Refuse($"the script file {written} is named by {why}: give its full path. {WayOut}");
        }
        // pwsh -WorkingDirectory moves where a relative path is read from, so the node cannot say which file it is.
        if (line.MovesFolder && !Path.IsPathFullyQualified(written))
        {
            return Refuse($"the script file {written} is relative and the line changes the working folder: give its full path. {WayOut}");
        }
        string path;
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            // A $HOME in single quotes is the folder of that name, as the shell reads it.
            var shaped = written.StartsWith('~') && line.File.Code.StartsWith('~') || written.StartsWith('$') && !line.File.Literals.Contains(0) ? MergeGuard.ShellPath(written, windows, home)
                : gitBash ? MergeGuard.ShellPath(written, windows, "")
                : written;
            path = Path.GetFullPath(shaped, cwd);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Refuse($"{written} is not a path the node can read. {WayOut}");
        }
        // Python runs a folder by its __main__.py: no one script file, so the line is reviewed as it stands.
        if (line.Runner == ScriptRunner.Python && Directory.Exists(path))
        {
            return null;
        }
        // A pwsh line that names bash is checked by the Git Bash it names, else by this machine's: the bare bash Windows finds is WSL's.
        string? named = null;
        if (windows && !gitBash && line.Runner is ScriptRunner.Bash or ScriptRunner.Sh)
        {
            var bash = IsNamedBash(line.Program) ? line.Program : (gitBashOf ?? GitBash.Resolve)();
            if (bash is null)
            {
                return null;
            }
            named = ShellScript.ShellName(bash);
        }
        byte[] bytes;
        try
        {
            if (!File.Exists(path) || !windows && (path.StartsWith("/dev/", StringComparison.Ordinal) || path.StartsWith("/proc/", StringComparison.Ordinal)))
            {
                return Refuse($"the script file {path} is not there, so there is nothing to review. {WayOut}");
            }
            using var stream = File.OpenRead(path);
            // No encoding holds more than four bytes to a character: past this it is too long whatever it is.
            var most = (ScriptBlobDecoder.MaxTextCharacters + 1) * 4;
            var buffer = new byte[(int)Math.Min(stream.Length + 1, most + 1)];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (read > most)
            {
                return TooLong(path);
            }
            bytes = buffer[..read];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Refuse($"the script file {path} cannot be read ({ex.GetType().Name}), so there is nothing to review. {WayOut}");
        }
        if (TextOf(bytes) is not { } text || text.Contains('\0'))
        {
            return Refuse($"the script file {path} holds a NUL or is not valid text, so it cannot be shown to the review. {WayOut}");
        }
        if (text.Length > ScriptBlobDecoder.MaxTextCharacters)
        {
            return TooLong(path);
        }
        var language = line.Runner switch
        {
            ScriptRunner.Pwsh => "pwsh",
            ScriptRunner.Python => PythonShell,
            ScriptRunner.Bash => gitBash ? shell : named ?? "bash",
            ScriptRunner.Sh => gitBash ? shell : named ?? ShellScript.UnixShell,
            _ => BareShell(text, extension, windows),
        };
        if (language == PythonShell && PythonCoding(text) is { } coding)
        {
            return Refuse($"the script file {path} declares the coding {coding}, which Python would read as other text than the review is shown: it is not valid text for the review. {WayOut}");
        }
        // pwsh and Python end a line at a lone CR; bash does not.
        if (language is "pwsh" or PythonShell)
        {
            text = LoneCr().Replace(text, "\n");
        }
        return new ScriptFileRead(new ScriptFileRef(path, line.Command, Convert.ToHexString(SHA256.HashData(bytes))), text, language, null);
    }

    private static ScriptFileRead Refuse(string why) => new(null, null, null, $"{ScriptGate.RefusedWords}{why}");

    private static ScriptFileRead TooLong(string path) => Refuse(string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"the script file {path} is longer than the {ScriptBlobDecoder.MaxTextCharacters:N0} characters a review reads. {WayOut}"));

    // What keeps the node from knowing which file the word names; null when it can.
    private static string? Unresolvable(Word word, bool gitBash)
    {
        if (word.Subs.Count > 0)
        {
            return "a substitution";
        }
        var text = word.Text;
        for (var i = text.IndexOf('$'); i >= 0; i = text.IndexOf('$', i + 1))
        {
            // $HOME at the start is the user's folder, which the node knows.
            if (!word.Literals.Contains(i) && !(i == 0 && HomeAtStart().IsMatch(text)))
            {
                return "a variable";
            }
        }
        if (word.Code.StartsWith('~') && text.Length > 1 && text[1] is not ('/' or '\\'))
        {
            return "a ~user";
        }
        if (word.Code.AsSpan().IndexOfAny('*', '?', '[') >= 0 || word.Code.Contains('{') && word.Code.Contains('}'))
        {
            return "a pattern";
        }
        // Git Bash's own folders (/tmp, /usr) are not where Windows would look for them; /c/ is a drive.
        if (gitBash && text.StartsWith('/') && !text.StartsWith("//", StringComparison.Ordinal) && !(text.Length > 2 && char.IsAsciiLetter(text[1]) && text[2] == '/'))
        {
            return "a folder of Git Bash's own";
        }
        return null;
    }

    // A full path to a bash that is not the Windows folder's (WSL's).
    private static bool IsNamedBash(string program) =>
        program.Length > 2 && program[1] == ':' && program[2] is '\\' or '/' && !GitBash.UnderFolder(program, Environment.GetEnvironmentVariable("SystemRoot"));

    private static string BareShell(string text, string extension, bool windows)
    {
        if (!windows && text.StartsWith("#!", StringComparison.Ordinal))
        {
            var shebang = text.Split('\n')[0].TrimEnd();
            if (shebang.Contains("pwsh", StringComparison.Ordinal))
            {
                return "pwsh";
            }
            if (shebang.Contains("python", StringComparison.Ordinal))
            {
                return PythonShell;
            }
            if (shebang.Contains("bash", StringComparison.Ordinal))
            {
                return "bash";
            }
            if (shebang.EndsWith("sh", StringComparison.Ordinal) || shebang.Contains("sh ", StringComparison.Ordinal))
            {
                return ShellScript.UnixShell;
            }
        }
        return extension switch
        {
            ".py" => PythonShell,
            ".sh" => ShellScript.UnixShell,
            _ => "pwsh",
        };
    }

    // The text of the bytes, by their byte order mark, else UTF-8; null when they are not valid text.
    private static string? TextOf(byte[] bytes)
    {
        (Encoding encoding, int mark) = bytes switch
        {
            [0xFF, 0xFE, 0, 0, ..] => (new UTF32Encoding(bigEndian: false, byteOrderMark: false, throwOnInvalidCharacters: true), 4),
            [0, 0, 0xFE, 0xFF, ..] => (new UTF32Encoding(bigEndian: true, byteOrderMark: false, throwOnInvalidCharacters: true), 4),
            [0xEF, 0xBB, 0xBF, ..] => (new UTF8Encoding(false, throwOnInvalidBytes: true), 3),
            [0xFF, 0xFE, ..] => (new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true), 2),
            [0xFE, 0xFF, ..] => (new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true), 2),
            _ => ((Encoding)new UTF8Encoding(false, throwOnInvalidBytes: true), 0),
        };
        try
        {
            return encoding.GetString(bytes, mark, bytes.Length - mark);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // The coding a Python file declares on its first two lines, when Python would read it as other text than UTF-8; null else.
    private static string? PythonCoding(string text)
    {
        foreach (var line in text.Split('\n', 3).Take(2))
        {
            if (CodingLine().Match(line) is { Success: true } match)
            {
                var name = match.Groups[1].Value;
                var plain = name.ToLowerInvariant().Replace('_', '-');
                return plain is "utf-8" or "utf8" or "utf-8-sig" or "ascii" or "us-ascii" or "latin-1" or "latin1" or "iso-8859-1" or "cp1252" ? null : name;
            }
        }
        return null;
    }

    [GeneratedRegex(@"^[ \t\f]*#.*?coding[:=][ \t]*([-_.a-zA-Z0-9]+)")]
    private static partial Regex CodingLine();

    [GeneratedRegex(@"\r(?!\n)")]
    private static partial Regex LoneCr();

    [GeneratedRegex(@"^\$(?:HOME|\{HOME\})(?:$|[/\\])")]
    private static partial Regex HomeAtStart();
}
