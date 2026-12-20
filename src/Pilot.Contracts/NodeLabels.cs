namespace Pilot.Contracts;

/// <summary>
/// A node's labels and taints and a flight's needs (#255), as pure text rules shared by the node, the CLI and the placement code.
/// A label is <c>key=value</c> (a bare key has an empty value), a taint is <c>key[=value]:NoSchedule</c> (its effect read after the
/// LAST colon, so a value may hold a drive path such as <c>C:/temp/e2</c>), a need is <c>key[=value]</c>. A need is met by a label
/// of its key (and its value, ignoring case, when the need gives one) or by a taint of its key; a taint keeps away every flight
/// that has no need naming its key. Removal is <c>key-</c>.
/// </summary>
public static class NodeLabels
{
    /// <summary>The one taint effect: a flight that does not need the taint's key is not placed on the node.</summary>
    public const string NoSchedule = "NoSchedule";

    /// <summary>The form of a label, as a refusal quotes it.</summary>
    public const string LabelForm = "key=value (or a bare key), or key- to remove; keys take letters, digits and . _ - /";

    /// <summary>The form of a taint, as a refusal quotes it.</summary>
    public const string TaintForm = "key[=value]:NoSchedule, or key- to remove; keys take letters, digits and . _ - /";

    /// <summary>The form of a need, as a refusal quotes it.</summary>
    public const string NeedForm = "key[=value]; keys take letters, digits and . _ - /";

    /// <summary>A node label.</summary>
    public readonly record struct Label(string Key, string Value)
    {
        /// <summary>The text a person types and the node says: <c>key=value</c>, or the bare key.</summary>
        public override string ToString() => Value.Length == 0 ? Key : $"{Key}={Value}";
    }

    /// <summary>A node taint; its effect is always <see cref="NoSchedule"/>.</summary>
    public readonly record struct Taint(string Key, string Value)
    {
        public override string ToString() => (Value.Length == 0 ? Key : $"{Key}={Value}") + ":" + NoSchedule;
    }

    /// <summary>What a flight needs of its node: a key, and a value when it gives one.</summary>
    public readonly record struct Need(string Key, string? Value)
    {
        public override string ToString() => Value is null ? Key : $"{Key}={Value}";
    }

    /// <summary>Whether <paramref name="key"/> is a valid key: letters, digits and <c>. _ - /</c>, not ending in <c>-</c> (that spells removal).</summary>
    public static bool ValidKey(string key)
    {
        if (key.Length == 0 || key[^1] == '-')
        {
            return false;
        }
        foreach (var c in key)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/'))
            {
                return false;
            }
        }
        return true;
    }

    private static bool ValidValue(string value)
    {
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Whether <paramref name="text"/> is a removal (<c>key-</c>); <paramref name="key"/> is then the key, which must itself be valid.</summary>
    public static bool IsRemoval(string text, out string key)
    {
        key = "";
        var trimmed = text.Trim();
        if (trimmed.Length < 2 || trimmed[^1] != '-' || trimmed.AsSpan().IndexOfAny('=', ':') >= 0)
        {
            return false;
        }
        key = trimmed[..^1];
        return true;
    }

    private static string Bad(string what, string text, string form) => $"'{text}' is not a {what}: use {form}";

    /// <summary>Parses <c>key=value</c> or a bare key; the error names the bad text and the form.</summary>
    public static bool TryParseLabel(string text, out Label label, out string error)
    {
        label = default;
        var trimmed = text.Trim();
        var eq = trimmed.IndexOf('=');
        var (key, value) = eq < 0 ? (trimmed, "") : (trimmed[..eq], trimmed[(eq + 1)..]);
        if (!ValidKey(key) || !ValidValue(value))
        {
            error = Bad("label", text, LabelForm);
            return false;
        }
        label = new Label(key, value);
        error = "";
        return true;
    }

    /// <summary>Parses <c>key[=value]:NoSchedule</c>, reading the effect after the last colon; any other effect is refused naming <see cref="NoSchedule"/>.</summary>
    public static bool TryParseTaint(string text, out Taint taint, out string error)
    {
        taint = default;
        var trimmed = text.Trim();
        var colon = trimmed.LastIndexOf(':');
        if (colon < 0)
        {
            error = Bad("taint", text, TaintForm);
            return false;
        }
        var effect = trimmed[(colon + 1)..];
        if (!effect.Equals(NoSchedule, StringComparison.Ordinal))
        {
            error = effect.Length == 0 || !ValidValue(effect)
                ? Bad("taint", text, TaintForm)
                : $"'{text}' has the effect '{effect}', and {NoSchedule} is the only one: use {TaintForm}";
            return false;
        }
        var body = trimmed[..colon];
        var eq = body.IndexOf('=');
        var (key, value) = eq < 0 ? (body, "") : (body[..eq], body[(eq + 1)..]);
        if (!ValidKey(key) || !ValidValue(value))
        {
            error = Bad("taint", text, TaintForm);
            return false;
        }
        taint = new Taint(key, value);
        error = "";
        return true;
    }

    /// <summary>Parses <c>key[=value]</c>; the error names the bad text and the form.</summary>
    public static bool TryParseNeed(string text, out Need need, out string error)
    {
        need = default;
        var trimmed = text.Trim();
        var eq = trimmed.IndexOf('=');
        var (key, value) = eq < 0 ? (trimmed, null) : (trimmed[..eq], trimmed[(eq + 1)..]);
        if (!ValidKey(key) || value is not null && !ValidValue(value))
        {
            error = Bad("need", text, NeedForm);
            return false;
        }
        need = new Need(key, value);
        error = "";
        return true;
    }

    /// <summary>Whether the node's labels and taints meet <paramref name="need"/>: a label of its key (and its value, ignoring case, when it gives one) or a taint of its key.</summary>
    public static bool Meets(Need need, IReadOnlyDictionary<string, string> labels, IReadOnlyList<Taint> taints)
    {
        if (labels.TryGetValue(need.Key, out var value) && (need.Value is null || value.Equals(need.Value, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        foreach (var taint in taints)
        {
            if (taint.Key.Equals(need.Key, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The first of <paramref name="needs"/> the node does not meet; null when it meets them all.</summary>
    public static Need? Missing(IReadOnlyList<Need> needs, IReadOnlyDictionary<string, string> labels, IReadOnlyList<Taint> taints)
    {
        foreach (var need in needs)
        {
            if (!Meets(need, labels, taints))
            {
                return need;
            }
        }
        return null;
    }

    /// <summary>The first of <paramref name="taints"/> no need of the flight names the key of (it keeps the flight away); null when the flight tolerates every one.</summary>
    public static Taint? Untolerated(IReadOnlyList<Need> needs, IReadOnlyList<Taint> taints)
    {
        foreach (var taint in taints)
        {
            var tolerated = false;
            foreach (var need in needs)
            {
                if (need.Key.Equals(taint.Key, StringComparison.Ordinal))
                {
                    tolerated = true;
                    break;
                }
            }
            if (!tolerated)
            {
                return taint;
            }
        }
        return null;
    }

    /// <summary>The labels as the node says them, sorted by key: <c>gpu=rtx4090</c>.</summary>
    public static string[] Say(IReadOnlyDictionary<string, string> labels) =>
        [.. labels.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new Label(p.Key, p.Value).ToString())];

    /// <summary>The taints as the node says them, sorted by key: <c>gpu-training=true:NoSchedule</c>.</summary>
    public static string[] Say(IReadOnlyList<Taint> taints) =>
        [.. taints.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => t.ToString())];

    /// <summary>Reads labels said by <see cref="Say(IReadOnlyDictionary{string, string})"/>, dropping any that no longer parse.</summary>
    public static Dictionary<string, string> ReadLabels(IEnumerable<string>? said)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var text in said ?? [])
        {
            if (TryParseLabel(text, out var label, out _))
            {
                labels[label.Key] = label.Value;
            }
        }
        return labels;
    }

    /// <summary>Reads taints said by <see cref="Say(IReadOnlyList{Taint})"/>, dropping any that no longer parse.</summary>
    public static List<Taint> ReadTaints(IEnumerable<string>? said)
    {
        var taints = new Dictionary<string, Taint>(StringComparer.Ordinal);
        foreach (var text in said ?? [])
        {
            if (TryParseTaint(text, out var taint, out _))
            {
                taints[taint.Key] = taint;
            }
        }
        return [.. taints.Values];
    }
}
