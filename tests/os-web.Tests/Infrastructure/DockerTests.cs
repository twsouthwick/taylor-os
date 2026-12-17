using System.ComponentModel;
using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace TayOs.Tests.Infrastructure;

[TraitDiscoverer(PostgresTraitDiscoverer.TypeName, "os-web.Tests")]
public sealed class PostgresFactAttribute : FactAttribute, ITraitAttribute
{
    public PostgresFactAttribute() => Skip = DockerAvailability.SkipReason;
}

[TraitDiscoverer(PostgresTraitDiscoverer.TypeName, "os-web.Tests")]
public sealed class PostgresTheoryAttribute : TheoryAttribute, ITraitAttribute
{
    public PostgresTheoryAttribute() => Skip = DockerAvailability.SkipReason;
}

public sealed class PostgresTraitDiscoverer : ITraitDiscoverer
{
    internal const string TypeName = "TayOs.Tests.Infrastructure.PostgresTraitDiscoverer";

    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute)
    {
        yield return new("Category", "Integration");
        yield return new("Database", "Postgres");
    }
}

internal static class DockerAvailability
{
    private const string RequiresDocker = "Requires a running Docker engine using Linux containers.";
    private static readonly Lazy<string?> Probe = new(Check);

    public static string? SkipReason => Probe.Value;

    private static string? Check()
    {
        using var docker = new Process
        {
            StartInfo = new ProcessStartInfo("docker")
            {
                ArgumentList = { "info", "--format", "{{.OSType}}" },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        try
        {
            docker.Start();
        }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3)
        {
            return $"{RequiresDocker} Docker CLI not found.";
        }

        var output = docker.StandardOutput.ReadToEndAsync();
        var errors = docker.StandardError.ReadToEndAsync();
        if (!docker.WaitForExit(10_000))
        {
            docker.Kill();
            docker.WaitForExit();
            return $"{RequiresDocker} Docker did not respond.";
        }

        if (docker.ExitCode != 0)
        {
            return $"{RequiresDocker} docker info exited with code {docker.ExitCode}: {errors.GetAwaiter().GetResult().Trim()}";
        }

        return output.GetAwaiter().GetResult().Trim() == "linux" ? null : RequiresDocker;
    }
}
