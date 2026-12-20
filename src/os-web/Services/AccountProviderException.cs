namespace TayOs.Services;

// Stage and path are parser-owned metadata. Detail, when present, may include the rejected provider URL for diagnosis.
internal sealed class CalendarPayloadException(string stage, string jsonPath, string? detail = null)
    : Exception("The provider returned unreadable calendar or authorization data.")
{
    public string Stage { get; } = stage;
    public string JsonPath { get; } = jsonPath;
    public string? Detail { get; } = detail;
}
