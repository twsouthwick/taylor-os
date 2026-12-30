using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Testing.Fakes.Tests;

[Trait("Category", "Unit")]
public sealed class TayOsTestHostTests
{
    [Fact]
    public async Task TheModulesLinkUsesTheFakeRegisteredBeforeItsDefault()
    {
        // Arrange
        var fake = new Greeting("From the fake");
        await using var host = new TayOsTestHost().With<IGreeting>(fake).Configure(AddGreetingModule);
        await using var otherHost = new TayOsTestHost().Configure(AddGreetingModule);
        await using var otherUser = await otherHost.OpenUserAsync();

        // Act
        await using var user = await host.OpenUserAsync();

        // Assert
        Assert.Equal("From the fake", user.Features.Get<IGreeting>()?.Text);
        Assert.Equal("From the module", otherUser.Features.Get<IGreeting>()?.Text);
    }

    [Fact]
    public async Task DisposingTheHostReleasesFeatureResourcesBeforeTheirDependencies()
    {
        // Arrange
        var calls = new List<string>();
        await using var host = new TayOsTestHost().With(new Resource(calls, "fake")).Configure(builder =>
        {
            builder.AddFeatureProvider<IUserFeatureContext, ResourceLink>();
            builder.Builder.Services.AddScoped(_ => new ScopedResource(calls));
            builder.Builder.Services.AddSingleton(_ => new RootResource(calls));
        });
        var user = await host.OpenUserAsync();

        // Act
        await host.DisposeAsync();

        // Assert
        Assert.Equal(["feature", "scope", "root", "fake"], calls);
        await user.DisposeAsync();
        Assert.Equal(4, calls.Count);
    }

    private static void AddGreetingModule(ITayOsBuilder builder)
    {
        builder.Builder.Services.TryAddSingleton<IGreeting>(new Greeting("From the module"));
        builder.AddFeatureProvider<IUserFeatureContext, GreetingLink>();
    }

    private interface IGreeting
    {
        string Text { get; }
    }

    private sealed record Greeting(string Text) : IGreeting;

    private sealed class GreetingLink(IGreeting greeting) : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set(greeting);
            return next();
        }
    }

    private sealed class ResourceLink : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var resource = context.Services.GetRequiredService<ScopedResource>();
            _ = context.Services.GetRequiredService<RootResource>();
            context.RegisterForDispose(new Resource(resource.Calls, "feature"));
            return next();
        }
    }

    private sealed class ScopedResource(List<string> calls) : Resource(calls, "scope");
    private sealed class RootResource(List<string> calls) : Resource(calls, "root");

    private class Resource(List<string> calls, string name) : IAsyncDisposable
    {
        public List<string> Calls => calls;

        public ValueTask DisposeAsync()
        {
            calls.Add(name);
            return ValueTask.CompletedTask;
        }
    }
}
