using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TayOs.Tests;

internal sealed class AutheliaFixture : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("tayos-authelia-");
    private readonly X509Certificate2 _root;
    internal RSA SigningKey { get; } = RSA.Create(2048);
    internal string DirectoryPath => _directory.FullName;
    internal string ClientSecret { get; } = NewSecret();
    internal string Password { get; } = NewSecret();
    internal const string SharedEmail = "shared@example.test";
    internal const string ClientId = "taylor-os-local";

    public AutheliaFixture()
    {
        using var rootKey = RSA.Create(2048);
        var now = DateTimeOffset.UtcNow;
        var rootRequest = new CertificateRequest("CN=Taylor OS Test CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        _root = rootRequest.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        Write("root.pem", _root.ExportCertificatePem());

        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        serverRequest.CertificateExtensions.Add(names.Build());
        using var server = serverRequest.Create(_root, now.AddMinutes(-4), now.AddHours(8), RandomNumberGenerator.GetBytes(16));
        using var serverWithKey = server.CopyWithPrivateKey(serverKey);
        File.WriteAllBytes(Path.Combine(DirectoryPath, "server.pfx"), serverWithKey.Export(X509ContentType.Pfx));
        Write("server.pem", server.ExportCertificatePem());
        Write("server-key.pem", serverKey.ExportPkcs8PrivateKeyPem());
        Write("signing-key.pem", SigningKey.ExportPkcs8PrivateKeyPem());
    }

    internal HttpClient CreateClient(CookieContainer cookies) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        CookieContainer = cookies,
        ServerCertificateCustomValidationCallback = (_, certificate, _, errors) => ValidateCertificate(certificate, errors)
    });

    internal bool ValidateCertificate(X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (certificate is not X509Certificate2 leaf || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }

    public void Dispose()
    {
        _root.Dispose();
        SigningKey.Dispose();
        foreach (var file in _directory.EnumerateFiles())
        {
            file.Delete();
        }

        _directory.Delete();
    }

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(DirectoryPath, name), content);

    private static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
