using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

public sealed partial class ProviderBoundaryTests
{
    // Code is handed its user. A feature link activates user-bound types for that user; DI never supplies one. The
    // bases also cover IUserData and IUserChanges.
    private static readonly Type[] UserBound = [typeof(ITayOsUser), typeof(IUserDbContextFactory), typeof(IOwnerChanges)];

    [Fact]
    public void NoRegisteredServiceTakesOrSuppliesTheUser()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(DashboardHost).Assembly.GetName().Name,
            EnvironmentName = "Development",
        });
        builder.Configuration["ConnectionStrings:taylordb"] = "Host=localhost;Database=unused";
        using var app = DashboardHost.Build(builder);

        var violations = builder.Services.SelectMany(UserBoundRegistrations).Distinct().Order(StringComparer.Ordinal);

        Assert.Empty(violations);
    }

    [Fact]
    public void UserBoundRegistrationsAreFoundInConstructorsAndServiceTypes()
    {
        Assert.Equal(["Scoped TayOs.Services.ITayOsUser"],
            UserBoundRegistrations(ServiceDescriptor.Scoped<ITayOsUser>(_ => null!)));
        Assert.Equal([$"{typeof(TakesUserData).FullName}(IUserData)"],
            UserBoundRegistrations(ServiceDescriptor.Scoped<TakesUserData, TakesUserData>()));
        Assert.Equal([$"{typeof(TakesLazyUser).FullName}(Func`1)"],
            UserBoundRegistrations(ServiceDescriptor.KeyedSingleton<object, TakesLazyUser>("key")));
        Assert.Equal([$"{typeof(TakesUserData).FullName}(IUserData)"],
            UserBoundRegistrations(ServiceDescriptor.Scoped<TakesUserData>(sp => new(sp.GetRequiredService<IUserData>()))));
        Assert.Equal([$"{typeof(TakesUserData).FullName}(IUserData)"],
            UserBoundRegistrations(ServiceDescriptor.KeyedScoped<TakesUserData>("key", (sp, _) => new(sp.GetRequiredService<IUserData>()))));
        Assert.Empty(UserBoundRegistrations(ServiceDescriptor.Singleton<TakesUsers, TakesUsers>()));
    }

    [Fact]
    public void NothingReadsTheAmbientHttpContext()
    {
        Assert.Empty(ProductionAssemblies().Where(ReferencesHttpContextAccessor).Select(assembly => assembly.GetName().Name));
    }

    private static bool ReferencesHttpContextAccessor(System.Reflection.Assembly assembly)
    {
        using var file = File.OpenRead(assembly.Location);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        return metadata.TypeReferences.Select(metadata.GetTypeReference).Any(type =>
            metadata.GetString(type.Namespace) == typeof(IHttpContextAccessor).Namespace &&
            metadata.GetString(type.Name) == nameof(IHttpContextAccessor));
    }

    private static IEnumerable<string> UserBoundRegistrations(ServiceDescriptor descriptor)
    {
        if (UserBound.Any(type => type.IsAssignableFrom(descriptor.ServiceType)))
            yield return $"{descriptor.Lifetime} {descriptor.ServiceType.FullName}";

        var implementation = descriptor.IsKeyedService ? descriptor.KeyedImplementationType : descriptor.ImplementationType;
        var factory = descriptor.IsKeyedService ? (object?)descriptor.KeyedImplementationFactory : descriptor.ImplementationFactory;
        // A factory can construct a concrete service type that DI would otherwise activate.
        if (implementation is null && factory is not null && descriptor.ServiceType is { IsInterface: false, IsAbstract: false })
            implementation = descriptor.ServiceType;
        if (implementation is null)
            yield break;
        foreach (var parameter in implementation.GetConstructors().SelectMany(constructor => constructor.GetParameters()))
        {
            if (IsUserBound(parameter.ParameterType))
                yield return $"{implementation.FullName}({parameter.ParameterType.Name})";
        }
    }

    private static bool IsUserBound(Type type) =>
        UserBound.Any(bound => bound.IsAssignableFrom(type))
        || (type.IsGenericType && type.GetGenericArguments().Any(IsUserBound));

    private sealed class TakesUserData(IUserData data)
    {
        public IUserData Data => data;
    }

    private sealed class TakesLazyUser(Func<ITayOsUser> user)
    {
        public Func<ITayOsUser> User => user;
    }

    private sealed class TakesUsers(TayOsUsers users)
    {
        public TayOsUsers Users => users;
    }
}
