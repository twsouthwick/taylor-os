using System.Text.Json;

namespace TayOs.Services;

internal interface IDelegatedTokenRefresher
{
    Task<DelegatedTokens> RefreshAsync(HttpClient client, ConnectedAccountRegistration registration,
        DelegatedTokens tokens, DateTimeOffset now, CancellationToken ct);
}

internal sealed class DelegatedTokenRefresher : IDelegatedTokenRefresher
{
    public async Task<DelegatedTokens> RefreshAsync(HttpClient client, ConnectedAccountRegistration registration,
        DelegatedTokens tokens, DateTimeOffset now, CancellationToken ct)
    {
        if (!string.Equals(tokens.ClientId, registration.ClientId, StringComparison.Ordinal))
        {
            // The operator changed the app registration; the old refresh token cannot be used with it.
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, registration.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = registration.ClientId,
                ["client_secret"] = registration.ClientSecret,
                ["refresh_token"] = tokens.RefreshToken
            })
        };
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, ct);
        OAuthEmailProvider.ThrowIfUnavailable(response);
        if (!response.IsSuccessStatusCode)
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }

        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = json.RootElement;
        var access = OAuthEmailProvider.ReadString(root, "access_token");
        if (string.IsNullOrWhiteSpace(access) || access.Any(c => c is <= ' ' or > '~'))
        {
            throw InvalidTokenResponse("$.access_token");
        }
        var seconds = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("expires_in", out var expires)
            ? expires.ValueKind == JsonValueKind.Number && expires.TryGetInt32(out var n) ? n
                : int.TryParse(expires.ValueKind == JsonValueKind.String ? expires.GetString() : null,
                    System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 0
            : 0;
        if (seconds <= 0)
        {
            throw InvalidTokenResponse("$.expires_in");
        }
        if (!string.Equals(OAuthEmailProvider.ReadString(root, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            throw InvalidTokenResponse("$.token_type");
        }

        var refresh = OAuthEmailProvider.ReadString(root, "refresh_token");
        return tokens with
        {
            AccessToken = access,
            RefreshToken = string.IsNullOrWhiteSpace(refresh) ? tokens.RefreshToken : refresh,
            ExpiresAtUtc = now.AddSeconds(seconds)
        };
    }

    private static AccountProviderException InvalidTokenResponse(string path) =>
        new(AccountProviderFailure.ReconnectRequired) { InvalidTokenResponsePath = path };
}
