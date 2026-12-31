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
using TayOs.Provider.GitHub;
using TayOs.Provider.Google;
using TayOs.Provider.CalDav;
using TayOs.Provider.HomeAssistant;
using TayOs.Home;
using TayOs.Provider.Ics;
using TayOs.Provider.Immich;
using TayOs.Photos;
using TayOs.Provider.Jellyfin;
using TayOs.Jobs;
using TayOs.Mail;
using TayOs.Media;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.News;
using TayOs.Provider.Rss;
using TayOs.Provider.Microsoft;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.Tasks;
using TayOs.Today;
using TayOs.Weather;
using TayOs.Provider.Noaa;
using TayOs.Provider.Nrcs;
using TayOs.Provider.OpenMeteo;
using TayOs.Provider.Ibi511;
using TayOs.Provider.Wsdot;
using TayOs.Provider.DriveBC;
using TayOs.Provider.AvalancheCanada;
using TayOs.Provider.AvalancheOrg;
using TayOs.Provider.TripCheck;
using TayOs.Traffic;
using TayOs.Mountains;
using TayOs.Provider.Test;
using TayOs.Images;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed partial class ProviderBoundaryTests
{
    private static readonly Type[] ProviderEntryPoints =
        [typeof(CalDavExtensions), typeof(GitHubExtensions), typeof(GoogleExtensions), typeof(HomeAssistantExtensions), typeof(IcsExtensions), typeof(ImmichExtensions), typeof(JellyfinExtensions), typeof(MicrosoftExtensions), typeof(RssExtensions),
            typeof(OpenMeteoExtensions), typeof(NoaaExtensions), typeof(NrcsExtensions), typeof(TestProviderExtensions), typeof(WsdotExtensions),
            typeof(DriveBCExtensions),
            typeof(AvalancheOrgExtensions), typeof(AvalancheCanadaExtensions), typeof(TripCheckExtensions), typeof(Ibi511Extensions)];
    private static readonly Type[] ModuleEntryPoints =
        [typeof(MailModule), typeof(CalendarModule), typeof(NewsModule), typeof(AgentsModule), typeof(WeatherModule), typeof(TasksModule), typeof(TodayModule),
            typeof(TrafficModule), typeof(MountainsModule), typeof(HomeModule), typeof(PhotosModule), typeof(MediaModule)];

    // Each platform service's reviewed public surface: its builder entry point, its options and the read APIs panes use.
    // The host reaches the rest of TayOs.Data's internals as its friend assembly, so Data exports only the user page
    // registration that tests compose through.
    private static readonly Dictionary<Assembly, Type[]> PlatformSurfaces = new()
    {
        [typeof(JobsModule).Assembly] = [typeof(JobsModule)],
        [typeof(AiRegistration).Assembly] =
        [
            typeof(AiRegistration), typeof(CopilotOptions), typeof(CopilotSessionOptions),
            typeof(CopilotSessionExport), typeof(CopilotSessionRedaction),
        ],
        [typeof(TayOsDbContext).Assembly] = [typeof(UserPagesRegistration)],
        [typeof(PostgresPersistence).Assembly] = [typeof(PostgresPersistence)],
    };
    private static readonly Assembly[] Platform =
    [
        typeof(TayOsUser).Assembly, typeof(ITayOsBuilder).Assembly,
        typeof(TayOsDbContext).Assembly, typeof(PaneComponent).Assembly
    ];

    [Fact]
    public void ModulesCanEnqueueJobsWithoutAccessToStorageOrLeases()
    {
        // Arrange
        var queue = typeof(TayOs.Services.IJobQueue);

        // Act
        var enqueue = Assert.Single(queue.GetMembers());

        // Assert
        Assert.Same(typeof(TayOsUser).Assembly, queue.Assembly);
        var method = Assert.IsAssignableFrom<MethodInfo>(enqueue);
        Assert.Equal(nameof(TayOs.Services.IJobQueue.EnqueueAsync), method.Name);
        Assert.Equal(typeof(Task<WorkItemProgress>), method.ReturnType);
        Assert.Equal([typeof(TabWorkRequest), typeof(bool), typeof(CancellationToken)],
            method.GetParameters().Select(parameter => parameter.ParameterType));
    }

    [Fact]
    public void ProvidersExposeOnlyTheirBuilderEntryPointsAndReferenceNoOtherProvider()
    {
        // Arrange
        var providers = ProviderEntryPoints.Select(type => type.Assembly.GetName().Name).ToHashSet();

        // Act
        var surfaces = ProviderEntryPoints.ToDictionary(entryPoint => entryPoint, entryPoint => ExportedTypes(entryPoint.Assembly).ToArray());

        // Assert
        foreach (var entryPoint in ProviderEntryPoints)
        {
            var provider = entryPoint.Assembly;
            Assert.Empty(provider.GetCustomAttributes<InternalsVisibleToAttribute>());
            Assert.Equal([entryPoint.FullName!], surfaces[entryPoint]);
            Assert.All(TaylorOsReferences(provider), reference => Assert.Contains(reference, new[] { "TayOs.Core", "TayOs.Plugins" }));
            Assert.DoesNotContain(provider.GetReferencedAssemblies(),
                reference => reference.Name!.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal));
        }

        Assert.Empty(typeof(ITayOsBuilder).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>());
        foreach (var assembly in Platform)
        {
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => providers.Contains(reference.Name));
        }
    }

    [Fact]
    public void ModulesExposeOnlyTheirBuilderEntryPointsAndDependOnlyOnPlatformPrimitives()
    {
        // Arrange
        var weatherSurface = new[] { typeof(WeatherModule).FullName!, typeof(WeatherOptions).FullName! };

        // Act
        var surfaces = ModuleEntryPoints.ToDictionary(entryPoint => entryPoint, entryPoint => ExportedTypes(entryPoint.Assembly).ToArray());

        // Assert
        foreach (var entryPoint in ModuleEntryPoints)
        {
            var module = entryPoint.Assembly;
            Assert.Empty(module.GetCustomAttributes<InternalsVisibleToAttribute>());
            Assert.Equal(entryPoint == typeof(WeatherModule)
                ? weatherSurface
                : [entryPoint.FullName!], surfaces[entryPoint]);
            Assert.All(TaylorOsReferences(module), reference => Assert.Contains(reference, new[] { "TayOs.Core", "TayOs.Plugins" }));
        }
    }

    [Fact]
    public void PlatformServicesExposeOnlyTheirReviewedSurfaceAndReferenceOnlyAllowedProjects()
    {
        // Arrange
        var postgres = typeof(PostgresPersistence).Assembly;

        // Act
        var exported = PlatformSurfaces.Keys.ToDictionary(assembly => assembly, assembly => ExportedTypes(assembly).ToArray());

        // Assert
        foreach (var (assembly, surface) in PlatformSurfaces)
        {
            Assert.Equal(surface.Select(type => type.FullName!).Order(StringComparer.Ordinal), exported[assembly]);
            string[] allowed = assembly == postgres
                ? ["TayOs.Core", "TayOs.Plugins", "TayOs.Data"]
                : ["TayOs.Core", "TayOs.Plugins"];
            Assert.All(TaylorOsReferences(assembly), reference => Assert.Contains(reference, allowed));
        }
    }

    [Fact]
    public void OnlyTheHostReferencesPlatformServicesModulesAndProviders()
    {
        // Arrange
        var implementations = PlatformSurfaces.Keys.Concat(ProviderEntryPoints.Concat(ModuleEntryPoints).Select(type => type.Assembly))
            .Select(assembly => assembly.GetName().Name!).ToHashSet(StringComparer.Ordinal);
        var shared = new[] { typeof(TayOsUser).Assembly, typeof(ITayOsBuilder).Assembly, typeof(PaneComponent).Assembly,
            typeof(ServiceDefaultsExtensions).Assembly };

        // Act
        var scanned = shared.Concat(PlatformSurfaces.Keys).Concat(ProviderEntryPoints.Concat(ModuleEntryPoints).Select(type => type.Assembly))
            .Select(assembly => (Assembly: assembly, References: assembly.GetReferencedAssemblies())).ToArray();

        // Assert
        foreach (var (assembly, references) in scanned)
        {
            Assert.DoesNotContain(references, reference =>
                implementations.Contains(reference.Name!) &&
                !(assembly == typeof(PostgresPersistence).Assembly && reference.Name == "TayOs.Data"));
            if (assembly != typeof(PostgresPersistence).Assembly)
            {
                Assert.DoesNotContain(references, reference =>
                    reference.Name!.StartsWith("Npgsql", StringComparison.Ordinal) ||
                    reference.Name!.StartsWith("Pgvector", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void HostDeclaresNoFeatureCode()
    {
        // Arrange
        Type[] featureContracts =
        [
            typeof(IJobHandler<>), typeof(IDbModelBuilderPlugin), typeof(IDatabaseMigration), typeof(IAccountProvider),
            typeof(IRetentionPolicy), typeof(IHostedService), typeof(IOwnedEntity), typeof(DbContext), typeof(Migration),
            // Dispatch resolvers belong to Plugins and Panes, not the host.
            typeof(IJobHandlerResolver), typeof(IFeatureProviderResolver), typeof(IAgentToolHandlerResolver),
            typeof(ICardActionHandlerResolver),
        ];
        var host = typeof(DashboardHost).Assembly;

        // Act
        var violations = host.GetTypes().Where(type => !type.Name.StartsWith('<'))
            .Where(type => type.Name.EndsWith("Store", StringComparison.Ordinal) || type.Name.EndsWith("Scheduler", StringComparison.Ordinal)
                || featureContracts.Any(contract => Implements(type, contract)))
            .Select(type => type.FullName).ToArray();

        // Assert
        Assert.Empty(violations);
    }

    [Fact]
    public void HostPaneFeatureFoldersHoldOnlyPaneInputAdapters()
    {
        // Arrange
        const string root = "TayOs.Components.Panes.";
        var panes = Path.Combine(SourceRoot().FullName, "src", "os-web", "Components", "Panes");

        // Act
        var folders = Directory.EnumerateDirectories(panes).Select(folder => Path.GetFileName(folder)!).ToArray();
        var entries = folders.ToDictionary(pane => pane,
            pane => Directory.EnumerateFileSystemEntries(Path.Combine(panes, pane)).Select(entry => Path.GetFileName(entry)).ToArray());
        // Each feature namespace holds its Add<Pane>PaneInputs() registration class and sealed adapters that implement
        // only the pane's input contracts from TayOs.Panes. Nested types are part of the type that declares them.
        var types = typeof(DashboardHost).Assembly.GetTypes()
            .Where(type => !type.IsNested && type.Namespace?.StartsWith(root, StringComparison.Ordinal) == true).ToArray();

        // Assert
        foreach (var pane in folders)
        {
            Assert.Equal([$"{pane}PaneInputs.cs"], entries[pane]);
        }

        Assert.Equal(folders.Order(StringComparer.Ordinal),
            types.Select(type => type.Namespace![root.Length..]).Distinct().Order(StringComparer.Ordinal));
        foreach (var type in types)
        {
            var pane = type.Namespace![root.Length..];
            Assert.False(type.IsPublic, $"{type.FullName} must be internal.");
            if (type.Name == $"{pane}PaneInputs")
            {
                Assert.True(type.IsAbstract && type.IsSealed, $"{type.FullName} must be a static registration class.");
                var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
                    .Where(method => !method.Name.StartsWith('<'));
                Assert.All(methods, method =>
                {
                    Assert.Equal($"Add{pane}PaneInputs", method.Name);
                    Assert.True(method.IsDefined(typeof(ExtensionAttribute)), $"{method.Name} must extend IServiceCollection.");
                    Assert.Equal(typeof(IServiceCollection), method.GetParameters()[0].ParameterType);
                    Assert.Equal(typeof(IServiceCollection), method.ReturnType);
                });
            }
            else
            {
                Assert.True(type.IsClass && type.IsSealed && !type.IsAbstract, $"{type.FullName} must be a sealed pane input adapter.");
                var contracts = type.GetInterfaces();
                Assert.NotEmpty(contracts);
                Assert.All(contracts, contract => Assert.Equal(typeof(PaneComponent).Assembly, contract.Assembly));
            }
        }
    }

    [Fact]
    public void HostServicesHoldOnlyHostConcerns()
    {
        // Arrange
        string[] hostConcerns =
        [
            // Sign-in, owner sessions and the current user.
            "OidcSignIn.cs", "OwnerSessions.cs", "OwnerCircuitFilter.cs", "CircuitCurrentUser.cs", "HttpCurrentUser.cs", "TayOsUserFeatures.cs",
            // Connected-account OAuth and delegated tokens.
            "ConnectedAccountOAuth.cs", "ConnectedAccountSettings.cs",
            "ConnectedAccountAccessGaps.cs", "DelegatedAccessTokens.cs", "DelegatedTokenRefresher.cs",
            // Shared cache, outbound HTTP policy, origins and composition.
            "SharedCache.cs", "ProviderHttpPolicy.cs", "DashboardOrigins.cs", "PlatformRegistration.cs",
            // Private account images: handle signing, the validated image cache and its endpoint.
            "AccountImageHandles.cs", "AccountImages.cs", "ImageMetadata.cs",
        ];
        var services = Path.Combine(SourceRoot().FullName, "src", "os-web", "Services");

        // Act
        var entries = Directory.EnumerateFileSystemEntries(services).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();

        // Assert
        Assert.Equal(hostConcerns.Order(StringComparer.Ordinal), entries);
    }

    [Fact]
    public void OnlyProvidersAndTheHostImageEndpointOpenAccountImages()
    {
        // Arrange
        // Image bytes go only from a provider's binding to the owner's browser through the host endpoint. Modules, agents,
        // AI tools, jobs and panes hold references, never the feature that opens the bytes.
        var root = SourceRoot().FullName;
        var src = Path.Combine(root, "src");
        string[] allowed =
        [
            Path.Combine("src", "TayOs.Core", "Images", "AccountImages.cs"),
            Path.Combine("src", "os-web", "Services", "AccountImages.cs"),
        ];
        var providers = Path.Combine("src", "Providers") + Path.DirectorySeparatorChar;

        // Act
        var openers = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".razor", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains(nameof(IAccountImageFeature), StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path))
            .Where(path => !allowed.Contains(path) && !path.StartsWith(providers, StringComparison.Ordinal)).ToArray();

        // Assert
        Assert.Empty(openers);
    }

    private static IEnumerable<string> ExportedTypes(Assembly assembly) =>
        // Extension blocks produce nested language metadata, not separately callable public types.
        assembly.GetExportedTypes().Where(type => !type.Name.StartsWith('<')).Select(type => type.FullName!).Order(StringComparer.Ordinal);

    private static IEnumerable<string> TaylorOsReferences(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Select(reference => reference.Name!).Where(name => name.StartsWith("TayOs", StringComparison.Ordinal));

    private static bool Implements(Type type, Type contract) =>
        contract.IsGenericTypeDefinition
            ? type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == contract)
            : contract.IsAssignableFrom(type);

    [Fact]
    public void HostComposesProvidersOnlyThroughTheirTaylorOsBuilderExtensions()
    {
        // Arrange
        using var file = File.OpenRead(typeof(DashboardHost).Assembly.Location);
        using var pe = new PEReader(file);
        var providerAssemblies = ProviderEntryPoints.ToDictionary(type => type.Assembly.GetName().Name!, StringComparer.Ordinal);
        var builderCalls = new HashSet<string>(StringComparer.Ordinal);

        // Act
        var metadata = pe.GetMetadataReader();
        var hostReferences = typeof(DashboardHost).Assembly.GetReferencedAssemblies();

        // Assert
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
        Assert.DoesNotContain(hostReferences, reference => reference.Name is { } name
            && (name.StartsWith("Microsoft.Graph", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.Kiota", StringComparison.Ordinal)
                || name.StartsWith("Google.Apis", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task RegisteredMigrationsMatchTheirModels()
    {
        // Arrange
        await using var services = AllModuleServices();
        await using var scope = services.CreateAsyncScope();
        // The runtime model includes plugin-level annotations such as mail's pgvector extension.
        // The platform snapshot is generated from the standalone platform model.
        await using var platformMigrations = new TayOsDbContextDesignFactory().CreateDbContext([]);
        var postgresAssembly = typeof(PostgresPersistence).Assembly;
        var modelPlugins = services.GetServices<IDbModelBuilderPlugin>().ToDictionary(plugin => plugin.Name, StringComparer.Ordinal);

        // Act
        var platformAssembly = platformMigrations.GetService<IMigrationsAssembly>();
        var migrations = scope.ServiceProvider.GetServices<IDatabaseMigration>().ToArray();

        // Assert
        Assert.Equal(postgresAssembly, platformAssembly.Assembly);
        Assert.NotEmpty(platformAssembly.Migrations);
        Assert.False(platformMigrations.Database.HasPendingModelChanges(), "Add a platform migration in TayOs.Data.Postgres.");
        AssertRowVersionsMatchSnapshot(platformMigrations, platformAssembly);
        Assert.Equal(modelPlugins.Keys.Order(StringComparer.Ordinal), migrations.Select(migration => migration.Name).Order(StringComparer.Ordinal));
        Assert.Contains("rss", modelPlugins.Keys);
        Assert.Equal(typeof(MailModule).Assembly, modelPlugins["mail"].GetType().Assembly);
        Assert.Equal(typeof(CalendarModule).Assembly, modelPlugins["calendar"].GetType().Assembly);
        Assert.Equal(typeof(WeatherModule).Assembly, modelPlugins["weather"].GetType().Assembly);
        Assert.Equal(typeof(TasksModule).Assembly, modelPlugins["tasks"].GetType().Assembly);
        Assert.Equal(typeof(TodayModule).Assembly, modelPlugins["today"].GetType().Assembly);
        Assert.Equal(typeof(TrafficModule).Assembly, modelPlugins["traffic"].GetType().Assembly);
        Assert.Equal(typeof(MountainsModule).Assembly, modelPlugins["mountains"].GetType().Assembly);
        foreach (var migration in migrations)
        {
            await using var context = await migration.CreateContextAsync(default);
            var assembly = context.GetService<IMigrationsAssembly>();
            Assert.Equal(postgresAssembly, assembly.Assembly);
            var options = RelationalOptionsExtension.Extract(context.GetService<IDbContextOptions>());
            Assert.Equal($"__ef_migrations_{migration.Name}", options.MigrationsHistoryTableName);
            Assert.Equal(modelPlugins[migration.Name].Schema, options.MigrationsHistoryTableSchema);
            Assert.False(context.Database.HasPendingModelChanges(), $"Add a migration in {assembly.Assembly.GetName().Name}.");
            AssertRowVersionsMatchSnapshot(context, assembly);
            var baseline = assembly.Migrations.First();
            Assert.EndsWith("_InitialCreate", baseline.Key, StringComparison.Ordinal);
            var creation = assembly.CreateMigration(baseline.Value, context.Database.ProviderName!);
            var tables = creation.UpOperations.OfType<CreateTableOperation>().ToArray();
            Assert.NotEmpty(tables);
            Assert.All(tables, table => Assert.Equal(modelPlugins[migration.Name].Schema, table.Schema));
        }
    }

    [Fact]
    public async Task PluginEntitiesStayOutOfPlatformSetsAndTables()
    {
        // Arrange
        await using var services = AllModuleServices();
        await using var platform = await services.GetRequiredService<IDbContextFactory<TayOsDbContext>>().CreateDbContextAsync();
        var platformSets = typeof(TayOsDbContext).GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Select(property => property.PropertyType)
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(DbSet<>))
            .Select(type => type.GenericTypeArguments[0]).ToHashSet();

        // Act
        var entities = platform.GetService<IDesignTimeModel>().Model.GetEntityTypes().ToArray();

        // Assert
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

    private static ServiceProvider AllModuleServices()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.TayOs.AddJobs().AddAI().AddAgents().AddNews()
            .AddMail().AddCalendar().AddWeather().AddTasks().AddToday().AddTraffic().AddMountains().AddMicrosoft().AddGoogle().AddGitHub().AddRss().AddOpenMeteo()
            .AddNoaa().AddWsdot().AddDriveBC().AddAvalancheOrg().AddAvalancheCanada().AddTripCheck().AddHome().AddHomeAssistant();
        builder.Configuration["ConnectionStrings:taylordb"] = "Host=127.0.0.1;Database=unused";
        builder.Services.AddLogging();
        builder.TayOs.AddPostgres();
        return builder.Services.BuildServiceProvider();
    }

    // PostgreSQL's system columns are excluded from migration DDL, so a pending-model check alone
    // doesn't verify that EF still uses them for optimistic concurrency.
    private static void AssertRowVersionsMatchSnapshot(DbContext context, IMigrationsAssembly migrations)
    {
        Assert.Equal(RowVersions(migrations.ModelSnapshot!.Model), RowVersions(context.GetService<IDesignTimeModel>().Model));

        static IEnumerable<(string Entity, Type Type, bool ConcurrencyToken, ValueGenerated Generated, string? StoreType)> RowVersions(IModel model) =>
            from entity in model.GetEntityTypes()
            let version = entity.FindProperty("xmin")
            where version is not null
            orderby entity.Name
            select (entity.Name, version.ClrType, version.IsConcurrencyToken, version.ValueGenerated, version.GetColumnType());
    }

    [Fact]
    public void AllProductionMigrationsAndSnapshotsLiveInPostgres()
    {
        // Arrange
        var postgres = typeof(PostgresPersistence).Assembly;
        var assemblies = Platform.Concat(PlatformSurfaces.Keys).Distinct()
            .Concat(ProviderEntryPoints.Concat(ModuleEntryPoints).Select(type => type.Assembly))
            .Append(typeof(DashboardHost).Assembly).Append(typeof(ServiceDefaultsExtensions).Assembly);

        // Act
        var migrationTypes = assemblies.SelectMany(assembly => assembly.GetTypes())
            .Where(type => !type.IsAbstract && (type.IsSubclassOf(typeof(Migration)) || type.IsSubclassOf(typeof(ModelSnapshot)))).ToArray();

        // Assert
        foreach (var type in migrationTypes)
        {
            var context = Assert.IsType<DbContextAttribute>(type.GetCustomAttribute<DbContextAttribute>()).ContextType;
            Assert.Equal(postgres, type.Assembly);
            Assert.True(context == typeof(TayOsDbContext) || context.Assembly == postgres, context.FullName);
        }
    }

    [Fact]
    public async Task PlatformDoesNotRegisterOrDeclareMailOrCalendarJobsAndTopics()
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Configuration["ConnectionStrings:taylordb"] = "Host=127.0.0.1;Database=unused";
        const BindingFlags declaredStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var moduleKindValues = new[] { typeof(MailJobKinds), typeof(CalendarJobKinds) }
            .SelectMany(catalog => catalog.GetProperties(declaredStatic))
            .Select(property => property.GetValue(null)).ToArray();
        string[] moduleTopics = [MailChangeTopics.Inbox().Name, CalendarChangeTopics.Calendar().Name];

        // Act
        builder.TayOs.AddPlatform();
        await using var services = builder.Services.BuildServiceProvider();
        var registrations = services.GetServices<JobRegistration>().ToArray();
        var schedules = services.GetServices<AccountSyncSchedule>().ToArray();
        var platformKinds = typeof(JobKind).GetProperties(declaredStatic).Where(property => property.PropertyType == typeof(JobKind)).ToArray();
        var platformTopicFactories = typeof(ChangeTopic).GetMethods(declaredStatic)
            .Where(method => method.ReturnType == typeof(ChangeTopic) && method.GetParameters().All(parameter => parameter.IsOptional)).ToArray();

        // Assert
        var moduleKinds = moduleKindValues.Select(value => Assert.IsType<JobKind>(value)).ToHashSet();
        Assert.DoesNotContain(registrations, registration => moduleKinds.Contains(registration.Kind));
        Assert.DoesNotContain(schedules, schedule => moduleKinds.Contains(schedule.Kind));
        Assert.DoesNotContain(platformKinds,
            property => moduleKinds.Contains(Assert.IsType<JobKind>(property.GetValue(null))));

        var platformTopics = platformTopicFactories
            .Select(method => Assert.IsType<ChangeTopic>(method.Invoke(null,
                method.GetParameters().Select(_ => Type.Missing).ToArray())).Name);
        Assert.DoesNotContain(platformTopics, moduleTopics.Contains);
    }

    [Fact]
    public void TheRetiredApplicationProjectDoesNotExist()
    {
        // Arrange
        var source = Path.Combine(SourceRoot().FullName, "src");

        // Act
        var folderExists = Directory.Exists(Path.Combine(source, "TayOs.Application"));
        var projects = Directory.EnumerateFiles(source, "TayOs.Application.csproj", SearchOption.AllDirectories).ToArray();

        // Assert
        Assert.False(folderExists);
        Assert.Empty(projects);
    }

    [Fact]
    public void OnlyTheHostUsesAspNetOAuthAndOnlyTheStartupMigratorAppliesMigrations()
    {
        // Arrange
        var root = SourceRoot();
        const string migratorPath = "src/TayOs.Data/Persistence/DatabaseMigrator.cs";
        var violations = new List<string>();
        var migratorCalls = new List<MatchCollection>();

        // Act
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
                    migratorCalls.Add(migrationCalls);
                }
                else if (migrationCalls.Count != 0)
                {
                    violations.Add($"{path} bypasses DatabaseMigrator.");
                }
            }
        }

        // Assert
        Assert.All(migratorCalls, calls => Assert.Equal("MigrateAsync", Assert.Single(calls).Groups[1].Value));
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
