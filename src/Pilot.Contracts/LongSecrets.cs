using System.Globalization;
using System.Security.Cryptography;
using SharpAstro.AppShell;

namespace Pilot.Contracts;

/// <summary>
/// Keeps secrets of any length in a store that takes only so many characters under one name, as Windows' Credential Manager does. What does not fit goes on under <c>name.2</c>, <c>name.3</c> and so on. A secret that fits is
/// kept under its name alone and as it is, so one from before this class reads as it did.
/// <para>It is for the login of the sign-in: Google says of no length that its tokens keep to.</para>
/// </summary>
/// <param name="store">What keeps the parts.</param>
/// <param name="most">How many characters it takes under one name.</param>
internal sealed class LongSecrets(ICredentialStore store, int most) : ICredentialStore
{
    /// <summary>What Windows takes under one name: 2560 bytes, two for each character.</summary>
    public const int MostOfWindows = 1280;

    // In front of a secret in parts: that it is one, how many parts, and the mark of this writing. The other parts have the mark too, so that parts of two writings (one broke off) are not taken for a secret.
    private const string InParts = "in-parts:";
    private const int MostInFront = 32;

    public string? Get(string key)
    {
        var first = store.Get(key);
        if (first?.StartsWith(InParts, StringComparison.Ordinal) is not true)
        {
            return first;
        }
        if (first.Split(':', 4) is not [_, var count, var mark, var text] || !int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var parts))
        {
            return null;
        }
        for (var part = 2; part <= parts; part++)
        {
            if (store.Get(NameOf(key, part)) is not { } more || !more.StartsWith(mark + ":", StringComparison.Ordinal))
            {
                return null;
            }
            text += more[(mark.Length + 1)..];
        }
        return text;
    }

    public void Set(string key, string? value)
    {
        if (value is null || (value.Length <= most && !value.StartsWith(InParts, StringComparison.Ordinal)))
        {
            // The first one last: what is left of a change that breaks off is found by the next.
            ForgetFrom(2, key);
            store.Set(key, value);
            return;
        }
        var (mark, parts) = (RandomNumberGenerator.GetHexString(8, lowercase: true), Cut(value, most - MostInFront));
        for (var part = 2; part <= parts.Count; part++)
        {
            store.Set(NameOf(key, part), $"{mark}:{parts[part - 1]}");
        }
        store.Set(key, $"{InParts}{parts.Count}:{mark}:{parts[0]}");
        ForgetFrom(parts.Count + 1, key);
    }

    private static string NameOf(string key, int part) => $"{key}.{part}";

    // The last one first: where this breaks off, what is left has no gap, and the next one to look finds all of it.
    private void ForgetFrom(int part, string key)
    {
        var end = part;
        while (store.Get(NameOf(key, end)) is not null)
        {
            end++;
        }
        while (--end >= part)
        {
            store.Set(NameOf(key, end), null);
        }
    }

    private static List<string> Cut(string value, int length)
    {
        var parts = new List<string>();
        for (var rest = value.AsSpan(); rest.Length > 0; rest = rest[parts[^1].Length..])
        {
            var end = Math.Min(length, rest.Length);
            // The two halves of a character stay together: alone, neither is one, and Windows' store would keep another in its place.
            parts.Add(rest[..(end < rest.Length && char.IsHighSurrogate(rest[end - 1]) ? end - 1 : end)].ToString());
        }
        return parts;
    }
}
