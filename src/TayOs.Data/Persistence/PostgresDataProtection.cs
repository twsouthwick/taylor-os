using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace TayOs.Data;

internal static class PostgresDataProtection
{
    public static void AddPostgresDataProtection(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment)
    {
        var dataProtection = services.AddDataProtection();
        services.AddSingleton<ProtectedCache>();
        var certificatePath = configuration["DataProtection:CertificatePath"];
        if (string.IsNullOrWhiteSpace(certificatePath))
        {
            if (!isDevelopment)
            {
                throw new InvalidOperationException(
                    "DataProtection:CertificatePath is required outside Development to encrypt the PostgreSQL key ring.");
            }

            // Development keeps ASP.NET's default per-user key ring (DPAPI-protected on Windows), so saved tokens and
            // dashboard payloads survive web restarts without storing unwrapped keys in the shared database.
            return;
        }

        var certificate = X509CertificateLoader.LoadPkcs12FromFile(
            certificatePath,
            configuration["DataProtection:CertificatePassword"],
            X509KeyStorageFlags.EphemeralKeySet);
        using var privateKey = certificate.GetRSAPrivateKey();
        if (privateKey is null)
        {
            certificate.Dispose();
            throw new InvalidOperationException(
                "The Data Protection certificate must include an RSA private key.");
        }

        dataProtection.ProtectKeysWithCertificate(certificate);
        services.AddTaylorOsExecutionScopes();
        services.AddSingleton<IXmlRepository>(sp => new PostgresXmlRepository(sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddOptions<KeyManagementOptions>()
            .Configure<IXmlRepository>((options, repository) => options.XmlRepository = repository);
    }
}
