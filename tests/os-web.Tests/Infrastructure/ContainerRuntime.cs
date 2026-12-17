using System.Diagnostics;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// A test that starts AppHost containers through Aspire, which picks the configured container runtime. The test
/// is reported as skipped only when Aspire reports that runtime as unavailable, unless
/// <see cref="ContainerRuntime.RequiredVariable"/> is set, as it is in CI.
/// </summary>
[XunitTestCaseDiscoverer(ContainerRuntimeFactDiscoverer.TypeName, "os-web.Tests")]
public class ContainerRuntimeFactAttribute : FactAttribute;

[XunitTestCaseDiscoverer(ContainerRuntimeTheoryDiscoverer.TypeName, "os-web.Tests")]
public class ContainerRuntimeTheoryAttribute : TheoryAttribute;

[XunitTestCaseDiscoverer(ContainerRuntimeFactDiscoverer.TypeName, "os-web.Tests")]
[TraitDiscoverer(PostgresTraitDiscoverer.TypeName, "os-web.Tests")]
public sealed class PostgresFactAttribute : ContainerRuntimeFactAttribute, ITraitAttribute;

[XunitTestCaseDiscoverer(ContainerRuntimeTheoryDiscoverer.TypeName, "os-web.Tests")]
[TraitDiscoverer(PostgresTraitDiscoverer.TypeName, "os-web.Tests")]
public sealed class PostgresTheoryAttribute : ContainerRuntimeTheoryAttribute, ITraitAttribute;

public sealed class PostgresTraitDiscoverer : ITraitDiscoverer
{
    internal const string TypeName = "TayOs.Tests.Infrastructure.PostgresTraitDiscoverer";

    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute)
    {
        yield return new("Category", "Integration");
        yield return new("Database", "Postgres");
    }
}

/// <summary>Thrown only when Aspire reports that the selected container runtime is unavailable.</summary>
public sealed class ContainerRuntimeUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public static class ContainerRuntime
{
    public const string RequiredVariable = "TAYOS_REQUIRE_CONTAINER_RUNTIME";

    private const string Advice =
        "Start a container runtime supported by Aspire (https://aka.ms/aspire/containers); ASPIRE_CONTAINER_RUNTIME " +
        "selects a non-default one.";

    internal static bool IsRequired =>
        Environment.GetEnvironmentVariable(RequiredVariable) is { } value &&
        (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Starts the app. Aspire's DCP dependency check throws from <c>CheckDcpInfoAndLogErrors</c> only when the
    /// selected container runtime is not installed or not healthy; that failure becomes
    /// <see cref="ContainerRuntimeUnavailableException"/> and every other startup failure propagates unchanged.
    /// </summary>
    public static async Task StartAsync(DistributedApplication app, CancellationToken ct)
    {
        try
        {
            await app.StartAsync(ct);
        }
        catch (DistributedApplicationException error) when (IsRuntimeCheckFailure(error))
        {
            throw new ContainerRuntimeUnavailableException(
                $"Aspire reported that no healthy container runtime is available: {error.Message}{Environment.NewLine}{Advice}", error);
        }
    }

    internal static bool IsRuntimeCheckFailure(Exception error) =>
        new StackTrace(error, false).GetFrame(0)?.GetMethod() is { Name: "CheckDcpInfoAndLogErrors" } method &&
        method.DeclaringType?.FullName == "Aspire.Hosting.Dcp.DcpDependencyCheck";

    /// <summary>
    /// Waits for the resources to become healthy. If Aspire marks any resource <see cref="KnownResourceStates.RuntimeUnhealthy"/>
    /// first, throws <see cref="ContainerRuntimeUnavailableException"/>; every other failure propagates unchanged.
    /// </summary>
    public static async Task WaitForHealthyAsync(DistributedApplication app, CancellationToken ct, params string[] resources)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var unavailable = WatchForUnhealthyRuntimeAsync(app, stop.Token);
        var healthy = Task.WhenAll(resources.Select(resource =>
            app.ResourceNotifications.WaitForResourceHealthyAsync(resource, WaitBehavior.StopOnResourceUnavailable, stop.Token)));
        try
        {
            await Task.WhenAny(unavailable, healthy);
        }
        finally
        {
            await stop.CancelAsync();
        }

        if (await unavailable is { } resource)
        {
            throw new ContainerRuntimeUnavailableException(
                $"Aspire reported resource '{resource}' as {KnownResourceStates.RuntimeUnhealthy}.{Environment.NewLine}{Advice}");
        }

        await healthy;
    }

    private static async Task<string?> WatchForUnhealthyRuntimeAsync(DistributedApplication app, CancellationToken ct)
    {
        try
        {
            await foreach (var update in app.ResourceNotifications.WatchAsync(ct))
            {
                if (update.Snapshot.State?.Text == KnownResourceStates.RuntimeUnhealthy)
                {
                    return update.Resource.Name;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }

        return null;
    }
}

public sealed class ContainerRuntimeFactDiscoverer(IMessageSink diagnosticMessageSink) : IXunitTestCaseDiscoverer
{
    internal const string TypeName = "TayOs.Tests.Infrastructure.ContainerRuntimeFactDiscoverer";

    public IEnumerable<IXunitTestCase> Discover(
        ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo factAttribute)
    {
        yield return new ContainerRuntimeTestCase(diagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(),
            discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod);
    }
}

public sealed class ContainerRuntimeTheoryDiscoverer(IMessageSink diagnosticMessageSink)
    : TheoryDiscoverer(diagnosticMessageSink)
{
    internal const string TypeName = "TayOs.Tests.Infrastructure.ContainerRuntimeTheoryDiscoverer";

    protected override IEnumerable<IXunitTestCase> CreateTestCasesForDataRow(ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod, IAttributeInfo theoryAttribute, object[] dataRow) =>
    [
        new ContainerRuntimeTestCase(DiagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(),
            discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod, dataRow)
    ];

    protected override IEnumerable<IXunitTestCase> CreateTestCasesForTheory(ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod, IAttributeInfo theoryAttribute) =>
    [
        new ContainerRuntimeTheoryTestCase(DiagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(),
            discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod)
    ];
}

public sealed class ContainerRuntimeTestCase : XunitTestCase
{
    [Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
    public ContainerRuntimeTestCase()
    {
    }

    public ContainerRuntimeTestCase(IMessageSink diagnosticMessageSink, TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions, ITestMethod testMethod, object[]? testMethodArguments = null)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod, testMethodArguments)
    {
    }

    public override Task<RunSummary> RunAsync(IMessageSink diagnosticMessageSink, IMessageBus messageBus,
        object[] constructorArguments, ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource) =>
        ContainerRuntimeSkipBus.RunAsync(messageBus, bus =>
            base.RunAsync(diagnosticMessageSink, bus, constructorArguments, aggregator, cancellationTokenSource));
}

public sealed class ContainerRuntimeTheoryTestCase : XunitTheoryTestCase
{
    [Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
    public ContainerRuntimeTheoryTestCase()
    {
    }

    public ContainerRuntimeTheoryTestCase(IMessageSink diagnosticMessageSink, TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions, ITestMethod testMethod)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod)
    {
    }

    public override Task<RunSummary> RunAsync(IMessageSink diagnosticMessageSink, IMessageBus messageBus,
        object[] constructorArguments, ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource) =>
        ContainerRuntimeSkipBus.RunAsync(messageBus, bus =>
            base.RunAsync(diagnosticMessageSink, bus, constructorArguments, aggregator, cancellationTokenSource));
}

/// <summary>Reports failures caused by <see cref="ContainerRuntimeUnavailableException"/> as skips.</summary>
internal sealed class ContainerRuntimeSkipBus(IMessageBus inner) : IMessageBus
{
    private static readonly string UnavailableType = typeof(ContainerRuntimeUnavailableException).FullName!;
    private int _skipped;

    public static async Task<RunSummary> RunAsync(IMessageBus messageBus, Func<IMessageBus, Task<RunSummary>> run)
    {
        if (ContainerRuntime.IsRequired)
        {
            return await run(messageBus);
        }

        var bus = new ContainerRuntimeSkipBus(messageBus);
        var summary = await run(bus);
        summary.Failed -= bus._skipped;
        summary.Skipped += bus._skipped;
        return summary;
    }

    public bool QueueMessage(IMessageSinkMessage message)
    {
        if (message is ITestFailed failed && failed.ExceptionTypes.FirstOrDefault() == UnavailableType)
        {
            _skipped++;
            return inner.QueueMessage(new TestSkipped(failed.Test, failed.Messages.FirstOrDefault() ?? "Container runtime unavailable."));
        }

        return inner.QueueMessage(message);
    }

    public void Dispose()
    {
    }
}
