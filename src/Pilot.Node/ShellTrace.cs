using System.Text;

namespace Pilot.Node;

public static partial class MergeGuard
{
    /// <summary>A word of <see cref="Trace"/>.</summary>
    internal sealed class ShellWord
    {
        /// <summary>The word as the shell reads it, quotes taken off; a substitution's text is not in it.</summary>
        public string Text { get; set; } = "";

        /// <summary>The characters that were not quoted, which is where code such as <c>[Convert]::FromBase64String</c> can stand.</summary>
        public string Code { get; set; } = "";

        /// <summary>Where in <see cref="Text"/> a <c>$</c> stands that this shell does not expand: single-quoted or escaped.</summary>
        public HashSet<int> Literals { get; } = [];

        /// <summary>The caller's line of each line of <see cref="Text"/>; the first is the word's own.</summary>
        public List<int> Lines { get; } = [];

        public int Line => Lines.Count > 0 ? Lines[0] : 1;

        /// <summary>The commands of each substitution standing in the word.</summary>
        public List<List<ShellPart>> Subs { get; } = [];

        /// <summary>Whether a <c>$( ... )</c> or backtick pair stands in it unquoted, so bash splits what it gives into words.</summary>
        public bool Split { get; set; }

        /// <summary><c>&gt;</c>, <c>&gt;&gt;</c>, <c>2&gt;</c>, <c>&lt;</c> or <c>&lt;&lt;&lt;</c>; null for a word that is no redirection.</summary>
        public string? Operator { get; init; }

        /// <summary>Whether its redirection was written <c>&gt;|</c>, which overwrites under <c>noclobber</c> too.</summary>
        public bool Clobber { get; init; }
    }

    /// <summary>A heredoc: its body is one word, whose <c>$</c> the shell expands unless the delimiter was quoted or the <c>$</c> escaped.</summary>
    internal sealed class ShellHeredoc
    {
        public string Delimiter { get; init; } = "";
        public bool Tabs { get; init; }
        public bool Quoted { get; init; }
        public ShellWord Body { get; } = new();
    }

    /// <summary>One command of <see cref="Trace"/>.</summary>
    internal sealed class ShellPart
    {
        public List<ShellWord> Words { get; } = [];

        /// <summary>Whether its stdin is the output of the part before it.</summary>
        public bool Piped { get; set; }

        /// <summary>Whether PowerShell's call operator <c>&amp;</c> stands in front of it.</summary>
        public bool Called { get; set; }

        public List<ShellHeredoc> Heredocs { get; } = [];

        /// <summary>Whether <c>()</c> stands after it: the name of a function being defined, in bash.</summary>
        public bool Defines { get; set; }

        /// <summary>Whether it stands right after a <c>)</c> that closed something other than a substitution.</summary>
        public bool AfterGroup { get; set; }

        /// <summary>Whether its words stand in a bash array's <c>x=( ... )</c>, which are no command.</summary>
        public bool Element { get; set; }

        /// <summary>Whether it begins in a bash <c>case</c> pattern or inside <c>[[ ... ]]</c>: words to match, no command.</summary>
        public bool Pattern { get; set; }

        /// <summary>Whether <c>&amp;&amp;</c> stands before it, or <c>||</c>.</summary>
        public bool And { get; set; }

        public bool Or { get; set; }

        /// <summary>Whether a single <c>&amp;</c> after it puts it in the background, with the commands <c>&amp;&amp;</c> and <c>||</c> tie it to.</summary>
        public bool Background { get; set; }

        /// <summary>The bash <c>( ... )</c> or PowerShell <c>{ ... }</c> it stands in, outermost first, each by a number of its own.</summary>
        public IReadOnlyList<int> Scopes { get; set; } = [];
    }

    // What Tokenize tells a trace, beside the parts it makes for Parse.
    private sealed class Tracer(string command, bool powershell, Func<int, int> line)
    {
        public List<ShellPart> Parts { get; } = [];

        private readonly List<ShellHeredoc> _pending = [];
        private readonly StringBuilder _code = new();
        private ShellPart _part = new();
        private ShellWord _word = new();
        private bool _lineStart = true;
        private bool _array;

        // In a case pattern, up to its ), and how many of an extglob's ( are open in it; in [[, up to the ]].
        private bool _pattern;
        private int _extglob;
        private bool _condition;

        // The ( or { open here, and how many were ever opened.
        private readonly List<int> _scopes = [];
        private int _opened;

        private void Scope(bool opens)
        {
            if (opens)
            {
                _scopes.Add(++_opened);
            }
            else if (_scopes.Count > 0)
            {
                _scopes.RemoveAt(_scopes.Count - 1);
            }
        }

        private int LineAt(int at) => line(command.AsSpan(0, Math.Min(at, command.Length)).Count('\n') + 1);

        public void Put(char c, int at, bool quoted)
        {
            if (_lineStart)
            {
                _word.Lines.Add(LineAt(at));
                _lineStart = false;
            }
            _lineStart = c == '\n';
            if (!quoted)
            {
                _code.Append(c);
            }
        }

        public void Literal(int index) => _word.Literals.Add(index);

        // An opening quote places a word that is empty, or starts with a substitution.
        public void Quote(int at)
        {
            if (_word.Lines.Count == 0)
            {
                _word.Lines.Add(LineAt(at));
                _lineStart = false;
            }
        }

        public void EndWord(string text)
        {
            _word.Text = text;
            _word.Code = _code.ToString();
            if (!powershell)
            {
                Matching(_word);
            }
            _part.Words.Add(_word);
            DropWord();
        }

        // Where bash matches words instead of running them: a case's patterns (after its in and after each ;;) and [[ ... ]].
        private void Matching(ShellWord word)
        {
            var first = _part.Words.All(w => w.Operator is not null);
            if (first)
            {
                _part.Pattern = _pattern || _condition;
            }
            if (word.Code == "esac" && first)
            {
                _pattern = false;
            }
            else if (word.Code == "]]")
            {
                _condition = false;
            }
            else if (word.Code is "in" or "[[")
            {
                var program = Strip([.. _part.Words.Where(w => w.Operator is null).Select(w => w.Text), word.Text]);
                if (program is ["case", _, "in"])
                {
                    _pattern = true;
                    _extglob = 0;
                }
                else if (program is ["[["])
                {
                    _condition = true;
                }
            }
        }

        public void DropWord()
        {
            _word = new ShellWord();
            _code.Clear();
            _lineStart = true;
        }

        public void EndPart()
        {
            if (_part.Words.Count > 0 || _part.Heredocs.Count > 0)
            {
                _part.Element = _array;
                _part.Scopes = [.. _scopes];
                Parts.Add(_part);
                _part = new ShellPart();
            }
        }

        // A ( or ) that is no substitution: it ends the part.
        public void Parenthesis(string text, int at)
        {
            var opens = text[at] == '(';
            var array = false;
            if (opens && _part.Words is [.., var last])
            {
                var next = at + 1;
                while (next < text.Length && text[next] is ' ' or '\t')
                {
                    next++;
                }
                _part.Defines = next < text.Length && text[next] == ')';
                array = !_part.Defines && last.Text.EndsWith('=');
            }
            EndPart();
            _part.AfterGroup |= !opens;
            _array = opens && (_array || array);
            if (!_pattern)
            {
                Scope(opens);
                return;
            }
            // @( !( ?( *( +( open a group inside the pattern; the ( a pattern may start with is closed by the pattern's own ).
            if (opens)
            {
                _extglob += at > 0 && text[at - 1] is '@' or '!' or '?' or '*' or '+' ? 1 : 0;
            }
            else if (_extglob > 0)
            {
                _extglob--;
            }
            else
            {
                _pattern = false;
            }
        }

        public void Separator(string text, int at)
        {
            var c = text[at];
            var before = at > 0 ? text[at - 1] : '\0';
            if (powershell && c is '{' or '}')
            {
                Scope(c == '{');
            }
            if (c is '|' or '&' && before == c)
            {
                (_part.And, _part.Or) = (c == '&', c == '|');
            }
            else if (c == ';')
            {
                (_part.And, _part.Or) = (false, false);
            }
            else if (c == '&' && before != '|' && !(at + 1 < text.Length && text[at + 1] == '&') && Parts.Count > 0
                && text.AsSpan(0, at).TrimEnd([' ', '\t']) is [.., var last] && last is not ('\n' or '\r' or ';' or '|' or '&' or '{' or '(' or '=' or ','))
            {
                Parts[^1].Background = true;
            }
            if (c == '|')
            {
                _part.Piped = before != '|' && !(at + 1 < text.Length && text[at + 1] == '|');
            }
            else if (c == '&' && before != '|')
            {
                if (powershell && before != '&' && !(at + 1 < text.Length && text[at + 1] == '&'))
                {
                    _part.Called = true;
                }
                else
                {
                    _part.Piped = false;
                }
            }
            else if (c == ';')
            {
                _part.Piped = false;
                // ;; ;& and ;;& stand only in a case, before its next pattern: also where a $( ... ) ended at a pattern's ).
                if (!powershell && at + 1 < text.Length && text[at + 1] is ';' or '&')
                {
                    _pattern = true;
                    _extglob = 0;
                }
            }
        }

        // The index of the substitution's last character, or null when none starts at <at>. Its commands go on the current word.
        public int? Substitution(string text, int at, char quote)
        {
            var c = text[at];
            var next = at + 1 < text.Length ? text[at + 1] : '\0';
            int from;
            int end;
            if (c == '`' && !powershell)
            {
                from = at + 1;
                end = text.IndexOf('`', from);
            }
            else
            {
                if (c == '$' && next == '(')
                {
                    from = at + 2;
                }
                else if (quote == '\0' && c is '<' or '>' && next == '(')
                {
                    from = at + 2;
                    Put(c, at, quoted: false);
                }
                else if (quote == '\0' && c == '(' && powershell)
                {
                    from = at + 1;
                }
                else
                {
                    return null;
                }
                end = SubstitutionEnd(text, from, powershell);
            }
            if (end < 0)
            {
                return null;
            }
            Quote(at);
            _word.Split |= quote == '\0' && c is '$' or '`';
            var first = text.AsSpan(0, from).Count('\n') + 1;
            _word.Subs.Add(Trace(text[from..end], powershell, n => line(first + n - 1)));
            return end;
        }

        // A redirection operator at <at>; a descriptor's copy (2>&1, >&2, <&3) redirects to no file and is dropped.
        public int Redirect(string text, int at, string descriptor)
        {
            var end = at;
            string op;
            var clobber = false;
            if (text[at] == '<')
            {
                op = string.CompareOrdinal(text, at, "<<<", 0, 3) == 0 ? "<<<" : "<";
                end = at + op.Length - 1;
                if (op == "<" && CopiesDescriptor(text, ref end))
                {
                    return end;
                }
            }
            else
            {
                op = ">";
                if (end + 1 < text.Length && text[end + 1] is '>' or '|')
                {
                    clobber = text[++end] == '|';
                    op = clobber ? ">" : ">>";
                }
                if (CopiesDescriptor(text, ref end))
                {
                    return end;
                }
                if (descriptor == "2")
                {
                    op = "2>";
                }
            }
            var word = new ShellWord { Operator = op, Clobber = clobber };
            word.Lines.Add(LineAt(at));
            _part.Words.Add(word);
            return end;
        }

        // Passes the & after a redirection operator that ends at <end>, and the descriptor after it where there is one.
        private static bool CopiesDescriptor(string text, ref int end)
        {
            if (end + 1 >= text.Length || text[end + 1] != '&')
            {
                return false;
            }
            end++;
            while (end + 1 < text.Length && (char.IsAsciiDigit(text[end + 1]) || text[end + 1] == '-'))
            {
                end++;
            }
            return char.IsAsciiDigit(text[end]) || text[end] == '-';
        }

        public void Heredoc((string Word, bool Tabs) delimiter, bool quoted)
        {
            var heredoc = new ShellHeredoc { Delimiter = delimiter.Word, Tabs = delimiter.Tabs, Quoted = quoted };
            _part.Heredocs.Add(heredoc);
            _pending.Add(heredoc);
        }

        public void HeredocBodies(string text, int from)
        {
            var at = from;
            foreach (var heredoc in _pending)
            {
                var end = SkipHeredocBodies(text, at, [(heredoc.Delimiter, heredoc.Tabs)]);
                if (end == at)
                {
                    break;
                }
                var body = text[at..end].TrimEnd('\n');
                var last = body.LastIndexOf('\n');
                Fill(heredoc, last < 0 ? "" : body[..last], text.AsSpan(0, at).Count('\n') + 1);
                at = end;
            }
            _pending.Clear();
        }

        private void Fill(ShellHeredoc heredoc, string raw, int first)
        {
            var body = new StringBuilder();
            for (var i = 0; i < raw.Length; i++)
            {
                var escaped = !heredoc.Quoted && raw[i] == '\\' && i + 1 < raw.Length && raw[i + 1] is '$' or '`' or '\\';
                if (escaped)
                {
                    i++;
                }
                if (raw[i] == '$' && (escaped || heredoc.Quoted))
                {
                    heredoc.Body.Literals.Add(body.Length);
                }
                body.Append(raw[i]);
            }
            heredoc.Body.Text = body.ToString();
            heredoc.Body.Lines.AddRange(raw.Split('\n').Select((_, k) => line(first + k)));
        }
    }
}
