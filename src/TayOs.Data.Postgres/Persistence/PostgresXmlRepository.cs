using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

internal sealed class PostgresXmlRepository : IXmlRepository
{
    private readonly IDbContextFactory<TayOsDbContext>? _dbContextFactory;
    private readonly IServiceScopeFactory? _scopes;

    public PostgresXmlRepository(IDbContextFactory<TayOsDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    internal PostgresXmlRepository(IServiceScopeFactory scopes) => _scopes = scopes;

    public IReadOnlyCollection<XElement> GetAllElements() => WithDatabase(db =>
    {
        return db.DataProtectionKeys
            .AsNoTracking()
            .OrderBy(key => key.FriendlyName)
            .Select(key => key.Xml)
            .AsEnumerable()
            .Select(XElement.Parse)
            .ToArray();
    });

    public void StoreElement(XElement element, string friendlyName)
    {
        var xml = element.ToString(SaveOptions.DisableFormatting);
        WithDatabase(db => db.Database.ExecuteSql(
            $"INSERT INTO data_protection_keys (\"FriendlyName\", \"Xml\") VALUES ({friendlyName}, {xml}) ON CONFLICT (\"FriendlyName\") DO NOTHING"));
    }

    private T WithDatabase<T>(Func<TayOsDbContext, T> work)
    {
        // The server shares one key ring across users and needs it even before authentication.
        using var scope = _scopes?.CreateSystemScope();
        var factory = _dbContextFactory
            ?? scope!.ServiceProvider.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
        using var db = factory.CreateDbContext();
        return work(db);
    }
}
