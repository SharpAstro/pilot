#nullable enable
namespace Pilot.Node.Flights;

public static partial class Briefs
{
    /// <summary>The 'Where it differs from a browser' list of DIR.Lib's html-for-ui.md as 11.124 has it, copied as text (the doc is not in the package).</summary>
    public const string HtmlDifferences = """
        - A container is a `vstack`. A child of a flex column with no `width`, and no `align-items` saying otherwise, stretches across it, as CSS does (`align-items` defaults to `stretch`): the translator emits `width: star` on it, so a field row in a column is as wide as the column and `justify-content:end` on that row right-aligns its children. `align-items` `start`, `flex-start`, `center`, `end` or `flex-end` on the column turns that off, and a `width`, `width:100%` or `flex-grow` on the child is kept as written. In block flow (no `display:flex` or `grid`), block-level children (`div`, `section`, `header`, `footer`, `nav`, `main`, `p`, `h1` to `h3`, `pre`) stretch the same way, and inline-level ones (`span`, `label`, `a`, `button`, `img`, `i`, `input`, `select`, `progress`, `canvas`) keep their own width, as in a line of text. A wrap's children never stretch, and a dock, overlay and modal already fill theirs.
        - A control that is not stretched (a row's child, an inline child of block flow, a child of a column with `align-items` other than `stretch`) and has no `width` and no `flex-grow` gets Edge's default width at 14 px: 130 for a range, 170 for a text input, 160 for a progress, and `auto` for a select (as wide as its widest option plus the caret). In a stretching column the stretch wins, so a progress fills the column where a browser keeps it at 10em.
        - A stretched text input, range, progress or select still counts its browser width (170, 130, 160, widest option plus the caret) toward a parent with no width, so a "label above field" column inside a row is as wide as its field (the translator emits `minWidth` beside `width: star`). A dropdown shows its first option when nothing is chosen, but its bound state stays empty until the user chooses, unlike a browser's `select.value`. Block level is decided by element name, so a `<span style="display:flex">` holding elements is not stretched in block flow.
        - A link, an icon, an image, a switch, a checkbox, a canvas, a fill, a button group and a segmented control keep their own width in a column even though a browser would stretch the element: the themed control draws its text or track at its left edge, so a stretched link's text would not sit where the browser's does, and an image would distort.
        - A flex row (`hstack`) centres its children across the row, so `align-items` omitted is `center`; a browser's default is `stretch`.
        - `flex-grow` on a child sets its size along the axis, as the prototype format's star sizes do; `justify-content` has no
          effect where a child grows, as in CSS.
        - A button, link or input is the themed control and draws its own text: its colour, size and weight are not set by CSS.
        - A dock is `data-dock` and `data-side`, not a CSS property, since CSS has no dock; the closest browser layout is a grid with named areas, which this subset does not read.
        - An overlay's second child fills the first (`inset:0`) in a browser as well, but only because the first is its positioned parent's in-flow content; the translator reads the two children, not the cascade of positions.
        - A modal's `dialog` is drawn as the card of an always-modal layer, not as the browser's top-layer `<dialog>` with its own backdrop.
        - There is no margin, float, other position, other percentage or `em`: spacing is `gap` and `padding`.
        - An empty `div` is a spacer (or a box with a background): it takes no space of its own unless it has a `width`, `height` or `flex-grow`. An empty `div` that declares `display:flex` or `display:grid` stays that container, with no children.
        - `width:100%` or `height:100%` is `star`, so it fills what is left across the parent's axis; along a flex parent's main axis a browser would overflow, so the translator asks for `flex-grow` instead, and in a wrap, which takes no stretch, either is a problem.
        """;
}
