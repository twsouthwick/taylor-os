namespace TayOs.Data;

public sealed class OwnerRecord
{
    public Guid Id { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    internal Guid? AgentInferenceConsent { get; set; }
}
