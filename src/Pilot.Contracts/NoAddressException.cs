namespace Pilot.Contracts;

/// <summary>What a node was to be asked at is no address (<see cref="NodeClient.IsAddress"/>), in words for the person. Nothing was sent anywhere.</summary>
internal sealed class NoAddressException(string given) : IOException($"{PlainText.Line(given, 80)} is no address: that is a host and a port from 1 to 65535")
{
    /// <summary>The one <paramref name="ex"/> was caused by, or null.</summary>
    public static NoAddressException? In(Exception? ex)
    {
        while (ex is not null and not NoAddressException)
        {
            ex = ex.InnerException;
        }
        return ex as NoAddressException;
    }
}
