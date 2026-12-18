using TayOs.Models;

namespace TayOs.Services;

internal interface IOutlookCalendarChanges
{
    Task<CalendarChangeSet> PreviewAsync(CalendarChangeRequest request, MailboxGrant destination,
        MailboxGrant? source, CancellationToken ct);

    Task<string?> ApplyAsync(CalendarSelection destination, MailboxGrant grant, CalendarChange change,
        IReadOnlyDictionary<string, string> created, Func<CancellationToken, Task<IAsyncDisposable>> beforeWrite,
        CancellationToken ct);
}
