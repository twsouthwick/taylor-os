namespace TayOs.Services;

/// <summary>Maps agent failures to durable Jobs states with actionable, credential- and prompt-free messages.</summary>
internal static class CopilotJobFailures
{
    public static async Task<T> RunAsync<T>(Func<Task<T>> run, CancellationToken cancellationToken)
    {
        try
        {
            return await run();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JobFailureException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw Map(exception);
        }
    }

    public static JobFailureException Map(Exception exception) => exception switch
    {
        AiProviderNotConfiguredException => new JobFailedException("copilot_not_configured",
            "Copilot isn't configured for this Taylor OS server. Ask the operator to set COPILOT_GITHUB_TOKEN (the AppHost parameter copilot-github-token), or in local development sign in with 'gh auth login'."),
        AgentToolUseException => new JobFailedException("ai_tool_blocked",
            "Copilot tried to use a tool, which Taylor OS doesn't allow. Nothing was changed or saved."),
        CopilotServiceException { Failure: var failure } => failure switch
        {
            CopilotFailure.Entitlement => new JobFailedException("copilot_entitlement",
                "The server's GitHub token for Copilot was rejected or doesn't include Copilot. Ask the operator to update COPILOT_GITHUB_TOKEN."),
            CopilotFailure.Quota => new JobFailedException("copilot_quota",
                "The Copilot usage quota is used up. Try again after it resets or check the Copilot plan."),
            CopilotFailure.RateLimited => new TransientJobException("Copilot is rate limiting requests.", "copilot_rate_limited"),
            CopilotFailure.Blocked => new JobFailedException("copilot_blocked",
                "Copilot declined this request under its content or organization policy. Nothing was saved."),
            CopilotFailure.ContextLimit => new JobFailedException("copilot_context_limit",
                "These messages are too large for Copilot. Try a smaller selection."),
            CopilotFailure.Timeout => new TransientJobException("Copilot didn't respond in time.", "copilot_timeout"),
            CopilotFailure.RuntimeMissing => new JobFailedException("copilot_runtime_missing",
                "The in-process Copilot runtime is missing or incompatible. Ask the operator to rebuild or republish Taylor OS for this server's platform."),
            _ => new TransientJobException("Copilot is unavailable.", "copilot_unavailable")
        },
        _ => new JobFailedException("ai_failed", "Copilot couldn't complete this job. Nothing was saved.")
    };
}

