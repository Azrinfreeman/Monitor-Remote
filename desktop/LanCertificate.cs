using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MonitorRemoteDesktop;

static class LanCertificate {
    // Create one server identity. The issuer key is ephemeral and never exported.
    public static (string Path, string Password, string Fingerprint) Create(string address, string root) {
        var ip = IPAddress.Parse(address);
        var id = Guid.NewGuid().ToString("N")[..8];
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        using var issuerKey = RSA.Create(3072);
        var issuer = new CertificateRequest($"CN=Monitor Remote LAN {id}", issuerKey,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        issuer.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        issuer.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        issuer.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(issuer.PublicKey, false));
        using var ca = issuer.CreateSelfSigned(start, start.AddDays(366));
        using var serverKey = RSA.Create(2048);
        var request = new CertificateRequest($"CN={ip}", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(ip);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var signed = request.Create(ca, start, start.AddDays(365), RandomNumberGenerator.GetBytes(16));
        using var server = signed.CopyWithPrivateKey(serverKey);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var directory = Path.Combine(root, "LAN-" + id);
        var publicDir = Path.Combine(directory, "iPhone");
        Directory.CreateDirectory(publicDir);
        var path = Path.Combine(directory, "server.pfx");
        File.WriteAllBytes(path, server.Export(X509ContentType.Pfx, password));
        File.WriteAllBytes(Path.Combine(publicDir, "Monitor-Remote-" + id + ".cer"), ca.RawData);
        return (path, password, ca.GetCertHashString(HashAlgorithmName.SHA256));
    }
}
