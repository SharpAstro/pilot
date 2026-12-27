using System.Text;

namespace Pilot.Node;

// How a shell splits a line into commands and words, bash and PowerShell each by its own rules: what every reader of a line in the node goes by.
public static partial class MergeGuard
{
    /// <summary>
    /// The command line as the words of each of its parts: split on <c>&amp;&amp; || ; | &amp;</c>, a newline, a backtick and
    /// parentheses outside quotes, the words read as a shell reads them (quotes taken off, a backslash escaping the next
    /// character outside single quotes). Inside quotes nothing splits, so a GraphQL query with a <c>;</c> in it stays one word.
    /// With <paramref name="powershell"/> the words are read as PowerShell reads them: the backtick is the escape (a backslash
    /// is a path's), a single quote doubled is a literal one, a double quote doubled likewise, and braces split as parentheses do.
    /// A <c>#</c> that starts a word, outside quotes, is a comment to the end of the line (in PowerShell <c>&lt;# ... #&gt;</c> too).
    /// </summary>
    internal static List<List<string>> Split(string command, bool powershell = false) =>
        Parse(command, powershell).Where(part => part is not ([ScopeOpen] or [ScopeClose])).ToList();

    /// <summary>The one-word parts <see cref="Parse"/> puts where a <c>( ... )</c>, <c>$( ... )</c> or backtick pair opens and closes: a <c>cd</c> inside does not move the folder outside.</summary>
    internal const string ScopeOpen = "\0(";
    internal const string ScopeClose = "\0)";

    /// <summary><see cref="Split"/> with <see cref="ScopeOpen"/> and <see cref="ScopeClose"/> parts where a subshell or command substitution starts and ends.</summary>
    internal static List<List<string>> Parse(string command, bool powershell) => Tokenize(command, powershell, null);

    /// <summary>
    /// <see cref="Parse"/>'s reading with what it drops, for <see cref="OpaqueScan"/>: each word's line, whether a part's stdin is the part
    /// before it (a pipe), redirections as words of their own, and a <c>$( ... )</c>, <c>&lt;( ... )</c> or backtick pair (in PowerShell any
    /// parentheses) and a <c>${ ... }</c> kept on the word it stands in instead of splitting it. The same tokenizer, so both read quoting, comments and heredocs alike.
    /// </summary>
    /// <param name="line">The line of the caller's text that a 1-based line of <paramref name="command"/> is on.</param>
    internal static List<ShellPart> Trace(string command, bool powershell, Func<int, int> line)
    {
        var trace = new Tracer(command, powershell, line);
        Tokenize(command, powershell, trace);
        return trace.Parts;
    }

    private static List<List<string>> Tokenize(string command, bool powershell, Tracer? trace)
    {
        var escape = powershell ? '`' : '\\';
        var parts = new List<List<string>>();
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;
        var tickOpen = false;
        char quote = '\0';
        var pending = new List<(string Word, bool Tabs)>();
        // The ${ open here, in a trace: the quote each stands in.
        var braces = new Stack<char>();

        // Every character of a word goes through here, so a trace knows its line, whether it was quoted, and whether a $ is only a character.
        void Put(char ch, int at, bool escaped = false)
        {
            if (ch == '$' && (escaped || quote == '\''))
            {
                trace?.Literal(word.Length);
            }
            word.Append(ch);
            trace?.Put(ch, at, quote != '\0');
        }
        // What a backtick makes of the character after it in a PowerShell string. Only a trace reads a string's text as a script.
        char Escaped(char ch) => trace is null || !powershell ? ch : ch switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => ch };
        // A here-string's body in a trace: @' ... '@ as it stands, @" ... "@ as a double-quoted string is read, except that a " is a character.
        void PutHereString(Tracer tracer, char kind, int from, int close)
        {
            quote = kind;
            tracer.Quote(from);
            var body = command[..close];
            for (var at = from; at < close; at++)
            {
                if (kind == '"' && tracer.Substitution(body, at, quote) is { } end)
                {
                    at = end;
                }
                else if (kind == '"' && command[at] == escape && at + 1 < close)
                {
                    at++;
                    Put(Escaped(command[at]), at, escaped: true);
                }
                else
                {
                    Put(command[at], at);
                }
            }
            quote = '\0';
        }
        void EndWord()
        {
            if (inWord)
            {
                trace?.EndWord(word.ToString());
                words.Add(word.ToString());
                word.Clear();
                inWord = false;
            }
        }
        void EndPart()
        {
            EndWord();
            if (words.Count > 0)
            {
                parts.Add(words);
                words = [];
            }
            trace?.EndPart();
        }

        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (trace is not null && quote != '\'')
            {
                // A substitution stays on the word it stands in, and a redirection is a word of its own; both only in a trace.
                if (trace.Substitution(command, i, quote) is { } end)
                {
                    inWord = true;
                    i = end;
                    continue;
                }
                // So does what stands in ${...}, spaces and all, up to the } quoted as its $ is. The second $ of $$ opens none.
                if (c == '$' && i + 1 < command.Length && command[i + 1] is '$' or '{')
                {
                    Put(c, i);
                    Put(command[++i], i);
                    inWord = true;
                    if (command[i] == '{')
                    {
                        braces.Push(quote);
                    }
                    continue;
                }
                if (braces.TryPeek(out var opened))
                {
                    var closes = c == '}' && opened == quote;
                    if (closes || quote == '\0' && c is not ('\'' or '"' or '\n') && c != escape)
                    {
                        if (closes)
                        {
                            braces.Pop();
                        }
                        Put(c, i);
                        inWord = true;
                        continue;
                    }
                    if (quote == '\0' && c == '\n')
                    {
                        // One left open ends with its line, so it hides none of the lines after it.
                        braces.Clear();
                    }
                }
                if (quote == '\0' && c is '<' or '>' && !(powershell && c == '<' && i + 1 < command.Length && command[i + 1] == '#')
                    && !(c == '<' && i + 1 < command.Length && command[i + 1] == '<' && !(i + 2 < command.Length && command[i + 2] == '<')))
                {
                    if (inWord && word.ToString() is var fd && (c == '>' && fd == "&" || fd.Length > 0 && fd.All(char.IsAsciiDigit)))
                    {
                        // The 2 of 2>, the 0 of 0< and the & of &> are the operator's, not a word.
                        trace.DropWord();
                        word.Clear();
                        inWord = false;
                    }
                    else
                    {
                        fd = "";
                        EndWord();
                    }
                    i = trace.Redirect(command, i, fd);
                    continue;
                }
            }
            if (quote == '\'')
            {
                if (c == '\'' && powershell && i + 1 < command.Length && command[i + 1] == '\'')
                {
                    Put(command[++i], i);
                }
                else if (c == '\'')
                {
                    quote = '\0';
                }
                else
                {
                    Put(c, i);
                }
            }
            else if (quote == '"')
            {
                if (c == '"' && powershell && i + 1 < command.Length && command[i + 1] == '"')
                {
                    Put(command[++i], i);
                }
                else if (c == '"')
                {
                    quote = '\0';
                }
                else if (!powershell && c == '\\' && NewlineAt(command, i + 1) is > 0 and var lineBreak)
                {
                    // Bash drops a backslash-newline, inside double quotes as outside.
                    i += lineBreak;
                }
                else if (c == escape && i + 1 < command.Length && (powershell || command[i + 1] is '"' or '\\' or '$' or '`'))
                {
                    i++;
                    Put(Escaped(command[i]), i, escaped: true);
                }
                else if (c == '$' && i + 1 < command.Length && command[i + 1] == '(' && SubstitutionEnd(command, i + 2, powershell) is >= 0 and var close)
                {
                    // $(...) inside double quotes runs: its text is commands of their own (a heredoc in it, as in git commit -m "$(cat <<'EOF' ...)", is read as
                    // one), not characters of this word, so a quote in its body does not end the string.
                    parts.Add([ScopeOpen]);
                    parts.AddRange(Parse(command[(i + 2)..close], powershell));
                    parts.Add([ScopeClose]);
                    i = close;
                }
                else if (c == '`' && !powershell && command.IndexOf('`', i + 1) is >= 0 and var tick)
                {
                    parts.Add([ScopeOpen]);
                    parts.AddRange(Parse(command[(i + 1)..tick], powershell));
                    parts.Add([ScopeClose]);
                    i = tick;
                }
                else
                {
                    Put(c, i);
                }
            }
            else if (c == '#' && !inWord)
            {
                // A comment runs to the end of the line (the line break itself is still the command's end), so a quote or a ; in it is no code.
                var stop = command.IndexOfAny(['\n', '\r'], i);
                i = stop < 0 ? command.Length : stop - 1;
            }
            else if (powershell && c == '<' && i + 1 < command.Length && command[i + 1] == '#')
            {
                // <# ... #> is a PowerShell block comment, anywhere outside quotes.
                EndWord();
                var close = command.IndexOf("#>", i + 2, StringComparison.Ordinal);
                i = close < 0 ? command.Length : close + 1;
            }
            else if (powershell && c == '@' && HereString(command, i) is { } here)
            {
                // A PowerShell here-string is one quoted word, whatever quotes or lines are in it.
                if (trace is null)
                {
                    word.Append(here.Text);
                }
                else
                {
                    PutHereString(trace, command[i + 1], here.End - 1 - here.Text.Length, here.End - 1);
                }
                inWord = true;
                i = here.End;
            }
            else if (!powershell && c == '<' && Heredoc(command, i) is { } heredoc)
            {
                if (inWord && word.Length > 0 && word.ToString().All(char.IsAsciiDigit))
                {
                    // The 0 of 0<<X.
                    trace?.DropWord();
                    word.Clear();
                    inWord = false;
                }
                else
                {
                    EndWord();
                }
                pending.Add(heredoc.Delimiter);
                trace?.Heredoc(heredoc.Delimiter, command.AsSpan(i, heredoc.End - i + 1).IndexOfAny('\'', '"', '\\') >= 0);
                i = heredoc.End;
            }
            else if (c == '\n' && pending.Count > 0)
            {
                // The body of a heredoc is text for the program's stdin, not commands: skip to the line that ends it.
                EndPart();
                trace?.HeredocBodies(command, i + 1);
                i = SkipHeredocBodies(command, i + 1, pending) - 1;
                pending.Clear();
            }
            else if (c is '\'' or '"')
            {
                quote = c;
                inWord = true;
                trace?.Quote(i);
            }
            else if (c == escape && i + 1 < command.Length)
            {
                if (NewlineAt(command, i + 1) is > 0 and var lineBreak)
                {
                    // A backtick at the end of a line continues the command on the next (PowerShell: a word break); bash
                    // drops a backslash-newline altogether, so "pr\<newline>merge" is one word.
                    if (powershell)
                    {
                        EndWord();
                    }
                    i += lineBreak;
                }
                else
                {
                    Put(command[++i], i, escaped: true);
                    inWord = true;
                }
            }
            else if (!powershell && c == '&' && (word.Length > 0 && word[^1] is '>' or '<' || i + 1 < command.Length && command[i + 1] == '>'))
            {
                // The & of a redirection (2>&1, >&2, &>file) is no separator: the words after it are still this command's.
                Put(c, i);
                inWord = true;
            }
            else if (c is '(' or ')')
            {
                EndWord();
                trace?.Parenthesis(command, i);
                EndPart();
                parts.Add([c == '(' ? ScopeOpen : ScopeClose]);
            }
            else if (c == '`' && !powershell)
            {
                // A backtick pair is a command substitution: the first opens it, the next closes it.
                EndPart();
                parts.Add([tickOpen ? ScopeClose : ScopeOpen]);
                tickOpen = !tickOpen;
            }
            else if (c is ';' or '|' or '&' or '\n' or '\r' || powershell && c is '{' or '}')
            {
                EndPart();
                trace?.Separator(command, i);
            }
            else if (char.IsWhiteSpace(c))
            {
                EndWord();
            }
            else
            {
                Put(c, i);
                inWord = true;
            }
        }
        EndPart();
        return parts;
    }

    /// <summary>
    /// The index of the <c>)</c> that closes the <c>$(</c> whose text starts at <paramref name="from"/>, or -1 when none does. Quotes,
    /// a <c>$(</c> in double quotes, heredoc bodies (bash) and here-strings (PowerShell) are skipped over as text, so a parenthesis
    /// or a quote in a heredoc's body neither ends nor extends it.
    /// </summary>
    private static int SubstitutionEnd(string command, int from, bool powershell)
    {
        var escape = powershell ? '`' : '\\';
        var depth = 1;
        var pending = new List<(string Word, bool Tabs)>();
        for (var i = from; i < command.Length; i++)
        {
            var c = command[i];
            if (c == escape && i + 1 < command.Length)
            {
                i++;
            }
            else if (c == '\'')
            {
                i = command.IndexOf('\'', i + 1);
                if (i < 0)
                {
                    return -1;
                }
            }
            else if (c == '"')
            {
                i = QuotedEnd(command, i + 1, powershell);
                if (i < 0)
                {
                    return -1;
                }
            }
            else if (powershell && c == '@' && HereString(command, i) is { } here)
            {
                i = here.End;
            }
            else if (!powershell && c == '<' && Heredoc(command, i) is { } heredoc)
            {
                pending.Add(heredoc.Delimiter);
                i = heredoc.End;
            }
            else if (c == '\n' && pending.Count > 0)
            {
                i = SkipHeredocBodies(command, i + 1, pending) - 1;
                pending.Clear();
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0)
            {
                return i;
            }
        }
        return -1;
    }

    // The index of the double quote that ends the string whose text starts at <from>, skipping a $(...) in it; -1 when unterminated.
    private static int QuotedEnd(string command, int from, bool powershell)
    {
        var escape = powershell ? '`' : '\\';
        for (var i = from; i < command.Length; i++)
        {
            if (command[i] == escape)
            {
                i++;
            }
            else if (command[i] == '"')
            {
                return i;
            }
            else if (command[i] == '$' && i + 1 < command.Length && command[i + 1] == '(')
            {
                i = SubstitutionEnd(command, i + 2, powershell);
                if (i < 0)
                {
                    return -1;
                }
            }
        }
        return -1;
    }

    /// <summary>How far to advance past the escape character for a line break at <paramref name="at"/> (1 for LF or CR, 2 for CRLF); 0 when none is there.</summary>
    private static int NewlineAt(string command, int at)
    {
        if (at >= command.Length || command[at] is not ('\n' or '\r'))
        {
            return 0;
        }
        return command[at] == '\r' && at + 1 < command.Length && command[at + 1] == '\n' ? 2 : 1;
    }

    // <<WORD, <<-WORD, <<'WORD', <<"WORD" or <<\WORD at <at>: the delimiter, and the index of the last character the operator and delimiter take. Not <<<, not an unfinished one.
    private static ((string Word, bool Tabs) Delimiter, int End)? Heredoc(string command, int at)
    {
        if (at + 2 >= command.Length || command[at + 1] != '<' || command[at + 2] == '<')
        {
            return null;
        }
        var j = at + 2;
        var tabs = command[j] == '-';
        if (tabs)
        {
            j++;
        }
        while (j < command.Length && command[j] is ' ' or '\t')
        {
            j++;
        }
        var word = new StringBuilder();
        while (j < command.Length && !char.IsWhiteSpace(command[j]) && command[j] is not (';' or '|' or '&' or '(' or ')' or '<' or '>'))
        {
            if (command[j] is '\'' or '"' && command.IndexOf(command[j], j + 1) is >= 0 and var close)
            {
                word.Append(command, j + 1, close - j - 1);
                j = close + 1;
            }
            else if (command[j] == '\\' && j + 1 < command.Length)
            {
                word.Append(command[j + 1]);
                j += 2;
            }
            else
            {
                word.Append(command[j++]);
            }
        }
        return word.Length > 0 ? ((word.ToString(), tabs), j - 1) : null;
    }

    /// <summary>
    /// The index after the bodies of the <paramref name="heredocs"/> whose first body line starts at <paramref name="from"/>, each
    /// ending at a line that is its delimiter alone. A heredoc with no such line is not skipped (bash would read the rest
    /// of the line as its body, but a <c>1&lt;&lt;2</c> in arithmetic is no heredoc, so the cautious reading is to look at the text).
    /// </summary>
    private static int SkipHeredocBodies(string command, int from, List<(string Word, bool Tabs)> heredocs)
    {
        var at = from;
        foreach (var (word, tabs) in heredocs)
        {
            var line = at;
            var end = -1;
            while (line < command.Length)
            {
                var stop = command.IndexOf('\n', line);
                var text = (stop < 0 ? command[line..] : command[line..stop]).TrimEnd('\r');
                if ((tabs ? text.TrimStart('\t') : text) == word)
                {
                    end = stop < 0 ? command.Length : stop + 1;
                    break;
                }
                if (stop < 0)
                {
                    break;
                }
                line = stop + 1;
            }
            if (end < 0)
            {
                return at;
            }
            at = end;
        }
        return at;
    }

    // @'...'@ and @"..."@ at <at>: the text between and the index of the closing quote's last character. The opener ends its line and the closer starts one.
    private static (string Text, int End)? HereString(string command, int at)
    {
        if (at + 1 >= command.Length || command[at + 1] is not ('\'' or '"'))
        {
            return null;
        }
        var quote = command[at + 1];
        var bodyStart = at + 2;
        while (bodyStart < command.Length && command[bodyStart] is ' ' or '\t')
        {
            bodyStart++;
        }
        var lead = NewlineAt(command, bodyStart);
        if (lead == 0)
        {
            return null;
        }
        bodyStart += lead;
        var closer = new string([quote, '@']);
        for (var close = command.IndexOf(closer, bodyStart - 1, StringComparison.Ordinal); close >= 0; close = command.IndexOf(closer, close + 1, StringComparison.Ordinal))
        {
            if (close > 0 && command[close - 1] == '\n')
            {
                return (command[bodyStart..Math.Max(bodyStart, close)], close + 1);
            }
        }
        return null;
    }
}
