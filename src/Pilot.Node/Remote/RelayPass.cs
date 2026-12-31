using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Pilot.Contracts;

namespace Pilot.Node.Remote;

/// <summary>Keeps the key of the certificate that this machine shows the relay.</summary>
internal interface IRelayKeys
{
    /// <summary>The key, or null when there is none.</summary>
    ECDsa? Open();

    /// <summary>Makes a new one in the place of the one before.</summary>
    ECDsa Make();
}

/// <summary>
/// In Windows' own key store, from which nobody gets the key out again: in the TPM chip where there is one that takes it, and with the user's other keys where there is none. P-384, as pairings use; a chip
/// that has only P-256 may use that, since the key is then no use outside of it.
/// </summary>
/// <param name="name">What the key is called there.</param>
[SupportedOSPlatform("windows")]
internal sealed class WindowsRelayKeys(string name) : IRelayKeys
{
    private static readonly CngProvider Chip = new("Microsoft Platform Crypto Provider");
    private static readonly CngProvider User = CngProvider.MicrosoftSoftwareKeyStorageProvider;

    public ECDsa? Open()
    {
        foreach (var place in new[] { Chip, User })
        {
            try
            {
                if (CngKey.Exists(name, place))
                {
                    using var key = CngKey.Open(name, place);
                    return new ECDsaCng(key);
                }
            }
            catch (CryptographicException)
            {
                // No chip here.
            }
        }
        return null;
    }

    public ECDsa Make()
    {
        Forget();
        foreach (var kind in new[] { CngAlgorithm.ECDsaP384, CngAlgorithm.ECDsaP256 })
        {
            try
            {
                return MakeIn(Chip, kind);
            }
            catch (CryptographicException)
            {
                // No chip here, or none that knows this kind.
            }
        }
        return MakeIn(User, CngAlgorithm.ECDsaP384);
    }

    /// <summary>Deletes it.</summary>
    public void Forget()
    {
        foreach (var place in new[] { Chip, User })
        {
            try
            {
                if (CngKey.Exists(name, place))
                {
                    CngKey.Open(name, place).Delete();
                }
            }
            catch (CryptographicException)
            {
                // No chip here.
            }
        }
    }

    private ECDsaCng MakeIn(CngProvider place, CngAlgorithm kind)
    {
        using var key = CngKey.Create(kind, name, new CngKeyCreationParameters { Provider = place, ExportPolicy = CngExportPolicies.None, KeyUsage = CngKeyUsages.Signing });
        return new ECDsaCng(key);
    }
}

/// <summary>Among the user's secrets (<see cref="UserSecrets"/>), where Windows' key store is not.</summary>
internal sealed class SecretRelayKeys(UserSecrets secrets) : IRelayKeys
{
    private const string Entry = "relay-key";

    public ECDsa? Open()
    {
        if (secrets.Store.Get(Entry) is not { } kept)
        {
            return null;
        }
        var key = ECDsa.Create();
        key.ImportFromPem(kept);
        return key;
    }

    public ECDsa Make()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        secrets.Store.Set(Entry, key.ExportPkcs8PrivateKeyPem());
        return key;
    }
}

/// <summary>
/// What this machine shows at the relay's door: a certificate that Cloudflare signed for it. The key is made here and stays here. The person takes the request for it (<see cref="RequestFile"/>) to
/// SharpAstro/cloud-ops, whose <c>pilot/relay.ps1 -AddDevice</c> has it signed, puts this machine on the relay's list and leaves the certificate beside the request.
/// </summary>
internal sealed class RelayPass(string folder, string machine, IRelayKeys keys, TimeProvider time)
{
    /// <summary>How long before its end the certificate is said to run out: time to ask for the next one.</summary>
    private static readonly TimeSpan EndsSoon = TimeSpan.FromDays(30);

    public string RequestFile { get; } = Path.Combine(folder, $"{machine}.csr");

    public string CertificateFile { get; } = Path.Combine(folder, $"{machine}.crt");

    /// <summary>When it was asked for; null when it was not.</summary>
    public DateTimeOffset? AskedAt => File.Exists(RequestFile) ? File.GetLastWriteTimeUtc(RequestFile) : null;

    /// <summary>Makes a key and writes the request for its certificate. Null when that is done; else why it is not.</summary>
    public string? Ask()
    {
        try
        {
            Directory.CreateDirectory(folder);
            // It is of the key before.
            File.Delete(CertificateFile);
            using var key = keys.Make();
            File.WriteAllText(RequestFile, new CertificateRequest($"CN=pilot {machine}", key, key.KeySize > 256 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256).CreateSigningRequestPem() + "\n");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or System.ComponentModel.Win32Exception)
        {
            return $"the request could not be made: {ex.Message}";
        }
    }

    /// <summary>The certificate with its key; or why there is none that can be used.</summary>
    public (X509Certificate2? Certificate, string? Why) Read()
    {
        if (!File.Exists(CertificateFile))
        {
            return (null, null);
        }
        try
        {
            using var signed = X509Certificate2.CreateFromPem(File.ReadAllText(CertificateFile));
            if (signed.NotAfter.ToUniversalTime() <= time.GetUtcNow())
            {
                return (null, $"its certificate ended on {signed.NotAfter:d MMMM yyyy}");
            }
            using var key = keys.Open();
            if (key is null)
            {
                return (null, "the key of its certificate is gone");
            }
            var whole = signed.CopyWithPrivateKey(key);
            if (!OperatingSystem.IsWindows() || keys is not SecretRelayKeys)
            {
                return (whole, null);
            }
            // Windows' TLS takes no key that is only in memory: loaded anew, it is where Windows finds it for as long as the certificate is open.
            using (whole)
            {
                return (X509CertificateLoader.LoadPkcs12(whole.Export(X509ContentType.Pkcs12), password: null), null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return (null, $"its certificate cannot be used: {ex.Message}");
        }
    }

    /// <summary>When the certificate ends, if that is soon; else null.</summary>
    public DateTimeOffset? EndsSoonOn(X509Certificate2 certificate) =>
        certificate.NotAfter.ToUniversalTime() is var end && end - time.GetUtcNow() < EndsSoon ? end : null;

    /// <summary>What lets this machine in, run in SharpAstro/cloud-ops by whoever has Cloudflare's key.</summary>
    /// <param name="node">The name it waits under at the relay (<see cref="RemoteStart.NameOf"/>).</param>
    public string Command(string node) =>
        $"pwsh pilot/relay.ps1 -AddDevice {machine} -Request \"{RequestFile}\" -Node {node} && pwsh pilot/relay.ps1 -Provision";
}

/// <summary>Which key store goes with a data folder.</summary>
internal static class RelayKeys
{
    /// <summary>Windows' own for the user's own data folder; else among the secrets that go with <paramref name="folder"/>, as for a second node, a test's, or on another system.</summary>
    public static IRelayKeys For(string folder) =>
        UserSecrets.AreTheUsersOwn(folder) && OperatingSystem.IsWindows() ? new WindowsRelayKeys("pilot-relay") : new SecretRelayKeys(UserSecrets.For(folder));
}
