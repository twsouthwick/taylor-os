using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes.CopilotSessions;

public sealed record CopilotSessionRailData(IReadOnlyList<CopilotSessionSummary> Sessions, CopilotSessionFilter Filter,
    EventCallback<CopilotSessionFilter> FilterChanged);

public sealed record CopilotSessionListData(IReadOnlyList<CopilotSessionSummary> Sessions, DateTimeOffset Now, Guid? Selected,
    EventCallback<CopilotSessionSummary> OnSelected);

/// <param name="SessionId">The selected session, or null when none is selected.</param>
public sealed record CopilotSessionDetailData(Guid? SessionId);
