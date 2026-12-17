using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Aspire.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Tests;

/// <summary>Synthetic sign-in secrets, plus TLS trust limited to the developer certificate Aspire serves.</summary>
internal sealed class AutheliaFixture : IDisposable
{
    private readonly X509Certificate2Collection _trusted = [];
    internal RSA SigningKey { get; } = RSA.Create(2048);
    internal string ClientSecret { get; } = NewSecret();
    internal string Password { get; } = NewSecret();
    internal const string SharedEmail = "shared@example.test";
    internal const string ClientId = "taylor-os-local";

    /// <summary>Trusts the developer certificates Aspire uses for the Authelia and web HTTPS endpoints.</summary>
    internal void TrustAspireDeveloperCertificates(IServiceProvider services)
    {
#pragma warning disable ASPIRECERTIFICATES001 // Same service the AppHost uses for WithHttpsCertificateConfiguration.
        _trusted.AddRange(services.GetRequiredService<IDeveloperCertificateService>().Certificates.ToArray());
#pragma warning restore ASPIRECERTIFICATES001
        if (_trusted.Count == 0)
        {
            throw new InvalidOperationException(
                "Aspire found no ASP.NET Core developer certificate. Create one with 'dotnet dev-certs https --trust'.");
        }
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
        chain.ChainPolicy.CustomTrustStore.AddRange(_trusted);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }

    public void Dispose() => SigningKey.Dispose();

    private static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
