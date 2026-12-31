using Part = Pilot.Node.MergeGuard.ShellPart;
using Word = Pilot.Node.MergeGuard.ShellWord;

namespace Pilot.Node.Flights;

// What the scan reads with the shell's words rather than line by line (#2246): >| overwrites, the text of bash -c and the guards.
public static partial class DestructiveScan
{
    private const string ClobberOp = ">| overwrite";

    /// <summary>One text a shell runs: the script's own, or the one an inner <c>bash -c</c> is given.</summary>
    /// <param name="Lines">The text's own lines; empty for the script's own, which the line-by-line reading has seen.</param>
    /// <param name="First">The first line of the script it stands on; a guard in it counts from here to <paramref name="Last"/>.</param>
    private sealed record Reading(List<Part> Parts, bool PowerShell, string[] Lines, Func<int, int> Line, int First, int Last);

    private static List<Reading> Readings(string script, bool powershell)
    {
        var parts = MergeGuard.Trace(script, powershell, n => n);
        List<Reading> readings = [new(parts, powershell, [], n => n, 1, int.MaxValue)];
        InnerTexts(parts, powershell, 0, readings);
        return readings;
    }

    // As PowerShellInBashScan goes into the text of bash -c and sh -c.
    private static void InnerTexts(List<Part> parts, bool powershell, int depth, List<Reading> into)
    {
        foreach (var part in parts)
        {
            foreach (var sub in part.Words.SelectMany(w => w.Subs))
            {
                InnerTexts(sub, powershell, depth, into);
            }
            var words = CommandWords(part);
            var from = words.Count - MergeGuard.Strip([.. words.Select(w => w.Text)], powershell).Count;
            if (from >= words.Count || depth >= OpaqueScan.Depth || !MergeGuard.Shells.Contains(MergeGuard.Name(words[from].Text)))
            {
                continue;
            }
            var args = words.Skip(from + 1).ToList();
            if (OpaqueScan.ShellOptions(args) is not (true, _, var at) || at >= args.Count)
            {
                continue;
            }
            var (text, line) = OpaqueScan.InnerText([args[at]]);
            var lines = text.Split('\n');
            var inner = MergeGuard.Trace(text, powershell: false, line);
            into.Add(new Reading(inner, false, lines, line, line(1), line(lines.Length)));
            InnerTexts(inner, powershell: false, depth + 1, into);
        }
    }

    // A redirection's operator and its target are no words of the command.
    private static List<Word> CommandWords(Part part) =>
        [.. part.Words.Where((w, i) => w.Operator is null && (i == 0 || part.Words[i - 1].Operator is null))];

    // The lines of the script's text on which >| overwrites something other than /dev/null.
    private static IEnumerable<int> Clobbers(List<Part> parts)
    {
        foreach (var part in parts)
        {
            for (var i = 0; i < part.Words.Count; i++)
            {
                var word = part.Words[i];
                if (word.Clobber && (i + 1 >= part.Words.Count || part.Words[i + 1].Text != "/dev/null"))
                {
                    yield return word.Line;
                }
                foreach (var line in word.Subs.SelectMany(Clobbers))
                {
                    yield return line;
                }
            }
        }
    }

    private static bool Is(Word word, string text) => word.Text == text && word.Code == text;

    /// <summary>
    /// The lines of bash or sh's exits that run when a check fails: <c>test || exit 1</c>, or an <c>exit</c> in the block such a check opens
    /// (<c>|| { ...; exit 1; }</c>, <c>then ...; exit 1; fi</c>), with other plain commands before it. Not one in a <c>( ... )</c>, or behind
    /// <c>&amp;&amp;</c> or <c>||</c> or in a nested <c>if</c>, loop or function inside that block.
    /// </summary>
    private static IEnumerable<int> BashExits(List<Part> parts)
    {
        // Each block open here: true for one a failed check opens.
        var blocks = new Stack<bool>();
        void Close()
        {
            if (blocks.Count > 0)
            {
                blocks.Pop();
            }
        }

        foreach (var part in parts)
        {
            var words = CommandWords(part);
            var (and, or) = (part.And, part.Or);
            var i = 0;
            for (var keyword = true; keyword && i < words.Count;)
            {
                switch (words[i].Code == words[i].Text ? words[i].Text : "")
                {
                    case "{":
                        blocks.Push(or);
                        break;
                    case "then":
                        blocks.Push(true);
                        break;
                    case "else":
                        Close();
                        blocks.Push(false);
                        break;
                    case "do" or "case":
                        blocks.Push(false);
                        break;
                    case "elif" or "fi" or "done" or "esac" or "}":
                        Close();
                        break;
                    case "if" or "while" or "until" or "!" or "time":
                        break;
                    default:
                        keyword = false;
                        break;
                }
                if (keyword)
                {
                    (and, or) = (false, false);
                    i++;
                }
            }
            if (i >= words.Count)
            {
                continue;
            }
            if (Is(words[i], "function") && Is(words[^1], "{"))
            {
                blocks.Push(false);
                continue;
            }
            if (!Is(words[i], "exit") || part.Scopes.Count > 0 || part.Background || part.Piped)
            {
                continue;
            }
            var checks = blocks.Count(check => check);
            if (checks == 0 ? or && i == 0 : checks == 1 && blocks.Peek() && !and && !or)
            {
                yield return words[i].Line;
            }
        }
    }

    // The same for pwsh, whose blocks are the { } the trace numbers: a check's is one opened right after if or elseif.
    private static IEnumerable<int> PowerShellExits(List<Part> parts)
    {
        var blocks = new Dictionary<int, bool>();
        for (var p = 0; p < parts.Count; p++)
        {
            var part = parts[p];
            var opened = p > 0 && parts[p - 1].Words is [var head, ..] && head.Text.ToLowerInvariant() is "if" or "elseif";
            foreach (var scope in part.Scopes)
            {
                if (!blocks.ContainsKey(scope))
                {
                    blocks[scope] = opened;
                    opened = false;
                }
            }
            var words = CommandWords(part);
            var i = words.FindIndex(w => w.Text.Equals("exit", StringComparison.OrdinalIgnoreCase) && w.Code == w.Text);
            if (i < 0)
            {
                continue;
            }
            var behindOr = i > 0 && words[i - 1].Text.Equals("-or", StringComparison.OrdinalIgnoreCase);
            var checks = part.Scopes.Count(scope => blocks[scope]);
            var runs = checks == 0
                ? behindOr || part.Or && i == 0
                : checks == 1 && i == 0 && blocks[part.Scopes[^1]] && !part.And && !part.Or && !part.Piped;
            if (runs)
            {
                yield return words[i].Line;
            }
        }
    }
}
