namespace Pilot.Commands;

/// <summary>A name in a command line that a person copies into a shell: bash, PowerShell or cmd, whichever they use.</summary>
internal static class CopyWord
{
    /// <summary>
    /// <paramref name="name"/> as one word of that line: as it stands when it holds letters, digits and <c>. _ - /</c> alone and does not begin like an option,
    /// in double quotes when it has a blank or one of <c>+ @ = , : \</c> besides (bash takes a bare backslash as an escape, PowerShell a comma as a list);
    /// null when it holds anything else, which some shell would act on, in quotes too, as bash does on two backslashes in a row.
    /// </summary>
    public static string? Of(string name)
    {
        if (name.Length == 0 || name[0] is '-' or '/' or '@' or ' ' || name[^1] is ' ' or '\\' || name.Contains("\\\\") || !name.All(c => char.IsAsciiLetterOrDigit(c) || "._-+@=,/\\: ".Contains(c)))
        {
            return null;
        }
        return name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/') ? name : $"\"{name}\"";
    }
}
