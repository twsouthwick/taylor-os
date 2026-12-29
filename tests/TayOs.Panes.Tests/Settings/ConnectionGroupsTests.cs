using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Settings;

[Trait("Category", "Unit")]
public sealed class ConnectionGroupsTests
{
    [Fact]
    public async Task AggregatesOnlyAttentionInRegistrationAndRowOrderAndKeepsOwnerActions()
    {
        var attention = new ConnectionAttention("Reconnect", "Access expired.");
        var firstRows = ConnectionGroupRows.Saved([new("2", "Second ID", "Subtitle", attention), new("1", "First ID", "Subtitle")]);
        var secondRows = ConnectionGroupRows.Saved([new("2", "Same ID, different group", "Subtitle", attention)]);
        var added = false;
        var groupDetail = new ConnectionDetail("Group settings", [new PaneTextControl("settings", PaneRegion.Detail, "Preferences")]);
        var add = new ConnectionDetail("Add first", [new PaneButtonControl("add", PaneRegion.Detail,
            new("Add", EventCallback.Factory.Create(this, () => { added = true; })))]);
        var user = Substitute.For<ITayOsUser>();
        var context = new PaneViewContext([], null, default, default);
        IConnectionGroup Group(string id, ConnectionGroupRows rows)
        {
            var group = Substitute.For<IConnectionGroup>();
            group.Id.Returns(id);
            group.ReadAsync(user, context, CancellationToken.None).Returns(rows);
            return group;
        }

        var first = Group("z-first", firstRows);
        first.AddAction.Returns(add);
        first.GroupDetail.Returns(groupDetail);
        var second = Group("a-second", secondRows);
        var empty = Group("empty", ConnectionGroupRows.Saved([]));
        using var services = new ServiceCollection().AddSingleton(first).AddSingleton(second).AddSingleton(empty)
            .AddScoped<ConnectionGroups>().BuildServiceProvider();
        using var scope = services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<ConnectionGroups>();
        var content = new List<(string GroupId, ConnectionGroupRows Content)>();
        foreach (var group in catalog.InOrder)
            content.Add((group.Id, await group.ReadAsync(user, context, CancellationToken.None)));

        Assert.Equal(["z-first", "a-second", "empty"], content.Select(entry => entry.GroupId));
        Assert.Equal(["2", "1"], content[0].Content.Rows.Select(row => row.Id));
        Assert.Equal(["2 saved", "1 saved", "None yet"], content.Select(entry => entry.Content.CountLabel));
        Assert.Equal([("z-first", firstRows.Rows[0]), ("a-second", secondRows.Rows[0])], ConnectionGroups.Attention(content));
        Assert.Same(groupDetail, catalog.InOrder[0].GroupDetail);
        var registeredAdd = Assert.IsType<ConnectionDetail>(catalog.InOrder[0].AddAction);
        await Assert.IsType<PaneButtonControl>(Assert.Single(registeredAdd.Controls)).Button.Click.InvokeAsync();
        Assert.True(added);
    }
}
