using System.Collections.Immutable;
using DIR.Lib;

namespace Pilot.Ui;

/// <summary>The window's chrome parts that are kept between frames (PIL1443), as the frame line names their builds.</summary>
internal enum KeptPartName
{
    /// <summary>Back and Forward at the top of the rail.</summary>
    Nav,

    /// <summary>The window's own arrangement: the rail, the page and the panel's leaves, and the For you bar's frame round them.</summary>
    Window,

    /// <summary>The toasts, the edge strip and the open bar's header over the page.</summary>
    Layer,

    /// <summary>The For you bar's cards panel.</summary>
    Panel,
}

/// <summary>
/// One chrome part's arranged tree, kept by DIR.Lib's <see cref="KeptLayout{TKey}"/> from frame to frame for as long as what the part's build reads
/// stands (PIL1443). The key is everything the build reads apart from what <see cref="KeptLayout{TKey}.TryGet"/> asks for by name (bounds, scale, font)
/// and the palette's generation, which this adds: a value the build reads that is not in the key is a part that shows its old value. The painting is
/// never kept: the caller paints the kept tree every frame, so its regions and hover register.
/// </summary>
/// <remarks>
/// A part that cannot say what its build reads right now (a panel under the pointer, with answers being typed) says <c>keepable: false</c>: it is
/// built this frame and forgotten, so no later frame reuses a tree made while something unkeyed could change.
/// </remarks>
internal sealed class KeptPart<TKey>(KeptPartName name) where TKey : struct, IEquatable<TKey>
{
    private KeptLayout<TKey> _kept;

    /// <summary>How many times the tree was built (the observable of "a frame that changes nothing builds nothing").</summary>
    public int Builds => _kept.Builds;

    /// <summary>The tree kept for <paramref name="key"/> and the rest, else <paramref name="arrange"/>'s, which is then kept (unless the part is not keepable now).</summary>
    public ImmutableArray<Layout.ArrangedNode<float>> Get(in TKey key, bool keepable, RectF32 bounds, DesignScale scale, string? fontPath,
        Func<ImmutableArray<Layout.ArrangedNode<float>>> arrange)
    {
        var generation = Palette.GenerationOf(Palette.Current);
        if (keepable && _kept.TryGet(key, bounds, scale, fontPath, generation, out var held))
        {
            return held;
        }
        var arranged = _kept.Keep(key, bounds, scale, fontPath, generation, arrange());
        FrameStages.Current?.CountBuild(name);
        if (!keepable)
        {
            _kept.Forget();
        }
        return arranged;
    }

    /// <summary>Drops the kept tree: the next frame builds.</summary>
    public void Forget() => _kept.Forget();
}
