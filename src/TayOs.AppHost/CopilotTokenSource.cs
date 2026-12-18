using System.Diagnostics;
using Microsoft.Extensions.Configuration;

namespace TayOs.AppHost;

/// <summary>Where the AppHost gets the one GitHub token Copilot jobs run under.</summary>
internal enum CopilotTokenSourceKind
{
    /// <summary>No token: Copilot jobs fail with an actionable "isn't configured" message.</summary>
    None,
    /// <summary>The <c>copilot-github-token</c> AppHost secret parameter. Always wins.</summary>
    Parameter,
    /// <summary>A <c>COPILOT_GITHUB_TOKEN</c> variable in the AppHost's own environment.</summary>
    Environment,
    /// <summary>Local development only: the signed-in GitHub CLI account's token from <c>gh auth token</c>.</summary>
    GitHubCli
}

internal static class CopilotTokenSource
{
    internal const string ParameterName = "copilot-github-token";
    internal const string EnvironmentVariable = "COPILOT_GITHUB_TOKEN";

    /// <summary>Set to <c>false</c> to stop local runs from asking <c>gh</c> for a token, as automated tests do.</summary>
    internal const string UseGitHubCliSetting = "Copilot:UseGitHubCliToken";

    private static readonly TimeSpan GitHubCliTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Picks the token source. An explicit parameter wins, then the AppHost's <c>COPILOT_GITHUB_TOKEN</c>. Only local
    /// runs (not publish or deploy) fall back to <c>gh auth token</c>, and only unless <see cref="UseGitHubCliSetting"/> is false.
    /// </summary>
    internal static CopilotTokenSourceKind Select(IConfiguration configuration, string? environmentToken, bool isRunMode)
    {
        if (configuration[$"Parameters:{ParameterName}"] is not null)
        {
            return CopilotTokenSourceKind.Parameter;
        }

        if (!string.IsNullOrEmpty(environmentToken))
        {
            return CopilotTokenSourceKind.Environment;
        }

        return isRunMode && configuration.GetValue(UseGitHubCliSetting, defaultValue: true)
            ? CopilotTokenSourceKind.GitHubCli
            : CopilotTokenSourceKind.None;
    }

    /// <summary>
    /// Reads the signed-in GitHub CLI token for local development. Returns <c>null</c>, and writes an actionable
    /// message without the token, when <c>gh</c> is missing, signed out or doesn't answer in time.
    /// </summary>
    internal static string? ReadGitHubCliToken(Func<TimeSpan, (int ExitCode, string Output)?> runGhAuthToken, TextWriter messages)
    {
        (int ExitCode, string Output)? result;
        try
        {
            result = runGhAuthToken(GitHubCliTimeout);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            messages.WriteLine($"Copilot: the GitHub CLI (gh) isn't installed, so Copilot jobs won't run. Install gh and run 'gh auth login' with a Copilot-enabled account, or set the '{ParameterName}' AppHost parameter.");
            return null;
        }

        var token = result is { ExitCode: 0, Output: var output } ? output.Trim() : string.Empty;
        if (token.Length == 0)
        {
            messages.WriteLine(result is null
                ? $"Copilot: 'gh auth token' didn't answer in time, so Copilot jobs won't run. Check 'gh auth status', or set the '{ParameterName}' AppHost parameter."
                : $"Copilot: the GitHub CLI isn't signed in, so Copilot jobs won't run. Run 'gh auth login' with a Copilot-enabled account, or set the '{ParameterName}' AppHost parameter.");
            return null;
        }

        messages.WriteLine("Copilot: using the GitHub CLI's signed-in account for local development.");
        return token;
    }

    /// <summary>Runs <c>gh auth token</c>; <c>null</c> when it doesn't finish within <paramref name="timeout"/>.</summary>
    internal static (int ExitCode, string Output)? RunGhAuthToken(TimeSpan timeout)
    {
        var startInfo = new ProcessStartInfo("gh", ["auth", "token"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        RemoveAmbientTokens(startInfo.Environment);
        var process = new Process { StartInfo = startInfo };
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync();
        // Drained but never shown, so nothing gh prints can leak into the AppHost output.
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            // gh may be refreshing the stored sign-in; killing it then can lose the credential, so let it finish alone.
            _ = Task.WhenAll(output, error).ContinueWith(_ => process.Dispose(), TaskScheduler.Default);
            return null;
        }

        using (process)
        {
            return (process.ExitCode, output.GetAwaiter().GetResult());
        }
    }

    /// <summary>
    /// gh prefers token variables over the saved sign-in, so they are removed and the fallback reads only the account
    /// the developer signed in with.
    /// </summary>
    internal static void RemoveAmbientTokens(IDictionary<string, string?> environment)
    {
        foreach (var name in environment.Keys.Where(name => AmbientTokenVariables.Contains(name, StringComparer.OrdinalIgnoreCase)).ToList())
        {
            environment.Remove(name);
        }
    }

    private static readonly string[] AmbientTokenVariables =
        ["GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN"];
}
