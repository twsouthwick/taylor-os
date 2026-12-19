using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.ServiceDefaults;
using TayOs.Services.News;
using Xunit;

namespace TayOs.NewsBrowser.Tests;

[Trait("Category", "Unit")]
public sealed class SignInWindowsTests
{
    private static readonly NewsBrowserSignInRequest Request =
        new("https://publisher.example.test/sign-in", ["https://publisher.example.test"], "publisher.example.test");

    [Fact]
    public async Task FinishingReturnsOnlyThePublishersCookiesAndClosesTheWindow()
    {
        var test = new Harness();
        test.Host.Cookies =
        [
            new("session", "synthetic-session-value", "publisher.example.test", "/", null, true, true),
            new("tracker", "synthetic-tracker-value", "ads.example.test", "/", null, true, false),
            new("sibling", "synthetic-sibling-value", "other.publisher.example.test", "/", null, true, false)
        ];
        var id = await test.Windows.StartAsync(Request, default);

        var cookies = await test.Windows.FinishAsync(id!, default);

        Assert.Equal(["session"], cookies!.Select(cookie => cookie.Name));
        Assert.True(Assert.Single(test.Host.Opened).Disposed);
        Assert.Null(await test.Windows.FinishAsync(id!, default));
    }

    [Fact]
    public async Task WindowsExpireAndAreLimited()
    {
        var test = new Harness(maxWindows: 2);
        var first = await test.Windows.StartAsync(Request, default);
        Assert.NotNull(await test.Windows.StartAsync(Request, default));
        Assert.Null(await test.Windows.StartAsync(Request, default));

        test.Time.Advance(TimeSpan.FromMinutes(15));

        Assert.All(test.Host.Opened, window => Assert.True(window.Disposed));
        Assert.Equal(0, test.Windows.Count);
        Assert.Null(await test.Windows.FinishAsync(first!, default));
    }

    [Fact]
    public async Task ConcurrentStartsReserveCapacityBeforeOpeningAndReleaseItOnFailureOrClose()
    {
        var test = new Harness(maxWindows: 2);
        var opening = new TaskCompletionSource();
        test.Host.Opening = () => opening.Task;

        var starts = Enumerable.Range(0, 3).Select(_ => test.Windows.StartAsync(Request, default)).ToArray();
        // Both slots are reserved while their windows are still opening, so the third start is refused at once.
        Assert.Null(await starts[2]);
        opening.SetResult();
        var ids = await Task.WhenAll(starts[..2]);
        Assert.All(ids, Assert.NotNull);

        test.Host.Opening = () => Task.FromException(new InvalidOperationException("synthetic launch failure"));
        Assert.True(await test.Windows.CloseAsync(ids[0]!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Windows.StartAsync(Request, default));
        test.Host.Opening = null;
        Assert.NotNull(await test.Windows.StartAsync(Request, default));
        Assert.Null(await test.Windows.StartAsync(Request, default));
    }

    [Fact]
    public async Task ClosingTheWindowEndsTheAttempt()
    {
        var test = new Harness();
        var id = await test.Windows.StartAsync(Request, default);

        Assert.Single(test.Host.Opened).Close();

        Assert.Null(await test.Windows.FinishAsync(id!, default));
    }

    internal sealed class Harness
    {
        public FakeTimeProvider Time { get; } = new();
        public FakeHost Host { get; } = new();
        public SignInWindows Windows { get; }

        public Harness(int maxWindows = 4) => Windows = new SignInWindows(Host,
            Options.Create(new NewsBrowserWorkerOptions { MaxWindows = maxWindows }), Time, NullLogger<SignInWindows>.Instance);
    }

    internal sealed class FakeHost : IBrowserHost
    {
        public List<FakeWindow> Opened { get; } = [];
        public NewsPublisherCookie[] Cookies { get; set; } = [];
        /// <summary>Runs before each window opens, so a test can hold opens in flight or make them fail.</summary>
        public Func<Task>? Opening { get; set; }

        public async Task<IBrowserWindow> OpenAsync(NewsBrowserSignInRequest request, CancellationToken ct)
        {
            if (Opening is { } opening)
            {
                await opening();
            }
            var window = new FakeWindow(Cookies);
            lock (Opened)
            {
                Opened.Add(window);
            }
            return window;
        }
    }

    internal sealed class FakeWindow(NewsPublisherCookie[] cookies) : IBrowserWindow
    {
        public bool Disposed { get; private set; }
        public event Action? Closed;
        public void Close() => Closed?.Invoke();

        public Task<IReadOnlyList<NewsPublisherCookie>> CookiesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NewsPublisherCookie>>(cookies);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

[Trait("Category", "Unit")]
public sealed class NewsBrowserEndpointTests
{
    private const string Key = "synthetic-browser-key-0123456789abcdef";

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-key")]
    public async Task RequestsWithoutTheKeyAreRejected(string? key)
    {
        await using var app = await StartAsync(Key);
        using var client = Client(app, key);

        var response = await client.PostAsJsonAsync("/sign-in", ValidRequest());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(app.Services.GetRequiredService<SignInWindowsTests.FakeHost>().Opened);
    }

    [Fact]
    public async Task AnUnsetKeyRejectsEverything()
    {
        await using var app = await StartAsync(null);
        using var client = Client(app, "");

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/sign-in", ValidRequest())).StatusCode);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.ServiceUnavailable, "Unhealthy")]
    [InlineData(Key, HttpStatusCode.OK, "Healthy")]
    public async Task AnonymousProbesCheckConfigurationWithoutOpeningAWindow(string? key, HttpStatusCode ready, string status)
    {
        await using var app = await StartAsync(key);
        using var client = Client(app, key: null);
        using var live = await client.GetAsync("/alive");
        using var health = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(ready, health.StatusCode);
        Assert.Equal(status, await health.Content.ReadAsStringAsync());
        Assert.Empty(app.Services.GetRequiredService<SignInWindowsTests.FakeHost>().Opened);
    }

    [Fact]
    public async Task StartFinishAndCancelUseTheAttemptId()
    {
        await using var app = await StartAsync(Key);
        using var client = Client(app, Key);
        var host = app.Services.GetRequiredService<SignInWindowsTests.FakeHost>();
        host.Cookies = [new("session", "synthetic-session-value", "publisher.example.test", "/", null, true, true)];

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/sign-in",
            new NewsBrowserSignInRequest("https://elsewhere.example.test/", ["https://publisher.example.test"], "publisher.example.test"))).StatusCode);
        var started = await (await client.PostAsJsonAsync("/sign-in", ValidRequest())).Content.ReadFromJsonAsync<NewsBrowserSignInStarted>();
        var finished = await client.PostAsync($"/sign-in/{started!.AttemptId}/finish", null);
        var result = await finished.Content.ReadFromJsonAsync<NewsBrowserSignInResult>();

        Assert.Equal("session", Assert.Single(result!.Cookies).Name);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/sign-in/{started.AttemptId}/finish", null)).StatusCode);
        var second = await (await client.PostAsJsonAsync("/sign-in", ValidRequest())).Content.ReadFromJsonAsync<NewsBrowserSignInStarted>();
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/sign-in/{second!.AttemptId}")).StatusCode);
        Assert.All(host.Opened, window => Assert.True(window.Disposed));
    }

    private static NewsBrowserSignInRequest ValidRequest() =>
        new("https://publisher.example.test/sign-in", ["https://publisher.example.test"], "publisher.example.test");

    private static HttpClient Client(WebApplication app, string? key)
    {
        var client = app.GetTestClient();
        if (key is not null)
        {
            client.DefaultRequestHeaders.Add(NewsBrowserWorker.KeyHeader, key);
        }
        return client;
    }

    private static async Task<WebApplication> StartAsync(string? key)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = null;
        builder.AddServiceDefaults();
        builder.Configuration["NewsBrowser:Key"] = key;
        builder.Services.AddSingleton<SignInWindowsTests.FakeHost>();
        builder.Services.AddSingleton<IBrowserHost>(services => services.GetRequiredService<SignInWindowsTests.FakeHost>());
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        builder.Services.AddNewsBrowserWorker();
        var app = builder.Build();
        app.MapDefaultEndpoints();
        app.MapNewsBrowserSignIn();
        await app.StartAsync();
        return app;
    }
}
