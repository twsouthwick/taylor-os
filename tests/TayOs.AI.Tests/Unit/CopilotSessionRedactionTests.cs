using System.Text.Json.Nodes;
using TayOs.Data;
using TayOs.Services;
using TayOs.Ai;
using Xunit;

namespace TayOs.Data.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class CopilotSessionRedactionTests
{
    [Theory]
    [InlineData("Authorization: Bearer abc.def.ghi-synthetic", "abc.def")]
    [InlineData("curl -H \"authorization: Basic c3ludGhldGljOnBhc3N3b3Jk\"", "c3ludGhldGljOnBhc3N3b3Jk")]
    [InlineData("use bearer SyntheticOpaqueToken123 for the call", "SyntheticOpaqueToken123")]
    [InlineData("token ghp_0123456789abcdefghijABCDEFGHIJ0123", "ghp_0123456789")]
    [InlineData("github_pat_11SYNTHETIC0000000000_abcdefghijklmnop", "github_pat_11SYNTHETIC")]
    [InlineData("jwt eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJzeW50aGV0aWMifQ.c2lnbmF0dXJl", "eyJzdWIiOiJzeW50aGV0aWMifQ")]
    [InlineData("{\"refresh_token\": \"synthetic-refresh-value\"}", "synthetic-refresh-value")]
    [InlineData("password=hunter2-synthetic&user=a", "hunter2-synthetic")]
    [InlineData("https://user:synthetic-pass@example.test/path", "synthetic-pass")]
    [InlineData("https://login.example.test/cb?state=x&code=synthetic-auth-code", "synthetic-auth-code")]
    [InlineData("AKIAABCDEFGHIJKLMNOP is a key", "AKIAABCDEFGHIJKLMNOP")]
    [InlineData("password=\"correct horse battery staple\" next", "horse battery")]
    [InlineData("{'secret': 'synthetic \\' quoted value'}", "quoted value")]
    [InlineData("Cookie: a=synthetic-one; b=synthetic-two", "synthetic-two")]
    [InlineData("send Basic dXNlcjpwYXNz to the server", "dXNlcjpwYXNz")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIsynthetic\n-----END RSA PRIVATE KEY-----", "MIIsynthetic")]
    public void CredentialsAreRemovedFromText(string text, string secret)
    {
        var redacted = CopilotSessionRedaction.Redact(text);

        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains(CopilotSessionRedaction.Redacted, redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Archive the basic newsletters from example.test.")]
    [InlineData("A basic news digest.")]
    [InlineData("The Messages digest lists three threads; status code: 200.")]
    public void OrdinaryTextIsKept(string text) => Assert.Equal(text, CopilotSessionRedaction.Redact(text));

    [Fact]
    public void PayloadsAreRedactedByPropertyNameAndValue()
    {
        var payload = CopilotSessionPayloads.Sanitize(CopilotSessionEventType.ToolCall, new JsonObject
        {
            ["tool"] = "list_senders",
            ["arguments"] = new JsonObject
            {
                ["sender"] = "news@example.test",
                ["headers"] = new JsonObject { ["X-Api-Key"] = "synthetic-key-1", ["Accept"] = "text/plain" },
                ["notes"] = new JsonArray("Bearer SyntheticOpaqueToken456", 3, true),
                ["clientSecret"] = new JsonObject { ["nested"] = "synthetic-secret-2" },
                ["pwd"] = "synthetic-password-3"
            }
        });

        var json = payload.ToJsonString();
        Assert.DoesNotContain("synthetic-key-1", json, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-secret-2", json, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-password-3", json, StringComparison.Ordinal);
        Assert.DoesNotContain("SyntheticOpaqueToken456", json, StringComparison.Ordinal);
        Assert.Equal("news@example.test", (string?)payload["arguments"]!["sender"]);
        Assert.Equal("text/plain", (string?)payload["arguments"]!["headers"]!["Accept"]);
        Assert.Equal(3, (double)payload["arguments"]!["notes"]![1]!);
    }

    [Fact]
    public void UnknownPropertiesAndMalformedIdentifiersAreRejected()
    {
        Assert.Throws<ArgumentException>(() => CopilotSessionPayloads.Sanitize(CopilotSessionEventType.UserMessage,
            new JsonObject { ["text"] = "hi", ["authorization"] = "synthetic" }));
        Assert.Throws<ArgumentException>(() => CopilotSessionPayloads.Sanitize(CopilotSessionEventType.RunFailed,
            new JsonObject { ["error"] = "Failed: Bearer synthetic" }));
        Assert.Throws<ArgumentException>(() => CopilotSessionPayloads.Sanitize(CopilotSessionEventType.ToolCall,
            new JsonObject { ["tool"] = "rm -rf /" }));
        Assert.Throws<ArgumentException>(() => CopilotSessionPayloads.Sanitize(CopilotSessionEventType.AssistantMessage,
            new JsonObject { ["text"] = new JsonObject() }));
        Assert.Throws<ArgumentException>(() => CopilotSessionPayloads.Sanitize((CopilotSessionEventType)99, []));
    }

    [Fact]
    public void LargeAndDeepValuesAreBounded()
    {
        JsonNode deep = "leaf";
        for (var i = 0; i < CopilotSessionPayloads.MaxDepth + 4; i++)
        {
            deep = new JsonObject { ["child"] = deep };
        }

        var payload = CopilotSessionPayloads.Sanitize(CopilotSessionEventType.ToolResult,
            new JsonObject { ["tool"] = "read", ["result"] = deep });
        var text = CopilotSessionPayloads.Sanitize(CopilotSessionEventType.UserMessage,
            new JsonObject { ["text"] = new string('a', CopilotSessionPayloads.MaxTextLength + 10) });

        Assert.DoesNotContain("leaf", payload.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(CopilotSessionPayloads.Truncated, payload.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(CopilotSessionPayloads.MaxTextLength + CopilotSessionPayloads.Truncated.Length, ((string)text["text"]!).Length);
    }
}
