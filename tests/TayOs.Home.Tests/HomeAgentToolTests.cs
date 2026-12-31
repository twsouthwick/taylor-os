using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Home.Tests;

[Trait("Category", "Unit")]
public sealed class HomeAgentToolTests
{
    private const string Alias = "house";
    private const string ToolId = "tayos.home.states";
    private static readonly DateTimeOffset Changed = HomeTestHost.Now.AddMinutes(-5);

    [Theory]
    [InlineData(null, 5)]
    [InlineData(10, 10)]
    public async Task TheToolCapsProviderReadsAndReportsHowManySavedMatchesWereNotChecked(int? limit, int count)
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        var ids = Enumerable.Range(0, 12).Select(index => $"sensor.device_{index:00}").ToArray();
        var name = new string('映', 100);
        var area = new string('映', 60);
        var state = new string('映', 120);
        foreach (var id in ids.Reverse())
            await SaveAsync(host, owner, id, name, new(HomeReadingKind.Value, state, LastChanged: Changed), area: area);
        var resource = await SelectAsync(owner);

        // Act
        var result = await ReadAsync(owner, resource, new { limit });

        // Assert
        Assert.Equal(ids.Take(count), host.Server.Reads);
        Assert.Equal(ids.Length - count, result.GetProperty("omitted").GetInt32());
        Assert.Equal(count, Items(result).Length);
        Assert.All(Items(result), item =>
        {
            Assert.Equal(["name", "area", "state", "lastChanged"], item.EnumerateObject().Select(property => property.Name));
            Assert.Equal(name, item.GetProperty("name").GetString());
            Assert.Equal(area, item.GetProperty("area").GetString());
            Assert.Equal(state[..64], item.GetProperty("state").GetString());
            Assert.Equal(Changed, item.GetProperty("lastChanged").GetDateTimeOffset());
        });
        Assert.True(Encoding.UTF8.GetByteCount(result.GetRawText()) <= 16 * 1024);
    }

    [Fact]
    public async Task TheToolMatchesOnlySavedDevicesOnTheSelectedAccountAndTreatsTextAsUntrusted()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await host.OpenAsync(Alias, "cabin");
        await SaveAsync(host, owner, "sensor.coffee", "Coffee", new(HomeReadingKind.Value, "82"));
        await SaveAsync(host, owner, "sensor.side", "Side\u202e \"door\"", new(HomeReadingKind.Value, "50\n", "%\u0007", Changed),
            area: "Mudroom");
        await SaveAsync(host, owner, "binary_sensor.cabin_door", "Cabin door", new(HomeReadingKind.Value, "off"), alias: "cabin");
        host.Server.Readings["binary_sensor.unsaved_door"] = new(HomeReadingKind.Value, "on");
        var resource = await SelectAsync(owner);

        // Act
        var result = await ReadAsync(owner, resource, new { query = "  DOOR " });

        // Assert
        Assert.Equal(["sensor.side"], host.Server.Reads);
        Assert.Equal(0, result.GetProperty("omitted").GetInt32());
        var item = Assert.Single(Items(result));
        Assert.Equal("Side \"door\"", item.GetProperty("name").GetString());
        Assert.Equal("Mudroom", item.GetProperty("area").GetString());
        Assert.Equal("50 %", item.GetProperty("state").GetString());
        Assert.Equal(Changed, item.GetProperty("lastChanged").GetDateTimeOffset());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeitherAgentModeDisclosesSavedOrNewlySensitiveDevices(bool preRead)
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        await SaveAsync(host, owner, "camera.porch", "Private camera", new(HomeReadingKind.Value, "streaming"),
            HomeEntitySensitivity.Camera);
        await SaveAsync(host, owner, "person.alex", "Private person", new(HomeReadingKind.Home), HomeEntitySensitivity.Presence);
        await SaveAsync(host, owner, "binary_sensor.office", "Private office", HomeEntityReading.Unavailable with
        {
            Sensitivity = HomeEntitySensitivity.Presence
        }, area: "Private area");
        await SaveAsync(host, owner, "binary_sensor.door", "Front door", new(HomeReadingKind.Value, "on", LastChanged: Changed),
            area: "Hall");
        var resource = await SelectAsync(owner);

        // Act
        var result = preRead
            ? JsonSerializer.SerializeToElement(await BriefingAsync(owner, resource))
            : await ReadAsync(owner, resource, new { limit = 2 });

        // Assert
        Assert.Equal(["binary_sensor.door", "binary_sensor.office"], host.Server.Reads);
        if (!preRead)
            Assert.Equal(0, result.GetProperty("omitted").GetInt32());
        var item = Assert.Single(preRead ? result.EnumerateArray().ToArray() : Items(result));
        Assert.Contains("Front door", item.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("Hall", item.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("Private", item.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APreReadUsesFiveLiveExcerptsAndNotesTheUncheckedMatches()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        var ids = Enumerable.Range(0, 7).Select(index => $"sensor.device_{index}").ToArray();
        foreach (var id in ids)
            await SaveAsync(host, owner, id, "Battery", new(HomeReadingKind.Value, "12", "%", Changed), area: "Hall");
        var resource = await SelectAsync(owner);

        // Act
        var items = await BriefingAsync(owner, resource);

        // Assert
        Assert.Equal(ids.Take(5), host.Server.Reads);
        Assert.Equal(ids.Take(5), items.Select(item => item.Excerpt.Reference));
        Assert.Equal("Partial sample. Unchecked saved matches: 2. Area: Hall. State: 12 %.", items[0].Excerpt.Excerpt);
        Assert.All(items.Skip(1), item => Assert.Equal("Area: Hall. State: 12 %.", item.Excerpt.Excerpt));
        Assert.All(items, item =>
        {
            Assert.Equal("Battery", item.Excerpt.Title);
            Assert.Equal(Changed, item.Excerpt.Timestamp);
            Assert.Null(item.Link);
        });
    }

    [Fact]
    public async Task APreReadWithNoShareableReadingsOnlyReportsPartialCoverage()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        var ids = Enumerable.Range(0, 6).Select(index => $"binary_sensor.sensitive_{index}").ToArray();
        foreach (var id in ids)
            await SaveAsync(host, owner, id, "Private device", HomeEntityReading.Unavailable with
            {
                Sensitivity = HomeEntitySensitivity.Presence
            });
        var resource = await SelectAsync(owner);

        // Act
        var items = await BriefingAsync(owner, resource);

        // Assert
        Assert.Equal(ids.Take(5), host.Server.Reads);
        var item = Assert.Single(items);
        Assert.Equal("Home status coverage", item.Excerpt.Title);
        Assert.Equal("Partial sample. Unchecked saved matches: 1.", item.Excerpt.Excerpt);
        Assert.Null(item.Link);
    }

    [Fact]
    public async Task AddingHomeTwiceRegistersOneStatesTool()
    {
        // Arrange
        await using var host = new TayOsTestHost();

        // Act
        var services = host.Configure(builder => builder.AddHome().AddHome()).Services;

        // Assert
        Assert.Single(services.GetKeyedServices<AgentToolRegistration>(ToolId));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EitherAgentModeStopsBeforeReadingARevokedOrModelDeniedGrant(bool preRead, bool revoked)
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        await SaveAsync(host, owner, "binary_sensor.door", "Front door", new(HomeReadingKind.Value, "on"));
        var resource = await SelectAsync(owner);
        if (revoked)
            owner.Revoke(Alias);
        else
            owner.User.Account(Alias)!.Features.Set(new AccountDataUse(ModelUse.Never));

        // Act
        Func<Task> read = () => preRead ? BriefingAsync(owner, resource) : ReadAsync(owner, resource, new { });

        // Assert
        await Assert.ThrowsAsync<AgentToolAccessException>(read);
        Assert.Empty(host.Server.Reads);
    }

    [Fact]
    public async Task ADeviceRemovedDuringAReadDoesNotReachTheToolResult()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        await SaveAsync(host, owner, "binary_sensor.door", "Front door", new(HomeReadingKind.Value, "on"));
        var resource = await SelectAsync(owner);
        host.Server.BeforeReadAsync = (id, ct) => owner.Home.RemoveAsync(Alias, id, ct);

        // Act
        var result = await ReadAsync(owner, resource, new { });

        // Assert
        Assert.Equal(["binary_sensor.door"], host.Server.Reads);
        Assert.Empty(Items(result));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(11, null)]
    [InlineData(1, "x")]
    [InlineData(1, "door\n")]
    public async Task InvalidArgumentsAreRejectedBeforeProviderIo(int limit, string? query)
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await host.OpenAsync(Alias);
        await SaveAsync(host, owner, "binary_sensor.door", "Front door", new(HomeReadingKind.Value, "on"));
        var resource = await SelectAsync(owner);

        // Act
        var read = () => ReadAsync(owner, resource, new { limit, query });

        // Assert
        await Assert.ThrowsAsync<AgentToolContractException>(read);
        Assert.Empty(host.Server.Reads);
    }

    private static async Task SaveAsync(HomeTestHost host, HomeTestHost.Owner owner, string id, string name,
        HomeEntityReading reading, HomeEntitySensitivity sensitivity = HomeEntitySensitivity.None, string? area = null, string alias = Alias)
    {
        host.Server.Entities.Add(new(id, name, id.Split('.')[0], sensitivity));
        host.Server.Readings.Add(id, reading);
        Assert.Equal(HomeAddResult.Added, await owner.Home.AddAsync(alias, id, sensitivity != HomeEntitySensitivity.None, default));
        if (area is not null)
        {
            var account = Assert.Single(await owner.Store.ReadAccountsAsync(default), value => value.Alias == alias);
            await owner.Store.RecordAreasAsync(alias, account.Revision, new(owner.User.Id, Guid.NewGuid(), Guid.NewGuid()),
                new Dictionary<string, string?> { [id] = area }, HomeTestHost.Now, default);
        }
    }

    private static async Task<AgentAccountResource<IHomeStateReader>> SelectAsync(HomeTestHost.Owner owner)
    {
        var scope = Assert.IsAssignableFrom<AgentToolScopeProvider<AgentAccountResource<IHomeStateReader>>>(
            owner.User.GetAgentToolScope(typeof(AgentAccountResource<IHomeStateReader>)));
        var grant = await scope.ResolveAsync(owner.User.Id, Alias, default);
        return Assert.IsType<AgentAccountResource<IHomeStateReader>>(grant?.Resource);
    }

    private static Task<JsonElement> ReadAsync(HomeTestHost.Owner owner, AgentAccountResource<IHomeStateReader> resource,
        object arguments) => Registration(owner).ReadAsync(Handlers(owner), owner.User, resource,
            JsonSerializer.SerializeToElement(arguments), default);

    private static Task<AgentReadItem[]> BriefingAsync(HomeTestHost.Owner owner, AgentAccountResource<IHomeStateReader> resource) =>
        Registration(owner).ReadBriefingAsync(Handlers(owner), owner.User, resource, default);

    private static AgentToolRegistration Registration(HomeTestHost.Owner owner) =>
        owner.Services.GetRequiredKeyedService<AgentToolRegistration>(ToolId);

    private static IAgentToolHandlerResolver Handlers(HomeTestHost.Owner owner) =>
        owner.Services.GetRequiredService<IAgentToolHandlerResolver>();

    private static JsonElement[] Items(JsonElement result) => [.. result.GetProperty("untrustedSourceItems").EnumerateArray()];
}
