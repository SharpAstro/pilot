using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>An image the host has decoded: tightly packed RGBA, row after row.</summary>
internal sealed record AttachmentPicture(int Width, int Height, byte[] Rgba);

/// <summary>One image the node keeps a copy of: its id (<see cref="NodeWire.AttachmentRoute"/> serves it), what it was recorded as, and the node that holds it.</summary>
internal sealed record AttachmentRef(string Id, string Title, string Ext, NodeMark? Node);

/// <summary>
/// The Attachments section of a flight's page and a session's details, and the viewer that opens one full size. The pages
/// only lay out; the host fetches and decodes through <see cref="Lookup"/> (once per id, null while it is on its way or
/// cannot be shown) and paints through <see cref="Draw"/>, because how a picture reaches the screen is the surface's own
/// (a Vulkan texture in the window, a blit in a capture).
/// </summary>
internal sealed class AttachmentGallery
{
    public const float ThumbWidth = 120f;
    public const float ThumbHeight = 76f;
    private const string ThumbKey = "thumb:";
    private const string FullKey = "full:";

    private static RGBAColor32 Faint => Palette.Current.Faint;
    private static RGBAColor32 Dim => Palette.Current.Dim;
    private static RGBAColor32 Bright => Palette.Current.Bright;
    private static RGBAColor32 Well => Palette.Current.Well;
    private static RGBAColor32 WellHover => Palette.Current.RowHoverBg;
    private static RGBAColor32 Scrim => Palette.Current.Scrim;

    private readonly Dictionary<string, AttachmentRef> _known = new(StringComparer.Ordinal);

    /// <summary>The decoded picture of a copy, or null while the host is still fetching it or cannot decode it.</summary>
    public Func<AttachmentRef, AttachmentPicture?>? Lookup { get; set; }

    /// <summary>True when the host has given up on a copy's picture (a format it cannot decode, or a fetch that failed): its well shows the extension.</summary>
    public Func<AttachmentRef, bool>? Failed { get; set; }

    /// <summary>Paints a picture in a rectangle already fitted to its shape.</summary>
    public Action<AttachmentPicture, RectF32>? Draw { get; set; }

    /// <summary>The copy open full size, or null.</summary>
    public AttachmentRef? Viewing { get; private set; }

    /// <summary>The copies among <paramref name="artifacts"/>, newest title first as given.</summary>
    public static IReadOnlyList<AttachmentRef> Of(IEnumerable<Artifact>? artifacts, NodeMark? node, string? prefix = null) =>
    [
        .. (artifacts ?? [])
            .Select(a => a is { Attachment: { } id, AttachmentExt: { } ext } ? new AttachmentRef(id, prefix is null ? a.Title : $"{prefix}: {a.Title}", ext, node) : null)
            .OfType<AttachmentRef>(),
    ];

    // A copy with no id is an image the node holds nothing of (a link out): it has no picture to fetch.
    private bool IsFailed(AttachmentRef copy) => copy.Id.Length == 0 || Failed?.Invoke(copy) == true;

    /// <summary>
    /// What <see cref="Section"/> reads of the host for these copies, one letter each: failed (shown as its extension), picture (decoded) or still coming. A row that
    /// holds a section is kept while this is the same string.
    /// </summary>
    public string StateOf(IReadOnlyList<AttachmentRef> copies)
    {
        var state = new char[copies.Count];
        for (var i = 0; i < state.Length; i++)
        {
            state[i] = IsFailed(copies[i]) ? 'f' : Lookup?.Invoke(copies[i]) is not null ? 'p' : 'w';
        }
        return new string(state);
    }

    /// <summary>Opens <paramref name="copy"/> in the window's viewer, which the chrome paints over everything (<see cref="Viewer"/>).</summary>
    public void Open(AttachmentRef copy) => Viewing = copy;

    public void Close() => Viewing = null;

    /// <summary>Escape shuts the viewer; true when it was open.</summary>
    public bool HandleKey(InputKey key)
    {
        if (Viewing is null || key != InputKey.Escape)
        {
            return false;
        }
        Close();
        return true;
    }

    /// <summary>The section, or null with nothing to show: a page without attachments has no heading for them.</summary>
    public Layout.Node? Section(string owner, IReadOnlyList<AttachmentRef> copies, Func<string, LegTip?>? legOf = null)
    {
        if (copies.Count == 0)
        {
            return null;
        }
        var thumbs = new List<Layout.Node>();
        for (var i = 0; i < copies.Count; i++)
        {
            thumbs.Add(Thumb(owner, copies[i], i, Open, legOf));
        }
        return Layout.Builder.VStack(
                Layout.Builder.Text("Attachments", 11f, Faint).RowH(18f),
                Layout.Builder.WrapH([.. thumbs]).WithGap(10f).WithLineGap(8f).WStar())
            .WithGap(4f)
            .WStar()
            .HAuto();
    }

    private Layout.Node Thumb(string owner, AttachmentRef copy, int index, Action<AttachmentRef> open, Func<string, LegTip?>? legOf = null)
    {
        if (copy.Id.Length > 0)
        {
            _known[copy.Id] = copy;
        }
        return Layout.Builder.VStack(
                (IsFailed(copy)
                    ? Layout.Builder.Text(copy.Ext.ToUpperInvariant(), 14f, Dim, trim: TextTrim.End)
                    : Layout.Builder.Fill(ThumbWidth, ThumbHeight, ThumbKey + copy.Id)).WFixed(ThumbWidth).HFixed(ThumbHeight).Bg(Well).BgHover(WellHover)
                    .Follows(new HitResult.ButtonHit($"attachment:{owner}:{(copy.Id.Length > 0 ? copy.Id : $"#{index}")}"), _ => open(copy)),
                Layout.Builder.Text(copy.Title, 11f, Dim, trim: TextTrim.End).RowH(16f).WithLegTip(copy.Title, legOf?.Invoke(copy.Title)))
            .WithGap(2f)
            .WFixed(ThumbWidth)
            .HAuto();
    }

    /// <summary>
    /// One thumbnail on its own, with no section heading, for a card: a click opens the window's viewer (<see cref="Open"/>).
    /// A copy the host cannot show (the node no longer holds it, or it did not decode) is said so in words beside the box, never a bare extension.
    /// </summary>
    public Layout.Node Single(string owner, AttachmentRef copy, Func<string, Layout.Node> words)
    {
        var thumb = Thumb(owner, copy, 0, Open);
        return IsFailed(copy)
            ? Layout.Builder.HStack(thumb, words($"No preview: the node no longer has this image, or it could not be read ({copy.Ext.ToUpperInvariant()})")).WithGap(8f).WStar().HAuto()
            : thumb;
    }

    /// <summary>The open copy full size, to fill the whole window with a title row; a click anywhere on it, or Escape, shuts it. Null with none open.</summary>
    public Layout.Node? Viewer()
    {
        if (Viewing is not { } copy)
        {
            return null;
        }
        if (copy.Id.Length > 0)
        {
            _known[copy.Id] = copy;
        }
        var viewer = Layout.Builder.VStack(
                Layout.Builder.Text($"{copy.Title} · click or Escape to close", 12f, Bright).RowH(22f),
                (IsFailed(copy)
                    ? Layout.Builder.Text($"No preview of a .{copy.Ext} here", 12f, Dim)
                    : Layout.Builder.Fill(32f, 32f, FullKey + copy.Id)).Stretch())
            .WithGap(8f)
            .Pad(24f, 16f)
            .Bg(Scrim)
            .Stretch()
            .Follows(new HitResult.ButtonHit("attachment:close"), _ => Close());
        return viewer;
    }

    /// <summary>The <c>drawFill</c> of a page that carries the section or the viewer: paints thumbnails and the full-size copy.</summary>
    public void DrawFill(Layout.Content.Fill fill, RectF32 rect)
    {
        if (fill.Key is not { } key || Draw is not { } draw || Lookup is not { } lookup)
        {
            return;
        }
        var id = key.StartsWith(ThumbKey, StringComparison.Ordinal) ? key[ThumbKey.Length..]
            : key.StartsWith(FullKey, StringComparison.Ordinal) ? key[FullKey.Length..]
            : null;
        if (id is null || !_known.TryGetValue(id, out var copy) || lookup(copy) is not { Width: > 0, Height: > 0 } picture)
        {
            return;
        }
        draw(picture, Fit(rect, picture.Width, picture.Height, upscale: key.StartsWith(FullKey, StringComparison.Ordinal)));
    }

    /// <summary>The largest rectangle of the picture's shape that fits in <paramref name="rect"/>, centred, larger than the picture only with <paramref name="upscale"/> (the viewer, as tianwen's LargePictureRect does).</summary>
    internal static RectF32 Fit(RectF32 rect, int width, int height, bool upscale = false)
    {
        var scale = MathF.Min(upscale ? float.MaxValue : 1f, MathF.Min(rect.Width / width, rect.Height / height));
        var w = width * scale;
        var h = height * scale;
        return new RectF32(rect.X + (rect.Width - w) / 2f, rect.Y + (rect.Height - h) / 2f, w, h);
    }
}
