using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Unison.Host;

/// <summary>The certificate a host serves TLS with: made when it starts, kept only in memory, never reused by another run.</summary>
internal static class HostCertificate
{
    public static X509Certificate2 Create()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new($"CN={Environment.MachineName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        // Schannel needs the private key in a key container: through a PFX in memory, gone when the process ends.
#if NETFRAMEWORK
        return new X509Certificate2(made.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.UserKeySet);
#else
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
#endif
    }
}
