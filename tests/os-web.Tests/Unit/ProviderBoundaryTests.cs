using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Components.Panes;
using TayOs.Data;
using TayOs.Google;
using TayOs.Models;
using TayOs.Providers.Microsoft;
using TayOs.Rss;
using TayOs.ServiceDefaults;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class ProviderBoundaryTests
{
    private static readonly Type[] ProviderEntryPoints = [typeof(GoogleExtensions), typeof(MicrosoftExtensions), typeof(RssExtensions)];
    private static readonly Assembly[] Platform =
    [
        typeof(TayOsUser).Assembly, typeof(ITayOsBuilder).Assembly, Assembly.Load("TayOs.Application"),
        typeof(TayOsDbContext).Assembly, typeof(PaneComponent).Assembly
    ];

    [Fact]
    public void ProvidersExposeOnlyTheirBuilderEntryPointsAndReferenceNoOtherProvider()
    {
        foreach (var entryPoint in ProviderEntryPoints)
        {
            var provider = entryPoint.Assembly;
            Assert.Empty(provider.GetCustomAttributes<InternalsVisibleToAttribute>());
            // Extension blocks produce nested language metadata, not separately callable public types.
            Assert.Equal([entryPoint], provider.GetExportedTypes().Where(type => !type.Name.StartsWith('<')));
            Assert.All(provider.GetReferencedAssemblies()
                .Where(reference => reference.Name!.StartsWith("TayOs", StringComparison.Ordinal)),
                reference => Assert.Contains(reference.Name, new[] { "TayOs.Core", "TayOs.Plugins" }));
            Assert.DoesNotContain(provider.GetReferencedAssemblies(),
                reference => reference.Name!.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal));
        }

        Assert.Empty(typeof(ITayOsBuilder).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>());
        var providers = ProviderEntryPoints.Select(type => type.Assembly.GetName().Name).ToHashSet();
        foreach (var assembly in Platform)
        {
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => providers.Contains(reference.Name));
        }
    }

    [Fact]
    public void HostComposesProvidersOnlyThroughTheirTaylorOsBuilderExtensions()
    {
        using var file = File.OpenRead(typeof(DashboardHost).Assembly.Location);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        var providerAssemblies = ProviderEntryPoints.ToDictionary(type => type.Assembly.GetName().Name!, StringComparer.Ordinal);
        var builderCalls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handle in metadata.TypeReferences)
        {
            var type = metadata.GetTypeReference(handle);
            if (type.ResolutionScope.Kind != HandleKind.AssemblyReference)
                continue;
            var assembly = metadata.GetString(metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name);
            if (!providerAssemblies.TryGetValue(assembly, out var entryPoint))
                continue;

            Assert.Equal((entryPoint.Namespace, entryPoint.Name), (metadata.GetString(type.Namespace), metadata.GetString(type.Name)));
            var method = Assert.Single(entryPoint.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly));
            Assert.Equal(typeof(ITayOsBuilder), Assert.Single(method.GetParameters()).ParameterType);
            Assert.Equal(typeof(ITayOsBuilder), method.ReturnType);
            foreach (var member in metadata.MemberReferences.Select(metadata.GetMemberReference).Where(member => member.Parent == handle))
            {
                var name = metadata.GetString(member.Name);
                Assert.Equal(method.Name, name);
                builderCalls.Add(assembly);
            }
        }

        Assert.Equal(providerAssemblies.Keys.Order(StringComparer.Ordinal), builderCalls.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(typeof(DashboardHost).Assembly.GetReferencedAssemblies(), reference => reference.Name is { } name
            && (name.StartsWith("Microsoft.Graph", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.Kiota", StringComparison.Ordinal)
                || name.StartsWith("Google.Apis", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task RegisteredMigrationsMatchTheirModelsAndPluginEntitiesStayOutOfPlatformSets()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        DashboardHost.RegisterProviders(builder.TayOs);
        builder.Services.AddLogging().AddSingleton<IDatabaseProvider, PostgresDatabaseProvider>();
        builder.Services.AddDbContextFactory<TayOsDbContext>((services, options) => options
            .UseNpgsql("Host=127.0.0.1;Database=unused", npgsql => npgsql.UseVector())
            .UseModelPlugins(services.GetServices<IDbModelBuilderPlugin>()));
        await using var services = builder.Services.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        await using var platform = await services.GetRequiredService<IDbContextFactory<TayOsDbContext>>().CreateDbContextAsync();

        Assert.False(platform.Database.HasPendingModelChanges(), "Add a platform migration in TayOs.Data.");
        var modelPlugins = services.GetServices<IDbModelBuilderPlugin>().ToDictionary(plugin => plugin.Name, StringComparer.Ordinal);
        var migrations = scope.ServiceProvider.GetServices<IDatabaseMigration>().ToArray();
        Assert.Equal(modelPlugins.Keys.Order(StringComparer.Ordinal), migrations.Select(migration => migration.Name).Order(StringComparer.Ordinal));
        Assert.Contains("rss", modelPlugins.Keys);
        foreach (var migration in migrations)
        {
            await using var context = await migration.CreateContextAsync(default);
            var assembly = context.GetService<IMigrationsAssembly>();
            Assert.Equal(modelPlugins[migration.Name].GetType().Assembly, assembly.Assembly);
            Assert.False(context.Database.HasPendingModelChanges(), $"Add a migration in {assembly.Assembly.GetName().Name}.");
            Assert.NotEmpty(assembly.Migrations);
            if (migration.Name == "rss")
                Assert.Contains("20261220010653_InitialCreate", assembly.Migrations.Keys);
        }

        var platformSets = typeof(TayOsDbContext).GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Select(property => property.PropertyType)
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(DbSet<>))
            .Select(type => type.GenericTypeArguments[0]).ToHashSet();
        foreach (var entity in platform.GetService<IDesignTimeModel>().Model.GetEntityTypes().Where(type => type.PluginName() is not null))
        {
            Assert.DoesNotContain(entity.ClrType, platformSets);
            Assert.True(entity.IsTableExcludedFromMigrations(), $"{entity.Name} must be migrated by its plugin.");
        }
    }

    [Fact]
    public void MigrationsAndSnapshotsLiveInTheAssemblyThatOwnsTheirContext()
    {
        var assemblies = Platform.Concat(ProviderEntryPoints.Select(type => type.Assembly))
            .Append(typeof(DashboardHost).Assembly).Append(typeof(ServiceDefaultsExtensions).Assembly);
        foreach (var type in assemblies.SelectMany(assembly => assembly.GetTypes())
            .Where(type => !type.IsAbstract && (type.IsSubclassOf(typeof(Migration)) || type.IsSubclassOf(typeof(ModelSnapshot)))))
        {
            var context = Assert.IsType<DbContextAttribute>(type.GetCustomAttribute<DbContextAttribute>()).ContextType;
            if (context.IsGenericType && context.GetGenericTypeDefinition() == typeof(PluginMigrationsDbContext<>))
                Assert.Equal(context.GenericTypeArguments[0].Assembly, type.Assembly);
            else
                Assert.Equal((typeof(TayOsDbContext), typeof(TayOsDbContext).Assembly), (context, type.Assembly));
        }
    }

    [Fact]
    public void OnlyTheHostUsesAspNetOAuthAndOnlyTheStartupMigratorAppliesMigrations()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "taylor-os.slnx")))
            root = root.Parent ?? throw new InvalidOperationException("The Taylor OS source checkout could not be found.");

        const string migratorPath = "src/TayOs.Data/Persistence/DatabaseMigrator.cs";
        var violations = new List<string>();
        foreach (var directory in new[] { "src", "tests" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root.FullName, directory), "*.cs", SearchOption.AllDirectories))
            {
                var path = Path.GetRelativePath(root.FullName, file).Replace('\\', '/');
                if (path.Split('/').Any(part => part is "bin" or "obj"))
                    continue;

                var text = File.ReadAllText(file);
                if (directory == "src" && !path.StartsWith("src/os-web/", StringComparison.Ordinal)
                    && Regex.IsMatch(text, @"\bMicrosoft\.AspNetCore\.Authentication\.OAuth\b|\.\s*AddOAuth\b"))
                    violations.Add($"{path} uses the host's ASP.NET Core OAuth API.");

                var migrationCalls = Regex.Matches(text, @"\.\s*(Migrate(?:Async)?|EnsureCreated(?:Async)?)\s*\(");
                if (path == migratorPath)
                {
                    Assert.Equal("MigrateAsync", Assert.Single(migrationCalls).Groups[1].Value);
                }
                else if (migrationCalls.Count != 0)
                {
                    violations.Add($"{path} bypasses DatabaseMigrator.");
                }
            }
        }
        Assert.Empty(violations);
    }
}
