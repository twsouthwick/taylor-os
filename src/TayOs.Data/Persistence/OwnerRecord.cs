namespace TayOs.Data;

internal sealed class OwnerRecord
{
    public Guid Id { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
}
