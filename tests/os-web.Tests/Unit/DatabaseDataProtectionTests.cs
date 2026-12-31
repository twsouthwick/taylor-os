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
        // Arrange
        var configuration = new ConfigurationBuilder().Build();

        // Act
        var exception = Record.Exception(() =>
            new ServiceCollection().AddDatabaseDataProtection(configuration, isDevelopment: false));

        // Assert
        Assert.Contains("DataProtection:CertificatePath", Assert.IsType<InvalidOperationException>(exception).Message);
    }

    [Fact]
    public void DevelopmentWithoutCertificateUsesTheDefaultKeyRing()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();

        // Act
        services.AddDatabaseDataProtection(new ConfigurationBuilder().Build(), isDevelopment: true);

        // Assert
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
        // Arrange
        using var rsa = RSA.Create(2048);
        WriteCertificate(new CertificateRequest("CN=Taylor OS test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var database = new UnusedDbContextFactory();
        var services = new ServiceCollection().AddLogging().AddSingleton<IDbContextFactory<TayOsDbContext>>(database);

        // Act
        services.AddDatabaseDataProtection(Configuration(), isDevelopment);

        // Assert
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
        // Arrange
        using var rsa = RSA.Create(2048);
        WriteCertificate(new CertificateRequest("CN=Taylor OS test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var database = new UnusedDbContextFactory();
        var resolvedWithUser = new List<bool>();
        var services = new ServiceCollection().AddLogging().AddScoped<IDbContextFactory<TayOsDbContext>>(sp =>
        {
            resolvedWithUser.Add(sp.GetService<ITayOsUser>() is not null);
            return database;
        });
        services.AddDatabaseDataProtection(Configuration(), isDevelopment: false);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        var keyRing = provider.GetRequiredService<IXmlRepository>();

        // Act
        var failure = Record.Exception(() => keyRing.GetAllElements());

        // Assert
        Assert.Equal("Unit tests never open a database.", Assert.IsType<InvalidOperationException>(failure).Message);
        Assert.NotEmpty(resolvedWithUser);
        Assert.DoesNotContain(true, resolvedWithUser);
        Assert.Equal(1, database.Attempts);
    }

    [Fact]
    public void ACertificateWithoutAnRsaPrivateKeyIsRejected()
    {
        // Arrange
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        WriteCertificate(new CertificateRequest("CN=Taylor OS test", ecdsa, HashAlgorithmName.SHA256));

        // Act
        var exception = Record.Exception(() =>
            new ServiceCollection().AddDatabaseDataProtection(Configuration(), isDevelopment: false));

        // Assert
        Assert.Contains("RSA private key", Assert.IsType<InvalidOperationException>(exception).Message);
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
