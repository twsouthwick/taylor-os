namespace TayOs.Components.Panes;

/// <summary>A named URL segment bound to a typed value owned by the pane.</summary>
public sealed class PaneRouteParameter
{
    private PaneRouteParameter(string name, Func<string, PaneDestination, PaneDestination?> bind,
        Func<PaneDestination, string?> format)
    {
        Name = name;
        Bind = bind;
        Format = format;
    }

    internal string Name { get; }
    internal Func<string, PaneDestination, PaneDestination?> Bind { get; }
    internal Func<PaneDestination, string?> Format { get; }

    public static PaneRouteParameter Create<T>(string name, TryParse<T> parse, Func<PaneDestination, T, PaneDestination> bind,
        Func<PaneDestination, string?> format) =>
        new(name, (segment, destination) => parse(segment, out var value) ? bind(destination, value) : null, format);

    public delegate bool TryParse<T>(string segment, out T value);
}

/// <summary>A detail path relative to the pane's canonical segment.</summary>
public sealed class PaneDetailRoute
{
    internal (string Literal, PaneRouteParameter? Parameter)[] Segments { get; }
    internal string? Section { get; }

    private PaneDetailRoute(string section)
    {
        if (!PaneRoutes.IsSafeSegment(section))
            throw new ArgumentException($"Invalid pane route section '{section}'.", nameof(section));
        Section = section;
        Segments = [(section, null)];
    }

    public static PaneDetailRoute ForSection(string section) => new(section);

    internal PaneDetailRoute WithinSection(string section) => new(section,
        [(section, null), .. Segments], Section);

    private PaneDetailRoute(string section, (string, PaneRouteParameter?)[] segments, string? detail)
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
public sealed record PaneUnavailable(string Title, string? SetupHref);

/// <summary>Matches and generates app-relative URLs from the registered panes.</summary>
public sealed class PaneRoutes
{
    private readonly Dictionary<string, IPaneView> _byId;
    private readonly Dictionary<string, IPaneView> _bySegment;
    private readonly IPaneView? _default;
    private readonly IPaneView? _setup;

    public PaneRoutes(IEnumerable<IPaneView> panes)
    {
        var views = panes.ToArray();
        _byId = views.ToDictionary(pane => pane.Id, StringComparer.Ordinal);
        _bySegment = views.ToDictionary(pane => pane.RouteSegment, StringComparer.OrdinalIgnoreCase);
        _default = views.SingleOrDefault(pane => pane.IsDefaultRoute);
        _setup = views.SingleOrDefault(pane => pane.IsSetupLanding);

        foreach (var pane in views)
        {
            if (!IsSafeSegment(pane.RouteSegment))
                throw new InvalidOperationException($"Invalid route segment for pane '{pane.Id}'.");

            var details = pane.DetailRoutes;
            for (var i = 0; i < details.Count; i++)
                for (var j = 0; j < i; j++)
                    if (Overlaps(details[i], details[j]))
                        throw new InvalidOperationException($"Overlapping detail routes for pane '{pane.Id}'.");
        }
    }

    public PaneDestination? Match(string relativeUri)
    {
        var end = relativeUri.AsSpan().IndexOfAny('?', '#');
        var path = end >= 0 ? relativeUri[..end] : relativeUri;
        if (path.Length == 0)
            return _default is null ? null : new(_default.Id);

        var segments = path.Split('/');
        if (segments.Any(segment => !IsSafeSegment(segment)) || !_bySegment.TryGetValue(segments[0], out var pane))
            return null;

        var destination = new PaneDestination(pane.Id);
        if (segments.Length == 1)
            return pane.HasRootRoute ? destination : null;
        foreach (var detail in pane.DetailRoutes)
            if (Bind(detail, segments.AsSpan(1), destination) is { } bound)
                return bound;

        return null;
    }

    /// <summary>
    /// The root path's destination when its default pane is hidden: the setup landing, if it is among the
    /// <paramref name="available"/> panes.
    /// </summary>
    public PaneDestination? RootFallback(string relativeUri, IEnumerable<string> available)
    {
        var end = relativeUri.AsSpan().IndexOfAny('?', '#');
        if ((end >= 0 ? end : relativeUri.Length) != 0 || _setup is null)
            return null;
        var panes = available.ToHashSet(StringComparer.Ordinal);
        return _default is not null && !panes.Contains(_default.Id) && panes.Contains(_setup.Id) ? _setup.LandingDestination : null;
    }

    /// <summary>The default pane's ID, such as for a link back to it.</summary>
    public string? DefaultPaneId => _default?.Id;

    /// <summary>A registered pane's title and setup link, shown at its route while it's hidden for the owner.</summary>
    public PaneUnavailable? Unavailable(string paneId) =>
        _byId.TryGetValue(paneId, out var pane)
            ? new(pane.Title, pane.SetupDestination is { } setup ? Href(setup) : _setup is null ? null : Href(_setup.LandingDestination))
            : null;

    public AccountSetupIntent? FindAccountSetupIntent(string? key) =>
        key is not null && _byId.TryGetValue(key, out var pane) ? pane.AccountSetup : null;

    public string? LandingHref(string paneId) =>
        _byId.TryGetValue(paneId, out var pane) ? Href(pane.LandingDestination) : null;

    public string? Href(PaneDestination destination)
    {
        if (!_byId.TryGetValue(destination.PaneId, out var pane))
            return null;

        foreach (var detail in pane.DetailRoutes)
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
        foreach (var pane in _bySegment.Values)
        {
            if (parts.Count == 0 || parts[0] is { } segment && !SameSegment(segment, pane.RouteSegment))
                continue;
            if ((parts.Count == 1 && (pane.HasRootRoute || prefix)) || pane.DetailRoutes.Any(route =>
                (prefix ? route.Segments.Length >= parts.Count - 1 : route.Segments.Length == parts.Count - 1)
                && parts.Skip(1).Select((part, i) => part is null || route.Segments[i].Parameter is not null
                    || SameSegment(part, route.Segments[i].Literal)).All(matches => matches)))
                throw new InvalidOperationException($"Pane '{pane.Id}' overlaps reserved path '/{string.Join('/', parts.Select(part => part ?? "*"))}'.");
        }
    }

    internal static bool IsSafeSegment(string? segment) =>
        segment is { Length: > 0 } && segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '~');

    private static bool SameSegment(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool Overlaps(PaneDetailRoute left, PaneDetailRoute right) =>
        left.Segments.Length == right.Segments.Length && left.Segments.Zip(right.Segments).All(pair =>
            pair.First.Parameter is not null || pair.Second.Parameter is not null || SameSegment(pair.First.Literal, pair.Second.Literal));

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
