using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Tests.Infrastructure;

internal sealed class SyntheticAccountRow : ProviderAccountRow;

internal sealed class SyntheticAccountModel : IDbModelBuilderPlugin
{
    public const string PluginName = "synthetic_accounts";
    public string Name => PluginName;
    public string Schema => PluginName;

    public void Configure(ModelBuilder modelBuilder) => ProviderAccountRow.Configure(modelBuilder.Entity<SyntheticAccountRow>());

    public static void Register(ITayOsBuilder builder)
    {
        builder.AddDbModelPlugin<SyntheticAccountModel>();
        builder.Builder.Services.AddPostgresPluginMigrations<SyntheticAccountMigrationsContext>(PluginName,
            typeof(SyntheticAccountModel).Assembly.GetName().Name);
    }
}

internal sealed class SyntheticAccountMigrationsContext(DbContextOptions<SyntheticAccountMigrationsContext> options)
    : PluginMigrationsDbContext(options, new SyntheticAccountModel());

[DbContext(typeof(SyntheticAccountMigrationsContext))]
[Migration("20261224000000_InitialSyntheticAccounts")]
public sealed class InitialSyntheticAccounts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            CREATE SCHEMA IF NOT EXISTS synthetic_accounts;
            CREATE TABLE synthetic_accounts.accounts (
                "OwnerId" uuid NOT NULL,
                "Alias" varchar(64) NOT NULL,
                "ProviderAccountId" varchar(255) COLLATE "C" NOT NULL,
                "Revision" uuid NOT NULL,
                "ProtectedTokens" bytea NOT NULL,
                "Access" integer NOT NULL,
                PRIMARY KEY ("OwnerId", "Alias"),
                UNIQUE ("OwnerId", "ProviderAccountId"),
                FOREIGN KEY ("OwnerId", "Alias") REFERENCES public.account_connections ("OwnerId", "Alias") ON DELETE CASCADE
            );
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable("accounts", SyntheticAccountModel.PluginName);
}
