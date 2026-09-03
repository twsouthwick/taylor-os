using System.Collections.Concurrent;
using System.Text.Json;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Graph;

namespace TayOs.Services;

/// <summary>
/// Owns Microsoft Graph client creation for the device-code auth flow. Durable sign-in/refresh
/// is handled by Azure.Identity's persistent MSAL token cache (encrypted by the OS credential
/// store, e.g. DPAPI on Windows) instead of any custom token storage/refresh code, matching the
/// requirement to rely on the official Microsoft SDKs rather than a hand-rolled auth layer.
/// </summary>
public sealed class MailboxAuthService
{
    private readonly IConfiguration _configuration;
    private readonly ConcurrentDictionary<string, GraphServiceClient> _clients = new(StringComparer.OrdinalIgnoreCase);

    public MailboxAuthService(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public bool IsGraphConfigured()
    {
        return !string.IsNullOrWhiteSpace(GetClientId()) && !string.IsNullOrWhiteSpace(GetTenantId());
    }

    public GraphServiceClient? CreateGraphClient(string alias, out string errorResult)
    {
        var clientId = GetClientId();
        var tenantId = GetTenantId();

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(tenantId))
        {
            errorResult = JsonSerializer.Serialize(new
            {
                message = "Microsoft Graph is not configured. Set GRAPH_CLIENT_ID and GRAPH_TENANT_ID before invoking Graph commands.",
                selectedMailbox = alias
            });
            return null;
        }

        errorResult = string.Empty;
        return _clients.GetOrAdd(alias, key =>
        {
            var credential = new DeviceCodeCredential(new DeviceCodeCredentialOptions
            {
                ClientId = clientId,
                TenantId = tenantId,
                // Persist the MSAL token cache (access + refresh tokens) to disk, encrypted by
                // the OS credential store, so sign-in survives app restarts without any custom
                // token persistence code. Each mailbox alias gets its own isolated cache.
                TokenCachePersistenceOptions = new TokenCachePersistenceOptions
                {
                    Name = $"TayOs.PersonalMail.{key}"
                },
                DeviceCodeCallback = (deviceCodeInfo, cancellationToken) =>
                {
                    Console.WriteLine(deviceCodeInfo.Message);
                    return Task.CompletedTask;
                }
            });

            return new GraphServiceClient(credential, ["User.Read", "Mail.ReadWrite"]);
        });
    }

    private string? GetClientId() => _configuration["Graph:ClientId"] ?? Environment.GetEnvironmentVariable("GRAPH_CLIENT_ID");

    private string? GetTenantId() => _configuration["Graph:TenantId"] ?? Environment.GetEnvironmentVariable("GRAPH_TENANT_ID");
}
