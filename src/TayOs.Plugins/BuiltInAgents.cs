using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Plugins;

public sealed record BuiltInAgentTool(string Id, bool Required)
{
    /// <summary>Picker label when an optional tool is not installed. This is not part of the definition fingerprint.</summary>
    [JsonIgnore]
    public string? UnavailableLabel { get; init; }
}

/// <summary>A shared, read-only definition. Publish a new version when its behavior changes.</summary>
public sealed record BuiltInAgentDefinition(string Id, string Version, string Title, string Description,
    string Instructions, ImmutableArray<BuiltInAgentTool> Tools)
{
    /// <summary>
    /// Asks the model for an Adaptive Card result and shows it in the run detail, falling back to the text when the
    /// card fails validation. Changing it changes the definition, so publish a new version.
    /// </summary>
    // Omitted when false so existing definitions keep their fingerprints.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CardOutput { get; init; }

    /// <summary>
    /// How a run reads its sources. These run settings aren't part of the definition fingerprint, so existing
    /// definitions keep theirs; publish a new version when changing them.
    /// </summary>
    [JsonIgnore]
    public BuiltInAgentMode Mode { get; init; }

    /// <summary>The fewest sources a run must select. Required tools always count toward it.</summary>
    [JsonIgnore]
    public int MinimumSources { get; init; }

    /// <summary>Featured definitions are listed first, by ascending order, before the rest of the catalog.</summary>
    [JsonIgnore]
    public int? FeaturedOrder { get; init; }
}

public enum BuiltInAgentMode
{
    /// <summary>The model gets the selected sources as read tools and decides what to read.</summary>
    ToolCalls,

    /// <summary>
    /// Taylor OS reads every selected source up front through its tool's briefing reader and gives the model the
    /// excerpts, one section per tool in definition order, with no tools. Every tool needs a briefing reader.
    /// </summary>
    PreRead
}

public static class BuiltInAgentExtensions
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddBuiltInAgent(BuiltInAgentDefinition definition)
        {
            ArgumentNullException.ThrowIfNull(definition);
            if (!ValidId(definition.Id, 128) || !ValidText(definition.Version, 128) || !ValidText(definition.Title, 160)
                || !ValidText(definition.Description, 512) || string.IsNullOrWhiteSpace(definition.Instructions)
                || definition.Instructions.Length > 16_000 || definition.Tools.IsDefault || definition.Tools.Length > 16
                || definition.Tools.Any(tool => tool is null || !ValidId(tool.Id, 64))
                || definition.Tools.Select(tool => tool.Id).Distinct(StringComparer.Ordinal).Count() != definition.Tools.Length
                || !Enum.IsDefined(definition.Mode) || definition.MinimumSources < 0
                || definition.MinimumSources > definition.Tools.Length || definition.FeaturedOrder < 0)
            {
                throw new ArgumentException("Invalid built-in agent definition.", nameof(definition));
            }

            var services = builder.Builder.Services;
            var key = (definition.Id, definition.Version);
            if (services.Any(service => service.ServiceType == typeof(BuiltInAgentDefinition) && Equals(service.ServiceKey, key)))
            {
                throw new InvalidOperationException($"Built-in agent '{definition.Id}' version '{definition.Version}' is already registered.");
            }
            services.TryAddKeyedSingleton(key, definition);
            return builder;
        }
    }

    private static bool ValidText(string value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl)
        && value == value.Trim();

    private static bool ValidId(string id, int max) => id is { Length: > 0 } && id.Length <= max && id.Contains('.')
        && id.Split('.').All(part => part.Length > 0 && char.IsAsciiLetterLower(part[0])
            && part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'));
}
