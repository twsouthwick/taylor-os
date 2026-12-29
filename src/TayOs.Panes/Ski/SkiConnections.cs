using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using TayOs.Models;
using TayOs.Mountains;
using TayOs.Services;

namespace TayOs.Components.Panes.Ski;

/// <summary>Describes the owner's saved ski resorts as Settings connections.</summary>
public sealed class SkiConnections : IConnectionGroup
{
    public string Id => SkiResortsSection.SectionId;
    public string Title => "Ski resorts";
    public string Icon => SkiPaneView.PaneIcon;
    public IReadOnlyList<ChangeTopic> ChangeTopics => [ISkiResorts.Changed, IUserProviders.Changed];
    public bool ClaimsService(IntegrationProvider provider) => provider.Capabilities.Any(capability =>
        capability == typeof(ISnowDepthFeature) || capability == typeof(IPassConditionsFeature));
    public ConnectionDetail AddAction => new("Add a ski resort",
        [new OwnedConnectionControl<SkiResortsSettingsTab>("add-ski-resort", new(ConnectionDetailKind.Add))]);
    public string AddDescription => "See snow and conditions for a resort you visit.";
    public IReadOnlyList<PaneControl> RowDetail(string itemId) =>
        [new OwnedConnectionControl<SkiResortsSettingsTab>($"resort-{itemId}", new(ConnectionDetailKind.Row, itemId))];

    // Adding searches for a place and names the resort, and a saved resort's detail holds its rename form.
    public PaneDetailPresentation Presentation(ConnectionSelection selection) => PaneDetailPresentation.TallSheet;

    public async Task<ConnectionGroupRows> ReadAsync(ITayOsUser user, PaneViewContext context, CancellationToken ct)
    {
        var resorts = await user.Features.GetRequiredFeature<ISkiSettingsInputs>().ListAsync(ct);
        return ConnectionGroupRows.Saved([.. resorts.Select(resort => new ConnectionRow(
            resort.Id.ToString(CultureInfo.InvariantCulture), resort.Name, SkiResortsSettingsTab.Subtitle(resort)))]);
    }
}
