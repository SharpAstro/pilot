using System.Net.Sockets;
using System.Text;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A node reply with no JSON in it (empty, or text) is a failed envelope that says the command may have run, never a throw.
/// And a picture is offered to a node before it is sent, so the reply of one that does not take it is read however large it is.
/// </summary>
public sealed class NodeClientReplyTests
{
    private const string NoAnswer = "the node sent no answer; the command may have run: check pilot status";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Serves one raw HTTP reply on a socket of its own and returns the client's envelope for a command.</summary>
    private static async Task<ResponseEnvelope<CommandResult>> SendAgainstAsync(int status, string reason, string body, string contentType = "text/plain")
    {
        var path = Path.Combine(Path.GetTempPath(), $"nr-{Guid.NewGuid().ToString("N")[..8]}.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        try
        {
            var server = Task.Run(async () =>
            {
                await using var stream = new NetworkStream(await listener.AcceptAsync(Ct), ownsSocket: true);
                // Read the request head and its body so the client's write completes before we answer.
                var buffer = new byte[8192];
                var seen = new StringBuilder();
                while (!seen.ToString().Contains("\r\n\r\n"))
                {
                    var n = await stream.ReadAsync(buffer, Ct);
                    if (n == 0) break;
                    seen.Append(Encoding.ASCII.GetString(buffer, 0, n));
                }
                var head = seen.ToString();
                var split = head.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
                var length = 0;
                foreach (var line in head[..split].Split("\r\n"))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        length = int.Parse(line[15..].Trim());
                    }
                }
                var have = Encoding.UTF8.GetByteCount(head[split..]);
                while (have < length)
                {
                    var n = await stream.ReadAsync(buffer, Ct);
                    if (n == 0) break;
                    have += n;
                }
                var payload = Encoding.UTF8.GetBytes(body);
                var reply = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(reply, Ct);
                await stream.WriteAsync(payload, Ct);
                await stream.FlushAsync(Ct);
            }, Ct);

            using var client = new NodeClient(path);
            var envelope = await client.SendAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.NodeTarget, Args = ["hi"], Who = "test" }, Ct);
            await server;
            return envelope;
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Empty200ReplyIsAFailedEnvelopeNotAThrow()
    {
        var envelope = await SendAgainstAsync(200, "OK", "");

        envelope.Success.ShouldBeFalse();
        envelope.StatusCode.ShouldBe(200);
        envelope.Error.ShouldContain("200");
        envelope.Error.ShouldContain(NoAnswer);
    }

    [Fact]
    public async Task Empty500ReplyIsAFailedEnvelopeNotAThrow()
    {
        var envelope = await SendAgainstAsync(500, "Internal Server Error", "");

        envelope.Success.ShouldBeFalse();
        envelope.StatusCode.ShouldBe(500);
        envelope.Error.ShouldContain("500");
        envelope.Error.ShouldContain(NoAnswer);
    }

    [Fact]
    public async Task NonJsonReplyIsAFailedEnvelopeWithAnExcerpt()
    {
        var envelope = await SendAgainstAsync(200, "OK", "<html>Bad gateway</html>", "text/html");

        envelope.Success.ShouldBeFalse();
        envelope.StatusCode.ShouldBe(200);
        envelope.Error.ShouldContain("200");
        envelope.Error.ShouldContain(NoAnswer);
        envelope.Error.ShouldContain("Bad gateway");
    }

    [Fact]
    public async Task APictureIsOfferedBeforeItIsSent()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = NodeClient.Remote($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}", "tok");
            var upload = client.UploadAttachmentAsync(new byte[10_000], "png", Ct);
            using var node = await listener.AcceptTcpClientAsync(Ct);
            using var said = new StreamReader(node.GetStream(), Encoding.ASCII);
            var head = new List<string>();
            while (await said.ReadLineAsync(Ct) is { Length: > 0 } line)
            {
                head.Add(line);
            }

            await node.GetStream().WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), Ct);

            (await upload).StatusCode.ShouldBe(403);
            head.ShouldContain("Expect: 100-continue");
        }
        finally
        {
            listener.Stop();
        }
    }
}
