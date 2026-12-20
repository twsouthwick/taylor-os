using TayOs.Models;

namespace TayOs.Data;

/// <summary>An owner's boost or mute for a News topic or source, applied when What matters is ranked.</summary>
internal sealed class NewsPreferenceRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public NewsPreferenceKind Kind { get; set; }
    public string Value { get; set; } = null!;
    public NewsPreferenceWeight Weight { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
