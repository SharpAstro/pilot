using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Pilot.Node;

/// <summary>Whether the program at the <paramref name="client"/> end of a connection to this machine's loopback, at <paramref name="server"/>, runs as the user the node runs as.</summary>
public delegate bool IsOwnUsers(IPEndPoint client, IPEndPoint server);

/// <summary>
/// The ports that sessions talk to on this machine's loopback, pilot's MCP server and Claude Code's hooks, take a connection only from a program of the user the node runs as.
/// </summary>
/// <remarks>
/// A session's token stands in its configuration. It has to stay good across every restart of the node, since a session outlives the node that wrote it, and a session sends it to whatever holds the port at the time. So the token by
/// itself opens nothing: it is good for this user's programs alone, which reach the node over its socket as well. Asked once for each connection, as it is accepted, when the other end is sure to be there.
/// <para>What another program is sent while the node is down, a hook's words say, it has read all the same. That is what a fixed port brings with it (<c>src/README.md</c>, Hooks).</para>
/// </remarks>
internal static class OwnUserOnly
{
    /// <summary>How often a closed connection is worth a line in the log: whoever makes them decides how many there are.</summary>
    private static readonly TimeSpan SayEvery = TimeSpan.FromMinutes(1);

    private static long _saidAt;

    /// <summary>Has <paramref name="kestrel"/> listen on <paramref name="port"/> of the loopback, for this user's programs alone.</summary>
    public static void ListenForOwnUser(this KestrelServerOptions kestrel, int port) => kestrel.Listen(IPAddress.Loopback, port, listen => listen.Use(next => async connection =>
    {
        var services = kestrel.ApplicationServices;
        if (connection is { RemoteEndPoint: IPEndPoint client, LocalEndPoint: IPEndPoint server } && services.GetRequiredService<IsOwnUsers>()(client, server))
        {
            await next(connection);
            return;
        }
        var time = services.GetRequiredService<TimeProvider>();
        var (now, last) = (time.GetTimestamp(), Interlocked.Read(ref _saidAt));
        if ((last == 0 || time.GetElapsedTime(last, now) >= SayEvery) && Interlocked.CompareExchange(ref _saidAt, now, last) == last)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OwnUserOnly)).LogWarning(
                "loopback port {Port}: closed a connection from {Client}, which no program of this user's is seen to have made (said once a minute at most)", port, connection.RemoteEndPoint);
        }
        connection.Abort();
    }));

    /// <summary>The operating system's word on it; no where it has none. macOS, which no release of pilot is for, is not asked, and there it is yes: the token is all that is checked.</summary>
    public static bool Asked(IPEndPoint client, IPEndPoint server) =>
        OperatingSystem.IsWindows() ? WindowsOwnerOf(client, server) is { } owner && owner == WindowsUserOf(Environment.ProcessId)
        : !OperatingSystem.IsLinux() || LinuxOwnerOf(client, server) == geteuid();

    /// <summary>
    /// The process at the <paramref name="client"/> end of the connection to <paramref name="server"/>; null when there is none, or the system does not say. Windows lists it with the connection. Linux lists a socket there, and which
    /// process holds that one is seen from the process: <paramref name="first"/> says where to look before all others of this user's.
    /// </summary>
    public static int? ProcessOf(IPEndPoint client, IPEndPoint server, IEnumerable<int> first) =>
        OperatingSystem.IsWindows() ? ProcessIn(AfInet, client, server) ?? ProcessIn(AfInet6, client, server)
        : OperatingSystem.IsLinux() ? LinuxProcessOf(client, server, first) : null;

    private static IPEndPoint Plain(IPEndPoint at) => at.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(at.Address.MapToIPv4(), at.Port) : at;

    // ---- Linux: the kernel lists each connection with the user its socket belongs to ----

    [DllImport("libc")]
    private static extern uint geteuid();

    private static uint? LinuxOwnerOf(IPEndPoint client, IPEndPoint server) => LinuxSocketOf(client, server)?.Owner;

    private static (uint Owner, string Inode)? LinuxSocketOf(IPEndPoint client, IPEndPoint server)
    {
        // A client may use an IPv6 socket for an IPv4 address, which is listed in the other table.
        foreach (var table in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
        {
            try
            {
                if (SocketIn(File.ReadLines(table), client, server) is { } socket)
                {
                    return socket;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // No IPv6 on this machine, or none of it to read.
            }
        }
        return null;
    }

    private static int? LinuxProcessOf(IPEndPoint client, IPEndPoint server, IEnumerable<int> first)
    {
        if (LinuxSocketOf(client, server) is not { } socket)
        {
            return null;
        }
        var held = $"socket:[{socket.Inode}]";
        var others = Directory.EnumerateDirectories("/proc").Select(folder => int.TryParse(Path.GetFileName(folder), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : 0).Where(pid => pid > 0);
        foreach (var pid in first.Concat(others))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd").Any(open => new FileInfo(open).LinkTarget == held))
                {
                    return pid;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It has ended, or is another user's.
            }
        }
        return null;
    }

    /// <summary>The user that owns the socket at the <paramref name="client"/> end of the connection to <paramref name="server"/>, from the lines of <c>/proc/net/tcp</c> or <c>tcp6</c>; null when the connection is not there.</summary>
    internal static uint? OwnerIn(IEnumerable<string> lines, IPEndPoint client, IPEndPoint server) => SocketIn(lines, client, server)?.Owner;

    /// <summary>As <see cref="OwnerIn"/>, with the number that the system knows the socket by.</summary>
    internal static (uint Owner, string Inode)? SocketIn(IEnumerable<string> lines, IPEndPoint client, IPEndPoint server)
    {
        var (from, to) = (Plain(client), Plain(server));
        foreach (var line in lines)
        {
            // sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid timeout inode ...
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 9 && AddressIn(fields[1]) is { } local && local.Equals(from) && AddressIn(fields[2]) is { } remote && remote.Equals(to)
                && uint.TryParse(fields[7], NumberStyles.None, CultureInfo.InvariantCulture, out var owner))
            {
                return (owner, fields[9]);
            }
        }
        return null;
    }

    // 0100007F:BA74: the address as the machine's own 32-bit numbers, one or four of them, and the port.
    private static IPEndPoint? AddressIn(string field)
    {
        if (field.Split(':') is not [{ Length: 8 or 32 } address, var port] || !int.TryParse(port, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }
        var bytes = new byte[address.Length / 2];
        for (var i = 0; i < bytes.Length; i += 4)
        {
            if (!uint.TryParse(address.AsSpan(i * 2, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var word))
            {
                return null;
            }
            MemoryMarshal.Write(bytes.AsSpan(i), word);
        }
        return Plain(new IPEndPoint(new IPAddress(bytes), number));
    }

    // ---- Windows: the table of connections names the process of each, and the process its user ----

    private const int NoError = 0;
    private const int InsufficientBuffer = 122;
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidConnections = 4;
    private const uint QueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUser = 1;

    [DllImport("iphlpapi.dll")]
    private static extern unsafe int GetExtendedTcpTable(byte* table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, int reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint process, uint access, out nint token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetTokenInformation(nint token, int infoClass, byte* info, int length, out int returned);

    private static SecurityIdentifier? WindowsOwnerOf(IPEndPoint client, IPEndPoint server) =>
        (ProcessIn(AfInet, client, server) ?? ProcessIn(AfInet6, client, server)) is { } pid ? WindowsUserOf(pid) : null;

    private static unsafe int? ProcessIn(int family, IPEndPoint client, IPEndPoint server)
    {
        var (from, to) = (Plain(client), Plain(server));
        // The table can grow between the two calls that it takes to size it.
        var size = 0;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var table = new byte[Math.Max(size, 4)];
            fixed (byte* at = table)
            {
                size = table.Length;
                var status = GetExtendedTcpTable(at, ref size, order: false, family, TcpTableOwnerPidConnections, 0);
                if (status == InsufficientBuffer)
                {
                    size += 4096;
                    continue;
                }
                return status == NoError ? ProcessIn(table, family == AfInet6, from, to) : null;
            }
        }
        return null;
    }

    // A count, then the rows. IPv4: state, local address and port, remote address and port, process; IPv6: local address, scope and port, the same of the remote end, state, process. A port stands in network order.
    private static int? ProcessIn(ReadOnlySpan<byte> table, bool v6, IPEndPoint from, IPEndPoint to)
    {
        var (row, local, localPort, remote, remotePort, process, address) = v6 ? (56, 0, 20, 24, 44, 52, 16) : (24, 4, 8, 12, 16, 20, 4);
        var rows = table[4..];
        for (var count = BinaryPrimitives.ReadUInt32LittleEndian(table); count > 0 && rows.Length >= row; count--, rows = rows[row..])
        {
            if (Is(from, rows, local, localPort, address) && Is(to, rows, remote, remotePort, address))
            {
                return BinaryPrimitives.ReadInt32LittleEndian(rows[process..]);
            }
        }
        return null;

        static bool Is(IPEndPoint end, ReadOnlySpan<byte> row, int address, int port, int length) =>
            BinaryPrimitives.ReadUInt16BigEndian(row[port..]) == end.Port && Plain(new IPEndPoint(new IPAddress(row.Slice(address, length)), end.Port)).Equals(end);
    }

    // Another user's process cannot be opened, or its token cannot: then it is not this user's either way.
    private static unsafe SecurityIdentifier? WindowsUserOf(int pid)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process == 0)
        {
            return null;
        }
        nint token = 0;
        try
        {
            if (!OpenProcessToken(process, TokenQuery, out token))
            {
                return null;
            }
            // A TOKEN_USER starts with the pointer to its SID, which follows it in the same block; a SID has 68 bytes at most.
            var info = stackalloc byte[256];
            return GetTokenInformation(token, TokenUser, info, 256, out _) ? new SecurityIdentifier(*(nint*)info) : null;
        }
        finally
        {
            if (token != 0)
            {
                CloseHandle(token);
            }
            CloseHandle(process);
        }
    }
}
