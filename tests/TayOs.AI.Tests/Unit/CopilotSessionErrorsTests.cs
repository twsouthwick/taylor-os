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
        // Arrange
        var errors = new CopilotSessionErrors();
        errors.Observe(Error(errorType, statusCode));
        var cause = new InvalidOperationException("Synthetic SDK failure.");

        // Act
        var translated = errors.Translate(cause);

        // Assert
        var failure = Assert.IsType<CopilotServiceException>(translated);
        Assert.Equal((CopilotFailure)expected, failure.Failure);
        Assert.Same(cause, failure.InnerException);
    }

    [Theory]
    [InlineData(true, CopilotFailure.Timeout)]
    [InlineData(false, CopilotFailure.Unavailable)]
    public void WithoutASessionErrorOnlyATimeoutIsDistinguished(bool timeout, object expected)
    {
        // Arrange
        var errors = new CopilotSessionErrors();
        errors.Observe(new SessionEvent());
        Exception cause = timeout ? new TimeoutException() : new InvalidOperationException();

        // Act
        var translated = errors.Translate(cause);

        // Assert
        Assert.Equal((CopilotFailure)expected, Assert.IsType<CopilotServiceException>(translated).Failure);
    }

    [Theory]
    [InlineData("Request session.create failed with message: Authentication failed: Failed to validate SDK token (401): GitHub returned: Bad credentials", CopilotFailure.Entitlement)]
    [InlineData("Request session.create failed with message: Authentication failed: Failed to validate SDK token (403)", CopilotFailure.Entitlement)]
    [InlineData("Request session.create failed with message: connection reset", CopilotFailure.Unavailable)]
    public void ARuntimeTokenRejectionIsAnEntitlementFailure(string message, object expected)
    {
        // Arrange
        var errors = new CopilotSessionErrors();
        var cause = new RemoteRpcException(message, -32603, null, null!);

        // Act
        var translated = errors.Translate(cause);

        // Assert
        Assert.Equal((CopilotFailure)expected, Assert.IsType<CopilotServiceException>(translated).Failure);
    }

    [Fact]
    public void TheLatestSessionErrorWinsOverTheExceptionType()
    {
        // Arrange
        var errors = new CopilotSessionErrors();
        errors.Observe(Error("quota", null));
        errors.Observe(Error("policy", null));

        // Act
        var translated = errors.Translate(new TimeoutException());

        // Assert
        Assert.Equal(CopilotFailure.Blocked, Assert.IsType<CopilotServiceException>(translated).Failure);
    }

    [Fact]
    public void ToolAttemptsAreRecorded()
    {
        // Arrange
        var errors = new CopilotSessionErrors();
        Assert.False(errors.ToolAttempted);

        // Act
        errors.RecordToolAttempt();

        // Assert
        Assert.True(errors.ToolAttempted);
    }

    internal static SessionErrorEvent Error(string errorType, int? statusCode) => new()
    {
        Data = new SessionErrorData { ErrorType = errorType, Message = "Synthetic error.", StatusCode = statusCode }
    };
}
