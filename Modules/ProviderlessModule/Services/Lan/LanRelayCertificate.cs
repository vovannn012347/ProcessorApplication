using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ProviderlessModule.Services.Lan;

/// <summary>
/// This node's TLS certificate for its clinic address on the relay. The key is made and kept here; the relay only
/// signs a certificate request with its local CA (it sees the public key, never the private one).
/// Files: Module_Data/Portal/keys/lanrelay_tls.key (private, never share), .crt (chain), .host (address it is for).
/// </summary>
public static class LanRelayCertificate
{
    private const string Dir = "./Module_Data/Portal/keys";
    private static string KeyFile => Path.GetFullPath(Path.Combine(Dir, "lanrelay_tls.key"));
    private static string CrtFile => Path.GetFullPath(Path.Combine(Dir, "lanrelay_tls.crt"));
    private static string HostFile => Path.GetFullPath(Path.Combine(Dir, "lanrelay_tls.host"));

    /// <summary>
    /// The certificate (with its private key) for <paramref name="host"/>, asking <paramref name="sign"/> (CSR PEM ->
    /// chain PEM) for a new one when there is none, it is for another address, or it expires within 30 days.
    /// </summary>
    public static async Task<X509Certificate2> EnsureAsync(string host, Func<string, Task<string>> sign)
    {
        Directory.CreateDirectory(Path.GetFullPath(Dir));
        using var key = LoadOrCreateKey();

        if (File.Exists(CrtFile) && File.Exists(HostFile) && File.ReadAllText(HostFile).Trim() == host)
        {
            try
            {
                var current = Load(File.ReadAllText(CrtFile), key);
                if (current.NotAfter > DateTime.Now.AddDays(30)) return current;
                current.Dispose();
            }
            catch (CryptographicException) { }
        }

        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256);
        string csr = Pem("CERTIFICATE REQUEST", request.CreateSigningRequest());
        string chain = await sign(csr);
        var cert = Load(chain, key);   // throws if the relay signed some other key
        File.WriteAllText(CrtFile, chain);
        File.WriteAllText(HostFile, host);
        return cert;
    }

    private static ECDsa LoadOrCreateKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(KeyFile))
        {
            key.ImportFromPem(File.ReadAllText(KeyFile));
            return key;
        }
        File.WriteAllText(KeyFile, Pem("PRIVATE KEY", key.ExportPkcs8PrivateKey()));
        return key;
    }

    private static X509Certificate2 Load(string chainPem, ECDsa key)
    {
        int end = chainPem.IndexOf("-----END CERTIFICATE-----", StringComparison.Ordinal);
        if (end < 0) throw new CryptographicException("The relay sent no certificate.");
        using var leaf = X509Certificate2.CreateFromPem(chainPem[..(end + 25)]);
        using var withKey = leaf.CopyWithPrivateKey(key);
        // A key that lives only in memory doesn't work for TLS servers on Windows: go through PKCS#12
        return new X509Certificate2(withKey.Export(X509ContentType.Pkcs12), (string?)null, X509KeyStorageFlags.Exportable);
    }

    private static string Pem(string label, byte[] der) =>
        new StringBuilder().Append("-----BEGIN ").Append(label).Append("-----\n")
            .Append(Convert.ToBase64String(der, Base64FormattingOptions.InsertLineBreaks).Replace("\r\n", "\n"))
            .Append("\n-----END ").Append(label).Append("-----\n").ToString();
}
