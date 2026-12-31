using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Pilot.Contracts;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>What a machine shows at the relay's door: a certificate for a key that is made there and never leaves it.</summary>
public sealed class RelayPassTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "p2t", Guid.NewGuid().ToString("N")[..8]);
    private readonly RemoteTime _time = new(Now);
    private readonly KeysInMemory _keys = new();

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    /// <summary>Keys that nothing keeps.</summary>
    private sealed class KeysInMemory : IRelayKeys
    {
        private ECParameters? _kept;

        public ECDsa? Open() => _kept is { } kept ? ECDsa.Create(kept) : null;

        public ECDsa Make()
        {
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            _kept = key.ExportParameters(includePrivateParameters: true);
            return key;
        }
    }

    private RelayPass Pass(IRelayKeys? keys = null) => new(_folder, "DU1", keys ?? _keys, _time);

    [Fact]
    public void ItsKeyStaysHereAndTheRequestSaysOnlyWhoAsks()
    {
        var pass = Pass();
        pass.AskedAt.ShouldBeNull();

        pass.Ask().ShouldBeNull();

        pass.AskedAt.ShouldNotBeNull();
        var file = Directory.EnumerateFiles(_folder).ShouldHaveSingleItem();
        File.ReadAllText(file).ShouldSatisfyAllConditions(t => t.ShouldStartWith("-----BEGIN CERTIFICATE REQUEST-----"), t => t.ShouldNotContain("PRIVATE"));
        RelaySigner.SubjectOf(file).ShouldBe("CN=pilot DU1");
        // Nobody has signed it yet, which is no fault.
        pass.Read().ShouldBe((null, null));
        pass.Command("the-node").ShouldBe($"pwsh pilot/relay.ps1 -AddDevice DU1 -Request \"{file}\" -Node the-node && pwsh pilot/relay.ps1 -Provision");
    }

    [Fact]
    public void TheCertificateGoesWithTheKeyAndNoOther()
    {
        var pass = Pass();
        pass.Ask().ShouldBeNull();
        RelaySigner.Sign(pass, Now.AddDays(730));
        var (certificate, why) = pass.Read();
        using (certificate)
        {
            why.ShouldBeNull();
            certificate.ShouldNotBeNull().HasPrivateKey.ShouldBeTrue();
            pass.EndsSoonOn(certificate).ShouldBeNull();
        }
        var signed = File.ReadAllText(pass.CertificateFile);

        // Asked for anew there is another key: the certificate before is gone, and is refused when somebody puts it back.
        pass.Ask().ShouldBeNull();
        File.Exists(pass.CertificateFile).ShouldBeFalse();
        File.WriteAllText(pass.CertificateFile, signed);

        pass.Read().ShouldSatisfyAllConditions(r => r.Certificate.ShouldBeNull(), r => r.Why.ShouldNotBeNull().ShouldStartWith("its certificate cannot be used"));
    }

    [Fact]
    public void ItsEndIsSaidAMonthBefore()
    {
        var pass = Pass();
        pass.Ask().ShouldBeNull();
        RelaySigner.Sign(pass, Now.AddDays(31));
        using (var certificate = pass.Read().Certificate.ShouldNotBeNull())
        {
            pass.EndsSoonOn(certificate).ShouldBeNull();
            _time.Pass(TimeSpan.FromDays(2));
            pass.EndsSoonOn(certificate).ShouldNotBeNull();
        }

        _time.Pass(TimeSpan.FromDays(30));
        pass.Read().ShouldSatisfyAllConditions(r => r.Certificate.ShouldBeNull(), r => r.Why.ShouldNotBeNull().ShouldStartWith("its certificate ended on "));
    }

    [Theory]
    [InlineData("")]
    [InlineData("no certificate")]
    [InlineData("-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----")]
    public void WhatIsNoCertificateIsSaidToBeNone(string text)
    {
        var pass = Pass();
        pass.Ask().ShouldBeNull();
        File.WriteAllText(pass.CertificateFile, text);

        pass.Read().ShouldSatisfyAllConditions(r => r.Certificate.ShouldBeNull(), r => r.Why.ShouldNotBeNull().ShouldStartWith("its certificate cannot be used"));
    }

    [Fact]
    public async Task ASecondNodesKeyIsAmongItsSecretsAndOpensTheDoor()
    {
        var pass = Pass(new SecretRelayKeys(new UserSecrets(new MemoryCredentialStore(), name => name)));
        pass.Ask().ShouldBeNull();
        RelaySigner.Sign(pass, Now.AddDays(730));

        await OpensTheDoorAsync(pass);
    }

    [Fact]
    public async Task InWindowsNobodyGetsTheKeyOutAndItOpensTheDoor()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows' key store");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        // The user's own key store: under a name of this test's, which is gone afterwards.
        var keys = new WindowsRelayKeys($"pilot-test-{Guid.NewGuid():N}");
        try
        {
            keys.Open().ShouldBeNull();
            var pass = Pass(keys);
            pass.Ask().ShouldBeNull();
            RelaySigner.Sign(pass, Now.AddDays(730));

            using (var key = keys.Open().ShouldNotBeNull())
            {
                Should.Throw<CryptographicException>(() => key.ExportPkcs8PrivateKey());
                Should.Throw<CryptographicException>(() => key.ExportParameters(includePrivateParameters: true));
            }
            await OpensTheDoorAsync(pass);
        }
        finally
        {
            keys.Forget();
        }
        keys.Open().ShouldBeNull();
    }

    // The relay's door asks for a certificate, and the one that comes proves its key.
    private static async Task OpensTheDoorAsync(RelayPass pass)
    {
        using var shows = pass.Read().Certificate.ShouldNotBeNull();
        using var door = RelaySigner.Door();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var opens = Task.Run(async () =>
        {
            using var comes = await listener.AcceptTcpClientAsync(Ct);
            await using var secure = new SslStream(comes.GetStream());
            string? shown = null;
            await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = door, ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    shown = certificate?.GetCertHashString();
                    return certificate is not null;
                },
            }, Ct);
            await secure.WriteAsync(new byte[] { 1 }, Ct);
            return shown;
        }, Ct);

        using var goes = new TcpClient();
        await goes.ConnectAsync((IPEndPoint)listener.LocalEndpoint, Ct);
        await using (var secure = new SslStream(goes.GetStream()))
        {
            await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "relay", ClientCertificates = [shows], RemoteCertificateValidationCallback = (_, _, _, _) => true }, Ct);
            (await secure.ReadAsync(new byte[1], Ct)).ShouldBe(1);
        }
        (await opens).ShouldBe(shows.GetCertHashString());
    }
}

/// <summary>Signs what a machine asks for, as Cloudflare does.</summary>
internal static class RelaySigner
{
    public static string SubjectOf(string request) => Load(request).SubjectName.Name;

    // Checks that whoever asks has the key.
    private static CertificateRequest Load(string request) => CertificateRequest.LoadSigningRequestPem(File.ReadAllText(request), HashAlgorithmName.SHA384, CertificateRequestLoadOptions.Default);

    public static void Sign(RelayPass pass, DateTimeOffset until)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var signer = new CertificateRequest("CN=signer", key, HashAlgorithmName.SHA384);
        signer.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, 0, critical: true));
        using var own = signer.CreateSelfSigned(DateTimeOffset.UnixEpoch.AddYears(50), until.AddYears(1));
        using var signed = Load(pass.RequestFile).Create(own, DateTimeOffset.UnixEpoch.AddYears(51), until, RandomNumberGenerator.GetBytes(8));
        File.WriteAllText(pass.CertificateFile, signed.ExportCertificatePem());
    }

    /// <summary>What the relay shows itself.</summary>
    public static X509Certificate2 Door()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var own = new CertificateRequest("CN=relay", key, HashAlgorithmName.SHA384).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(own.Export(X509ContentType.Pkcs12), password: null);
    }
}
