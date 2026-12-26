using System.Text.Json;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;

namespace TayOs.Plugins;

public abstract record AgentToolResource;
public sealed record AgentOwnerResource : AgentToolResource;
public sealed record AgentAccountResource(string Alias) : AgentToolResource;
public sealed record AgentCalendarResource(string AccountAlias, string CalendarId) : AgentToolResource;
public sealed record AgentFeedResource(Guid FeedId) : AgentToolResource;

/// <summary>The handed user and exact resource authorized by the host, never deserialized from model arguments.</summary>
public sealed record AgentToolContext<TResource>(ITayOsUser User, TResource Resource) where TResource : AgentToolResource
{
    public Guid OwnerId => User.Id;
    public TimeZoneInfo? TimeZone { get; init; }
}
public sealed record AgentToolResourceGrant<TResource>(TResource Resource, Guid Revision) where TResource : AgentToolResource
{
    /// <summary>An additional revision when inclusion of the selected resource can change independently of the grant.</summary>
    public Guid SelectionRevision { get; init; }
}

/// <summary>Trusted, read-only plugin code.</summary>
public interface IAgentToolHandler<TResource, in TArguments, TResult> where TResource : AgentToolResource
{
    /// <summary>Read only the exact resource in <paramref name="context"/>, using its User for user-bound features and stores.</summary>
    Task<TResult> ReadAsync(AgentToolContext<TResource> context, TArguments arguments, CancellationToken ct);
}

/// <summary>Metadata and typed dispatch for one registered agent tool.</summary>
public abstract class AgentToolRegistration
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        NumberHandling = JsonNumberHandling.Strict,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        MaxDepth = 16
    };

    private protected AgentToolRegistration(string id, string description, Type resourceType, Type arguments, Type result)
    {
        Id = id;
        Description = description;
        ResourceType = resourceType;
        ArgumentSchema = Schema(arguments);
        ResultSchema = Schema(result);
        if (ArgumentSchema.ValueKind != JsonValueKind.Object || !ArgumentSchema.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String || type.GetString() != "object")
        {
            throw new ArgumentException("Agent tool arguments must use a non-nullable JSON object contract.");
        }
    }

    public string Id { get; }
    public string Description { get; }
    public Type ResourceType { get; }
    public JsonElement ArgumentSchema { get; }
    public JsonElement ResultSchema { get; }
    public abstract bool HasBriefingReader { get; }
    public abstract Task<JsonElement> ReadAsync(IServiceProvider services, ITayOsUser user, AgentToolResource resource,
        JsonElement arguments, CancellationToken ct, TimeZoneInfo? timeZone = null);

    public abstract Task<AgentReadItem[]> ReadBriefingAsync(IServiceProvider services, ITayOsUser user,
        AgentToolResource resource, CancellationToken ct, TimeZoneInfo? timeZone = null);

    private static JsonElement Schema(Type type) => JsonSerializer.SerializeToElement(
        Json.GetJsonSchemaAsNode(type, new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true }));
}

public sealed class AgentToolContractException(string message) : InvalidOperationException(message);

/// <summary>The selected source became unavailable during retrieval.</summary>
public sealed class AgentToolAccessException() : InvalidOperationException("The selected source is no longer available.");

public static class AgentToolExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Registers one trusted read-only handler with explicit argument and result validation.</summary>
        public ITayOsBuilder AddAgentTool<THandler, TResource, TArguments, TResult>(string id, string description,
            Func<TArguments, bool> validateArguments, Func<TResult, bool> validateResult,
            Func<THandler, AgentToolContext<TResource>, CancellationToken, Task<AgentReadItem[]>>? readBriefing = null)
            where THandler : class, IAgentToolHandler<TResource, TArguments, TResult>
            where TResource : AgentToolResource
            where TArguments : class
            where TResult : class
        {
            ArgumentNullException.ThrowIfNull(validateArguments);
            ArgumentNullException.ThrowIfNull(validateResult);
            if (!IsToolId(id))
            {
                throw new ArgumentException("Use a stable namespaced agent tool ID, such as 'example.recent-items'.", nameof(id));
            }
            if (string.IsNullOrWhiteSpace(description) || description.Length > 512)
            {
                throw new ArgumentException("An agent tool needs a description of at most 512 characters.", nameof(description));
            }
            if (typeof(TResource).IsAbstract)
            {
                throw new ArgumentException("An agent tool needs a concrete resource type.");
            }
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(AgentToolRegistration) && Equals(service.ServiceKey, id)))
            {
                throw new InvalidOperationException($"Agent tool '{id}' is already registered.");
            }
            services.TryAddScoped<THandler>();
            services.TryAddKeyedSingleton<AgentToolRegistration>(id,
                new Registration<THandler, TResource, TArguments, TResult>(id, description, validateArguments, validateResult,
                    readBriefing));
            return builder;
        }
    }

    private static bool IsToolId(string id) => id is { Length: <= 64 } && id.Contains('.')
        && id.Split('.').All(part => part.Length > 0 && char.IsAsciiLetterLower(part[0])
            && part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'));

    private sealed class Registration<THandler, TResource, TArguments, TResult>(string id, string description,
        Func<TArguments, bool> validateArguments, Func<TResult, bool> validateResult,
        Func<THandler, AgentToolContext<TResource>, CancellationToken, Task<AgentReadItem[]>>? readBriefing)
        : AgentToolRegistration(id, description, typeof(TResource), typeof(TArguments), typeof(TResult))
        where THandler : class, IAgentToolHandler<TResource, TArguments, TResult>
        where TResource : AgentToolResource
        where TArguments : class
        where TResult : class
    {
        public override bool HasBriefingReader => readBriefing is not null;

        public override Task<AgentReadItem[]> ReadBriefingAsync(IServiceProvider services, ITayOsUser user, AgentToolResource resource,
            CancellationToken ct, TimeZoneInfo? timeZone = null) => readBriefing is not null
            ? readBriefing(services.GetRequiredService<THandler>(), Context(user, resource, timeZone), ct)
            : throw new AgentToolContractException("The tool does not provide briefing excerpts.");

        public override async Task<JsonElement> ReadAsync(IServiceProvider services, ITayOsUser user, AgentToolResource resource,
            JsonElement arguments, CancellationToken ct, TimeZoneInfo? timeZone = null)
        {
            var context = Context(user, resource, timeZone);
            TArguments? input;
            try
            {
                input = arguments.Deserialize<TArguments>(Json);
            }
            catch (JsonException)
            {
                throw new AgentToolContractException("The tool arguments do not match its contract.");
            }
            if (input is null || !validateArguments(input))
            {
                throw new AgentToolContractException("The tool arguments are not valid.");
            }
            ct.ThrowIfCancellationRequested();
            var result = await services.GetRequiredService<THandler>().ReadAsync(context, input, ct);
            if (result is null || !validateResult(result))
            {
                throw new AgentToolContractException("The tool returned a result that did not pass validation.");
            }
            return JsonSerializer.SerializeToElement(result, Json);
        }

        private static AgentToolContext<TResource> Context(ITayOsUser user, AgentToolResource resource, TimeZoneInfo? timeZone) =>
            resource is TResource exact && user.Id != Guid.Empty ? new(user, exact) { TimeZone = timeZone }
                : throw new AgentToolContractException("The tool requires a different source scope.");
    }
}
