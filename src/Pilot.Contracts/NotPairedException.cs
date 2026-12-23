using System.Net;

namespace Pilot.Contracts;

/// <summary>
/// A node that answered and does not let this machine in, in words for the person: the two were never paired, or the pairing was taken back there. It is not away and not out of order, so
/// whoever waits for a node that is does not wait for this one.
/// </summary>
public sealed class NotPairedException(string message, Exception? inner = null) : HttpRequestException(message, inner, HttpStatusCode.Forbidden)
{
    /// <summary>Whether <paramref name="status"/> is how a node refuses a machine that it does not let in.</summary>
    internal static bool Is(HttpStatusCode? status) => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    /// <summary>The one <paramref name="ex"/> was caused by, or null.</summary>
    public static NotPairedException? In(Exception? ex)
    {
        while (ex is not null and not NotPairedException)
        {
            ex = ex.InnerException;
        }
        return ex as NotPairedException;
    }
}
