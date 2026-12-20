using Microsoft.Extensions.DependencyInjection;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Testing.Plugin;

/// <summary>A module's own job payload, built on the server from the request.</summary>
public sealed record TestModulePayload(string Source, string Title, string Note);

/// <summary>A job handler built only against Core and <c>TayOs.Plugins</c>, as a module's would be.</summary>
public sealed class TestModuleJobHandler : IJobHandler<TestModulePayload>
{
    public static readonly JobKind Kind = new("TestModule.Digest");

    public Task<JobOutcome> RunAsync(TestModulePayload payload, JobExecution execution, CancellationToken cancellationToken) =>
        Task.FromResult(new JobOutcome(new JobResult([new(payload.Source, payload.Title, payload.Note)], [], 1, 0), payload.Note));
}

public static class TestModuleJobExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers an owner-wide module job on its own lane, with a payload the module builds.</summary>
        public IServiceCollection AddTestModuleJob() =>
            services.AddJob<TestModulePayload, TestModuleJobHandler>(TestModuleJobHandler.Kind, replaySafe: true, lane: ":test-module",
                connection: JobConnection.None,
                createPayload: request => new TestModulePayload(request.Source, request.Title, $"Note: {request.Description}"));
    }
}
