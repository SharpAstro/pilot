namespace Pilot.Node.Flights;

/// <summary>
/// A <c>dotnet test</c> job that says how it is getting on and names a hang (pilot #964). PIL801's whole-suite run (j4444) printed
/// "A total of 1 test files matched the specified pattern." and then nothing for 22 minutes, until the owner cancelled it: the default
/// console logger prints nothing per test, and the run carried no hang timeout, so a hang and a slow run looked the same. Each VSTest
/// <c>dotnet test</c> segment of a job gets, unless it already says otherwise, a console logger at normal verbosity (a line per test) and
/// a hang timeout that ends a test stuck for 5 minutes naming it (no dump: the name is what is wanted, and a full dump is gigabytes). A
/// whole-suite run (no filter, allowed with a why) leaves the Slow category out, which CI runs in its own shards. A Microsoft.Testing.Platform
/// run takes other switches and is left alone.
/// </summary>
public static class TestRunReporting
{
    /// <summary>A line per test in the job's log.</summary>
    public const string Progress = "--logger 'console;verbosity=normal'";

    /// <summary>A test that runs 5 minutes is a hang: the run ends naming it, with no dump.</summary>
    public const string HangGuard = "--blame-hang-timeout 5m --blame-hang-dump-type none";

    /// <summary>What a whole-suite run leaves out: the Slow tests, CI's shards.</summary>
    public const string NoSlow = "--filter 'Category!=Slow'";

    /// <summary>
    /// <paramref name="line"/> with each VSTest <c>dotnet test</c> segment given what it lacks of <see cref="Progress"/> and
    /// <see cref="HangGuard"/>, and <see cref="NoSlow"/> when it has no filter and <paramref name="wholeSuite"/> allowed that. Unchanged when
    /// <paramref name="platform"/> (the folder selects Microsoft.Testing.Platform) or a segment carries a Platform switch.
    /// </summary>
    public static string With(string line, bool platform, bool wholeSuite)
    {
        if (platform)
        {
            return line;
        }
        var result = line;
        var cursor = 0;
        foreach (var segment in CheckPaths.Segments(line))
        {
            var at = result.IndexOf(segment, cursor, StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }
            var widened = Widen(segment, wholeSuite);
            result = string.Concat(result.AsSpan(0, at), widened, result.AsSpan(at + segment.Length));
            cursor = at + widened.Length;
        }
        return result;
    }

    private static string Widen(string segment, bool wholeSuite)
    {
        var tokens = CheckPaths.Tokenize(segment);
        var start = tokens.Count > 0 && tokens[0].Value == "&" ? 1 : 0;
        if (tokens.Count < start + 2
            || !Path.GetFileNameWithoutExtension(tokens[start].Value).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || !tokens[start + 1].Value.Equals("test", StringComparison.OrdinalIgnoreCase))
        {
            return segment;
        }
        var words = tokens.Skip(start + 2).Select(t => t.Value).TakeWhile(v => v != "--").ToList();
        var filters = TestFilters.Read(words);
        if (filters.Any(f => TestFilters.IsPlatform(f.Option)))
        {
            return segment;
        }
        var add = new List<string>();
        if (wholeSuite && filters.Count == 0)
        {
            add.Add(NoSlow);
        }
        if (!words.Any(w => w.StartsWith("--logger", StringComparison.OrdinalIgnoreCase) || w == "-l" || w.StartsWith("-l:", StringComparison.Ordinal)))
        {
            add.Add(Progress);
        }
        if (!words.Any(w => w.StartsWith("--blame-hang", StringComparison.OrdinalIgnoreCase)))
        {
            add.Add(HangGuard);
        }
        return add.Count == 0 ? segment : TestFilters.Append(segment, string.Join(' ', add));
    }
}
