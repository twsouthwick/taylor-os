using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Testing.Plugin;

namespace TayOs.Testing.Postgres;

public sealed class TestPluginDesignFactory : PluginMigrationsDesignFactory<TestPlugin>
{
    protected override void ConfigureProvider(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=127.0.0.1;Database=taylordb",
            postgres => postgres.MigrationsAssembly(typeof(TestPluginDesignFactory).Assembly.FullName));
}
