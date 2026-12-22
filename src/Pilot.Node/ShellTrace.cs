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

        /// <summary><c>&gt;</c>, <c>&gt;&gt;</c>, <c>2&gt;</c>, <c>&lt;</c> or <c>&lt;&lt;&lt;</c>; null for a word that is no redirection.</summary>
        public string? Operator { get; init; }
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

        /// <summary>Whether its words stand in a bash array's <c>x=( ... )</c>, which are no command.</summary>
        public bool Element { get; set; }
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
            _part.Words.Add(_word);
            DropWord();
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
            _array = opens && (_array || array);
        }

        public void Separator(string text, int at)
        {
            var c = text[at];
            var before = at > 0 ? text[at - 1] : '\0';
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
            var first = text.AsSpan(0, from).Count('\n') + 1;
            _word.Subs.Add(Trace(text[from..end], powershell, n => line(first + n - 1)));
            return end;
        }

        // A redirection operator at <at>; a descriptor's copy (2>&1, >&2) redirects to no file and is dropped.
        public int Redirect(string text, int at, string descriptor)
        {
            var end = at;
            string op;
            if (text[at] == '<')
            {
                op = string.CompareOrdinal(text, at, "<<<", 0, 3) == 0 ? "<<<" : "<";
                end = at + op.Length - 1;
            }
            else
            {
                op = ">";
                if (end + 1 < text.Length && text[end + 1] is '>' or '|')
                {
                    op = text[++end] == '>' ? ">>" : ">";
                }
                if (end + 1 < text.Length && text[end + 1] == '&')
                {
                    end++;
                    while (end + 1 < text.Length && (char.IsAsciiDigit(text[end + 1]) || text[end + 1] == '-'))
                    {
                        end++;
                    }
                    if (char.IsAsciiDigit(text[end]) || text[end] == '-')
                    {
                        return end;
                    }
                }
                if (descriptor == "2")
                {
                    op = "2>";
                }
            }
            var word = new ShellWord { Operator = op };
            word.Lines.Add(LineAt(at));
            _part.Words.Add(word);
            return end;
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
