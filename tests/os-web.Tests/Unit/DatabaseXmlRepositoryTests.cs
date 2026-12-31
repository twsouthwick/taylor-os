using System.Data;
using System.Data.Common;
using System.Xml;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TayOs.Data;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Runs the repository against an offline Npgsql context: an interceptor suppresses the connection and answers each
/// command, so no database is opened. Persisting keys across restarts runs against PostgreSQL in
/// <c>PersistenceMigrationTests</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DatabaseXmlRepositoryTests
{
    private readonly OfflineDatabase _database = new();

    [Fact]
    public void StoredKeysAreSentAsCompactParametersAndNeverOverwritten()
    {
        // Arrange
        var key = XElement.Parse("""
            <key id="00000000-0000-0000-0000-000000000001">
              <value>synthetic</value>
            </key>
            """);
        const string friendlyName = "key-'; DROP TABLE data_protection_keys; --";

        // Act
        new DatabaseXmlRepository(_database).StoreElement(key, friendlyName);

        // Assert
        var command = Assert.Single(_database.Commands);
        Assert.DoesNotContain(friendlyName, command.Text);
        Assert.Contains("ON CONFLICT (\"FriendlyName\") DO NOTHING", command.Text);
        Assert.Equal([friendlyName, key.ToString(SaveOptions.DisableFormatting)], command.Parameters);
    }

    [Fact]
    public void SavedKeysAreParsedInFriendlyNameOrder()
    {
        // Arrange
        _database.Rows = ["<key id=\"a\"/>", "<key id=\"b\"><value>v</value></key>"];

        // Act
        var keys = new DatabaseXmlRepository(_database).GetAllElements();

        // Assert
        Assert.Equal(["a", "b"], keys.Select(key => (string?)key.Attribute("id")));
        Assert.Equal("v", keys.Last().Element("value")?.Value);
        Assert.Contains("ORDER BY", Assert.Single(_database.Commands).Text);
    }

    [Fact]
    public void ACorruptSavedKeyFailsInsteadOfBeingSkipped()
    {
        // Arrange
        _database.Rows = ["<key id=\"a\"/>", "<key"];

        // Act & Assert
        Assert.Throws<XmlException>(() => new DatabaseXmlRepository(_database).GetAllElements());
    }

    private sealed record RecordedCommand(string Text, object?[] Parameters);

    private sealed class OfflineDatabase : IDbContextFactory<TayOsDbContext>, IDbConnectionInterceptor, IDbCommandInterceptor
    {
        public List<RecordedCommand> Commands { get; } = [];

        public string[] Rows { get; set; } = [];

        public TayOsDbContext CreateDbContext() => new(new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql("Host=offline.invalid;Database=unused", npgsql => npgsql.UseVector())
            .AddInterceptors(this)
            .Options, PostgresPlatformOperations.Instance);

        public InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result) => InterceptionResult.Suppress();

        public InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Record(command);
            return InterceptionResult<int>.SuppressWithResult(1);
        }

        public InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Record(command);
            var table = new DataTable();
            table.Columns.Add("Xml", typeof(string));
            foreach (var row in Rows)
            {
                table.Rows.Add(row);
            }

            return InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader());
        }

        private void Record(DbCommand command) => Commands.Add(new(command.CommandText,
            command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value).ToArray()));
    }
}
