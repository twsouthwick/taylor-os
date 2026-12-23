using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TayOs.Ai;

/// <summary>
/// Removes credentials, tokens and authorization headers from text before it's stored. Anything it can't scan in time
/// is replaced entirely.
/// </summary>
public static partial class CopilotSessionRedaction
{
    public const string Redacted = "[REDACTED]";
    private const int SerializedJsonMaxDepth = 256;

    private const string SecretKeys =
        @"access[_-]?token|refresh[_-]?token|id[_-]?token|client[_-]?secret|api[_-]?key|apikey|x-api-key|password|passwd|pwd|"
        + @"secret|token|auth[_-]?token|session[_-]?id|sessionid|cookie|set-cookie|private[_-]?key|signature";

    // Normalized JSON property names whose values are always replaced, whatever they contain.
    private static readonly string[] SecretNameParts =
        ["authorization", "token", "secret", "password", "passwd", "pwd", "passphrase", "apikey", "cookie", "credential",
         "privatekey", "sessionid", "signature", "bearer"];

    /// <summary>Whether a JSON property with <paramref name="name"/> holds a credential and must not be stored.</summary>
    public static bool IsSecretName(string name)
    {
        var normalized = new string([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
        return SecretNameParts.Any(part => normalized.Contains(part, StringComparison.Ordinal));
    }

    public static string Redact(string value)
    {
        try
        {
            value = PrivateKey().Replace(value, Redacted);
            value = AuthorizationHeader().Replace(value, m => $"{m.Groups["name"].Value}{m.Groups["sep"].Value}{Redacted}");
            value = BearerCredential().Replace(value, m => $"{m.Groups["scheme"].Value} {Redacted}");
            value = BasicCredential().Replace(value, m => IsBasicCredential(m.Groups["value"].Value)
                ? $"{m.Groups["scheme"].Value} {Redacted}" : m.Value);
            value = UrlCredentials().Replace(value, m => $"{m.Groups["scheme"].Value}{Redacted}@");
            value = KeyValue().Replace(value, m =>
            {
                var quote = m.Groups["value"].Value[0] is '"' or '\'' ? m.Groups["value"].Value[..1] : "";
                return $"{m.Groups["key"].Value}{m.Groups["sep"].Value}{quote}{Redacted}{quote}";
            });
            value = QueryCredential().Replace(value, m => $"{m.Groups["key"].Value}{Redacted}");
            value = KnownToken().Replace(value, Redacted);
            return value;
        }
        catch (RegexMatchTimeoutException)
        {
            return Redacted;
        }
    }

    /// <summary>
    /// Redacts serialized JSON, such as tool data a tool returned as a string: secret-named properties are replaced and every
    /// name and string value is redacted. Text that isn't JSON is returned unchanged.
    /// </summary>
    public static string RedactJson(string text)
    {
        JsonElement parsed;
        try
        {
            parsed = JsonElement.Parse(text, new JsonDocumentOptions { MaxDepth = SerializedJsonMaxDepth });
        }
        catch (JsonException)
        {
            return text;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = SerializedJsonMaxDepth });
        try
        {
            WriteRedacted(writer, parsed);
            writer.Flush();
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (InvalidOperationException)
        {
            // A malformed Unicode escape can fail during decoding, after the JSON has been parsed.
            return Redacted;
        }
    }

    private static void WriteRedacted(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    var name = property.Name;
                    writer.WritePropertyName(Redact(name));
                    if (IsSecretName(name))
                    {
                        writer.WriteStringValue(Redacted);
                    }
                    else
                    {
                        WriteRedacted(writer, property.Value);
                    }
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var child in value.EnumerateArray())
                {
                    WriteRedacted(writer, child);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(Redact(value.GetString()!));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z0-9 ]*PRIVATE KEY-----|$)",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PrivateKey();

    // Header-style credentials are redacted to the end of the line, so every cookie in a Cookie header goes.
    [GeneratedRegex(@"(?<name>\b(?:(?:proxy-)?authorization|set-cookie|cookie|x-api-key)\b)(?<sep>[""']?\s*[:=]\s*)[^\r\n]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AuthorizationHeader();

    [GeneratedRegex(@"\b(?<scheme>bearer)\s+[A-Za-z0-9\-._~+/]{8,}=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BearerCredential();

    [GeneratedRegex(@"\b(?<scheme>basic)\s+(?<value>[A-Za-z0-9+/]{4,}={0,2})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BasicCredential();

    // Prose such as "basic understanding" isn't base64 for "user:password", so it's kept.
    private static bool IsBasicCredential(string value)
    {
        var bytes = new byte[value.Length];
        return Convert.TryFromBase64String(value, bytes, out var written) && Array.IndexOf(bytes, (byte)':', 0, written) >= 0;
    }

    [GeneratedRegex(@"(?<scheme>\b[a-z][a-z0-9+.\-]*://)[^/\s:@]+:[^/\s@]+@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UrlCredentials();

    // A quoted value is consumed whole, including escaped quotes; an unterminated one runs to the end of the text.
    [GeneratedRegex(@"(?<key>[""']?\b(?:" + SecretKeys + @")\b[""']?)(?<sep>\s*[:=]\s*)(?<value>""(?:[^""\\]|\\.)*""?|'(?:[^'\\]|\\.)*'?|[^\s""'&,;}]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex KeyValue();

    [GeneratedRegex(@"(?<key>[?&](?:code|sig|signature|key|client_assertion)=)[^&\s#""']+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex QueryCredential();

    // GitHub, JWT, AWS, Slack, Google and OpenAI-style token shapes.
    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|eyJ[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]*"
        + @"|(?:AKIA|ASIA)[0-9A-Z]{16}|xox[abposr]-[A-Za-z0-9\-]{10,}|AIza[0-9A-Za-z_\-]{30,}|ya29\.[0-9A-Za-z_\-]{20,}|sk-[A-Za-z0-9_\-]{20,})",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex KnownToken();
}

/// <summary>
/// Validates and redacts event payloads against the fixed shape of their <see cref="CopilotSessionEventType"/>. Unknown
/// event types or properties, and values of the wrong kind, are rejected so nothing unexpected is stored.
/// </summary>
internal static partial class CopilotSessionPayloads
{
    internal const int MaxTextLength = 16_000;
    internal const int MaxDepth = 8;
    internal const int MaxEntries = 100;
    internal const string Truncated = "[TRUNCATED]";

    private enum Field
    {
        Text,
        Tool,
        Code,
        Json
    }

    private static readonly Dictionary<CopilotSessionEventType, Dictionary<string, Field>> Shapes = new()
    {
        [CopilotSessionEventType.UserMessage] = new() { ["text"] = Field.Text },
        [CopilotSessionEventType.AssistantMessage] = new() { ["text"] = Field.Text },
        [CopilotSessionEventType.ToolCall] = new() { ["tool"] = Field.Tool, ["arguments"] = Field.Json },
        [CopilotSessionEventType.ToolResult] = new() { ["tool"] = Field.Tool, ["result"] = Field.Json },
        [CopilotSessionEventType.ToolFailed] = new() { ["tool"] = Field.Tool, ["error"] = Field.Code },
        [CopilotSessionEventType.RunFailed] = new() { ["error"] = Field.Code },
        [CopilotSessionEventType.ContentOmitted] = new() { ["kind"] = Field.Code },
    };

    /// <summary>Returns a redacted copy of <paramref name="payload"/>, or throws when it doesn't match its type's shape.</summary>
    public static JsonObject Sanitize(CopilotSessionEventType type, JsonObject payload)
    {
        if (!Shapes.TryGetValue(type, out var shape))
        {
            throw new ArgumentException("Unknown Copilot session event type.", nameof(type));
        }

        var sanitized = new JsonObject();
        foreach (var (name, value) in payload)
        {
            if (!shape.TryGetValue(name, out var field))
            {
                throw new ArgumentException("The payload has a property its event type doesn't allow.", nameof(payload));
            }

            sanitized[name] = field switch
            {
                Field.Text => Text(value),
                Field.Tool => Identifier(value, ToolName()),
                Field.Code => Identifier(value, Code()),
                _ => Json(value, 0)
            };
        }

        return sanitized;
    }

    private static JsonNode Text(JsonNode? value) =>
        value is JsonValue node && node.GetValueKind() == JsonValueKind.String
            ? Clip(CopilotSessionRedaction.Redact(JsonSerializer.Deserialize<string>(node.ToJsonString())!))
            : throw new ArgumentException("Expected text.", nameof(value));

    private static JsonNode Identifier(JsonNode? value, Regex pattern) =>
        value is JsonValue node && node.TryGetValue<string>(out var text) && pattern.IsMatch(text)
            ? JsonValue.Create(text)
            : throw new ArgumentException("Expected an identifier.", nameof(value));

    private static JsonNode? Json(JsonNode? value, int depth)
    {
        if (depth >= MaxDepth)
        {
            return Truncated;
        }

        switch (value)
        {
            case null:
                return null;
            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var (name, child) in obj.Take(MaxEntries))
                {
                    copy[Clip(CopilotSessionRedaction.Redact(name), 128)] = CopilotSessionRedaction.IsSecretName(name)
                        ? CopilotSessionRedaction.Redacted
                        : Json(child, depth + 1);
                }
                return copy;
            }
            case JsonArray array:
                return new JsonArray([.. array.Take(MaxEntries).Select(child => Json(child, depth + 1))]);
            case JsonValue node when node.GetValueKind() == JsonValueKind.String:
                return Clip(CopilotSessionRedaction.Redact(JsonSerializer.Deserialize<string>(node.ToJsonString())!));
            case JsonValue node when node.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                return JsonNode.Parse(node.ToJsonString());
            default:
                // Anything else isn't stored.
                return Truncated;
        }
    }

    private static string Clip(string text, int maxLength = MaxTextLength) =>
        text.Length <= maxLength ? text : string.Concat(text.AsSpan(0, maxLength), Truncated);

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex ToolName();

    [GeneratedRegex("^[a-z0-9_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Code();
}
