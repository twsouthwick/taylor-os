using System.Net;
using System.Security.Cryptography;

namespace TayOs.Tests;

/// <summary>Synthetic sign-in secrets for the Authelia test.</summary>
internal sealed class AutheliaFixture : IDisposable
{
    internal RSA SigningKey { get; } = RSA.Create(2048);
    internal string ClientSecret { get; } = NewSecret();
    internal string Password { get; } = NewSecret();
    internal const string SharedEmail = "shared@example.test";
    internal const string ClientId = "taylor-os-local";

    internal static HttpClient CreateClient(CookieContainer cookies) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        CookieContainer = cookies
    });

    public void Dispose() => SigningKey.Dispose();

    private static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
