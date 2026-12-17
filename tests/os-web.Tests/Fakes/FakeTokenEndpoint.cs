using System.Net;
using Xunit;

namespace TayOs.Tests.Fakes;

/// <summary>The OAuth token endpoint for refresh grants. Any other request fails: tests never use the network.</summary>
internal sealed class FakeTokenEndpoint : HttpMessageHandler
{
    public List<string> RefreshTokens { get; } = [];
    public bool Reject { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != "https://oauth2.googleapis.com/token")
        {
            throw new InvalidOperationException("Tests never reach the network.");
        }
        var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
        Assert.Equal("refresh_token", form["grant_type"]);
        RefreshTokens.Add(form["refresh_token"]!);
        return Reject
            ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant"}""") }
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"access_token":"refreshed-{{RefreshTokens.Count}}","token_type":"Bearer","expires_in":3600}""")
            };
    }
}
