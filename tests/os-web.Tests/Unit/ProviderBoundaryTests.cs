using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Agents;
using TayOs.Ai;
using TayOs.Components.Panes;
using TayOs.Data;
using TayOs.Google;
using TayOs.Jobs;
using TayOs.Models;
using TayOs.News;
using TayOs.News.Rss;
using TayOs.Providers.Microsoft;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.Today;
using TayOs.Weather;
using TayOs.Weather.Noaa;
using TayOs.Weather.OpenMeteo;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class ProviderBoundaryTests
{
    private static readonly Type[] ProviderEntryPoints =
        [typeof(GoogleExtensions), typeof(MicrosoftExtensions), typeof(RssExtensions), typeof(OpenMeteoExtensions), typeof(NoaaExtensions)];
    private static readonly Type[] WeatherProviderEntryPoints = [typeof(OpenMeteoExtensions), typeof(NoaaExtensions)];
    private static readonly Type[] ModuleEntryPoints = [typeof(MailModule), typeof(CalendarModule), typeof(WeatherModule), typeof(TodayModule)];

    // Weather providers implement these contracts, so the module exposes them alongside its entry point.
    private static readonly Type[] WeatherContracts =
    [
        typeof(WeatherLocation), typeof(SavedWeatherPlace), typeof(SaveWeatherPlaceResult), typeof(TemperatureUnit),
        typeof(IWeatherPlaces), typeof(IWeatherProvider), typeof(IRadarProvider), typeof(IAlertProvider), typeof(WeatherHttp),
        typeof(WeatherReport), typeof(CurrentWeather), typeof(WeatherForecast), typeof(HourlyForecast), typeof(DailyForecast),
        typeof(WeatherUnavailableException), typeof(RadarCoverage), typeof(RadarFrameState), typeof(RadarFrame),
        typeof(RadarReport), typeof(RadarUnavailableException), typeof(AlertCoverage), typeof(AlertSeverity),
        typeof(WeatherAlert), typeof(AlertReport), typeof(AlertsUnavailableException),
    ];
    private static readonly Assembly[] Platform =
    [
        typeof(TayOsUser).Assembly, typeof(ITayOsBuilder).Assembly,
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
            string[] allowed = WeatherProviderEntryPoints.Contains(entryPoint)
                ? ["TayOs.Core", "TayOs.Plugins", "TayOs.Weather"]
                : ["TayOs.Core", "TayOs.Plugins"];
            Assert.All(provider.GetReferencedAssemblies()
                .Where(reference => reference.Name!.StartsWith("TayOs", StringComparison.Ordinal)),
                reference => Assert.Contains(reference.Name, allowed));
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
    public void ModulesExposeOnlyTheirBuilderEntryPointsAndDependOnlyOnPlatformPrimitives()
    {
        foreach (var entryPoint in ModuleEntryPoints)
        {
            var module = entryPoint.Assembly;
            Assert.Empty(module.GetCustomAttributes<InternalsVisibleToAttribute>());
            Type[] exported = entryPoint == typeof(WeatherModule) ? [entryPoint, .. WeatherContracts] : [entryPoint];
            Assert.Equal(exported.OrderBy(type => type.FullName),
                module.GetExportedTypes().Where(type => !type.Name.StartsWith('<')).OrderBy(type => type.FullName));
            Assert.All(module.GetReferencedAssemblies().Where(reference => reference.Name!.StartsWith("TayOs", StringComparison.Ordinal)),
                reference => Assert.Contains(reference.Name, new[] { "TayOs.Core", "TayOs.Plugins" }));
        }

        var modules = ModuleEntryPoints.Select(type => type.Assembly.GetName().Name).ToHashSet();
        foreach (var assembly in Platform.Concat(ProviderEntryPoints.Select(type => type.Assembly)).Concat(ModuleEntryPoints.Select(type => type.Assembly)))
        {
            // Only weather providers may use the weather module's contracts.
            var allowed = WeatherProviderEntryPoints.Contains(ProviderEntryPoints.FirstOrDefault(type => type.Assembly == assembly))
                ? typeof(WeatherModule).Assembly.GetName().Name
                : null;
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => modules.Contains(reference.Name) && reference.Name != allowed);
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
        builder.TayOs.AddJobs().AddAI().AddAgents().AddNews()
            .AddMail().AddCalendar().AddWeather().AddToday().AddMicrosoft().AddGoogle().AddRss().AddOpenMeteo().AddNoaa();
        builder.Services.AddLogging().AddSingleton<IDatabaseProvider, PostgresDatabaseProvider>();
        builder.Services.AddDbContextFactory<TayOsDbContext>((services, options) => options
            .UseNpgsql("Host=127.0.0.1;Database=unused", npgsql => npgsql.UseVector())
            .UseModelPlugins(services.GetServices<IDbModelBuilderPlugin>()));
        await using var services = builder.Services.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        await using var platform = await services.GetRequiredService<IDbContextFactory<TayOsDbContext>>().CreateDbContextAsync();

        // The runtime model includes plugin-level annotations such as mail's pgvector extension.
        // The platform snapshot is generated from the standalone platform model.
        await using var platformMigrations = new TayOsDbContextDesignFactory().CreateDbContext([]);
        Assert.False(platformMigrations.Database.HasPendingModelChanges(), "Add a platform migration in TayOs.Data.");
        var modelPlugins = services.GetServices<IDbModelBuilderPlugin>().ToDictionary(plugin => plugin.Name, StringComparer.Ordinal);
        var migrations = scope.ServiceProvider.GetServices<IDatabaseMigration>().ToArray();
        Assert.Equal(modelPlugins.Keys.Order(StringComparer.Ordinal), migrations.Select(migration => migration.Name).Order(StringComparer.Ordinal));
        Assert.Contains("rss", modelPlugins.Keys);
        Assert.Equal(typeof(MailModule).Assembly, modelPlugins["mail"].GetType().Assembly);
        Assert.Equal(typeof(CalendarModule).Assembly, modelPlugins["calendar"].GetType().Assembly);
        Assert.Equal(typeof(WeatherModule).Assembly, modelPlugins["weather"].GetType().Assembly);
        Assert.Equal(typeof(TodayModule).Assembly, modelPlugins["today"].GetType().Assembly);
        foreach (var migration in migrations)
        {
            await using var context = await migration.CreateContextAsync(default);
            var assembly = context.GetService<IMigrationsAssembly>();
            Assert.Equal(modelPlugins[migration.Name].GetType().Assembly, assembly.Assembly);
            Assert.False(context.Database.HasPendingModelChanges(), $"Add a migration in {assembly.Assembly.GetName().Name}.");
            var baseline = assembly.Migrations.First();
            Assert.EndsWith("_InitialCreate", baseline.Key, StringComparison.Ordinal);
            var creation = assembly.CreateMigration(baseline.Value, context.Database.ProviderName!);
            var tables = creation.UpOperations.OfType<CreateTableOperation>().ToArray();
            Assert.NotEmpty(tables);
            Assert.All(tables, table => Assert.Equal(modelPlugins[migration.Name].Schema, table.Schema));
        }

        var platformSets = typeof(TayOsDbContext).GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Select(property => property.PropertyType)
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(DbSet<>))
            .Select(type => type.GenericTypeArguments[0]).ToHashSet();
        var entities = platform.GetService<IDesignTimeModel>().Model.GetEntityTypes().ToArray();
        foreach (var entity in entities.Where(type => type.PluginName() is not null))
        {
            Assert.DoesNotContain(entity.ClrType, platformSets);
            Assert.True(entity.IsTableExcludedFromMigrations(), $"{entity.Name} must be migrated by its plugin.");
        }

        var moduleTables = entities.Where(entity => entity.PluginName() is "mail" or "calendar" or "weather")
            .Select(entity => entity.GetTableName()).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var entity in entities.Where(entity => entity.PluginName() is null))
        {
            Assert.False(entity.GetSchema() is "mail" or "calendar" or "weather"
                || entity.GetTableName() is { } table && (moduleTables.Contains(table) || table.StartsWith("weather_", StringComparison.Ordinal)),
                $"{entity.Name} must be owned by its module.");
            Assert.DoesNotContain(entity.GetProperties(),
                property => property.Name is "CleanupEnabled" or "IsSelected" or "ExcludedCalendarIds" or "CalendarSyncedAt");
        }
    }

    [Fact]
    public void MigrationsAndSnapshotsLiveInTheAssemblyThatOwnsTheirContext()
    {
        var assemblies = Platform.Concat(ProviderEntryPoints.Concat(ModuleEntryPoints).Select(type => type.Assembly))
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
    public async Task PlatformDoesNotRegisterOrDeclareMailOrCalendarJobsAndTopics()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Configuration["ConnectionStrings:taylordb"] = "Host=127.0.0.1;Database=unused";
        builder.TayOs.AddPlatform();
        await using var services = builder.Services.BuildServiceProvider();

        const BindingFlags declaredStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var moduleKinds = new[] { typeof(MailJobKinds), typeof(CalendarJobKinds) }
            .SelectMany(catalog => catalog.GetProperties(declaredStatic))
            .Select(property => Assert.IsType<JobKind>(property.GetValue(null))).ToHashSet();
        Assert.DoesNotContain(services.GetServices<JobRegistration>(), registration => moduleKinds.Contains(registration.Kind));
        Assert.DoesNotContain(services.GetServices<AccountSyncSchedule>(), schedule => moduleKinds.Contains(schedule.Kind));
        Assert.DoesNotContain(typeof(JobKind).GetProperties(declaredStatic).Where(property => property.PropertyType == typeof(JobKind)),
            property => moduleKinds.Contains(Assert.IsType<JobKind>(property.GetValue(null))));

        string[] moduleTopics = [MailChangeTopics.Inbox().Name, CalendarChangeTopics.Calendar().Name];
        var platformTopics = typeof(ChangeTopic).GetMethods(declaredStatic)
            .Where(method => method.ReturnType == typeof(ChangeTopic) && method.GetParameters().All(parameter => parameter.IsOptional))
            .Select(method => Assert.IsType<ChangeTopic>(method.Invoke(null,
                method.GetParameters().Select(_ => Type.Missing).ToArray())).Name);
        Assert.DoesNotContain(platformTopics, moduleTopics.Contains);
    }

    [Fact]
    public void TheRetiredApplicationProjectDoesNotExist()
    {
        var source = Path.Combine(SourceRoot().FullName, "src");
        Assert.False(Directory.Exists(Path.Combine(source, "TayOs.Application")));
        Assert.Empty(Directory.EnumerateFiles(source, "TayOs.Application.csproj", SearchOption.AllDirectories));
    }

    [Fact]
    public void OnlyTheHostUsesAspNetOAuthAndOnlyTheStartupMigratorAppliesMigrations()
    {
        var root = SourceRoot();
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

    private static DirectoryInfo SourceRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "taylor-os.slnx")))
            root = root.Parent ?? throw new InvalidOperationException("The Taylor OS source checkout could not be found.");
        return root;
    }
}
