using System.Text.RegularExpressions;
using Word = Pilot.Node.MergeGuard.ShellWord;

namespace Pilot.Node;

public static partial class OpaqueScan
{
    internal sealed partial class HandedFiles
    {
        // Programs whose last word is the file or folder they write, and those that may name it anywhere.
        private static readonly string[] Movers = "cp mv ln install tee dd copy move copy-item move-item rename-item".Split(' ');
        private static readonly string[] Writers = "tee set-content add-content out-file sc ac new-item ni".Split(' ');

        // Archives, whose last word is what goes into them.
        private static readonly string[] Packers = "tar bsdtar zip 7z gzip".Split(' ');

        /// <summary>The files a command writes: a copy of a file is handed to a shell as the file is.</summary>
        private sealed partial class Text
        {
            // Whether the command is known to write what it is given into the files Into finds. Of any other it only may be so.
            private static bool Copying(string program, List<Word> own) =>
                Movers.Contains(program) || Writers.Contains(program)
                || program == "git" && own.Exists(w => w.Text == "mv")
                || program == "find" && (own.Exists(w => FindPrints().IsMatch(w.Text)) || Executed(own).Any(e => Copying(MergeGuard.Name(e[0].Text), e)));

            // The files a command may write by one of the words, the first of which is its program or what it runs. <puts>: what a name is put in the place of.
            private List<string> Into(string program, List<Word> own, List<string> puts)
            {
                var made = new List<string>();
                if (program == "find")
                {
                    // It writes what the commands it runs do.
                    made.AddRange(Executed(own).SelectMany(e => Into(MergeGuard.Name(e[0].Text), e, ["{}"])));
                    made.AddRange(own.Zip(own.Skip(1)).Where(w => FindPrints().IsMatch(w.First.Text)).Select(w => Written(w.Second, puts)));
                }
                else if (Writers.Contains(program) || own is [var first, ..] && Method().IsMatch(first.Text))
                {
                    var named = own.Skip(Writers.Contains(program) ? 1 : 0).Where(w => !w.Text.StartsWith('-')).ToList();
                    made.AddRange(Said(named).Concat(named.Select(w => Written(w, puts))));
                }
                else
                {
                    var words = 0;
                    for (var i = 1; i < own.Count; i++)
                    {
                        var text = own[i].Text;
                        var equals = text.IndexOf('=');
                        if (equals < 0 && i + 1 < own.Count && WritesTo().IsMatch(text))
                        {
                            made.Add(Written(own[i + 1], puts));
                        }
                        else if (equals > 0 && WritesTo().IsMatch(text[..equals]))
                        {
                            made.Add(text[(equals + 1)..]);
                        }
                        else if (text.Length > 2 && WritesTo().IsMatch(text[..2]))
                        {
                            // -ox.sh
                            made.Add(text[2..]);
                        }
                        // The last word, or the last before a switch, which may have a value after it: cp x y -S .bak.
                        words += text.StartsWith('-') ? 0 : 1;
                        if (!Packers.Contains(program) && !text.StartsWith('-') && (i + 1 == own.Count || words > 1 && own[i + 1].Text.StartsWith('-')))
                        {
                            made.Add(Written(own[i], puts));
                        }
                    }
                }
                return [.. made.Where(m => m.Length > 0)];
            }

            // The commands a find runs, each up to its ; or +, or to the -exec of a find it runs itself.
            private static IEnumerable<List<Word>> Executed(List<Word> own)
            {
                static bool Runs(Word word) => word.Text is "-exec" or "-execdir" or "-ok" or "-okdir";
                for (var i = 0; i < own.Count; i++)
                {
                    if (Runs(own[i]))
                    {
                        var command = own.Skip(i + 1).TakeWhile(w => w.Text is not (";" or "+") && !Runs(w)).ToList();
                        if (Math.Min(command.Count, MergeGuard.Strip([.. command.Select(w => w.Text)]).Count) is > 0 and var left)
                        {
                            yield return command[^left..];
                        }
                        i += command.Count;
                    }
                }
            }

            // The name of a file a command writes, with a * where a substitution stands in it or a name is put in: "$(date).sh", {}.sh. Nothing for a
            // name that is only put in, since the file keeps its own.
            private static string Written(Word word, List<string> puts)
            {
                var name = BaseName(word.Text.Replace('\\', '/'));
                if (puts.Contains(name))
                {
                    return "";
                }
                var filled = puts.Aggregate(name, (made, put) => made.Replace(put, "*", StringComparison.Ordinal));
                return word.Subs.Count > 0 && name.Any(char.IsAsciiLetterOrDigit) ? $"*{filled}*" : filled == name ? word.Text : filled;
            }

            // The files a program given as a text names where it writes: sed 'w x.sh', awk '{ print > "x.sh" }', python -c "open('x.sh', 'w')".
            private static List<string> NamedToWrite(IEnumerable<string> texts) =>
                [.. texts.SelectMany(t => WritesInText().Matches(t)).Select(m => m.Groups["name"].Value).Distinct(StringComparer.Ordinal)];

            // A switch that names the file or folder a program writes.
            [GeneratedRegex(@"^(?:of|-[oOt]|--out\S*|--target-directory|-(?:outfile|output\w*|filepath|destination|path|literalpath|newname))$", RegexOptions.IgnoreCase)]
            private static partial Regex WritesTo();

            // [IO.File]::Copy('x', 'y') and $file.CopyTo('y'), whose words are all in the parentheses.
            [GeneratedRegex(@"::|\.(?:CopyTo|MoveTo)$", RegexOptions.IgnoreCase)]
            private static partial Regex Method();

            // The switches by which a find writes a file of its own.
            [GeneratedRegex(@"^-f(?:printf?|print0|ls)$")]
            private static partial Regex FindPrints();

            // What stands behind a >, a w or a quote.
            [GeneratedRegex(@"(?:>\s*[""']?|\bw\s+|[""'])(?<name>[^\s""'<>|;,(){}]+)")]
            private static partial Regex WritesInText();
        }
    }
}
