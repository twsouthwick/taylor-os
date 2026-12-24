using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class DatabaseDataProtectionTests : IDisposable
{
    private const string Password = "synthetic-pfx-password";
    private readonly string _certificatePath = Path.Combine(Path.GetTempPath(), $"tayos-test-{Guid.NewGuid():N}.pfx");

    [Fact]
    public void DataProtectionRequiresCertificateOutsideDevelopment()
    {
        var configuration = new ConfigurationBuilder().Build();
        var exception = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddDatabaseDataProtection(configuration, isDevelopment: false));
        Assert.Contains("DataProtection:CertificatePath", exception.Message);
    }

    [Fact]
    public void DevelopmentWithoutCertificateUsesTheDefaultKeyRing()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDatabaseDataProtection(new ConfigurationBuilder().Build(), isDevelopment: true);
        using var provider = services.BuildServiceProvider();
        // Resolving the provider does not read or write the per-user key ring.
        Assert.IsNotType<EphemeralDataProtectionProvider>(provider.GetRequiredService<IDataProtectionProvider>());
        Assert.Null(provider.GetService<IXmlRepository>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACertificateEncryptsTheKeyRingStoredInTheDatabase(bool isDevelopment)
    {
        using var rsa = RSA.Create(2048);
        WriteCertificate(new CertificateRequest("CN=Taylor OS test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var database = new UnusedDbContextFactory();
        var services = new ServiceCollection().AddLogging().AddSingleton<IDbContextFactory<TayOsDbContext>>(database);

        services.AddDatabaseDataProtection(Configuration(), isDevelopment);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value;
        Assert.IsType<DatabaseXmlRepository>(options.XmlRepository);
        Assert.Same(provider.GetRequiredService<IXmlRepository>(), options.XmlRepository);
        Assert.IsType<CertificateXmlEncryptor>(options.XmlEncryptor);
        Assert.NotNull(provider.GetRequiredService<ProtectedCache>());
        Assert.Equal(0, database.Attempts);
    }

    [Fact]
    public void KeyRingResolvesItsDatabaseOutsideTheCallerScope()
    {
        using var rsa = RSA.Create(2048);
        WriteCertificate(new CertificateRequest("CN=Taylor OS test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var database = new UnusedDbContextFactory();
        var services = new ServiceCollection().AddLogging().AddScoped<IDbContextFactory<TayOsDbContext>>(sp =>
        {
            Assert.Throws<UnauthorizedAccessException>(() => sp.GetRequiredService<ICurrentUser>().User);
            return database;
        });
        services.AddDatabaseDataProtection(Configuration(), isDevelopment: false);
        using var provider = services.BuildServiceProvider(validateScopes: true);

        var keyRing = provider.GetRequiredService<IXmlRepository>();
        var failure = Assert.Throws<InvalidOperationException>(() => keyRing.GetAllElements());
        Assert.Equal("Unit tests never open a database.", failure.Message);
        Assert.Equal(1, database.Attempts);
    }

    [Fact]
    public void ACertificateWithoutAnRsaPrivateKeyIsRejected()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        WriteCertificate(new CertificateRequest("CN=Taylor OS test", ecdsa, HashAlgorithmName.SHA256));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddDatabaseDataProtection(Configuration(), isDevelopment: false));

        Assert.Contains("RSA private key", exception.Message);
    }

    public void Dispose() => File.Delete(_certificatePath);

    private void WriteCertificate(CertificateRequest request)
    {
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(_certificatePath, certificate.Export(X509ContentType.Pfx, Password));
    }

    private IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["DataProtection:CertificatePath"] = _certificatePath,
        ["DataProtection:CertificatePassword"] = Password
    }).Build();
}
