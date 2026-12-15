namespace Pilot.Ui;

/// <summary>
/// The render thread's guard (#193). The window's render loop marks its own thread; the page builders (NodeFeed's, FleetWatch's, FleetPages.Merge)
/// call <see cref="NoteBuild"/>, which on the marked thread counts a build made there. Every screen is built by the page builder off the render
/// thread, so the count stays 0; a test asserts it, and pilot-gui logs the first such build with its stack, once.
/// </summary>
public static class RenderThread
{
    [ThreadStatic]
    private static bool _marked;

    private static long _builds;
    private static int _reported;

    /// <summary>Called by a build on the render thread, once per build, with the stack of the first one: null until one is made.</summary>
    public static event Action<string>? FirstBuild;

    /// <summary>Marks the calling thread as the render thread (the loop calls it on its own thread, before its first frame).</summary>
    public static void Mark() => _marked = true;

    /// <summary>Clears the mark of the calling thread (a test that marks its own thread leaves none behind).</summary>
    public static void Unmark() => _marked = false;

    /// <summary>Whether the calling thread is the marked render thread.</summary>
    public static bool IsMarked => _marked;

    /// <summary>How many builds were made on a marked thread since the process started (or <see cref="Reset"/>).</summary>
    public static long Builds => Interlocked.Read(ref _builds);

    /// <summary>Sets the count to 0 and lets the first build be reported again (tests).</summary>
    public static void Reset()
    {
        Interlocked.Exchange(ref _builds, 0);
        Interlocked.Exchange(ref _reported, 0);
    }

    /// <summary>A page builder calls this when it runs: a cheap thread-static read, and on the marked thread a count.</summary>
    public static void NoteBuild(string what)
    {
        if (!_marked)
        {
            return;
        }
        Interlocked.Increment(ref _builds);
        if (Interlocked.Exchange(ref _reported, 1) == 0)
        {
            FirstBuild?.Invoke($"{what} was built on the render thread:{Environment.NewLine}{Environment.StackTrace}");
        }
    }
}
