using System.Net;
using System.Text;
using AngleSharp.Html.Parser;
using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Data;
using TayOs.Jobs;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class CredentialAccountFlowTests(PostgresFixture postgres)
{
    private const string ProviderId = "synthetic-server";
    private const string Connect = "/auth/accounts/credentials/" + ProviderId + "/connect";
    private const string Address = "https://calendar.example.test/private/embedded-secret";
    private const string OldSecret = "old-synthetic-secret";
    private const string NewSecret = "new-synthetic-secret";

    [PostgresFact]
    public async Task CredentialPostVerifiesProtectsFiltersRenewsAndDisconnectsInTheOwnerScope()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory([new CredentialModel()]);
        var contexts = new OwnerContexts(factory);
        await using (var db = await factory.CreateDbContextAsync())
            await CreateCredentialTableAsync(db);

        var clock = new FakeTimeProvider();
        var users = new AppUserStore(factory, clock);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var server = new FakeTransport();
        await using var host = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), clock, configure: tayOs =>
        {
            tayOs.AddCredentialAccountProvider<FakeProvider, CredentialRow>(FakeProvider.ServerKind, FakeProvider.Fields)
                .AddCredentialAccountAccess(ProviderId, ConnectedAccountAccess.CalendarRead, typeof(CalendarProbe))
                .AddCredentialAccountAccess(ProviderId, ConnectedAccountAccess.TasksRead, typeof(TasksProbe))
                .AddFeatureProvider<IAccountFeatureContext, FakeLink>()
                .AddJobStateStore().AddUserFeatures().AddAccountFeatures().AddAccountBindingClients();
            tayOs.Builder.Services.AddSingleton(factory);
            tayOs.Builder.Services.AddSingleton<ProtectedJobData>();
            tayOs.Builder.Services.AddOwnerChanges();
            tayOs.Builder.Services.AddHttpClient(CredentialAccountHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => server);
        }, optIn: false);
        using var aliceBrowser = await host.SignInAsync(alice);
        using var bobBrowser = await host.SignInAsync(bob);
        await using var scope = await host.Services.OpenUserAsync(alice);
        var user = scope;
        var store = user.AccountStore(ProviderId);

        using (var denied = await PostAsync(aliceBrowser, Connect, Address, OldSecret, antiforgery: false))
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        await AssertOutcomeAsync(aliceBrowser, Connect, "https://127.0.0.1/hidden", OldSecret, "credential-invalid");
        Assert.Equal(0, server.Requests);
        await AssertOutcomeAsync(aliceBrowser, Connect, Address, "rejected", "credential-verification-failed");
        Assert.Empty(await store.LoadAllAsync(default));
        Assert.Equal(1, server.Requests);

        await AssertOutcomeAsync(aliceBrowser, Connect, "webcal" + Address["https".Length..], OldSecret, "connected");
        var original = Assert.Single(await store.LoadAllAsync(default));
        Assert.Equal(ConnectedAccountAccess.CalendarRead, original.Access);
        Assert.Equal("https://calendar.example.test", original.DisplayName);
        Assert.Equal(OldSecret, original.Credential!.Authorization?.Split(' ')[1]);
        Assert.Throws<InvalidOperationException>(() => original.Tokens);
        await using (var db = await contexts.CreateDbContextAsync(alice))
        {
            var row = await db.Set<CredentialRow>().SingleAsync();
            Assert.DoesNotContain(OldSecret, Encoding.UTF8.GetString(row.ProtectedCredential));
            Assert.DoesNotContain("embedded-secret", Encoding.UTF8.GetString(row.ProtectedCredential));
        }

        var alias = original.ConnectionId;
        var account = Assert.Single(await user.ReadAccountsAsync(default));
        var probe = Assert.IsType<CalendarProbe>(account.Features.Get<CalendarProbe>());
        Assert.Null(account.Features.Get<TasksProbe>());
        Assert.Equal("verified", await probe.ReadAsync());
        var reconnect = $"/auth/accounts/credentials/{ProviderId}/reconnect/{alias}";
        var remove = $"/auth/accounts/remove/{alias}";
        using (var denied = await PostAsync(bobBrowser, reconnect, Address, NewSecret))
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using (var denied = await bobBrowser.PostAsync(remove))
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        server.RejectOld = true;
        var rejected = await Assert.ThrowsAsync<AccountProviderException>(probe.ReadAsync);
        Assert.Equal(AccountProviderFailure.ReconnectRequired, rejected.Failure);
        Assert.NotNull((await user.ReadAccountAsync(alias, default))!.Features.Get<AccountCredentialUpdateRequired>());
        Assert.True((await store.GetGrantAsync(alias, default))!.CredentialRejected);
        await AssertOutcomeAsync(aliceBrowser, reconnect, Address, NewSecret, "credential-updated", displayName: "School calendar");
        var renewed = (await store.GetGrantAsync(alias, default))!;
        Assert.Equal("School calendar", renewed.DisplayName);
        Assert.NotEqual(original.Revision, renewed.Revision);
        await user.CredentialAccountStore(ProviderId)
            .MarkCredentialRejectedAsync(alias, original.Revision, default);
        Assert.False((await store.GetGrantAsync(alias, default))!.CredentialRejected);
        account = (await user.ReadAccountAsync(alias, default))!;
        Assert.Null(account.Features.Get<AccountCredentialUpdateRequired>());
        Assert.Equal("verified", await account.Features.Get<CalendarProbe>()!.ReadAsync());
        Assert.Equal(AccountGrantBindingStatus.RevisionChanged, (await user.BindAccountAsync(alias, original.Revision, default)).Status);

        using var removed = await aliceBrowser.PostAsync(remove);
        Assert.Equal("/connections/accounts?accounts=removed-credential", removed.Headers.Location?.OriginalString);
        Assert.Empty(await user.ReadAccountsAsync(default));
        Assert.Empty(await store.LoadAllAsync(default));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfirmingAVerifiedCredentialSavesOnlyTheExchangedKey()
    {
        // Arrange
        var factory = new InMemoryContexts(new CredentialModel());
        var clock = new FakeTimeProvider();
        var userId = await new AppUserStore(factory, clock).ResolveAsync("https://login.example.test", "alice", null, default);
        using var transport = new ResponseTransport(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => new(HttpStatusCode.OK) { Content = new StringContent(NewSecret) },
            "/access-token" => new(HttpStatusCode.OK) { Content = new StringContent("short-lived-token") },
            _ => new(request.Headers.Authorization?.Parameter == "short-lived-token" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
        });
        await using var host = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), clock, configure: tayOs =>
        {
            tayOs.AddCredentialAccountProvider<ExchangingProvider, CredentialRow>(FakeProvider.ServerKind, FakeProvider.Fields)
                .AddCredentialAccountAccess(ProviderId, ConnectedAccountAccess.CalendarRead, typeof(CalendarProbe))
                .AddFeatureProvider<IAccountFeatureContext, FakeLink>()
                .AddJobStateStore().AddUserFeatures().AddAccountFeatures().AddAccountBindingClients();
            tayOs.Builder.Services.AddSingleton<IDbContextFactory<TayOsDbContext>>(factory);
            tayOs.Builder.Services.AddSingleton<ProtectedJobData>();
            tayOs.Builder.Services.AddOwnerChanges();
            tayOs.Builder.Services.AddHttpClient(CredentialAccountHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => transport);
        }, optIn: false);
        using var browser = await host.SignInAsync(userId);
        await using var user = await host.Services.OpenUserAsync(userId);
        var store = user.AccountStore(ProviderId);
        using var warning = await PostAsync(browser, Connect, Address, OldSecret);
        var html = await warning.Content.ReadAsStringAsync();
        var page = new HtmlParser().ParseDocument(html);
        var fields = page.QuerySelectorAll("input").Select(input =>
            KeyValuePair.Create(input.GetAttribute("name")!, input.GetAttribute("value")!)).ToArray();
        Assert.Empty(await store.LoadAllAsync(default));

        // Act
        using var confirmed = await browser.SendAsync(HttpMethod.Post, Connect, new FormUrlEncodedContent(fields));

        // Assert
        Assert.Equal(HttpStatusCode.OK, warning.StatusCode);
        Assert.Contains("Check the requested permissions.", html);
        Assert.DoesNotContain(OldSecret, html);
        Assert.DoesNotContain(NewSecret, html);
        Assert.DoesNotContain(Address, html);
        Assert.Equal("/connections/accounts?accounts=connected", confirmed.Headers.Location?.OriginalString);
        var grant = Assert.Single(await store.LoadAllAsync(default));
        Assert.Equal($"Bearer {NewSecret}", grant.Credential?.Authorization);
        var account = Assert.Single(await user.ReadAccountsAsync(default));
        Assert.Equal(2, account.Features.Get<AccountKeyCredential>()?.DaysRemaining);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FormDisplaysProviderFieldsWithoutSavedValues()
    {
        using var bunit = new BunitContext();
        var provider = new AccountProvider("Synthetic server", Connect, [new(ConnectedAccountAccess.CalendarRead, [])], [])
        {
            CredentialFields = FakeProvider.Fields
        };
        var form = bunit.Render<AccountAccessChooser>(parameters => parameters
            .Add(component => component.Provider, provider).Add(component => component.Action, Connect)
            .Add(component => component.Initial, ConnectedAccountAccess.CalendarRead));
        var address = form.Find("input[name='credential.address']");
        var password = form.Find("input[name='credential.password']");
        Assert.Equal("url", address.GetAttribute("type"));
        Assert.Equal("password", password.GetAttribute("type"));
        Assert.Null(address.GetAttribute("value"));
        Assert.Null(password.GetAttribute("value"));
        Assert.Equal("Use an app-specific password.", form.Find($"#{password.GetAttribute("aria-describedby")}").TextContent);
        Assert.Null(address.GetAttribute("aria-describedby"));
        Assert.Null(form.Find("input[name='displayName']").GetAttribute("value"));
        Assert.Equal("Verify and update", form.Find("button[type='submit']").TextContent);
    }

    [Theory]
    [InlineData("https://169.254.169.254/")]
    [InlineData("https://public.example.test/")]
    [Trait("Category", "Unit")]
    public async Task CredentialClientRechecksRedirectsAndNeverSendsAuthCrossOrigin(string redirect)
    {
        var addresses = new List<string>();
        using var transport = new ResponseTransport(request =>
        {
            addresses.Add(request.RequestUri!.AbsoluteUri);
            Assert.Equal(OldSecret, request.Headers.Authorization?.Parameter);
            Assert.Null(request.Headers.Host);
            return new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri(addresses.Count == 1 ? "/same-origin" : redirect, UriKind.RelativeOrAbsolute) }
            };
        });
        var factory = new StubHandlerFactory(transport);
        var http = new CredentialAccountHttp(factory, new FakeTimeProvider());
        using var client = http.Create(new(new Uri(Address), $"Bearer {OldSecret}"));
        using var request = new HttpRequestMessage(HttpMethod.Get, Address);
        request.Headers.Host = "other.example.test";
        var error = await Assert.ThrowsAsync<AccountProviderException>(() => client.SendAsync(request));
        Assert.Equal(AccountProviderFailure.Incomplete, error.Failure);
        Assert.Equal([Address, "https://calendar.example.test/same-origin"], addresses);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CredentialClientFollowsSameOriginPropfindRedirectsWithTheirBody()
    {
        var requests = new List<(string Method, string Path, string Body)>();
        using var transport = new ResponseTransport(request =>
        {
            requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, request.Content!.ReadAsStringAsync().Result));
            Assert.Equal(OldSecret, request.Headers.Authorization?.Parameter);
            return request.RequestUri.AbsolutePath == "/.well-known/caldav"
                ? new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri("/dav/", UriKind.Relative) } }
                : new HttpResponseMessage(HttpStatusCode.MultiStatus);
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), new FakeTimeProvider());
        using var client = http.Create(new(new Uri(Address), $"Bearer {OldSecret}"));
        using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), "/.well-known/caldav") { Content = new StringContent("<propfind/>") };
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.MultiStatus, response.StatusCode);
        Assert.Equal([("PROPFIND", "/.well-known/caldav", "<propfind/>"), ("PROPFIND", "/dav/", "<propfind/>")], requests);
        Assert.Equal("https://calendar.example.test/dav/", response.RequestMessage?.RequestUri?.AbsoluteUri);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ForbiddenResourceDoesNotRejectCredentialsForOtherReads()
    {
        using var transport = new ResponseTransport(request => new HttpResponseMessage(
            request.RequestUri!.AbsolutePath == "/forbidden" ? HttpStatusCode.Forbidden : HttpStatusCode.OK));
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), new FakeTimeProvider());
        var rejections = 0;
        using var client = http.Create(new(new Uri(Address), $"Bearer {OldSecret}"), _ =>
        {
            rejections++;
            return Task.CompletedTask;
        });
        using var denied = await client.GetAsync("/forbidden");
        using var allowed = await client.GetAsync(Address);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(0, rejections);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CredentialClientChecksBodySizeEvenWhenTheCallerOnlyWaitsForHeaders()
    {
        using var transport = new ResponseTransport(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("") { Headers = { ContentLength = CredentialAccountHttp.MaxResponseBytes + 1L } }
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), new FakeTimeProvider());
        using var client = http.Create(new(new Uri(Address)));
        var error = await Assert.ThrowsAsync<AccountProviderException>(
            () => client.GetAsync(Address, HttpCompletionOption.ResponseHeadersRead));
        Assert.Equal(AccountProviderFailure.Transient, error.Failure);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task VerificationUsesTheExchangedTokenRatherThanTheSubmittedPassword()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var provider = new ExchangingProvider(clock);
        using var transport = new ResponseTransport(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => request.Method == HttpMethod.Post && request.Content!.ReadAsStringAsync().GetAwaiter().GetResult() == OldSecret
                ? new(HttpStatusCode.OK) { Content = new StringContent(NewSecret) }
                : new(HttpStatusCode.Unauthorized),
            "/access-token" when request.Headers.Authorization?.Parameter == NewSecret =>
                new(HttpStatusCode.OK) { Content = new StringContent("short-lived-token") },
            _ => new(request.Headers.Authorization?.Parameter == "short-lived-token" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), clock);

        // Act
        var verified = await http.VerifyAsync(provider, new(new Uri(Address)), new Dictionary<string, string> { ["password"] = OldSecret },
            ConnectedAccountAccess.CalendarRead, default, _ => Task.CompletedTask);

        // Assert
        Assert.NotNull(verified);
        Assert.Equal($"Bearer {NewSecret}", verified.Value.Credential.Authorization);
        Assert.Equal(clock.GetUtcNow().AddDays(2), verified.Value.Credential.ExpiresAtUtc);
        Assert.Equal("stable-user-id", Assert.IsType<CredentialVerification.Confirm>(verified.Value.Verification).Profile.Id);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AnOverprivilegedKeyIsRefusedWithTheProvidersSafeReason()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var provider = new ExchangingProvider(clock);
        using var transport = new ResponseTransport(request => request.RequestUri!.AbsolutePath is "/token" or "/access-token"
            ? new(HttpStatusCode.OK) { Content = new StringContent(NewSecret) } : new(HttpStatusCode.Forbidden));
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), clock);

        // Act
        var verified = await http.VerifyAsync(provider, new(new Uri(Address)), new Dictionary<string, string> { ["password"] = OldSecret },
            ConnectedAccountAccess.CalendarRead, default, _ => Task.CompletedTask);

        // Assert
        Assert.NotNull(verified);
        Assert.Equal("Create a read-only key.", Assert.IsType<CredentialVerification.Refused>(verified.Value.Verification).Reason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AConfirmationCanOnlyBeUsedOnceByTheInitiatingOwnerSession()
    {
        // Arrange
        using var pending = new CredentialConfirmations(new EphemeralDataProtectionProvider(), new FakeTimeProvider());
        var binding = new CredentialConfirmations.Binding(Guid.NewGuid(), "original-session", ProviderId, Guid.NewGuid());
        var verified = new CredentialConfirmations.Verified(new("stable-user-id", "Calendar"), new(new Uri(Address), NewSecret),
            ConnectedAccountAccess.CalendarRead, new(binding.Connection!.Value.ToString("N"), Guid.NewGuid()), []);
        var ticket = Assert.IsType<string>(pending.Issue(binding, verified));

        // Act
        var wrongOwner = pending.Take(binding with { Owner = Guid.NewGuid() }, ticket);
        var wrongSession = pending.Take(binding with { Session = "other-session" }, ticket);
        var confirmed = pending.Take(binding, ticket);
        var replayed = pending.Take(binding, ticket);

        // Assert
        Assert.Null(wrongOwner);
        Assert.Null(wrongSession);
        Assert.NotNull(confirmed);
        Assert.Equal(verified.Target, confirmed.Target);
        Assert.Equal(verified.Access, confirmed.Access);
        Assert.Equal(verified.Credential, confirmed.Credential);
        Assert.Null(replayed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AConfirmationCannotBeUsedAtItsExpiry()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        using var pending = new CredentialConfirmations(new EphemeralDataProtectionProvider(), clock);
        var binding = new CredentialConfirmations.Binding(Guid.NewGuid(), "original-session", ProviderId, null);
        var ticket = Assert.IsType<string>(pending.Issue(binding, new(new("stable-user-id", "Calendar"),
            new(new Uri(Address)), ConnectedAccountAccess.CalendarRead, null, [])));
        clock.Advance(TimeSpan.FromMinutes(5));

        // Act
        var expired = pending.Take(binding, ticket);

        // Assert
        Assert.Null(expired);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AccessTokenIsReusedUntilExpiryAndRenewedWithTheSavedKey()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var exchanges = 0;
        List<string?> authorizations = [];
        using var transport = new ResponseTransport(request =>
        {
            authorizations.Add(request.Headers.Authorization?.Parameter);
            return new(HttpStatusCode.OK) { Content = new StringContent($"token-{++exchanges}") };
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), clock);
        using var tokens = new CredentialAccessTokens(http, new EphemeralDataProtectionProvider(), clock);
        var source = new ExchangingProvider(clock);
        var key = new CredentialAccessTokens.Key(Guid.NewGuid(), ProviderId, "alias", Guid.NewGuid());
        var credential = new ServerAccountCredential(new Uri(Address), $"Bearer {OldSecret}");
        Task<CredentialRequestAuthorization> ReadAsync() => tokens.GetAsync(key, source, credential, _ => Task.CompletedTask, default);

        // Act
        var first = await ReadAsync();
        clock.Advance(TimeSpan.FromHours(23));
        var reused = await ReadAsync();
        clock.Advance(TimeSpan.FromHours(1));
        var renewed = await ReadAsync();
        tokens.Remove(key, first.Generation);
        var afterLateRejection = await ReadAsync();

        // Assert
        Assert.Equal("Bearer token-1", first.Value);
        Assert.Equal(first, reused);
        Assert.Equal("Bearer token-2", renewed.Value);
        Assert.Equal(renewed, afterLateRejection);
        Assert.Equal([OldSecret, OldSecret], authorizations);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RejectedShortLivedAuthorizationDoesNotMarkTheSavedKeyRejectedOrReplayTheRequest()
    {
        // Arrange
        var requests = 0;
        var rejections = 0;
        List<Guid> invalidations = [];
        var generation = Guid.NewGuid();
        using var transport = new ResponseTransport(_ =>
        {
            requests++;
            return new(HttpStatusCode.Unauthorized);
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), new FakeTimeProvider());
        using var client = http.Create(new(new Uri(Address), $"Bearer {OldSecret}"), _ =>
        {
            rejections++;
            return Task.CompletedTask;
        }, accessToken: _ => Task.FromResult(new CredentialRequestAuthorization($"Bearer {NewSecret}", generation)),
            invalidateAccessToken: invalidations.Add);

        // Act
        var failure = await Assert.ThrowsAsync<AccountProviderException>(() => client.GetAsync(Address));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, failure.Failure);
        Assert.Equal(1, requests);
        Assert.Equal([generation], invalidations);
        Assert.Equal(0, rejections);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AClientAlreadyBoundToAnExpiredCredentialDoesNotSendAnotherRequest()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var expiry = clock.GetUtcNow().AddDays(2);
        var requests = 0;
        using var transport = new ResponseTransport(_ =>
        {
            requests++;
            return new(HttpStatusCode.OK);
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), clock);
        using var client = http.Create(new(new Uri(Address)) { ExpiresAtUtc = expiry });
        clock.Advance(TimeSpan.FromDays(2));

        // Act
        var expired = await Assert.ThrowsAsync<AccountProviderException>(() => client.GetAsync(Address));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, expired.Failure);
        Assert.Equal(0, requests);
    }

    private static async Task AssertOutcomeAsync(Browser browser, string path, string address, string secret, string outcome,
        string? displayName = null)
    {
        using var response = await PostAsync(browser, path, address, secret, displayName: displayName);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/connections/accounts?accounts={outcome}", response.Headers.Location?.OriginalString);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    private static Task<HttpResponseMessage> PostAsync(Browser browser, string path, string address, string secret,
        bool antiforgery = true, string? displayName = null) =>
        browser.SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent([
            new("access", "2"), new("credential.address", address), new("credential.password", secret),
            .. displayName is not null ? new[] { KeyValuePair.Create("displayName", displayName) } : [],
            .. antiforgery ? new[] { KeyValuePair.Create("__RequestVerificationToken", browser.Session.AntiforgeryToken) } : []
        ]));

    private static Task CreateCredentialTableAsync(DbContext db) => db.Database.ExecuteSqlRawAsync("""
        CREATE SCHEMA synthetic_credentials;
        CREATE TABLE synthetic_credentials.accounts (
            "OwnerId" uuid NOT NULL,
            "Alias" varchar(64) NOT NULL,
            "ProviderAccountId" varchar(255) COLLATE "C" NOT NULL,
            "Revision" uuid NOT NULL,
            "ProtectedCredential" bytea NOT NULL,
            "CredentialRejected" boolean NOT NULL,
            "Access" integer NOT NULL,
            PRIMARY KEY ("OwnerId", "Alias"),
            UNIQUE ("OwnerId", "ProviderAccountId"),
            FOREIGN KEY ("OwnerId", "Alias") REFERENCES public.account_connections ("OwnerId", "Alias") ON DELETE CASCADE
        );
        """);

    private sealed class InMemoryContexts(params IDbModelBuilderPlugin[] plugins) : IDbContextFactory<TayOsDbContext>
    {
        private readonly DbContextOptions<TayOsDbContext> _options = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseInMemoryDatabase($"credential-accounts-{Guid.NewGuid():N}")
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .UseModelPlugins(plugins)
            .Options;

        public TayOsDbContext CreateDbContext() => new(_options, new NoLockOperations());
    }

    private sealed class NoLockOperations : IPlatformDatabaseOperations
    {
        public IJobDatabaseOperations Jobs => throw new NotSupportedException();
        public IOwnedRowLockStore RowLocks => throw new NotSupportedException();
        public ICopilotSessionDatabaseOperations CopilotSessions => throw new NotSupportedException();
        public Task LockOwnerAsync(TayOsDbContext db, CancellationToken ct) => Task.CompletedTask;
        public bool IsUniqueViolation(DbUpdateException exception, string constraintName) => false;
        public int StoreDataProtectionKey(TayOsDbContext db, string friendlyName, string xml) => throw new NotSupportedException();
    }

    private sealed class CredentialRow : CredentialAccountRow;

    private sealed class CredentialModel : IDbModelBuilderPlugin
    {
        public string Name => Schema;
        public string Schema => "synthetic_credentials";
        public void Configure(ModelBuilder modelBuilder) => ProviderAccountRow.Configure(modelBuilder.Entity<CredentialRow>());
    }

    private sealed class FakeProvider : ICredentialAccountProvider
    {
        public static readonly AccountProviderKind ServerKind = new(ProviderId, "Synthetic server");
        public static readonly AccountCredentialField[] Fields =
            [
                new("address", "Server address", AccountCredentialFieldKind.Address),
                new("password", "Password", AccountCredentialFieldKind.Secret) { Help = "Use an app-specific password." }
            ];
        public AccountProviderKind Kind => ServerKind;

        public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields) =>
            Uri.TryCreate(fields["address"], UriKind.Absolute, out var address) ? new(address, $"Bearer {fields["password"]}") : null;

        public async Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct) =>
            await client.GetStringAsync(client.BaseAddress!, ct) == "verified"
                ? new("stable-user-id", client.BaseAddress!.GetLeftPart(UriPartial.Authority)) : null;
    }

    private sealed class ExchangingProvider(TimeProvider time) : ICredentialAccountExchange, ICredentialAccountTokenSource
    {
        public AccountProviderKind Kind => FakeProvider.ServerKind;

        public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields) => new(new Uri(Address));

        public async Task<ServerAccountCredential?> ExchangeAsync(HttpClient client, IReadOnlyDictionary<string, string> fields,
            CancellationToken ct)
        {
            using var body = new StringContent(fields["password"]);
            using var response = await client.PostAsync("/token", body, ct);
            response.EnsureSuccessStatusCode();
            return new(client.BaseAddress!, $"Bearer {await response.Content.ReadAsStringAsync(ct)}");
        }

        public Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct) =>
            throw new NotSupportedException();

        public async Task<CredentialVerification?> CheckAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct)
        {
            using var response = await client.GetAsync(client.BaseAddress!, ct);
            return response.IsSuccessStatusCode
                ? new CredentialVerification.Confirm(new("stable-user-id", "Calendar"), "Check the requested permissions.",
                    time.GetUtcNow().AddDays(2))
                : new CredentialVerification.Refused("Create a read-only key.");
        }

        public async Task<CredentialAccessToken> GetAccessTokenAsync(HttpClient client, CancellationToken ct) =>
            new($"Bearer {await client.GetStringAsync("/access-token", ct)}", time.GetUtcNow().AddDays(1));
    }

    private sealed class FakeLink : IFeatureProvider<IAccountFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.ProviderRow<CredentialRow>() is not null)
            {
                if (context.Allows(typeof(CalendarProbe)))
                    context.Host.Features.Set(new CalendarProbe(context.Http));
                // Deliberately bypass Bind so the outer grant filter has to remove this feature.
                context.Host.Features.Set(new TasksProbe());
            }
            return next();
        }
    }

    private sealed class CalendarProbe(HttpClient http)
    {
        public Task<string> ReadAsync() => http.GetStringAsync(http.BaseAddress!);
    }

    private sealed class TasksProbe;

    private sealed class StubHandlerFactory(HttpMessageHandler handler) : IHttpMessageHandlerFactory
    {
        public HttpMessageHandler CreateHandler(string name) => handler;
    }

    private sealed class ResponseTransport(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(response(request));
    }

    private sealed class FakeTransport : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public bool RejectOld { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Assert.Equal(Address, request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            var authorized = request.Headers.Authorization?.Parameter is NewSecret
                || request.Headers.Authorization?.Parameter is OldSecret && !RejectOld;
            return Task.FromResult(authorized ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("verified") }
                : new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }
    }
}
