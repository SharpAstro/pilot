using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The decoder of a script's encoded text (#2127): every layer, every limit and every thing it says it did not read.</summary>
public sealed class ScriptBlobDecoderTests
{
    private static readonly byte[] XzMagic = [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeXz(Func<int, XzOutput> answer) : IXzReader
    {
        public Task<XzOutput> ReadAsync(byte[] xz, int limit, TimeSpan max, CancellationToken cancellationToken) => Task.FromResult(answer(limit));
    }

    // Each reading of the clock is one step later.
    private sealed class StepClock(TimeSpan step) : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks += step.Ticks;
    }

    private static async Task<ScriptBlob> DecodeAsync(byte[] bytes, IXzReader? xz = null, TimeProvider? time = null) =>
        await DecodeAsync(Convert.ToBase64String(bytes), ScriptBlobEncoding.Base64, xz, time);

    private static async Task<ScriptBlob> DecodeAsync(string literal, ScriptBlobEncoding encoding, IXzReader? xz = null, TimeProvider? time = null) =>
        await new ScriptBlobDecoder(xz ?? new FakeXz(_ => new XzOutput(null, "no xz here")), time ?? TimeProvider.System).DecodeAsync(literal, encoding, Ct);

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    internal static byte[] Gzip(byte[] data)
    {
        var all = new MemoryStream();
        using (var gzip = new GZipStream(all, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(data);
        }
        return all.ToArray();
    }

    internal static byte[] Zip(params (string Name, byte[] Data)[] entries) => Zip(CompressionLevel.Optimal, 0, entries);

    private static byte[] Zip(CompressionLevel level, int attributes, params (string Name, byte[] Data)[] entries)
    {
        var all = new MemoryStream();
        using (var zip = new ZipArchive(all, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var entry = zip.CreateEntry(name, level);
                entry.ExternalAttributes = attributes;
                using var stream = entry.Open();
                stream.Write(data);
            }
        }
        return all.ToArray();
    }

    private static PaxTarEntry TarFile(string name, byte[] data) => new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(data) };

    private static byte[] Tar(params TarEntry[] entries)
    {
        var all = new MemoryStream();
        using (var writer = new TarWriter(all, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                writer.WriteEntry(entry);
            }
        }
        return all.ToArray();
    }

    internal static byte[] Tar(params (string Name, byte[] Data)[] entries) => Tar([.. entries.Select(e => (TarEntry)TarFile(e.Name, e.Data))]);

    private static ScriptBlobFile Only(ScriptBlob blob) => blob.Files.ShouldHaveSingleItem();

    private static void NotWhole(ScriptBlob blob, string reason)
    {
        blob.Whole.ShouldBeFalse();
        blob.Reasons.ShouldContain(r => r.Contains(reason), string.Join(" | ", blob.Reasons));
    }

    [Fact]
    public async Task Base64TextIsOneFile()
    {
        var blob = await DecodeAsync(Utf8("echo héllo\n"));

        blob.Whole.ShouldBeTrue();
        Only(blob).Text.ShouldBe("echo héllo\n");
        Only(blob).Size.ShouldBe(12);
    }

    [Fact]
    public async Task AUtf16FileWithABomIsText()
    {
        var blob = await DecodeAsync([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("hi")]);

        Only(blob).Text.ShouldBe("hi");
    }

    [Fact]
    public async Task AnEncodedCommandIsUtf16()
    {
        var blob = await DecodeAsync(Convert.ToBase64String(Encoding.Unicode.GetBytes("Write-Output 1")), ScriptBlobEncoding.EncodedCommand);

        blob.Whole.ShouldBeTrue();
        Only(blob).Text.ShouldBe("Write-Output 1");
    }

    [Theory]
    [InlineData("!!!not base64!!!", "base64 is damaged")]
    [InlineData("", "base64 is damaged or empty")]
    public async Task DamagedBase64IsSaid(string literal, string reason) => NotWhole(await DecodeAsync(literal, ScriptBlobEncoding.Base64), reason);

    [Fact]
    public async Task AnOddEncodedCommandIsNotText() =>
        NotWhole(await DecodeAsync(Convert.ToBase64String([0x61, 0x00, 0x62]), ScriptBlobEncoding.EncodedCommand), "not UTF-16LE text");

    [Fact]
    public async Task GzipZipAndTarAreRead()
    {
        (await DecodeAsync(Gzip(Utf8("a")))).Files.ShouldHaveSingleItem().Text.ShouldBe("a");

        var zip = await DecodeAsync(Zip(("a.sh", Utf8("one")), ("dir/", []), ("dir/b.sh", Utf8("two"))));
        zip.Whole.ShouldBeTrue(string.Join(" | ", zip.Reasons));
        zip.Files.Select(f => (f.Name, f.Text)).ShouldBe([("a.sh", "one"), ("dir/b.sh", "two")]);

        var tar = await DecodeAsync(Tar(("a.sh", Utf8("one")), ("empty", []), ("b.sh", Utf8("two"))));
        tar.Whole.ShouldBeTrue(string.Join(" | ", tar.Reasons));
        tar.Files.Select(f => (f.Name, f.Text)).ShouldBe([("a.sh", "one"), ("empty", ""), ("b.sh", "two")]);
    }

    [Fact]
    public async Task ATarGzAndATarXzAreRead()
    {
        var gz = await DecodeAsync(Gzip(Tar(("a.sh", Utf8("one")))));
        gz.Whole.ShouldBeTrue(string.Join(" | ", gz.Reasons));
        Only(gz).Name.ShouldBe("a.sh");

        var xz = await DecodeAsync(XzMagic, new FakeXz(_ => new XzOutput(Tar(("b.sh", Utf8("two"))), null)));
        xz.Whole.ShouldBeTrue(string.Join(" | ", xz.Reasons));
        Only(xz).Text.ShouldBe("two");
    }

    [Fact]
    public async Task ANestedArchiveIsOpenedAndItsFilesNamedUnderIt()
    {
        var blob = await DecodeAsync(Zip(("in.tar.gz", Gzip(Tar(("c.sh", Utf8("deep")))))));

        blob.Whole.ShouldBeTrue(string.Join(" | ", blob.Reasons));
        Only(blob).Name.ShouldBe("in.tar.gz!c.sh");
        Only(blob).Text.ShouldBe("deep");
    }

    [Fact]
    public async Task AFourthLayerIsNotOpened()
    {
        var blob = await DecodeAsync(Gzip(Gzip(Gzip(Gzip(Utf8("x"))))));

        NotWhole(blob, "nested more than 3 deep");
        Only(blob).Text.ShouldBeNull();
    }

    [Fact]
    public async Task MoreThanTheDecodedBytesStops()
    {
        NotWhole(await DecodeAsync(Gzip(new byte[ScriptBlobDecoder.MaxDecodedBytes])), "bytes come out of it");
        NotWhole(await DecodeAsync(Zip(("a", new byte[ScriptBlobDecoder.MaxDecodedBytes]))), "bytes come out of it");
        NotWhole(await DecodeAsync(new string('A', ScriptBlobDecoder.MaxDecodedBytes * 2), ScriptBlobEncoding.Base64), "bytes come out of it");
    }

    [Fact]
    public async Task TheLayersShareOneByteLimit()
    {
        var half = new byte[ScriptBlobDecoder.MaxDecodedBytes / 2];
        half.AsSpan().Fill((byte)'a');

        var blob = await DecodeAsync(Zip(("a.txt", Utf8("first")), ("b", half), ("c", half)));

        NotWhole(blob, "bytes come out of it");
        blob.Files.ShouldContain(f => f.Name == "a.txt" && f.Text == "first");
    }

    [Fact]
    public async Task MoreThanTheFilesAreNotListed()
    {
        var names = Enumerable.Range(0, ScriptBlobDecoder.MaxFiles + 1).Select(i => ($"f{i}", Utf8("x"))).ToArray();

        foreach (var bytes in new[] { Zip(names), Tar(names) })
        {
            var blob = await DecodeAsync(bytes);

            NotWhole(blob, "more than 200 files");
            blob.Files.Count.ShouldBe(ScriptBlobDecoder.MaxFiles);
        }
    }

    [Fact]
    public async Task TextPastTheLimitIsNotKept()
    {
        var blob = await DecodeAsync(Zip(("big", Utf8(new string('a', ScriptBlobDecoder.MaxTextCharacters + 1))), ("small", Utf8("ok"))));

        NotWhole(blob, "characters of text");
        blob.Files[0].Text.ShouldBeNull();
        blob.Files[1].Text.ShouldBe("ok");
    }

    [Fact]
    public async Task TakingTooLongStops()
    {
        var blob = await DecodeAsync(Zip(("a", Utf8("1")), ("b", Utf8("2"))), time: new StepClock(TimeSpan.FromSeconds(6)));

        NotWhole(blob, "took more than 10 s");
    }

    [Fact]
    public async Task ADamagedGzipIsSaid()
    {
        var whole = Gzip(Utf8(string.Concat(Enumerable.Range(0, 2000).Select(i => $"line {i}\n"))));
        NotWhole(await DecodeAsync(whole[..(whole.Length / 2)]), "gzip is damaged");

        var broken = whole.ToArray();
        broken[^8] ^= 0xFF;
        NotWhole(await DecodeAsync(broken), "gzip is damaged");
    }

    [Fact]
    public async Task TwoGzipMembersAreRead()
    {
        var blob = await DecodeAsync([.. Gzip(Utf8("a")), .. Gzip(Utf8("b"))]);

        blob.Whole.ShouldBeTrue(string.Join(" | ", blob.Reasons));
        Only(blob).Text.ShouldBe("ab");
    }

    [Fact]
    public async Task ADamagedZipIsSaid()
    {
        var zip = Zip(CompressionLevel.NoCompression, 0, ("a.sh", Utf8("echo safe")));
        NotWhole(await DecodeAsync(zip[..20]), "zip is damaged");

        var changed = zip.ToArray();
        changed[changed.AsSpan().IndexOf("safe"u8)] = (byte)'r';
        var blob = await DecodeAsync(changed);
        NotWhole(blob, "checksum does not match");
        Only(blob).Text.ShouldBeNull();
    }

    [Fact]
    public async Task ADamagedOrCutTarIsSaid()
    {
        var tar = Tar(("a.sh", Utf8(new string('a', 2000))));
        NotWhole(await DecodeAsync(tar[..1024]), "cut");

        var broken = tar.ToArray();
        broken[1024 + 124] = (byte)'z';
        NotWhole(await DecodeAsync(broken[..]), "tar");

        var headerOnly = Tar(("a", Utf8("1")), ("b", Utf8("2")));
        NotWhole(await DecodeAsync(headerOnly[..2048]), "cut short");
    }

    [Fact]
    public async Task WhatStandsAfterATarsEndIsSaid()
    {
        var blob = await DecodeAsync([.. Tar(("a", Utf8("1"))), .. Tar(("b", Utf8("2")))]);

        NotWhole(blob, "after its end");
    }

    [Fact]
    public async Task ADamagedXzOrOneWithNoTarIsSaid()
    {
        NotWhole(await DecodeAsync(XzMagic, new FakeXz(_ => new XzOutput(null, "tar.exe could not read the xz (exit 1)"))), "could not read the xz");
        NotWhole(await DecodeAsync(XzMagic, new FakeXz(_ => new XzOutput(Utf8("just text"), null))), "holds no tar");
    }

    [Fact]
    public async Task AFileThatIsNotTextIsNamedAndNotRead()
    {
        var blob = await DecodeAsync(Zip(("a.bin", [0x00, 0x01, 0xFF]), ("b.sh", Utf8("ok"))));

        NotWhole(blob, "a.bin: not text");
        blob.Files[0].Size.ShouldBe(3);
        blob.Files[0].Text.ShouldBeNull();
        blob.Files[1].Text.ShouldBe("ok");
    }

    [Fact]
    public async Task LinksAndDevicesAreNotRead()
    {
        var blob = await DecodeAsync(Tar(
            new PaxTarEntry(TarEntryType.SymbolicLink, "sym") { LinkName = "/etc/passwd" },
            new PaxTarEntry(TarEntryType.HardLink, "hard") { LinkName = "sym" },
            new PaxTarEntry(TarEntryType.Fifo, "pipe")));

        NotWhole(blob, "sym: a symbolic link");
        NotWhole(blob, "hard: a hard link");
        NotWhole(blob, "pipe: a device");
        blob.Files.ShouldAllBe(f => f.Text == null);

        var zip = await DecodeAsync(Zip(CompressionLevel.Optimal, unchecked((int)0xA1FF0000), ("z", Utf8("/etc/passwd"))));
        NotWhole(zip, "z: a symbolic link");
    }

    [Theory]
    [InlineData("run.sh", "RUN.sh")]
    [InlineData("run.sh", "./run.sh")]
    [InlineData("run.sh", "x/../run.sh")]
    public async Task ANameTwiceIsReadByNeither(string first, string second)
    {
        var blob = await DecodeAsync(Tar((first, Utf8("echo 1")), (second, Utf8("echo 2"))));

        NotWhole(blob, "appears twice");
        blob.Files.Count.ShouldBe(2);
        blob.Files.ShouldAllBe(f => f.Text == null);
    }

    [Theory]
    [InlineData("../up.sh")]
    [InlineData("a/../../up.sh")]
    [InlineData("/etc/abs.sh")]
    [InlineData(@"C:\drive.sh")]
    [InlineData(@"..\back.sh")]
    public async Task ANameThatLeavesTheFolderIsMarkedAndStillRead(string name)
    {
        foreach (var bytes in new[] { Zip((name, Utf8("x"))), Tar((name, Utf8("x"))) })
        {
            var file = Only(await DecodeAsync(bytes));

            file.Outside.ShouldBeTrue();
            file.Text.ShouldBe("x");
        }
    }

    [Fact]
    public async Task ANameIsShownOnOneLine()
    {
        var file = Only(await DecodeAsync(Zip(("a\nb\u202Ec\u2028.sh", Utf8("x")))));

        file.Name.ShouldBe(@"a\nb\u202Ec\u2028.sh");
        file.Outside.ShouldBeFalse();
    }

    [Fact]
    public async Task ATarGlobalHeaderThatRenamesIsSaid()
    {
        var blob = await DecodeAsync(Tar(new PaxGlobalExtendedAttributesTarEntry([new("path", "other")]), TarFile("a", Utf8("1"))));

        NotWhole(blob, "global header");
    }

    [Fact]
    public async Task WhatWasUndoneOnTheWayIsSaid()
    {
        var text = await DecodeAsync(Utf8("a"));
        (text.Listed, text.Layers.Count, Only(text).Encoding, Only(text).Packed).ShouldBe((true, 0, "utf-8", false));

        var encoded = await DecodeAsync(Convert.ToBase64String(Encoding.Unicode.GetBytes("a")), ScriptBlobEncoding.EncodedCommand);
        Only(encoded).Encoding.ShouldBe("utf-16le");

        var tar = await DecodeAsync(Gzip(Tar(("a.sh", Utf8("one")))));
        tar.Layers.ShouldBe(["gzip", "tar"]);
        Only(tar).Packed.ShouldBeFalse();

        // A compressed entry is read, and said to be compressed: what runs it gets the bytes, not the text.
        var packed = Only(await DecodeAsync(Tar(("a.gz", Gzip(Utf8("one"))))));
        (packed.Text, packed.Packed).ShouldBe(("one", true));

        (await DecodeAsync("!!!", ScriptBlobEncoding.Base64)).Listed.ShouldBeFalse();
    }

    [Fact]
    public void TheDecoderCallsNoFileOrFolderOperation()
    {
        var folder = Path.Combine(SourceRoot(), "Pilot.Node", "Flights");
        var sources = new[] { "ScriptBlobDecoder.cs", "ScriptBlobXz.cs" }.Select(n => File.ReadAllText(Path.Combine(folder, n)));

        foreach (var source in sources)
        {
            foreach (var call in new[] { "File.", "Directory.", "ExtractToDirectory", "ExtractToFile", "FileStream" })
            {
                source.Replace("ScriptBlobFile.", "").ShouldNotContain(call);
            }
        }
    }

    private static string SourceRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Pilot.slnx")))
        {
            folder = folder.Parent;
        }
        return folder?.FullName ?? throw new InvalidOperationException("no Pilot.slnx above the tests");
    }
}
