using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Pilot.Node.Flights;
using Part = Pilot.Node.MergeGuard.ShellPart;
using Word = Pilot.Node.MergeGuard.ShellWord;

namespace Pilot.Node;

/// <summary>A literal a script writes out that something it runs or unpacks is decoded from.</summary>
/// <param name="Literal">The encoded text, as the shell reads it.</param>
/// <param name="Line">1-based line of the script it stands on.</param>
public sealed record OpaqueBlob(string Literal, int Line, ScriptBlobEncoding Encoding);

/// <summary>What runs a decoded thing, which says how its bytes are read.</summary>
public enum OpaqueRunner
{
    Unknown,
    Bash,
    Pwsh,
    WindowsPowerShell,

    /// <summary>python, perl or node.</summary>
    Other,

    /// <summary>Started as a program from bash: its shebang says by what.</summary>
    ExecutedByBash,

    /// <summary>Started as a program from PowerShell: its name or shebang says by what.</summary>
    ExecutedByPwsh,
}

/// <summary>One thing a line runs, or unpacks, that came out of a decoding.</summary>
/// <param name="Blob">The literal it was decoded from; null when the scan cannot say.</param>
/// <param name="Unchanged">Whether it reaches the run as it came out of the literal, by the allowed steps only.</param>
/// <param name="Text">It runs as text the script already read from the bytes (<c>GetString</c>), not as bytes.</param>
/// <param name="Gunzips">How often the script decompresses it on the way.</param>
/// <param name="Entry">The entry of an unpacked archive that runs; null for the blob itself.</param>
/// <param name="Unpacks"><c>tar</c> or <c>zip</c> for an unpacking, which runs nothing itself.</param>
/// <param name="FromFile">pwsh reads it as a script file, so it may see a byte order mark.</param>
public sealed record OpaqueRun(OpaqueBlob? Blob, bool Unchanged, OpaqueRunner Runner, bool Text, int Gunzips, string? Entry, string? Unpacks, bool FromFile);

/// <summary>What <see cref="OpaqueScan.Read"/> saw.</summary>
/// <param name="Unpacked">The unpackings of a readable blob, which are no finding by themselves.</param>
public sealed record OpaqueReading(IReadOnlyList<OpaqueFinding> Findings, IReadOnlyList<OpaqueRun> Unpacked)
{
    /// <summary>The 1-based lines of the literals the script decodes, whether or not it runs what comes out.</summary>
    public IReadOnlyList<int> Own { get; init; } = [];

    /// <summary>The names, with no folder, of the files it writes decoded data to.</summary>
    public IReadOnlyList<string> Writes { get; init; } = [];

    /// <summary>The names, with no folder, of the files it runs, decoded or not.</summary>
    public IReadOnlyList<string> Starts { get; init; } = [];
}

public static partial class OpaqueScan
{
    /// <summary>
    /// Why the files of <paramref name="blob"/> cannot be listed for <paramref name="tool"/> (<c>tar</c> or <c>zip</c>) after the script
    /// decompressed it <paramref name="gunzips"/> times; null when they can.
    /// </summary>
    public static string? WhyNotListed(ScriptBlob? blob, string tool, int gunzips)
    {
        if (blob is null)
        {
            return "it was not decoded";
        }
        if (!blob.Listed)
        {
            return string.Join("; ", blob.Reasons.Take(3));
        }
        // The script's own decompressions come off the front; tar undoes one more gzip or xz itself.
        var rest = blob.Layers.Skip(gunzips).ToList();
        var fits = blob.Layers.Take(gunzips).All(l => l == "gzip")
            && (tool == "tar" ? rest is ["tar"] or ["gzip", "tar"] or ["xz", "tar"] : rest is ["zip"]);
        if (!fits)
        {
            return $"it is not a {tool} archive the script can unpack";
        }
        return blob.Files.FirstOrDefault(f => f.Outside) is { } outside ? $"{outside.Name} leaves the folder it is unpacked in" : null;
    }

    /// <summary>What a value held by a word, a pipe or a file is, on its way from a literal.</summary>
    private enum Form
    {
        /// <summary>The literal itself.</summary>
        Encoded,

        /// <summary>Its bytes, decoded.</summary>
        Bytes,

        /// <summary>Its bytes read as UTF-8 text.</summary>
        Utf8,

        /// <summary>Its bytes read as UTF-16LE text.</summary>
        Utf16,
    }

    /// <summary>How the scan followed a value back to a literal. Null, everywhere, is a value it cannot follow.</summary>
    /// <param name="Changed">Something other than the allowed steps touched it.</param>
    /// <param name="Entry">The entry of an unpacked archive, once it is one.</param>
    /// <param name="Slots">The variables and files it went through: whatever changes one of them changes it.</param>
    private sealed record Trail(OpaqueBlob Blob, Form Form, int Gunzips, bool Changed, string? Entry, ImmutableHashSet<string> Slots)
    {
        public Trail Through(string slot) => this with { Slots = Slots.Add(slot) };

        public Trail Change() => this with { Changed = true };

        /// <summary>Which literal it holds, and changed or not: two of these in one variable or file leave open which one runs.</summary>
        public string Content => $"{(Changed ? "!" : "")}{Entry}\0{Blob.Literal}";
    }

    // One run or unpacking seen, resolved once the whole script has been read.
    private sealed record Seen(int Line, string What, Trail? Trail, OpaqueRunner Runner, bool FromFile, string? Unpacks);

    /// <summary>The programs that read the files they name and change none.</summary>
    private static readonly HashSet<string> Readers = new(
        ("cat head tail less more ls stat file wc md5sum sha1sum sha256sum sha512sum cksum cygpath realpath readlink basename dirname test [ [[ grep "
        + "echo printf chmod rm cd pushd export local declare readonly typeset get-content gc type get-item gi get-childitem gci dir test-path get-filehash "
        + "resolve-path join-path split-path write-host write-output write remove-item ri del set-location sl push-location select-string").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    // Beside the readers, what writes no file: builtins, the words of control flow and cmdlets that only print or shape what they are given.
    private static readonly HashSet<string> Silent = new(
        ("set exit return true false : sleep start-sleep mkdir md umask shopt wait pwd date whoami hostname uname id get-date get-location set-strictmode write-error write-warning write-verbose "
        + "write-information out-null out-host out-string select-object format-table format-list measure-object popd pop-location chdir unset if then else elif fi for foreach while until do done "
        + "case esac in select switch try catch finally elseif param function break continue throw { } !").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    // The names the trail relies on: a script that gives one of them another meaning is not followed.
    private static readonly HashSet<string> Relied = new(
        Readers.Concat(("base64 gbase64 openssl xxd zcat gunzip gzip tar bsdtar unzip expand-archive cp mv copy move copy-item move-item tee set-content add-content out-file sc read mapfile "
        + "bash sh zsh dash pwsh powershell cmd wsl iex invoke-expression eval source . python python3 perl node").Split(' ')),
        StringComparer.OrdinalIgnoreCase);

    // The methods that only make another value of what they are called on.
    private static readonly HashSet<string> ValueMethods = new(
        ("replace trim trimstart trimend split join tostring substring contains startswith endswith tolower toupper tolowerinvariant toupperinvariant indexof equals getstring getbytes format padleft padright").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\[(?<type>[\w.]+)\]::(?<member>\w+)")]
    private static partial Regex StaticMember();

    [GeneratedRegex(@"\[[^\[\]]*\]")]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"\.(?<method>[A-Za-z_]\w*)")]
    private static partial Regex Member();

    // The static calls that change no file and no array, WriteAllBytes, WriteAllText and ExtractToDirectory being followed where they are read.
    private static bool Harmless(string type, string member) =>
        (type.StartsWith("system.", StringComparison.OrdinalIgnoreCase) ? type[7..] : type).ToLowerInvariant() switch
        {
            "io.path" or "convert" or "text.encoding" or "math" or "string" or "datetime" or "guid" or "console" or "timespan" or "int" or "int32" or "char" or "regex" => true,
            "io.file" => member.ToLowerInvariant() is "readalltext" or "readallbytes" or "readalllines" or "exists" or "delete" or "writeallbytes" or "writealltext",
            "io.directory" => member.ToLowerInvariant() is "createdirectory" or "exists",
            "environment" => member.ToLowerInvariant() is "newline" or "getfolderpath" or "getenvironmentvariable" or "machinename" or "username",
            "scriptblock" or "management.automation.scriptblock" => member.Equals("create", StringComparison.OrdinalIgnoreCase),
            "io.compression.zipfile" => member.Equals("extracttodirectory", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };

    // The expressions that only read what they are given.
    [GeneratedRegex(@"^\[(?:System\.)?(?:IO\.File\]::(?:ReadAllText|ReadAllBytes|ReadAllLines|Exists|Delete)|IO\.Path\]::\w+|Convert\]::FromBase64String|Text\.Encoding\]::\w+\.GetString)$", RegexOptions.IgnoreCase)]
    private static partial Regex ReadingExpression();

    [GeneratedRegex(@"^\[(?:System\.)?Convert\]::FromBase64String$", RegexOptions.IgnoreCase)]
    private static partial Regex FromBase64();

    [GeneratedRegex(@"^\[(?:System\.)?Text\.Encoding\]::(?<encoding>UTF8|Unicode)\.GetString$", RegexOptions.IgnoreCase)]
    private static partial Regex GetString();

    [GeneratedRegex(@"^\[(?:System\.Management\.Automation\.)?ScriptBlock\]::Create$", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptBlockCreate();

    [GeneratedRegex(@"^[A-Za-z0-9+/=\s]*[A-Za-z0-9][A-Za-z0-9+/=\s]*$")]
    private static partial Regex Base64Text();

    private sealed partial class Reader
    {
        private static readonly SamePath Paths = new();

        // What each file and variable was last given, and every content it was ever given: two leave open which one runs.
        private readonly Dictionary<string, Trail?> _files = new(Paths);
        private readonly Dictionary<string, HashSet<string>> _written = new(Paths);
        private readonly Dictionary<string, HashSet<string>> _assigned = new(StringComparer.Ordinal);

        // Slots something other than the allowed steps touched, and the names commands that may write mention.
        private readonly HashSet<string> _touched = new(StringComparer.Ordinal);
        private readonly List<string> _mentions = [];

        // Words a recognised step takes, so they are no mention.
        private readonly HashSet<Word> _taken = [];

        private readonly Dictionary<Part, Trail?> _gave = [];
        private readonly Dictionary<string, Trail?> _marked = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Trail> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Seen> _seen = [];

        // How deep in PowerShell's parentheses the command being read stands.
        private int _paren;

        // Set for the command being read: the scan read the text it was given as a script, and it ran a file.
        private bool _read;
        private bool _ranFile;

        // Something not followed may have rewritten files; the script has a loop or a function, so where it stands says nothing; a name the
        // trail relies on means something else.
        private bool _disturbed;
        private bool _unordered;
        private bool _unfollowed;

        public required Func<OpaqueBlob, ScriptBlob?>? Blobs { get; init; }

        /// <summary>The full name of the folder the script starts in; empty when nobody said.</summary>
        public required string Cwd { get; init; }

        /// <summary>The lines of the literals the script decodes.</summary>
        public SortedSet<int> Own { get; } = [];

        /// <summary>The names of the files it runs.</summary>
        public HashSet<string> Starts { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The names of the files it writes decoded data to.</summary>
        public IEnumerable<string> Writes => _decodedFiles.Select(BaseName);

        private static bool IsCygpath(Word target) => target.Subs is [[{ Words: [var tool, ..] }]] && MergeGuard.Name(tool.Text) == "cygpath";

        private static bool WritesNothing(string program, List<Word> args) =>
            Readers.Contains(program) || Silent.Contains(program)
            || program.ToLowerInvariant() is "new-item" or "ni" && args.Any(a => a.Text.Equals("directory", StringComparison.OrdinalIgnoreCase));

        // Every file the script made may hold other text from here on; with <variables>, every variable and array too.
        private void Disturb(bool variables = false)
        {
            _disturbed = true;
            foreach (var path in _files.Keys.ToList())
            {
                _files[path] = _files[path]?.Change();
            }
            foreach (var path in _entries.Keys.ToList())
            {
                _entries[path] = _entries[path].Change();
            }
            if (variables)
            {
                foreach (var key in _variables.Keys.ToList())
                {
                    _variables[key] = _variables[key] with { Trail = _variables[key].Trail?.Change() };
                }
            }
        }

        // Functions, aliases and loops.
        private void Definitions(Part part)
        {
            if (part.Words.Count == 0)
            {
                return;
            }
            var first = part.Words[0].Text.ToLowerInvariant();
            if (first is "for" or "foreach" or "while" or "until" or "do" or "foreach-object" or "%" or "function" or "trap" || part.Defines
                || part.Words.Any(w => w.Text.Equals("foreach-object", StringComparison.OrdinalIgnoreCase)))
            {
                _unordered = true;
            }
            var names = part.Defines ? [part.Words[^1].Text]
                : first switch
                {
                    "function" or "filter" => part.Words.Skip(1).Take(1).Select(w => w.Text),
                    "alias" => part.Words.Skip(1).Select(w => w.Text.Split('=')[0]),
                    "set-alias" or "new-alias" or "sal" or "nal" => part.Words.Skip(1).Select(w => w.Text),
                    _ => [],
                };
            var named = names.ToList();
            _unfollowed |= named.Any(Relied.Contains);
            _functions.UnionWith(named.Select(Key));
            // for d in ... gives d another value.
            if (first is "for" or "select" && part.Words.Count > 1)
            {
                Renew(part.Words[1].Text);
            }
            else if (first == "foreach")
            {
                foreach (var word in part.Words[0].Subs.Concat(part.Words.Skip(1).SelectMany(w => w.Subs)).SelectMany(sub => sub).SelectMany(p => p.Words.Take(1)))
                {
                    foreach (var variable in Expansions(word).ToList())
                    {
                        Renew(variable.Groups["name"].Value);
                    }
                }
            }
        }

        // PowerShell's calls that may write a file or change an array in place.
        private void Calls(List<Word> words)
        {
            if (!_powershell)
            {
                return;
            }
            foreach (var word in words)
            {
                var statics = StaticMember().Matches(word.Code);
                var unnamed = word.Code.Split("::").Length - 1 > statics.Count;
                var method = word.Subs.Count > 0 && Member().Matches(Bracketed().Replace(word.Code, ""))
                    .Any(m => !ValueMethods.Contains(m.Groups["method"].Value));
                if (unnamed || method || statics.Any(m => !Harmless(m.Groups["type"].Value, m.Groups["member"].Value)))
                {
                    Disturb(variables: true);
                }
            }
        }

        /// <summary>The findings with what each runs, and the unpackings that are no finding.</summary>
        public (SortedDictionary<int, List<OpaqueRun>> Runs, List<OpaqueRun> Unpacked) Resolve()
        {
            var changed = Changed();
            var runs = new SortedDictionary<int, List<OpaqueRun>>();
            var unpacked = new List<OpaqueRun>();
            foreach (var seen in _seen)
            {
                var trail = seen.Trail;
                var run = new OpaqueRun(trail?.Blob, !_unfollowed && trail is { Changed: false } && !trail.Slots.Overlaps(changed), seen.Runner,
                    trail?.Form is Form.Utf8 or Form.Utf16, trail?.Gunzips ?? 0, trail?.Entry, seen.Unpacks, seen.FromFile);
                // An unpacking of what can be listed and was not changed runs nothing: it is shown, not held.
                if (seen.Unpacks is not null && run.Unchanged && !Found.ContainsKey(seen.Line))
                {
                    unpacked.Add(run);
                    continue;
                }
                if (seen.Unpacks is not null)
                {
                    Add(seen.Line, seen.What);
                }
                if (!runs.TryGetValue(seen.Line, out var list))
                {
                    runs[seen.Line] = list = [];
                }
                list.Add(run);
            }
            return (runs, unpacked);
        }

        // Every slot whose content cannot be relied on.
        private HashSet<string> Changed()
        {
            var changed = new HashSet<string>(_touched, StringComparer.Ordinal);
            changed.UnionWith(_assigned.Where(a => a.Value.Count > 1).Select(a => VariableSlot(a.Key)));
            var tracked = _files.Where(f => f.Value is not null).Select(f => f.Key).ToList();
            // One name, one content: which folder a write went to is not known well enough to say that it left a file of that name alone.
            changed.UnionWith(tracked.Where(path => _written.Where(w => SameName(w.Key, path)).SelectMany(w => w.Value).Distinct().Skip(1).Any()
                || _entries.Keys.Any(entry => SameName(entry, path))).Select(FileSlot));
            foreach (var mention in _mentions)
            {
                changed.UnionWith(tracked.Where(path => Names(mention, path)).Select(FileSlot));
                changed.UnionWith(_entries.Keys.Where(entry => Names(mention, entry)).Select(FileSlot));
            }
            // Where a line stands says nothing in a loop or a function.
            if (_unordered && _disturbed)
            {
                changed.UnionWith(_files.Keys.Concat(_entries.Keys).Select(FileSlot));
            }
            // Writing over an unpacked entry changes it, whatever else was ever written there.
            changed.UnionWith(_entries.Keys.Where(entry => _written.Keys.Any(path => Names(path, entry))).Select(FileSlot));
            return changed;
        }

        private static string FileSlot(string path) => "f:" + SamePath.Key(path).ToLowerInvariant();

        private static string VariableSlot(string key) => "v:" + key;

        private static string BaseName(string path) => path[(path.TrimEnd('/').LastIndexOf('/') + 1)..].TrimEnd('/');

        // Whether two paths end in one name, whatever folder either is in, or the first in a pattern the second's name fits. Windows drops
        // the dots and blanks a name ends in.
        private static bool SameName(string path, string file)
        {
            var name = BaseName(file).TrimEnd('.', ' ');
            var last = BaseName(path).TrimEnd('.', ' ');
            return name.Length > 0 && (last.Equals(name, StringComparison.OrdinalIgnoreCase)
                || last.AsSpan().IndexOfAny('*', '?', '[') >= 0
                    && Regex.IsMatch(name, "^" + Regex.Escape(last).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal).Replace(@"\[", "[", StringComparison.Ordinal) + "$",
                        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking));
        }

        // Whether a word names the file: by its name, inside a longer word, or by a pattern.
        private static bool Names(string mention, string path)
        {
            var name = BaseName(path);
            if (name.Length == 0 || mention.Length == 0)
            {
                return false;
            }
            if (SameName(mention, path))
            {
                return true;
            }
            static bool Part(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-';
            for (var at = mention.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0; at = mention.IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase))
            {
                if ((at == 0 || !Part(mention[at - 1])) && (at + name.Length == mention.Length || !Part(mention[at + name.Length])))
                {
                    return true;
                }
            }
            return false;
        }

        // The word as the shell expands it, without noting a name the script has not used.
        private string Peek(Word word)
        {
            if (word.Text.Length == 0 && word.Subs is [[.., { Words: [.., var inner] }]])
            {
                return Peek(inner);
            }
            var text = new StringBuilder(Within(word));
            var at = 0;
            foreach (var variable in Expansions(word))
            {
                var name = variable.Groups["name"].Value;
                text.Append(word.Text, at, variable.Index - at).Append(_variables.TryGetValue(Key(name), out var held) ? held.Value : Unknown(name));
                at = variable.Index + variable.Length;
            }
            return text.Append(word.Text, at, word.Text.Length - at).ToString();
        }

        private static string Normal(string path)
        {
            var parts = new List<string>();
            foreach (var part in path.Split('/'))
            {
                if (part.Length == 0 || part == ".")
                {
                    continue;
                }
                if (part == ".." && parts is [.., var last] && last != ".." && !last.Contains(UnknownMark, StringComparison.Ordinal))
                {
                    parts.RemoveAt(parts.Count - 1);
                    continue;
                }
                parts.Add(part);
            }
            return (path.StartsWith('/') ? "/" : "") + string.Join('/', parts);
        }

        private static string EntryKey(string path) => SamePath.Key(path).ToLowerInvariant();

        // Whether a folder is one the scan can name, so what is put in it can be compared with what runs.
        private static bool Known(string folder) => folder.AsSpan().IndexOfAny([UnknownMark, DecodedMark, '*', '?', '$']) < 0;

        private string Named(Word word) => Placed(FileName(Peek(word)));

        private Trail? FileTrail(Word word)
        {
            if (word.Text.Length == 0 && word.Code.StartsWith('<'))
            {
                return TrailOf(word);
            }
            _taken.Add(word);
            return TrailAt(Named(word));
        }

        private void WriteFile(string path, Trail? trail, bool append)
        {
            if (path is "" or "/dev/null" or "nul" || path.Equals(Unknown("null"), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            // A name the scan cannot read may be any of them.
            if (!Known(path))
            {
                Disturb();
            }
            if (!_written.TryGetValue(path, out var contents))
            {
                _written[path] = contents = new(StringComparer.Ordinal);
            }
            // What is added to is not what either of them was.
            trail = append ? trail?.Change() : trail;
            contents.Add(append ? "+" : trail?.Content ?? "?");
            if (append)
            {
                contents.Add(trail?.Content ?? "?");
            }
            // Written over with what the scan cannot follow, it is still that file, changed, and not one nobody knows.
            _files[path] = trail ?? (_files.GetValueOrDefault(path) ?? EntryOf(path))?.Change();
        }

        private void Assigned(string key, string value, Trail? trail)
        {
            if (trail is null && value.Length == 0)
            {
                return;
            }
            if (!_assigned.TryGetValue(key, out var contents))
            {
                _assigned[key] = contents = new(StringComparer.Ordinal);
            }
            contents.Add(trail?.Content ?? "?");
        }

        // The variables a word refers to that hold something followed to a literal.
        private IEnumerable<(string Key, Trail Trail)> References(Word word)
        {
            foreach (Match match in (_powershell ? PowerShellVariable() : ShellName()).Matches(word.Text))
            {
                var key = Key(match.Groups["name"].Value);
                if (_variables.TryGetValue(key, out var held) && held.Trail is { } trail)
                {
                    yield return (key, trail.Through(VariableSlot(key)));
                }
            }
        }

        // The literal behind a word that is read in a way the scan does not follow, as changed; null when none can be seen.
        private Trail? Tainted(Word word)
        {
            if (References(word).Select(r => r.Trail).FirstOrDefault() is { } referenced)
            {
                return referenced.Change();
            }
            foreach (Match mark in Marked().Matches(word.Text))
            {
                if (_marked.GetValueOrDefault(Key(mark.Groups[1].Value)) is { } marked)
                {
                    return marked.Change();
                }
            }
            return word.Subs.SelectMany(s => s).Select(p => _gave.GetValueOrDefault(p) ?? p.Words.Select(Tainted).FirstOrDefault(t => t is not null)).FirstOrDefault(t => t is not null)?.Change();
        }

        private Trail? Tainted(IEnumerable<Word> words) => words.Select(Tainted).FirstOrDefault(t => t is not null);

        private Trail? Literal(Word word) =>
            word.Subs.Count == 0 && Base64Text().IsMatch(word.Text)
                ? new Trail(new OpaqueBlob(word.Text, word.Line, ScriptBlobEncoding.Base64), Form.Encoded, 0, false, null, [])
                : null;

        // What a substitution gives out: that of its pipeline's last command, and changed when it runs more than one.
        private Trail? SubTrail(List<Part> sub)
        {
            if (sub.Count == 0)
            {
                return null;
            }
            var last = _gave.GetValueOrDefault(sub[^1]);
            return sub.Skip(1).All(TakesOutput) && !sub.Any(p => p.AfterGroup)
                ? last
                : (last ?? sub.Select(p => _gave.GetValueOrDefault(p)).FirstOrDefault(t => t is not null))?.Change();
        }

        // What the word holds as this shell gives it to a command.
        private Trail? TrailOf(Word word)
        {
            var bare = word.Subs.Count == 0;
            if (bare && WholeDecoded().IsMatch(word.Text))
            {
                return _marked.GetValueOrDefault(Key(word.Text[1..^1]));
            }
            if (bare && Variable().Match(word.Text) is { Success: true, Index: 0 } whole && whole.Length == word.Text.Length && !word.Literals.Contains(0))
            {
                if (whole.Groups["op"].Value.Length > 0 || !_variables.TryGetValue(Key(whole.Groups["name"].Value), out var held) || held.Trail is not { } trail)
                {
                    return Tainted(word);
                }
                _taken.Add(word);
                trail = trail.Through(VariableSlot(Key(whole.Groups["name"].Value)));
                // Unquoted, bash splits the value into words: only a literal of one word stays itself.
                var split = !_powershell && word.Code.Contains('$') && (trail.Form != Form.Encoded || trail.Blob.Literal.AsSpan().IndexOfAny(' ', '\t', '\n') >= 0);
                return split ? trail.Change() : trail;
            }
            if (word.Text.Length == 0 && word.Subs is [var sub])
            {
                if (_powershell && sub is [{ Words: [var only], Piped: false }])
                {
                    return TrailOf(only);
                }
                var given = SubTrail(sub);
                return !_powershell && word.Split && given is { Form: not Form.Encoded } ? given.Change() : given;
            }
            if (_powershell && word.Subs is [[{ Words: [var argument] }]] && Expression(word.Text, argument) is { } read)
            {
                _taken.Add(word);
                return read;
            }
            return Literal(word) ?? Tainted(word);
        }

        // [Convert]::FromBase64String, [Text.Encoding]::UTF8.GetString and [scriptblock]::Create of one argument.
        private Trail? Expression(string name, Word argument)
        {
            if (FromBase64().IsMatch(name))
            {
                return Decoded(TrailOf(argument));
            }
            if (GetString().Match(name) is { Success: true } text)
            {
                var bytes = TrailOf(argument);
                if (bytes is not { Form: Form.Bytes, Gunzips: 0 })
                {
                    return bytes?.Change();
                }
                return text.Groups["encoding"].Value.Equals("Unicode", StringComparison.OrdinalIgnoreCase) ? Utf16(bytes) : bytes with { Form = Form.Utf8 };
            }
            return ScriptBlockCreate().IsMatch(name) ? AsText(TrailOf(argument)) : null;
        }

        private static Trail Utf16(Trail trail) => trail with { Form = Form.Utf16, Blob = trail.Blob with { Encoding = ScriptBlobEncoding.EncodedCommand } };

        // The bytes a decoding of a literal gives; anything else it is given comes out changed.
        private static Trail? Decoded(Trail? source) =>
            source is { Form: Form.Encoded, Changed: false } ? source with { Form = Form.Bytes } : source?.Change();

        // iex, a script block and WriteAllText take text the script has read out of the bytes.
        private static Trail? AsText(Trail? trail) => trail is { Form: Form.Utf8 or Form.Utf16 } ? trail : trail?.Change();

        // A shell takes bytes or text, and never the literal itself.
        private static Trail? AsScript(Trail? trail) => trail is { Form: Form.Encoded } ? trail.Change() : trail;

        private static List<string> Flags(List<Word> args) => args.Select(a => a.Text).Where(t => t.Length > 1 && t[0] == '-').ToList();

        private List<Word> Operands(List<Word> args, params string[] valued)
        {
            var operands = new List<Word>();
            for (var i = 0; i < args.Count; i++)
            {
                if (valued.Contains(args[i].Text, StringComparer.OrdinalIgnoreCase))
                {
                    i++;
                }
                else if (args[i].Text.Length < 2 || args[i].Text[0] != '-')
                {
                    operands.Add(args[i]);
                }
            }
            return operands;
        }

        // The one file a program reads, or its stdin when it names none; anything else is more than one source.
        private Trail? Source(List<Word> operands, Trail? stdin) => operands switch
        {
            [] => stdin,
            [{ Text: "-" }] => stdin,
            [var one] => FileTrail(one),
            _ => operands.Select(FileTrail).ToList().FirstOrDefault(t => t is not null)?.Change(),
        };

        // What base64 -d, openssl -d and xxd -r give out.
        private Trail? Unencoded(string program, List<Word> args, Trail? stdin)
        {
            var flags = Flags(args);
            if (program is "base64" or "gbase64")
            {
                var source = Source(Operands(args, "-o", "--output"), stdin);
                var garbage = flags.Any(f => f == "--ignore-garbage" || f[1] != '-' && f.Contains('i'));
                // base64 -d stops at a blank inside a line, so what comes out is only part of it.
                return !garbage && source is { Form: Form.Encoded } && source.Blob.Literal.AsSpan().TrimEnd().IndexOfAny(' ', '\t', '\r') >= 0 ? source.Change() : Decoded(source);
            }
            if (program == "openssl")
            {
                var at = args.FindIndex(a => a.Text == "-in");
                var source = at >= 0 && at + 1 < args.Count ? FileTrail(args[at + 1]) : stdin;
                var whole = flags.All(f => f is "-d" or "-a" or "-A" or "-base64" or "-in" or "-out")
                    // openssl reads nothing of a long line unless told it is one.
                    && (flags.Contains("-A") || source?.Blob.Literal.Split('\n').All(l => l.Length <= 76) == true);
                return whole ? Decoded(source) : source?.Change();
            }
            return (stdin ?? Tainted(args))?.Change();
        }

        private Trail? Gunzipped(string program, List<Word> args, Trail? stdin)
        {
            var flags = Flags(args);
            var files = Operands(args, "-S", "--suffix");
            var source = Source(files, stdin);
            var decompresses = program != "gzip" || flags.Any(f => f == "--decompress" || f[1] != '-' && f.Contains('d'));
            return decompresses && source is { Form: Form.Bytes } ? source with { Gunzips = source.Gunzips + 1 } : source?.Change();
        }

        private Trail? Concatenated(string program, List<Word> args, Trail? stdin)
        {
            var cmdlet = _powershell && program is "cat" or "gc" or "type" or "get-content";
            var plain = Flags(args).All(f => cmdlet && f.ToLowerInvariant() is "-raw" or "-path" or "-literalpath");
            var source = Source(Operands(args), stdin);
            // Without -Raw, Get-Content gives lines.
            return plain && (!cmdlet || Flags(args).Any(f => f.Equals("-raw", StringComparison.OrdinalIgnoreCase))) ? source : source?.Change();
        }

        private Trail? Echoed(string program, List<Word> args)
        {
            if (program == "printf")
            {
                return args switch
                {
                    [var format, var value] when format.Text is "%s" or "%s\\n" => TrailOf(value),
                    [var only] when only.Text.AsSpan().IndexOfAny('%', '\\') < 0 => TrailOf(only),
                    _ => Tainted(args),
                };
            }
            var values = args.Where(a => a.Text is not ("-n" or "-NoNewline")).ToList();
            return values is [var one] && (one.Text.Length < 2 || one.Text[0] != '-') ? TrailOf(one) : Tainted(args);
        }

        private void Records(int line, string what, Trail? trail, OpaqueRunner runner, bool fromFile = false, string? unpacks = null) =>
            _seen.Add(new Seen(line, what, trail, runner, fromFile, unpacks));

        private OpaqueRunner Shell() => _powershell ? OpaqueRunner.Pwsh : OpaqueRunner.Bash;

        // tar, unzip, Expand-Archive and ZipFile.ExtractToDirectory of something decoded: its entries are decoded files from here on.
        // Says whether the archive is one the scan follows. The folder the script stands in need have no name the scan knows: a run after no
        // other move is in the same one. A folder the unpacking names must be one it can read.
        private bool Unpack(int line, Trail? archive, bool decoded, string tool, bool understood, string folder)
        {
            if (archive is not { Form: not Form.Encoded } && !decoded)
            {
                return false;
            }
            var trail = archive is { Form: Form.Bytes } && understood ? archive : archive?.Change();
            const string what = "unpacks decoded data";
            Records(line, what, trail, OpaqueRunner.Unknown, unpacks: tool);
            var blob = trail is { Changed: false } ? Blobs?.Invoke(trail.Blob) : null;
            var whyNot = trail is { Changed: false } ? WhyNotListed(blob, tool, trail.Gunzips) : "it was changed";
            if (whyNot is not null || blob is null || trail is null)
            {
                Add(line, what);
                return true;
            }
            var prefix = trail.Entry is { } outer ? outer + "!" : "";
            foreach (var file in blob.Files.Where(f => f.Name.StartsWith(prefix, StringComparison.Ordinal) && !f.Name[prefix.Length..].Contains('!')))
            {
                var name = file.Name[prefix.Length..].Replace('\\', '/');
                var placed = Normal(folder.Length == 0 ? name : $"{folder}/{name}");
                var key = EntryKey(placed);
                var entry = trail with { Entry = file.Name, Slots = trail.Slots.Add(FileSlot(key)) };
                // Over a file already there, which of the two is left is not said.
                _entries[key] = _entries.ContainsKey(key) || _files.GetValueOrDefault(placed) is not null ? entry.Change() : entry;
                Perhaps(placed, entry);
            }
            return true;
        }

        // tar: only an extraction with the options that change neither the names nor where the files go is understood.
        private bool Tar(Word head, List<Word> args, Trail? stdin, bool decoded)
        {
            var extracts = false;
            var lists = false;
            Word? into = null;
            var understood = true;
            Word? archive = null;
            var named = false;
            for (var i = 0; i < args.Count; i++)
            {
                var text = args[i].Text;
                if (text.StartsWith("--", StringComparison.Ordinal))
                {
                    var (option, value) = text.IndexOf('=') is var at and >= 0 ? (text[..at], text[(at + 1)..]) : (text, null);
                    switch (option)
                    {
                        case "--extract" or "--get":
                            extracts = true;
                            break;
                        case "--list":
                            lists = true;
                            break;
                        case "--file":
                            named = true;
                            archive = value is null ? (++i < args.Count ? args[i] : null) : Cut(args[i], text.Length - value.Length, value.Length);
                            break;
                        case "--directory":
                            into = value is null ? (++i < args.Count ? args[i] : null) : Cut(args[i], text.Length - value.Length, value.Length);
                            understood &= into is not null;
                            break;
                        case "--verbose" or "--gzip" or "--gunzip" or "--xz" or "--no-same-owner" or "--no-same-permissions" or "--overwrite" or "--force-local":
                            break;
                        default:
                            understood = false;
                            break;
                    }
                }
                else if (text.Length > 1 && text[0] == '-' || i == 0 && text.Length > 0 && text.All(char.IsAsciiLetter))
                {
                    var bundle = text.TrimStart('-');
                    for (var c = 0; c < bundle.Length; c++)
                    {
                        if (bundle[c] == 'x')
                        {
                            extracts = true;
                        }
                        else if (bundle[c] is 'f' or 'C')
                        {
                            // The rest of a -word is the value; an old-style bundle takes the next word.
                            var attached = text[0] == '-' && c + 1 < bundle.Length;
                            var value = attached ? Cut(args[i], text.Length - bundle.Length + c + 1, bundle.Length - c - 1) : ++i < args.Count ? args[i] : null;
                            if (bundle[c] == 'f')
                            {
                                (named, archive) = (true, value);
                            }
                            else
                            {
                                into = value;
                                understood &= value is not null;
                            }
                            if (attached)
                            {
                                break;
                            }
                        }
                        else if (bundle[c] == 't')
                        {
                            lists = true;
                        }
                        else if (bundle[c] is not ('v' or 'z' or 'j' or 'J' or 'p' or 'o' or 'm'))
                        {
                            understood = false;
                        }
                    }
                }
                else
                {
                    // Members named: only those are unpacked.
                    understood = false;
                }
            }
            var stream = !named || archive is null || archive.Text == "-";
            var source = stream ? stdin : FileTrail(archive ?? head);
            if (!extracts)
            {
                return lists;
            }
            var folder = Into(into, ref understood);
            return Unpack(head.Line, source, stream ? decoded : archive is not null && IsDecodedFile(Named(archive)), "tar", understood, folder);
        }

        // unzip: what -p prints is decoded too; a listing unpacks nothing.
        private bool Unzip(Word head, List<Word> args, out Trail? printed, out bool quiet)
        {
            printed = null;
            quiet = true;
            var flags = Flags(args);
            var operands = Operands(args, "-d");
            if (operands is not [var archive, ..])
            {
                return false;
            }
            var source = FileTrail(archive);
            var decoded = IsDecodedFile(Named(archive));
            if (flags.Any(f => f is "-l" or "-t" or "-v" or "-Z" or "-z"))
            {
                return false;
            }
            if (flags.Any(f => f.Contains('p') || f.Contains('c')))
            {
                printed = source?.Change();
                return decoded;
            }
            var at = args.FindIndex(a => a.Text == "-d");
            var understood = operands.Count == 1 && flags.All(f => f is "-o" or "-q" or "-qq" or "-d");
            var folder = Into(at >= 0 && at + 1 < args.Count ? args[at + 1] : null, ref understood);
            // Members named are all that is unpacked, and -n keeps a file that is already there.
            quiet = Unpack(head.Line, source, decoded, "zip", understood, folder);
            return false;
        }

        private bool Expand(Word head, List<Word> args)
        {
            var at = args.FindIndex(a => a.Text.ToLowerInvariant() is "-path" or "-literalpath");
            var archive = at >= 0 && at + 1 < args.Count ? args[at + 1] : Operands(args, "-destinationpath").FirstOrDefault();
            if (archive is null)
            {
                return false;
            }
            var understood = Flags(args).All(f => f.ToLowerInvariant() is "-path" or "-literalpath" or "-destinationpath" or "-force" or "-verbose");
            var to = args.FindIndex(a => a.Text.ToLowerInvariant() == "-destinationpath");
            var into = to >= 0 && to + 1 < args.Count ? args[to + 1] : Operands(args, "-path", "-literalpath", "-destinationpath").FirstOrDefault(a => !ReferenceEquals(a, archive));
            // With no destination it makes a folder of the archive's own name.
            var folder = into is not null ? Into(into, ref understood) : Placed(System.IO.Path.GetFileNameWithoutExtension(FileName(Peek(archive))));
            return Unpack(head.Line, FileTrail(archive), IsDecodedFile(Named(archive)), "zip", understood, folder);
        }

        // [IO.Compression.ZipFile]::ExtractToDirectory('a.zip', 'dir').
        private void ExtractMethods(List<Word> words)
        {
            foreach (var word in words)
            {
                if (word.Code.Contains("ZipFile]::ExtractToDirectory", StringComparison.OrdinalIgnoreCase) && word.Subs is [[{ Words: [var first, ..] }, ..]])
                {
                    var comma = first.Text.IndexOf(',');
                    var archive = comma < 0 ? first : Cut(first, 0, comma);
                    archive.Lines.AddRange(first.Lines);
                    // .NET reads a relative name against the process's own folder, which Set-Location does not move.
                    var path = At(_process, FileName(Peek(archive)));
                    _taken.Add(first);
                    _taken.Add(word);
                    var second = comma >= 0 && comma < first.Text.Length - 1 ? Cut(first, comma + 1, first.Text.Length - comma - 1) : word.Subs[0][0].Words.ElementAtOrDefault(1);
                    var folder = second is null ? null : Folder(second);
                    if (!Unpack(word.Line, TrailAt(path), IsDecodedFile(path), "zip", folder is not null && Known(folder), At(_process, folder ?? Another("folder"))))
                    {
                        Disturb();
                    }
                }
            }
        }

        // What a command may write that the scan does not follow: the files its words name, and a PowerShell byte array it is handed.
        private void Mentions(string program, List<Word> args, List<Word> words)
        {
            Reassigns(program, args);
            if (_powershell && _paren > 0 || Readers.Contains(program))
            {
                return;
            }
            foreach (var word in _powershell ? Nested(words) : words)
            {
                if (_taken.Contains(word) || ReadingExpression().IsMatch(word.Text))
                {
                    continue;
                }
                if (Peek(word) is { Length: > 0 } text)
                {
                    _mentions.Add(Placed(FileName(text)));
                }
                if (_powershell)
                {
                    // An array is changed in place, and [ref] hands over the variable itself.
                    foreach (var (_, trail) in References(word).Where(r => r.Trail.Form == Form.Bytes || word.Code.Contains("[ref]", StringComparison.OrdinalIgnoreCase)))
                    {
                        _touched.UnionWith(trail.Slots);
                    }
                }
            }
        }

        private static IEnumerable<Word> Nested(IEnumerable<Word> words) =>
            words.SelectMany(w => Nested(w.Subs.SelectMany(s => s).SelectMany(p => p.Words)).Prepend(w));

        // The builtins and cmdlets that set a variable named as a plain word.
        private void Reassigns(string program, List<Word> args)
        {
            var sets = _powershell
                ? program is "set-variable" or "new-variable" or "clear-variable" or "remove-variable" or "sv" or "nv" or "clv" or "rv"
                : program is "read" or "unset" or "mapfile" or "readarray" or "getopts" or "let" or "declare" or "typeset" or "local" or "for" or "select"
                    || program == "printf" && args.Any(a => a.Text == "-v");
            if (!sets)
            {
                return;
            }
            foreach (var arg in args)
            {
                var name = arg.Text.Split('=', '[')[0];
                Renew(name);
                if (_variables.TryGetValue(Key(name), out var held) && held.Trail is { } trail)
                {
                    _touched.UnionWith(trail.Slots.Add(VariableSlot(Key(name))));
                }
            }
        }
    }
}
