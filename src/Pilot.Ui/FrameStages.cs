using System.Diagnostics;

namespace Pilot.Ui;

/// <summary>The parts of one render-thread frame that are timed (#193).</summary>
internal enum FrameStage
{
    /// <summary>The frame's pick-up and per-frame derivations before <c>PilotChrome.Render</c> (the builder's newest pages, the reads asked).</summary>
    Pickup,

    /// <summary>The rail (back and forward, the page tabs).</summary>
    Rail,

    /// <summary>The shown page's whole <c>Render</c>: <see cref="Tree"/>, <see cref="Arrange"/> and <see cref="Paint"/> together.</summary>
    Page,

    /// <summary>The page's tree build: <see cref="Page"/> less its arrange and paint.</summary>
    Tree,

    /// <summary>The layout engine's arrange of the page's tree.</summary>
    Arrange,

    /// <summary>The paint of the page's arranged nodes.</summary>
    Paint,

    /// <summary>The notifications layer (toasts and the edge strip) over the page.</summary>
    Layer,

    /// <summary>The cards panel.</summary>
    Cards,
}

/// <summary>
/// What one frame's stages took, kept by the render thread alone: it is the only writer, so there is no lock. <see cref="Current"/> is
/// per thread (null where nobody times, so a view rendered on another thread, as tests do in parallel, records nothing).
/// <see cref="Record"/> adds to the frame in hand; <c>FrameWatch.Frame</c> reads it and <see cref="Clear"/>s it.
/// </summary>
internal sealed class FrameStages
{
    /// <summary>How many stages there are.</summary>
    public static readonly int Count = Enum.GetValues<FrameStage>().Length;

    [ThreadStatic]
    private static FrameStages? _current;

    /// <summary>The recorder of the calling thread, or null where none is timing.</summary>
    public static FrameStages? Current
    {
        get => _current;
        set => _current = value;
    }

    private readonly long[] _ticks = new long[Count];

    /// <summary>How many kept parts there are.</summary>
    public static readonly int KeptCount = Enum.GetValues<KeptPartName>().Length;

    private readonly int[] _builds = new int[KeptCount];

    /// <summary>A kept chrome part was built this frame (<see cref="KeptPart{TKey}"/>).</summary>
    public void CountBuild(KeptPartName part) => _builds[(int)part]++;

    /// <summary>How many times <paramref name="part"/> was built in the frame in hand.</summary>
    public int BuildsOf(KeptPartName part) => _builds[(int)part];

    // The arrange and paint of every RenderLayout since the last TakeLayout: the chrome takes them around the page alone.
    private long _arrangeTicks;
    private long _paintTicks;

    /// <summary>Adds <paramref name="took"/> to <paramref name="stage"/> of the frame in hand.</summary>
    public void Record(FrameStage stage, TimeSpan took) => _ticks[(int)stage] += took.Ticks;

    /// <summary>What <paramref name="stage"/> took in the frame in hand.</summary>
    public TimeSpan Took(FrameStage stage) => TimeSpan.FromTicks(_ticks[(int)stage]);

    /// <summary>Starts the frame over.</summary>
    public void Clear()
    {
        Array.Clear(_ticks);
        Array.Clear(_builds);
        _arrangeTicks = _paintTicks = 0;
    }

    /// <summary>Called by a widget's <c>RenderLayout</c> with what its arrange and its paint took.</summary>
    public void Layout(TimeSpan arrange, TimeSpan paint)
    {
        _arrangeTicks += arrange.Ticks;
        _paintTicks += paint.Ticks;
    }

    /// <summary>Forgets the layout times so far, as the page is about to render.</summary>
    public void StartPage() => _arrangeTicks = _paintTicks = 0;

    /// <summary>The page took <paramref name="total"/>: records it, and its arrange and paint (what RenderLayout told since <see cref="StartPage"/>) and, as the rest, its tree build.</summary>
    public void EndPage(TimeSpan total)
    {
        var arrange = TimeSpan.FromTicks(_arrangeTicks);
        var paint = TimeSpan.FromTicks(_paintTicks);
        Record(FrameStage.Page, total);
        Record(FrameStage.Arrange, arrange);
        Record(FrameStage.Paint, paint);
        var tree = total - arrange - paint;
        Record(FrameStage.Tree, tree > TimeSpan.Zero ? tree : TimeSpan.Zero);
    }

    /// <summary>The time since <paramref name="from"/> (a <see cref="Stopwatch.GetTimestamp"/>).</summary>
    public static TimeSpan Since(long from) => Stopwatch.GetElapsedTime(from);
}
