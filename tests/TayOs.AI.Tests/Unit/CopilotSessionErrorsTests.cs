using Microsoft.Copilot;
using TayOs.Services;
using TayOs.Ai;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotSessionErrorsTests
{
    [Theory]
    [InlineData("authentication", null, CopilotFailure.Entitlement)]
    [InlineData("authorization", null, CopilotFailure.Entitlement)]
    [InlineData("server", 401, CopilotFailure.Entitlement)]
    [InlineData("server", 403, CopilotFailure.Entitlement)]
    [InlineData("quota", null, CopilotFailure.Quota)]
    [InlineData("rate_limit", null, CopilotFailure.RateLimited)]
    [InlineData("server", 429, CopilotFailure.RateLimited)]
    [InlineData("policy", null, CopilotFailure.Blocked)]
    [InlineData("context_limit", null, CopilotFailure.ContextLimit)]
    [InlineData("server", 500, CopilotFailure.Unavailable)]
    public void ObservedSessionErrorsDecideTheFailure(string errorType, int? statusCode, object expected)
    {
        var errors = new CopilotSessionErrors();
        errors.Observe(Error(errorType, statusCode));
        var cause = new InvalidOperationException("Synthetic SDK failure.");

        var translated = Assert.IsType<CopilotServiceException>(errors.Translate(cause));

        Assert.Equal((CopilotFailure)expected, translated.Failure);
        Assert.Same(cause, translated.InnerException);
    }

    [Fact]
    public void WithoutASessionErrorOnlyATimeoutIsDistinguished()
    {
        var errors = new CopilotSessionErrors();
        errors.Observe(new SessionEvent());

        Assert.Equal(CopilotFailure.Timeout, Failure(errors, new TimeoutException()));
        Assert.Equal(CopilotFailure.Unavailable, Failure(errors, new InvalidOperationException()));
    }

    [Theory]
    [InlineData("Request session.create failed with message: Authentication failed: Failed to validate SDK token (401): GitHub returned: Bad credentials", CopilotFailure.Entitlement)]
    [InlineData("Request session.create failed with message: Authentication failed: Failed to validate SDK token (403)", CopilotFailure.Entitlement)]
    [InlineData("Request session.create failed with message: connection reset", CopilotFailure.Unavailable)]
    public void ARuntimeTokenRejectionIsAnEntitlementFailure(string message, object expected)
    {
        var errors = new CopilotSessionErrors();

        Assert.Equal((CopilotFailure)expected, Failure(errors, new RemoteRpcException(message, -32603, null, null!)));
    }

    [Fact]
    public void TheLatestSessionErrorWinsOverTheExceptionType()
    {
        var errors = new CopilotSessionErrors();
        errors.Observe(Error("quota", null));
        errors.Observe(Error("policy", null));

        Assert.Equal(CopilotFailure.Blocked, Failure(errors, new TimeoutException()));
    }

    [Fact]
    public void ToolAttemptsAreRecorded()
    {
        var errors = new CopilotSessionErrors();
        Assert.False(errors.ToolAttempted);

        errors.RecordToolAttempt();

        Assert.True(errors.ToolAttempted);
    }

    private static CopilotFailure Failure(CopilotSessionErrors errors, Exception exception) =>
        Assert.IsType<CopilotServiceException>(errors.Translate(exception)).Failure;

    internal static SessionErrorEvent Error(string errorType, int? statusCode) => new()
    {
        Data = new SessionErrorData { ErrorType = errorType, Message = "Synthetic error.", StatusCode = statusCode }
    };
}
