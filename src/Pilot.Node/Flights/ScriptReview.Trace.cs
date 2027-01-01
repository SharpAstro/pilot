using Part = Pilot.Node.MergeGuard.ShellPart;
using Word = Pilot.Node.MergeGuard.ShellWord;

namespace Pilot.Node.Flights;

// What the scan reads with the shell's words rather than line by line (#2246): >| overwrites, the text of bash -c and the guards.
public static partial class DestructiveScan
{
    private const string ClobberOp = ">| overwrite";

    /// <summary>One text a shell runs: the script's own, or the one an inner <c>bash -c</c> is given.</summary>
    /// <param name="Lines">The text's own lines; empty for the script's own, which the line-by-line reading has seen.</param>
    private sealed record Reading(List<Part> Parts, bool PowerShell, string[] Lines, Func<int, int> Line);

    private static List<Reading> Readings(string script, bool powershell)
    {
        var parts = MergeGuard.Trace(script, powershell, n => n);
        List<Reading> readings = [new(parts, powershell, [], n => n)];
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
            into.Add(new Reading(inner, false, lines, line));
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

    /// <summary>An exit that runs when a check fails, and the lines of the script it guards: those after it from <paramref name="First"/> to <paramref name="Last"/>.</summary>
    private sealed record Guard(int Line, int First, int Last);

    /// <summary>
    /// The guards of the script's own commands, and of each text of more than one line a quoted word or a heredoc holds: the lines in it are listed
    /// as operations whatever shell it is handed to (<c>ssh</c>, <c>wsl</c>, a heredoc), so its exits are read too, for its own lines only.
    /// </summary>
    private static List<Guard> Guards(List<Part> parts, bool powershell)
    {
        List<Guard> into = [.. Exits(parts, powershell, 1, int.MaxValue)];
        TextGuards(parts, 0, into);
        return into;
    }

    private static void TextGuards(List<Part> parts, int depth, List<Guard> into)
    {
        if (depth >= OpaqueScan.Depth)
        {
            return;
        }
        foreach (var part in parts)
        {
            // The shell named last before the text is the one that gets it: bash -c '...', ssh pi pwsh -c '...', bash -s and a heredoc.
            bool? named = null;
            foreach (var word in part.Words.Concat(part.Heredocs.Select(h => h.Body)))
            {
                var name = word.Text.Contains('\n') ? "" : MergeGuard.Name(word.Text).ToLowerInvariant();
                named = MergeGuard.Shells.Contains(name) ? false : name is "pwsh" or "powershell" ? true : named;
                foreach (var sub in word.Subs)
                {
                    TextGuards(sub, depth, into);
                }
                if (!word.Text.Contains('\n') || word.Lines.Count == 0)
                {
                    continue;
                }
                var (text, line) = OpaqueScan.InnerText([word]);
                var (first, last) = (line(1), line(text.Split('\n').Length));
                var bash = MergeGuard.Trace(text, powershell: false, line);
                var pwsh = MergeGuard.Trace(text, powershell: true, line);
                var asPowerShell = named ?? WrittenForPowerShell(bash);
                // A block of one shell does not end where the other looks for its end, so a text is read as one of them. Where nothing tells which,
                // no block's words are in it, and pwsh's reading adds only the exits bash's has not.
                List<Guard> guards = [.. Exits(asPowerShell is true ? pwsh : bash, asPowerShell is true, first, last)];
                if (asPowerShell is null)
                {
                    guards.AddRange(Exits(pwsh, true, first, last).Where(g => !guards.Exists(b => b.Line == g.Line)).ToList());
                }
                into.AddRange(guards);
                if (asPowerShell is not true)
                {
                    TextGuards(bash, depth + 1, into);
                }
                if (asPowerShell is not false)
                {
                    TextGuards(pwsh, depth + 1, into);
                }
            }
        }
    }

    // Which shell a text is written for, by the words of its blocks as bash reads them: bash closes each if, loop and case with a word of its own,
    // pwsh never does. Null when it has neither shell's.
    private static bool? WrittenForPowerShell(List<Part> parts)
    {
        var starts = Starts(parts).ToList();
        return starts.Exists(w => w is "then" or "fi" or "done" or "esac") ? false
            : starts.Exists(w => w.ToLowerInvariant() is "if" or "elseif" or "switch" or "catch") ? true
            : null;
    }

    // The first word of each command, past a } that closes a block before it.
    private static IEnumerable<string> Starts(List<Part> parts) =>
        parts.SelectMany(p => CommandWords(p).SkipWhile(w => Is(w, "}")).Take(1).Where(w => w.Code == w.Text).Select(w => w.Text)
            .Concat(p.Words.SelectMany(w => w.Subs).SelectMany(Starts)));

    private static IEnumerable<Guard> Exits(List<Part> parts, bool powershell, int first, int last) =>
        powershell ? PowerShellExits(parts, first, last) : BashExits(parts, first, last);

    /// <summary>A block open in a bash or pwsh text.</summary>
    /// <param name="check">Whether a failed check opens it: <c>then</c>, <c>else</c> or <c>|| {</c>.</param>
    /// <param name="conditional">Whether it may not run, so that an exit inside it says nothing of what stands after it.</param>
    private sealed class Block(bool check, bool conditional)
    {
        public bool Check => check;

        public bool Conditional => conditional;

        public int End { get; set; } = int.MaxValue;
    }

    // The last line each ( ) or { } holds a command on.
    private static Dictionary<int, int> ScopeEnds(List<Part> parts)
    {
        var ends = new Dictionary<int, int>();
        foreach (var part in parts)
        {
            var end = LastLine(part);
            foreach (var scope in part.Scopes)
            {
                ends[scope] = Math.Max(end, ends.GetValueOrDefault(scope));
            }
        }
        return ends;
    }

    private static int LastLine(Part part) =>
        part.Words.Concat(part.Heredocs.Select(h => h.Body))
            .SelectMany(w => w.Lines.Concat(w.Subs.SelectMany(sub => sub.Select(LastLine))))
            .DefaultIfEmpty()
            .Max();

    /// <summary>
    /// The exits of bash or sh that run when a check fails: <c>test || exit 1</c>, or an <c>exit</c> in the block such a check opens
    /// (<c>|| { ...; exit 1; }</c>, <c>then ...; exit 1; fi</c>, <c>else ...; exit 1; fi</c>), with other plain commands before it, and not behind
    /// <c>&amp;&amp;</c> or <c>||</c> or in a nested <c>if</c>, loop or function inside that block. Each guards up to the end of what holds the check:
    /// a block that may not run, a <c>( ... )</c> or a <c>$( ... )</c>, else the rest of the text.
    /// </summary>
    private static List<Guard> BashExits(List<Part> parts, int first, int last)
    {
        var found = new List<(int Line, Block? Within, int ScopeEnd)>();
        var guards = new List<Guard>();
        var scopes = ScopeEnds(parts);
        var blocks = new Stack<Block>();
        void Open(bool check, bool conditional) => blocks.Push(new Block(check, conditional));
        void Close(int line)
        {
            if (blocks.TryPop(out var block))
            {
                block.End = line;
            }
        }

        foreach (var part in parts)
        {
            // A $( ... ) is a shell of its own: its exits guard its own lines.
            foreach (var sub in part.Words.Concat(part.Heredocs.Select(h => h.Body)).SelectMany(w => w.Subs))
            {
                var end = sub.Select(LastLine).DefaultIfEmpty().Max();
                guards.AddRange(BashExits(sub, first, Math.Min(last, end)));
            }
            var words = CommandWords(part);
            var (and, or) = (part.And, part.Or);
            var i = 0;
            for (var keyword = true; keyword && i < words.Count;)
            {
                switch (words[i].Code == words[i].Text ? words[i].Text : "")
                {
                    case "{":
                        Open(check: or, conditional: and || or);
                        break;
                    case "then":
                        Open(check: true, conditional: true);
                        break;
                    case "else":
                        Close(words[i].Line);
                        Open(check: true, conditional: true);
                        break;
                    case "do":
                        Open(check: false, conditional: false);
                        break;
                    case "case":
                        Open(check: false, conditional: true);
                        break;
                    case "elif" or "fi" or "done" or "esac" or "}":
                        Close(words[i].Line);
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
                Open(check: false, conditional: false);
                continue;
            }
            if (!Is(words[i], "exit") || part.Background || part.Piped)
            {
                continue;
            }
            // Behind || it is the check's own exit; else it ends the check's block, which is then no part of what holds it.
            var behindOr = or && i == 0;
            if (!behindOr && !(blocks.TryPeek(out var top) && top.Check && !and && !or))
            {
                continue;
            }
            var within = blocks.Skip(behindOr ? 0 : 1).FirstOrDefault(b => b.Conditional);
            found.Add((words[i].Line, within, part.Scopes.Count > 0 ? scopes[part.Scopes[^1]] : int.MaxValue));
        }
        // A block's end is known once it has closed.
        guards.AddRange(found.Select(f => new Guard(f.Line, first, Math.Min(last, Math.Min(f.Within?.End ?? int.MaxValue, f.ScopeEnd)))));
        return guards;
    }

    // The same for pwsh, whose blocks are the { } the trace numbers: a check's is one opened right after if, elseif or else.
    private static List<Guard> PowerShellExits(List<Part> parts, int first, int last)
    {
        var guards = new List<Guard>();
        var ends = ScopeEnds(parts);
        var blocks = new Dictionary<int, Block>();
        for (var p = 0; p < parts.Count; p++)
        {
            var part = parts[p];
            // As in bash, the exits in a $( ... ), @( ... ) or ( ... ) guard its own lines.
            foreach (var sub in part.Words.SelectMany(w => w.Subs))
            {
                var end = sub.Select(LastLine).DefaultIfEmpty().Max();
                guards.AddRange(PowerShellExits(sub, first, Math.Min(last, end)));
            }
            var head = p > 0 && parts[p - 1].Words is [var word, ..] ? word.Text.ToLowerInvariant() : "";
            var opened = head is "if" or "elseif" or "else";
            foreach (var scope in part.Scopes)
            {
                if (!blocks.ContainsKey(scope))
                {
                    blocks[scope] = new Block(opened, opened || head is "catch" or "switch" || part.And || part.Or) { End = ends[scope] };
                    opened = false;
                }
            }
            var words = CommandWords(part);
            var i = words.FindIndex(w => w.Text.Equals("exit", StringComparison.OrdinalIgnoreCase) && w.Code == w.Text);
            if (i < 0 || part.Background)
            {
                continue;
            }
            var behindOr = i > 0 && words[i - 1].Text.Equals("-or", StringComparison.OrdinalIgnoreCase) || part.Or && i == 0;
            if (!behindOr && !(i == 0 && part.Scopes.Count > 0 && blocks[part.Scopes[^1]].Check && !part.And && !part.Or && !part.Piped))
            {
                continue;
            }
            var within = part.Scopes.Reverse().Skip(behindOr ? 0 : 1).Select(s => blocks[s]).FirstOrDefault(b => b.Conditional);
            guards.Add(new Guard(words[i].Line, first, Math.Min(last, within?.End ?? int.MaxValue)));
        }
        return guards;
    }
}
