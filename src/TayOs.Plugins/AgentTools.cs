using System.Text.Json;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;

namespace TayOs.Plugins;

public abstract record AgentToolResource;

/// <summary>A resource read from one connected account, so the host can apply that account's data-use policy.</summary>
public interface IAccountSourceResource
{
    string AccountAlias { get; }
}

/// <summary>
/// A tool result whose items a module can mark sensitive. The host calls <see cref="WithoutSensitiveItems"/> before the
/// result is validated, recorded or sent to the model.
/// </summary>
public interface IModelSafeResult<out TResult>
{
    TResult WithoutSensitiveItems();
}

public sealed record AgentOwnerResource : AgentToolResource;
public sealed record AgentAccountResource(string Alias) : AgentToolResource, IAccountSourceResource
{
    string IAccountSourceResource.AccountAlias => Alias;
}

public sealed record AgentCalendarResource(string AccountAlias, string CalendarId) : AgentToolResource, IAccountSourceResource;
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

/// <summary>
/// A tool that can also return one image of its exact resource. The host calls <see cref="ReadWithImageAsync"/> only for
/// agents whose owner turned on the tool's image opt-in; every other agent gets <see cref="IAgentToolHandler{TResource,TArguments,TResult}.ReadAsync"/>.
/// </summary>
public interface IAgentToolImageHandler<TResource, in TArguments, TResult> : IAgentToolHandler<TResource, TArguments, TResult>
    where TResource : AgentToolResource
{
    /// <summary>
    /// Read the exact resource and, when one is available, an image already held by a provider for it. Never fetch an
    /// address from the model or from the image itself.
    /// </summary>
    Task<AgentToolReply<TResult>> ReadWithImageAsync(AgentToolContext<TResource> context, TArguments arguments, CancellationToken ct);
}

/// <summary>A tool result with an optional image that the host sends to the model alongside the JSON result.</summary>
public sealed record AgentToolReply<TResult>(TResult Result, AgentToolImage? Image = null);

/// <summary>
/// One bounded image for the model. <paramref name="Citation"/> names the source and capture time; the host shows it with
/// the run's sources, so output that uses the image can be traced to it.
/// </summary>
public sealed record AgentToolImage(ReadOnlyMemory<byte> Bytes, string MediaType, string Citation, string? Link = null)
{
    /// <summary>The largest image the host sends: 512 KiB.</summary>
    public const int MaxBytes = 512 * 1024;

    public const int MaxCitationLength = 240;

    /// <summary>JPEG and PNG only. GIF can animate and WebP isn't accepted by every hosted model.</summary>
    public static IReadOnlyList<string> AllowedMediaTypes { get; } = ["image/jpeg", "image/png"];

    /// <summary>
    /// Whether the image fits <see cref="MaxBytes"/>, is an allowed type and its bytes carry that type's signature, and
    /// whether the citation is short single-line text and the link a public HTTPS address.
    /// </summary>
    public static bool Valid(AgentToolImage? image) => image is not null
        && image.Bytes.Length is > 0 and <= MaxBytes
        && AllowedMediaTypes.Contains(image.MediaType, StringComparer.Ordinal)
        && ImageSignature.Sniff(image.Bytes.Span) == image.MediaType
        && image.Citation is { Length: > 0 and <= MaxCitationLength } citation && citation == citation.Trim()
        && !citation.Any(char.IsControl)
        && (image.Link is null || (Uri.TryCreate(image.Link, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps
            && link.UserInfo.Length == 0 && link.AbsoluteUri == image.Link && image.Link.Length <= 1024));

    public override string ToString() => $"{nameof(AgentToolImage)} {{ MediaType = {MediaType}, Bytes = {Bytes.Length} }}";
}

/// <summary>A validated tool result: the JSON the model reads and, for image reads only, one validated image.</summary>
public sealed record AgentToolReadResult(JsonElement Result, AgentToolImage? Image);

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

    private protected AgentToolRegistration(string id, string description, Type resourceType, Type arguments, Type result,
        string? imageOptIn = null)
    {
        Id = id;
        ImageOptIn = imageOptIn;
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

    /// <summary>
    /// The owner-facing label of the tool's image opt-in, such as "Let this agent view camera images", or null when the tool
    /// never returns images.
    /// </summary>
    public string? ImageOptIn { get; }

    public abstract bool HasBriefingReader { get; }
    public abstract Task<JsonElement> ReadAsync(IAgentToolHandlerResolver handlers, ITayOsUser user, AgentToolResource resource,
        JsonElement arguments, CancellationToken ct, TimeZoneInfo? timeZone = null);

    /// <summary>Reads with the tool's image opt-in. Only tools with an <see cref="ImageOptIn"/> support it.</summary>
    public virtual Task<AgentToolReadResult> ReadWithImageAsync(IAgentToolHandlerResolver handlers, ITayOsUser user,
        AgentToolResource resource, JsonElement arguments, CancellationToken ct, TimeZoneInfo? timeZone = null) =>
        throw new AgentToolContractException("The tool does not return images.");

    public abstract Task<AgentReadItem[]> ReadBriefingAsync(IAgentToolHandlerResolver handlers, ITayOsUser user,
        AgentToolResource resource, CancellationToken ct, TimeZoneInfo? timeZone = null);

    private static JsonElement Schema(Type type) => JsonSerializer.SerializeToElement(
        Json.GetJsonSchemaAsNode(type, new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true }));
}

public sealed class AgentToolContractException(string message) : InvalidOperationException(message);

/// <summary>The selected source became unavailable during retrieval.</summary>
public sealed class AgentToolAccessException() : InvalidOperationException("The selected source is no longer available.");

/// <summary>Resolves the required handler for a registered tool from the executing owner's scope.</summary>
public interface IAgentToolHandlerResolver
{
    THandler Resolve<THandler, TResource, TArguments, TResult>()
        where THandler : class, IAgentToolHandler<TResource, TArguments, TResult>
        where TResource : AgentToolResource;
}

internal sealed class AgentToolHandlerResolver(IServiceProvider services) : IAgentToolHandlerResolver
{
    public THandler Resolve<THandler, TResource, TArguments, TResult>()
        where THandler : class, IAgentToolHandler<TResource, TArguments, TResult>
        where TResource : AgentToolResource =>
        services.GetRequiredService<THandler>();
}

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
            Check<TResource>(builder, id, description, validateArguments, validateResult);
            builder.Builder.Services.TryAddScoped<IAgentToolHandlerResolver, AgentToolHandlerResolver>();
            builder.Builder.Services.TryAddScoped<THandler>();
            builder.Builder.Services.TryAddKeyedSingleton<AgentToolRegistration>(id,
                new Registration<THandler, TResource, TArguments, TResult>(id, description, validateArguments, validateResult,
                    readBriefing));
            return builder;
        }

        /// <summary>
        /// Registers a read-only handler that can also return one image. Owners turn images on per agent with
        /// <paramref name="imageOptIn"/>; agents without it, built-in agents and briefings get the text-only result.
        /// </summary>
        public ITayOsBuilder AddAgentImageTool<THandler, TResource, TArguments, TResult>(string id, string description,
            string imageOptIn, Func<TArguments, bool> validateArguments, Func<TResult, bool> validateResult,
            Func<THandler, AgentToolContext<TResource>, CancellationToken, Task<AgentReadItem[]>>? readBriefing = null)
            where THandler : class, IAgentToolImageHandler<TResource, TArguments, TResult>
            where TResource : AgentToolResource
            where TArguments : class
            where TResult : class
        {
            if (string.IsNullOrWhiteSpace(imageOptIn) || imageOptIn.Length > 120 || imageOptIn.Any(char.IsControl))
            {
                throw new ArgumentException("An image tool needs an opt-in label of at most 120 characters.", nameof(imageOptIn));
            }
            Check<TResource>(builder, id, description, validateArguments, validateResult);
            builder.Builder.Services.TryAddScoped<IAgentToolHandlerResolver, AgentToolHandlerResolver>();
            builder.Builder.Services.TryAddScoped<THandler>();
            builder.Builder.Services.TryAddKeyedSingleton<AgentToolRegistration>(id,
                new ImageRegistration<THandler, TResource, TArguments, TResult>(id, description, imageOptIn, validateArguments,
                    validateResult, readBriefing));
            return builder;
        }
    }

    private static void Check<TResource>(ITayOsBuilder builder, string id, string description, object validateArguments,
        object validateResult)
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
        if (builder.Builder.Services.Any(service => service.ServiceType == typeof(AgentToolRegistration) && Equals(service.ServiceKey, id)))
        {
            throw new InvalidOperationException($"Agent tool '{id}' is already registered.");
        }
    }

    private static bool IsToolId(string id) => id is { Length: <= 64 } && id.Contains('.')
        && id.Split('.').All(part => part.Length > 0 && char.IsAsciiLetterLower(part[0])
            && part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'));

    private class Registration<THandler, TResource, TArguments, TResult>(string id, string description,
        Func<TArguments, bool> validateArguments, Func<TResult, bool> validateResult,
        Func<THandler, AgentToolContext<TResource>, CancellationToken, Task<AgentReadItem[]>>? readBriefing,
        string? imageOptIn = null)
        : AgentToolRegistration(id, description, typeof(TResource), typeof(TArguments), typeof(TResult), imageOptIn)
        where THandler : class, IAgentToolHandler<TResource, TArguments, TResult>
        where TResource : AgentToolResource
        where TArguments : class
        where TResult : class
    {
        public override bool HasBriefingReader => readBriefing is not null;

        public override Task<AgentReadItem[]> ReadBriefingAsync(IAgentToolHandlerResolver handlers, ITayOsUser user, AgentToolResource resource,
            CancellationToken ct, TimeZoneInfo? timeZone = null) => readBriefing is not null
            ? WithoutSensitiveItems(readBriefing(handlers.Resolve<THandler, TResource, TArguments, TResult>(),
                Context(user, resource, timeZone), ct))
            : throw new AgentToolContractException("The tool does not provide briefing excerpts.");

        // Null results and items stay, so the session still rejects them as invalid.
        private static async Task<AgentReadItem[]> WithoutSensitiveItems(Task<AgentReadItem[]> read)
        {
            var items = await read;
            return items is null ? items! : [.. items.Where(item => item is not { Sensitive: true })];
        }

        public override async Task<JsonElement> ReadAsync(IAgentToolHandlerResolver handlers, ITayOsUser user, AgentToolResource resource,
            JsonElement arguments, CancellationToken ct, TimeZoneInfo? timeZone = null)
        {
            var context = Context(user, resource, timeZone);
            var input = Arguments(arguments);
            ct.ThrowIfCancellationRequested();
            return Result(await handlers.Resolve<THandler, TResource, TArguments, TResult>().ReadAsync(context, input, ct));
        }

        private protected TArguments Arguments(JsonElement arguments)
        {
            TArguments? input;
            try
            {
                input = arguments.Deserialize<TArguments>(Json);
            }
            catch (JsonException)
            {
                throw new AgentToolContractException("The tool arguments do not match its contract.");
            }
            return input is not null && validateArguments(input) ? input
                : throw new AgentToolContractException("The tool arguments are not valid.");
        }

        private protected JsonElement Result(TResult? result)
        {
            if (result is IModelSafeResult<TResult> safe)
                result = safe.WithoutSensitiveItems();
            return result is not null && validateResult(result)
                ? JsonSerializer.SerializeToElement(result, Json)
                : throw new AgentToolContractException("The tool returned a result that did not pass validation.");
        }

        private protected static AgentToolContext<TResource> Context(ITayOsUser user, AgentToolResource resource, TimeZoneInfo? timeZone) =>
            resource is TResource exact && user.Id != Guid.Empty ? new(user, exact) { TimeZone = timeZone }
                : throw new AgentToolContractException("The tool requires a different source scope.");
    }

    private sealed class ImageRegistration<THandler, TResource, TArguments, TResult>(string id, string description,
        string imageOptIn, Func<TArguments, bool> validateArguments, Func<TResult, bool> validateResult,
        Func<THandler, AgentToolContext<TResource>, CancellationToken, Task<AgentReadItem[]>>? readBriefing)
        : Registration<THandler, TResource, TArguments, TResult>(id, description, validateArguments, validateResult, readBriefing,
            imageOptIn)
        where THandler : class, IAgentToolImageHandler<TResource, TArguments, TResult>
        where TResource : AgentToolResource
        where TArguments : class
        where TResult : class
    {
        public override async Task<AgentToolReadResult> ReadWithImageAsync(IAgentToolHandlerResolver handlers, ITayOsUser user,
            AgentToolResource resource, JsonElement arguments, CancellationToken ct, TimeZoneInfo? timeZone = null)
        {
            var context = Context(user, resource, timeZone);
            var input = Arguments(arguments);
            ct.ThrowIfCancellationRequested();
            var reply = await handlers.Resolve<THandler, TResource, TArguments, TResult>().ReadWithImageAsync(context, input, ct)
                ?? throw new AgentToolContractException("The tool returned a result that did not pass validation.");
            if (reply.Image is not null && !AgentToolImage.Valid(reply.Image))
            {
                throw new AgentToolContractException("The tool returned an image that did not pass validation.");
            }
            return new(Result(reply.Result), reply.Image);
        }
    }
}
