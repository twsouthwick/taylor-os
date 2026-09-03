namespace TayOs.Data;

/// <summary>
/// Lifecycle status of a <see cref="PreparedMailboxOperationRecord"/>. Mirrors the
/// prepare/confirm/cancel safety model: a row starts as <see cref="Prepared"/> and can only ever
/// move forward to a terminal state - it is never reused or replayed.
/// </summary>
public enum PreparedOperationStatus
{
    Prepared,
    Executed,
    Canceled,
    Expired
}
