using TayOs.Pages;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;

namespace TayOs.Data.Tests.Unit.Pages;

/// <summary>Composes the platform's user pages through <c>AddUserPages()</c> over in-memory stores.</summary>
internal static class UserPagesHost
{
    public static readonly PageLayout Layout = new([new PageRow([new PageColumn(["sample-block"])])]);
    public static readonly PageTemplate TodayStarter = new("today", "Today", "clock", "grid") { IsStarter = true };
    public static readonly PageTemplate Newspaper = new("newspaper", "Newspaper", "paper", "newspaper") { IsStarter = true, Layout = Layout };
    public static readonly PageTemplate Later = new("later", "Later", "star", "focus");

    public static TayOsTestHost Create(InMemoryUserPageStore? pages = null, InMemoryDashboardPreferenceStore? preferences = null,
        DesignStyleCatalog? catalog = null, params PageTemplate[] templates)
    {
        var host = new TayOsTestHost()
            .With<IUserPageStore>(pages ?? new InMemoryUserPageStore())
            .With<IDashboardPreferenceStore>(preferences ?? new InMemoryDashboardPreferenceStore());
        if (catalog is not null)
            host.With(catalog);
        return host.Configure(tayOs =>
        {
            foreach (var template in templates)
                tayOs.AddPageTemplate(template);
            tayOs.AddUserPages();
        });
    }

    public static SavedPage Page(string id, int order, bool isHidden = false, string? templateId = null) =>
        new(id, $"Page {id}", "page", "grid", order, isHidden, templateId);
}
