using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

public sealed class PostgresXmlRepository : IXmlRepository
{
    private readonly IDbContextFactory<TayOsDbContext> _dbContextFactory;

    public PostgresXmlRepository(IDbContextFactory<TayOsDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var db = _dbContextFactory.CreateDbContext();
        return db.DataProtectionKeys
            .AsNoTracking()
            .OrderBy(key => key.FriendlyName)
            .Select(key => key.Xml)
            .AsEnumerable()
            .Select(XElement.Parse)
            .ToArray();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        using var db = _dbContextFactory.CreateDbContext();
        var xml = element.ToString(SaveOptions.DisableFormatting);
        db.Database.ExecuteSqlInterpolated(
            $"INSERT INTO data_protection_keys (\"FriendlyName\", \"Xml\") VALUES ({friendlyName}, {xml}) ON CONFLICT (\"FriendlyName\") DO NOTHING");
    }
}
