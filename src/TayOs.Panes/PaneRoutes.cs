using System.Buffers.Text;
using System.Text;

namespace TayOs.Components.Panes;

/// <summary>A named URL segment bound to a typed value owned by the pane.</summary>
public sealed class PaneRouteParameter
{
    private PaneRouteParameter(string name, Func<string, PaneDestination, PaneDestination?> bind,
        Func<PaneDestination, string?> format, IReadOnlySet<string>? reserved = null)
    {
        Name = name;
        Bind = bind;
        Format = format;
        Reserved = reserved ?? new HashSet<string>();
    }

    internal string Name { get; }

    /// <summary>Literal segments the parameter never binds, so a sibling route can use them.</summary>
    internal IReadOnlySet<string> Reserved { get; }
    internal Func<string, PaneDestination, PaneDestination?> Bind { get; }
    internal Func<PaneDestination, string?> Format { get; }

    public static PaneRouteParameter Create<T>(string name, TryParse<T> parse, Func<PaneDestination, T, PaneDestination> bind,
        Func<PaneDestination, string?> format) =>
        new(name, (segment, destination) => parse(segment, out var value) ? bind(destination, value) : null, format);

    public delegate bool TryParse<T>(string segment, out T value);

    /// <summary>
    /// Free text, such as an account alias. A value that is already a safe segment is written as-is; any other value,
    /// one starting with <c>~</c>, or one of <paramref name="reserved"/>, is written as <c>~</c> and its UTF-8 bytes in
    /// unpadded base64url. Reserved values are compared case-insensitively, as route literals are, and are left for a sibling
    /// route's literal segment.
    /// </summary>
    public static PaneRouteParameter Text(string name, Func<PaneDestination, string, PaneDestination> bind,
        Func<PaneDestination, string?> format, params string[] reserved)
    {
        var literals = reserved.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new(name, (segment, destination) => TryDecodeText(segment, literals, out var value) ? bind(destination, value) : null,
            destination => format(destination) is { Length: > 0 } value ? EncodeText(value, literals) : null, literals);
    }

    // The marker cannot appear in a canonical encoded text segment.
    internal static PaneRouteParameter WithPrefixedText(PaneRouteParameter text, string prefix, PaneRouteParameter alternate) =>
        new(text.Name, (segment, destination) => segment.StartsWith(prefix, StringComparison.Ordinal)
            ? alternate.Bind(segment[prefix.Length..], destination)
            : text.Bind(segment, destination),
            destination => alternate.Format(destination) is { } value ? prefix + value : text.Format(destination),
            text.Reserved);

    private const char EncodedTextPrefix = '~';
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    private static string EncodeText(string value, IReadOnlySet<string> reserved) =>
        PaneRoutes.IsSafeSegment(value) && value[0] != EncodedTextPrefix && !reserved.Contains(value)
            ? value
            : EncodedTextPrefix + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(value));

    private static bool TryDecodeText(string segment, IReadOnlySet<string> reserved, out string value)
    {
        value = segment;
        if (segment.Length == 0 || reserved.Contains(segment))
            return false;
        if (segment[0] != EncodedTextPrefix)
            return true;

        value = "";
        var encoded = segment.AsSpan(1);
        if (!Base64Url.IsValid(encoded, out var length) || length == 0)
            return false;
        var bytes = new byte[length];
        if (Base64Url.DecodeFromChars(encoded, bytes) != length)
            return false;
        try
        {
            value = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        // Only the canonical form matches, so each value has one path.
        return EncodeText(value, reserved) == segment;
    }
}

/// <summary>A canonical detail path, relative to the pane's segment unless it specifies its own segment.</summary>
public sealed class PaneDetailRoute
{
    internal (string Literal, PaneRouteParameter? Parameter)[] Segments { get; }
    internal string? Section { get; }
    internal string? RouteSegment { get; private init; }

    private PaneDetailRoute(string section)
    {
        if (!PaneRoutes.IsSafeSegment(section))
            throw new ArgumentException($"Invalid pane route section '{section}'.", nameof(section));
        Section = section;
        Segments = [(section, null)];
    }

    public static PaneDetailRoute ForSection(string section) => new(section);

    /// <summary>Literal segments that open the pane's destination without a view or item, such as a path it used to have.</summary>
    internal static PaneDetailRoute Path(params string[] literals) =>
        literals.All(PaneRoutes.IsSafeSegment)
            ? new(null, [.. literals.Select(literal => (literal, (PaneRouteParameter?)null))], null)
            : throw new ArgumentException("Invalid pane route segment.", nameof(literals));

    internal PaneDetailRoute WithinSection(string section) => new(section,
        [(section, null), .. Segments], Section);

    /// <summary>The same route below a leading literal segment, keeping the destination it opens.</summary>
    internal PaneDetailRoute Under(string literal) => PaneRoutes.IsSafeSegment(literal)
        ? new(Section, [(literal, null), .. Segments], Detail)
        : throw new ArgumentException($"Invalid pane route segment '{literal}'.", nameof(literal));

    /// <summary>
    /// Matches incoming links at another top-level segment, such as a destination's earlier path. Generated links always use
    /// the pane's own segment.
    /// </summary>
    internal PaneDetailRoute AtSegment(string segment) => new(Section, Segments, Detail) { RouteSegment = segment };

    private PaneDetailRoute(string? section, (string, PaneRouteParameter?)[] segments, string? detail)
    {
        Section = section;
        Segments = segments;
        Detail = detail;
    }

    private string? Detail { get; }

    internal PaneDestination Complete(PaneDestination destination) =>
        Section is { } section
            ? destination with { Section = section, ItemId = Detail ?? destination.ItemId }
            : destination;

    public PaneDetailRoute(string template, params PaneRouteParameter[] parameters)
    {
        var byName = parameters.ToDictionary(parameter => $"{{{parameter.Name}}}", StringComparer.Ordinal);
        Segments = template.Split('/').Select(BindSegment).ToArray();
        if (byName.Count > 0 || parameters.Length == 0)
            throw new ArgumentException($"Pane route '{template}' must bind each parameter exactly once.", nameof(template));

        (string, PaneRouteParameter?) BindSegment(string segment)
        {
            if (byName.Remove(segment, out var parameter))
                return ("", parameter);
            if (PaneRoutes.IsSafeSegment(segment))
                return (segment, null);
            throw new ArgumentException($"Invalid segment '{segment}' in pane route '{template}'.", nameof(template));
        }
    }
}

/// <summary>A hidden pane's label and where the owner can set it up.</summary>
public sealed record PaneUnavailable(string Title, string? SetupHref, string? SetupLabel)
{
    public string? Icon { get; init; }
}

/// <summary>Matches and generates app-relative URLs from the registered panes.</summary>
public sealed class PaneRoutes
{
    private readonly Dictionary<string, IPaneView> _byId;
    private readonly Dictionary<string, RouteEntry> _bySegment = new(StringComparer.OrdinalIgnoreCase);
    private readonly IPaneView? _default;
    private readonly IPaneView? _setup;

    private sealed class RouteEntry(string? primaryPaneId, bool hasRoot = false)
    {
        public string? PrimaryPaneId { get; } = primaryPaneId;
        public string? Root { get; } = hasRoot ? primaryPaneId : null;
        public List<(string PaneId, PaneDetailRoute Route)> Details { get; } = [];
    }

    public PaneRoutes(IEnumerable<IPaneView> panes)
    {
        var views = panes.ToArray();
        _byId = views.ToDictionary(pane => pane.Id, StringComparer.Ordinal);
        _default = views.SingleOrDefault(pane => pane.IsDefaultRoute);
        _setup = views.SingleOrDefault(pane => pane.IsSetupLanding);

        foreach (var pane in views)
        {
            ValidateSegment(pane.RouteSegment, pane.Id);
            _bySegment.Add(pane.RouteSegment, new(pane.Id, pane.HasRootRoute));
        }

        foreach (var pane in views)
        {
            foreach (var detail in pane.DetailRoutes)
            {
                var segment = detail.RouteSegment ?? pane.RouteSegment;
                ValidateSegment(segment, pane.Id);
                if (!_bySegment.TryGetValue(segment, out var entry))
                    _bySegment.Add(segment, entry = new(null));
                if (entry.Details.Any(existing => Overlaps(detail, existing.Route)))
                    throw new InvalidOperationException($"Overlapping detail routes for pane '{pane.Id}' at '{segment}'.");
                entry.Details.Add((pane.Id, detail));
            }
        }
    }

    private static void ValidateSegment(string segment, string paneId)
    {
        if (!IsSafeSegment(segment))
            throw new InvalidOperationException($"Invalid route segment '{segment}' for pane '{paneId}'.");
    }

    public PaneDestination? Match(string relativeUri) => Match(relativeUri, defaultPaneConfirmed: true);

    /// <summary>
    /// Matches the path after checking default-pane availability. Null means that check is pending. While the setup landing
    /// is hidden, the root path and the landing's own path open the default pane when it's confirmed, or the landing's
    /// <see cref="IPaneView.SetupDestination"/> otherwise.
    /// </summary>
    public PaneDestination? Match(string relativeUri, bool? defaultPaneConfirmed, bool setupLandingHidden = false)
    {
        var end = relativeUri.AsSpan().IndexOfAny('?', '#');
        var path = end >= 0 ? relativeUri[..end] : relativeUri;
        if (path.Length == 0)
            return defaultPaneConfirmed switch
            {
                true when _default is not null => new(_default.Id),
                false when setupLandingHidden => _setup?.SetupDestination,
                false => _setup?.LandingDestination,
                _ => null,
            };

        var segments = path.Split('/');
        if (segments.Any(segment => !IsSafeSegment(segment)) || !_bySegment.TryGetValue(segments[0], out var entry))
            return null;

        if (segments.Length == 1 && setupLandingHidden && _setup is not null && entry.Root == _setup.Id)
            return defaultPaneConfirmed switch
            {
                true when _default is not null => new(_default.Id),
                false => _setup.SetupDestination,
                _ => null,
            };
        if (segments.Length == 1 && entry.Root is { } root)
            return new(root);
        foreach (var (paneId, detail) in entry.Details)
            if (Bind(detail, segments.AsSpan(1), new(paneId)) is { } bound)
                return bound;

        return null;
    }

    /// <summary>The default pane's ID, such as for a link back to it.</summary>
    public string? DefaultPaneId => _default?.Id;
    public string? DefaultPaneTitle => _default?.Title;

    /// <summary>The setup landing's ID, or null when none is registered.</summary>
    public string? SetupLandingId => _setup?.Id;

    /// <summary>
    /// A registered pane's title and setup link, shown at its route while it's hidden for the owner. While the setup landing
    /// is also hidden, the link goes to the landing's own setup destination, or is omitted when the default pane is confirmed.
    /// </summary>
    public PaneUnavailable? Unavailable(string paneId, bool setupLandingHidden = false, bool defaultPaneConfirmed = false)
    {
        if (!_byId.TryGetValue(paneId, out var pane))
            return null;
        if (pane.SetupDestination is { } setup)
        {
            var label = _byId.TryGetValue(setup.PaneId, out var targetPane)
                ? $"Set up {pane.Title} in {targetPane.Title}"
                : $"Set up {pane.Title}";
            return new(pane.Title, Href(setup), label) { Icon = pane.Icon };
        }
        if (_setup is null || !setupLandingHidden)
            return new(pane.Title, _setup is null ? null : Href(_setup.LandingDestination), _setup?.Title) { Icon = pane.Icon };
        return !defaultPaneConfirmed && _setup.SetupDestination is { } fallback && _byId.TryGetValue(fallback.PaneId, out var target)
            ? new(pane.Title, Href(fallback), target.Title) { Icon = pane.Icon }
            : new(pane.Title, null, null) { Icon = pane.Icon };
    }

    public AccountSetupIntent? FindAccountSetupIntent(string? key) =>
        key is not null && _byId.TryGetValue(key, out var pane) ? pane.AccountSetup : null;

    public string? LandingHref(string paneId) =>
        _byId.TryGetValue(paneId, out var pane) ? Href(pane.LandingDestination) : null;

    public string? Href(PaneDestination destination)
    {
        if (!_byId.TryGetValue(destination.PaneId, out var pane))
            return null;

        foreach (var detail in pane.DetailRoutes.Where(detail => detail.RouteSegment is null))
        {
            var segments = detail.Segments.Select(segment => segment.Parameter is { } parameter
                ? parameter.Format(destination) : segment.Literal).ToArray();
            if (segments.All(IsSafeSegment) && Bind(detail, segments, new(pane.Id)) == destination)
                return $"./{pane.RouteSegment}/{string.Join('/', segments)}";
        }

        // A view or section without an item opens the pane's canonical path; the shell keeps the destination in memory.
        return pane.HasRootRoute && (pane.DetailRoutes.Count == 0 || destination.ItemId is null)
            ? $"./{pane.RouteSegment}"
            : null;
    }

    // Treat parameters as wildcards when checking for overlapping route shapes.
    public void ValidateReservedRoute(IReadOnlyList<string?> parts, bool prefix = false)
    {
        foreach (var (segment, entry) in _bySegment)
        {
            if (parts.Count == 0 || parts[0] is { } first && !SameSegment(first, segment))
                continue;
            var paneId = (parts.Count == 1 ? prefix ? entry.PrimaryPaneId : entry.Root : null)
                ?? entry.Details.FirstOrDefault(detail =>
                    (prefix ? detail.Route.Segments.Length >= parts.Count - 1 : detail.Route.Segments.Length == parts.Count - 1)
                    && parts.Skip(1).Select((part, i) => part is null || detail.Route.Segments[i].Parameter is not null
                        || SameSegment(part, detail.Route.Segments[i].Literal)).All(matches => matches)).PaneId;
            if (paneId is not null)
                throw new InvalidOperationException($"Pane '{paneId}' overlaps reserved path '/{string.Join('/', parts.Select(part => part ?? "*"))}'.");
        }
    }

    internal static bool IsSafeSegment(string? segment) =>
        segment is { Length: > 0 } && segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '~');

    private static bool SameSegment(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool Overlaps(PaneDetailRoute left, PaneDetailRoute right) =>
        left.Segments.Length == right.Segments.Length && left.Segments.Zip(right.Segments).All(pair =>
            (pair.First.Parameter, pair.Second.Parameter) switch
            {
                (null, null) => SameSegment(pair.First.Literal, pair.Second.Literal),
                ({ } parameter, null) => !parameter.Reserved.Contains(pair.Second.Literal),
                (null, { } parameter) => !parameter.Reserved.Contains(pair.First.Literal),
                _ => true,
            });

    private static PaneDestination? Bind(PaneDetailRoute route, ReadOnlySpan<string?> segments, PaneDestination destination)
    {
        if (route.Segments.Length != segments.Length)
            return null;
        for (var i = 0; i < segments.Length; i++)
        {
            var (literal, parameter) = route.Segments[i];
            var segment = segments[i]!;
            if (parameter is null)
            {
                if (!SameSegment(segment, literal))
                    return null;
            }
            else if (parameter.Bind(segment, destination) is { } bound)
            {
                destination = bound;
            }
            else
            {
                return null;
            }
        }
        return route.Complete(destination);
    }
}
