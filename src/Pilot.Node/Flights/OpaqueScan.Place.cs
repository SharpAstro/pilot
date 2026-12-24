using System.Collections.Immutable;
using Part = Pilot.Node.MergeGuard.ShellPart;
using Word = Pilot.Node.MergeGuard.ShellWord;

namespace Pilot.Node;

/// <summary>
/// Where the script stands: the folder a relative name is read against. A <c>cd</c> in a subshell, a pipe or the background moves nothing
/// after it, one in a branch, a loop or a function leaves the folder unknown, and one that may have failed keeps the folder before it as
/// another the script may stand in. Of an unpacked file it says which one runs. Of a file the script itself wrote it may only add a match,
/// never take one away: such a file is known by its name wherever the script seems to stand, since a <c>cd</c> that did not happen, a link or
/// another spelling of the folder would hide it.
/// </summary>
public static partial class OpaqueScan
{
    // More folders than this the script may stand in is not knowing.
    private const int MaxPlaces = 16;

    // What fails only where the rest of the script is lost too: a cd tied to these by && is as sure as one alone.
    private static readonly HashSet<string> Likely = new(
        "mkdir md cd chdir pushd set echo printf true : base64 tar unzip cp mv chmod rm touch new-item set-location push-location write-output write-host expand-archive".Split(' '),
        StringComparer.OrdinalIgnoreCase);

    /// <param name="Folder">The folder when every move worked; empty for the one the script started in.</param>
    /// <param name="Now">The folders it may stand in at this command.</param>
    /// <param name="All">Those it may stand in after the <c>&amp;&amp;</c> that ties this command to a move is over.</param>
    private sealed record Place(string Folder, ImmutableHashSet<string> Now, ImmutableHashSet<string> All)
    {
        public static Place In(string folder) => new(folder, [folder], [folder]);
    }

    // What Reader.Script knows of the ( ), { }, branches and && around the command it reads.
    private sealed class Walk(Place start)
    {
        public Stack<(int Id, Place Place)> Scopes { get; } = new();

        /// <summary>The folder at the last boundary of each bash compound command open here.</summary>
        public Stack<string> Blocks { get; } = new();

        /// <summary>Where the commands tied by <c>&amp;&amp;</c> and <c>||</c> started.</summary>
        public Place Chain { get; set; } = start;

        /// <summary>Whether every command of the chain so far is one that works.</summary>
        public bool Sure { get; set; } = true;

        /// <summary>Whether the chain moved after a command that may have stopped it, so nothing is known after it.</summary>
        public bool Doubtful { get; set; }
    }

    private sealed partial class Reader
    {
        private Place _place = Place.In("");

        // The folder this process started in, which .NET reads a relative name against.
        private string _process = "";

        // The entry of an archive that stands at a path if a move before its unpacking did not happen.
        private readonly Dictionary<string, Trail> _perhaps = new(StringComparer.Ordinal);

        // Functions and aliases, which may move the script where they are called.
        private readonly HashSet<string> _functions = new(StringComparer.Ordinal);

        // The folder each word with a substitution in it was read to stand in: one word is one place.
        private readonly Dictionary<Word, string> _within = [];
        private int _versions;

        // A value not known, and not the one the name had before.
        private string Another(string name) => Unknown($"{name}{MarkVersion}{++_versions}");

        // The variable holds something else from here on.
        private void Renew(string name)
        {
            if (_variables.TryGetValue(Key(name), out var held))
            {
                _variables[Key(name)] = held with { Value = Another(held.Name) };
            }
        }

        private void Lost()
        {
            _place = Place.In(Another("folder"));
            Moved();
        }

        private void Moved()
        {
            foreach (var name in (string[])["PWD", "OLDPWD"])
            {
                Renew(name);
            }
        }

        // What stands before a word's own text where a substitution is in it: cygpath's own path, or a folder nobody can name.
        private string Within(Word word)
        {
            if (word.Subs.Count == 0 || word.Text.Length == 0)
            {
                return "";
            }
            if (!_within.TryGetValue(word, out var within))
            {
                _within[word] = within = (IsCygpath(word) ? Peek(word.Subs[0][0].Words[^1]) : Another("folder")) + (word.Text[0] is '/' or '\\' ? "" : "/");
            }
            return within;
        }

        // The folder a word names; null where the script does not say.
        private string? Folder(Word word)
        {
            if (word.Subs.Count > 0)
            {
                return word.Text.Length == 0 && IsCygpath(word) ? Folder(word.Subs[0][0].Words[^1]) : null;
            }
            var folder = FileName(Peek(word));
            return folder is ['-' or '+' or '~', ..] || folder.AsSpan().IndexOfAny(['*', '?', '[', '$', DecodedMark]) >= 0 || folder.IndexOf(':') > 1 ? null : folder;
        }

        // Where an archive is unpacked: in the folder the script stands in, or in the one named, which has to be one the scan can read.
        private string Into(Word? named, ref bool understood)
        {
            if (named is null)
            {
                return Placed(".");
            }
            var folder = Folder(named);
            understood &= folder is not null && Known(folder);
            return Placed(folder ?? Another("folder"));
        }

        private static bool Rooted(string path) => path is ['/' or '~' or UnknownMark, ..] or [_, ':', ..];

        private string At(string folder, string path) =>
            Local(Normal(folder.Length == 0 || Rooted(path) ? path : $"{folder.TrimEnd('/')}/{path}"));

        // The folder the script starts in, by its full name or by a way out of it and back, is the one it starts in.
        private string Local(string path)
        {
            if (Cwd.Length == 0 || !Rooted(path) && !path.StartsWith("..", StringComparison.Ordinal))
            {
                return path;
            }
            var full = Rooted(path) ? path : Normal($"{Cwd}/{path}");
            var (key, start) = (EntryKey(full), EntryKey(Cwd));
            return key == start ? "" : key.StartsWith(start + "/", StringComparison.Ordinal) ? full[(start.Length + 1)..] : full;
        }

        // A file's name as it stands after the folder the script last moved to, in one spelling.
        private string Placed(string path) => path.Length == 0 ? "" : At(_place.Folder, path);

        // The other places a file named so may be at, when a move before it did not happen.
        private IEnumerable<string> Elsewhere(string placed)
        {
            var folder = _place.Folder.TrimEnd('/') + "/";
            var tail = _place.Folder.Length == 0 ? Rooted(placed) ? null : placed
                : placed.StartsWith(folder, StringComparison.Ordinal) ? placed[folder.Length..] : null;
            return tail is null ? [] : _place.Now.Where(f => f != _place.Folder).Select(f => At(f, tail));
        }

        private void Moves(string program, List<Word> args, bool wrapped)
        {
            if (program is "popd" or "pop-location" or "cd..")
            {
                Lost();
                return;
            }
            if (program is not ("cd" or "chdir" or "pushd" or "set-location" or "sl" or "push-location"))
            {
                return;
            }
            var to = args.Where(a => _powershell ? a.Text.ToLowerInvariant() is not ("-path" or "-literalpath") : a.Text != "--").ToList();
            if (wrapped || to is not [var one] || Folder(one) is not { } folder || !_powershell && _variables.ContainsKey("CDPATH")
                // Where a loop or a function moves from is not where it was read.
                || _unordered && !Rooted(folder))
            {
                Lost();
                return;
            }
            var now = _place.Now.Select(f => At(f, folder)).ToImmutableHashSet();
            var all = _place.All.Union(now);
            if (all.Count > MaxPlaces)
            {
                Lost();
                return;
            }
            _place = new Place(At(_place.Folder, folder), now, all);
            Moved();
        }

        // Before a command: what closed since the last one, and what this one opens.
        private void Enter(Walk walk, Part part)
        {
            var same = 0;
            foreach (var (id, _) in walk.Scopes.Reverse())
            {
                if (same == part.Scopes.Count || part.Scopes[same] != id)
                {
                    break;
                }
                same++;
            }
            Close(walk, same);
            foreach (var id in part.Scopes.Skip(same))
            {
                walk.Scopes.Push((id, _place));
            }
            if (!part.And && !part.Or && !part.Piped)
            {
                EndChain(walk);
            }
            if (!part.And && !part.Piped && !ReferenceEquals(_place.Now, _place.All))
            {
                _place = _place with { Now = _place.All };
            }
            if (!_powershell)
            {
                Blocks(walk, part);
            }
        }

        private void EndChain(Walk walk)
        {
            if (walk.Doubtful)
            {
                Lost();
            }
            (walk.Chain, walk.Sure, walk.Doubtful) = (_place, true, false);
        }

        private void Close(Walk walk, int open)
        {
            while (walk.Scopes.Count > open)
            {
                var (_, place) = walk.Scopes.Pop();
                if (!_powershell)
                {
                    // A subshell moved only itself.
                    (_place, walk.Doubtful) = (place, false);
                }
                else if (_place.Folder != place.Folder)
                {
                    // A branch, a loop or a script block, which may not have run.
                    Lost();
                }
            }
        }

        // if, a loop, case and { }: what moved in one part of it may not have when the next is reached.
        private void Blocks(Walk walk, Part part)
        {
            void Boundary(bool closes)
            {
                if (walk.Blocks.TryPop(out var folder))
                {
                    if (folder != _place.Folder)
                    {
                        Lost();
                    }
                    if (!closes)
                    {
                        walk.Blocks.Push(_place.Folder);
                    }
                }
            }
            var words = part.Words.Where(w => w.Operator is null).Select(w => w.Code).ToList();
            if (part.Pattern && words is not ["esac", ..])
            {
                Boundary(closes: false);
                return;
            }
            if (words is ["function", ..])
            {
                if (words.Contains("{"))
                {
                    walk.Blocks.Push(_place.Folder);
                }
                return;
            }
            foreach (var word in words)
            {
                switch (word)
                {
                    case "if" or "while" or "until" or "{":
                        walk.Blocks.Push(_place.Folder);
                        break;
                    case "then" or "else" or "elif" or "do":
                        Boundary(closes: false);
                        break;
                    case "!" or "time":
                        break;
                    case "for" or "select" or "case":
                        walk.Blocks.Push(_place.Folder);
                        return;
                    case "fi" or "done" or "esac" or "}":
                        Boundary(closes: true);
                        return;
                    default:
                        return;
                }
            }
        }

        // After a command: whether what it moved holds for the next one.
        private void Leave(Walk walk, Part part, Part? next, Place before)
        {
            if (!_powershell && !ReferenceEquals(_place, before) && (part.Piped || next is not null && TakesOutput(next)))
            {
                // bash runs each command of a pipe in a subshell.
                _place = before;
            }
            if (part.Background)
            {
                if (!part.And && !part.Or)
                {
                    _place = before;
                }
                else if (_place.Folder != walk.Chain.Folder)
                {
                    Lost();
                }
            }
            else if (_place.Folder != before.Folder)
            {
                if (part.Or)
                {
                    Lost();
                }
                walk.Doubtful |= !walk.Sure;
            }
            var program = MergeGuard.Strip(part.Words.Where(w => w.Operator is null).Select(w => w.Text).ToList(), _powershell) is [var name, ..] ? MergeGuard.Name(name) : "";
            walk.Sure &= !part.Or && Likely.Contains(program);
        }

        private void Finish(Walk walk)
        {
            Close(walk, 0);
            EndChain(walk);
        }

        // The entry of an unpacked archive a path runs or reads: the one unpacked to that very place.
        private Trail? EntryOf(string path) => _entries.GetValueOrDefault(EntryKey(path));

        // Notes where an unpacked entry stands if a move before the unpacking did not happen.
        private void Perhaps(string path, Trail entry)
        {
            var others = Elsewhere(path).Select(EntryKey).ToList();
            if (others.Count == 0)
            {
                _perhaps.Remove(EntryKey(path));
                return;
            }
            foreach (var key in others)
            {
                if (_entries.TryGetValue(key, out var other) && other.Content != entry.Content)
                {
                    _entries[key] = other.Change();
                }
                _perhaps[key] = entry;
            }
        }

        // Whether a decoded file stands at the path, or may: one the script wrote by its name, and an unpacked one by its place, where a move
        // may not have happened and in a folder nobody can name too.
        private bool IsDecodedFile(string path) =>
            _decodedFiles.Any(f => SameName(path, f))
            || Elsewhere(path).Prepend(path).Any(p => EntryOf(p) is not null || _perhaps.ContainsKey(EntryKey(p)) || _entries.Keys.Any(f => MayBe(p, f)));

        // Two paths that may be one unpacked file, since the folder of either is not known.
        private static bool MayBe(string path, string file) =>
            (!Known(path) || !Known(file)) && BaseName(path) is { Length: > 0 } name && name.Equals(BaseName(file), StringComparison.OrdinalIgnoreCase);

        private Trail? TrailAt(string path)
        {
            Trail? Exact(string at) => _files.GetValueOrDefault(at) ?? EntryOf(at);
            Trail? Possible(string at) => Exact(at) ?? _perhaps.GetValueOrDefault(EntryKey(at));
            var others = Elsewhere(path).ToList();
            if (Exact(path)?.Through(FileSlot(path)) is { } trail)
            {
                // Another content where the script may stand instead leaves open which one it is.
                return others.Append(path).Any(o => (o == path ? _perhaps.GetValueOrDefault(EntryKey(o)) : Possible(o)) is { } other && other.Content != trail.Content) ? trail.Change() : trail;
            }
            return (others.Prepend(path).Select(Possible).FirstOrDefault(t => t is not null)
                ?? _files.Where(f => f.Value is not null && SameName(path, f.Key)).Select(f => f.Value).FirstOrDefault()
                ?? others.Prepend(path).SelectMany(p => _entries.Where(e => MayBe(p, e.Key)).Select(e => (Trail?)e.Value)).FirstOrDefault())?.Change();
        }
    }
}
