namespace Pilot.Ui;

/// <summary>
/// A reference compared by identity, for a key that holds a palette or theme: those are records, and a deep compare per row would cost what
/// keeping the row saves. Shared by every page that keeps its rows (#193), as SessionsView does.
/// </summary>
internal readonly record struct Same(object Value)
{
    public bool Equals(Same other) => ReferenceEquals(Value, other.Value);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Value);
}

/// <summary>
/// The fitted columns (and the dragged widths) of a table as one string, the same reference while they are unchanged, so each row's key
/// compares it at a pointer's cost. One per page.
/// </summary>
internal sealed class ColumnsShape
{
    private string _shape = "";

    public string Of<TWidth>(IReadOnlyList<DIR.Lib.ListColumn> columns, IEnumerable<KeyValuePair<string, TWidth>> saved)
    {
        var text = string.Join('|', columns.Select(c => $"{c.Header}:{c.Width.Value}:{c.Width.Min}:{c.Slot}"))
            + "#" + string.Join('|', saved.OrderBy(w => w.Key, StringComparer.Ordinal).Select(w => $"{w.Key}={w.Value}"));
        return text == _shape ? _shape : _shape = text;
    }
}
