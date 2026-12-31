using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Tasks;

internal sealed class TaskSourceRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string AccountAlias { get; init; }
    public Guid Revision { get; set; }
    public Guid Generation { get; set; }
    public TaskSourceStatus Status { get; set; }
    public DateTimeOffset? LastGoodAt { get; set; }
    public List<TaskListRow> Lists { get; } = [];
}

internal sealed class TaskListRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string AccountAlias { get; init; }
    public required string ListId { get; init; }
    public required string Name { get; init; }
    public List<TaskItemRow> Items { get; } = [];

    internal TaskListSnapshot ToSnapshot() => new(new(new(AccountAlias, ListId), Name),
        Items.Select(row => row.ToItem()).ToArray());
}

internal enum TaskDueKind { Date = 1, Instant = 2 }

internal sealed class TaskItemRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string AccountAlias { get; init; }
    public required string ListId { get; init; }
    public required string TaskId { get; init; }
    public required string Title { get; init; }
    public string? Notes { get; init; }
    public string? Link { get; init; }
    public TaskDueKind? DueKind { get; init; }
    public DateOnly? DueDate { get; init; }
    public DateTimeOffset? DueAt { get; init; }
    public bool IsCompleted { get; init; }
    public required string Version { get; init; }

    internal static TaskItemRow FromItem(Guid ownerId, TaskItem item) => new()
    {
        OwnerId = ownerId,
        AccountAlias = item.Key.List.AccountAlias,
        ListId = item.Key.List.ListId,
        TaskId = item.Key.TaskId,
        Title = item.Fields.Title,
        Notes = item.Fields.Notes,
        Link = item.Link?.AbsoluteUri,
        DueKind = item.Fields.Due is { } due ? due switch
        {
            DateDue => TaskDueKind.Date,
            TimedDue => TaskDueKind.Instant,
            _ => throw new InvalidOperationException("A task due date must have a value.")
        } : null,
        DueDate = item.Fields.Due is { } dateDue && dateDue is DateDue date ? date.Date : null,
        DueAt = item.Fields.Due is { } timedDue && timedDue is TimedDue timed ? timed.At.ToUniversalTime() : null,
        IsCompleted = item.IsCompleted,
        Version = item.Version
    };

    internal TaskItem ToItem() => new(new(new(AccountAlias, ListId), TaskId),
        new(Title, Notes, DueKind switch
        {
            null when DueDate is null && DueAt is null => (TaskDue?)null,
            TaskDueKind.Date when DueDate is { } date && DueAt is null => new TaskDue(new DateDue(date)),
            TaskDueKind.Instant when DueAt is { } at && DueDate is null => new TaskDue(new TimedDue(at)),
            _ => throw new InvalidOperationException("The stored task due date is invalid.")
        }), IsCompleted, Version) { Link = Link is null ? null : new Uri(Link, UriKind.Absolute) };
}

internal sealed class TaskModel : IDbModelBuilderPlugin
{
    public string Name => "tasks";
    public string Schema => "tasks";

    public void Configure(ModelBuilder modelBuilder)
    {
        var sources = modelBuilder.Entity<TaskSourceRow>();
        sources.ToTable("sources");
        sources.HasKey(row => new { row.OwnerId, row.AccountAlias });
        sources.HasOne<AccountConnection>().WithMany()
            .HasForeignKey(row => new { row.OwnerId, row.AccountAlias }).OnDelete(DeleteBehavior.Cascade);

        var lists = modelBuilder.Entity<TaskListRow>();
        lists.ToTable("lists");
        lists.HasKey(row => new { row.OwnerId, row.AccountAlias, row.ListId });
        lists.Property(row => row.ListId).AsOrdinal();
        lists.HasOne<TaskSourceRow>().WithMany(row => row.Lists)
            .HasForeignKey(row => new { row.OwnerId, row.AccountAlias }).OnDelete(DeleteBehavior.Cascade);

        var items = modelBuilder.Entity<TaskItemRow>();
        items.ToTable("items");
        items.HasKey(row => new { row.OwnerId, row.AccountAlias, row.ListId, row.TaskId });
        items.Property(row => row.ListId).AsOrdinal();
        items.Property(row => row.TaskId).AsOrdinal();
        items.HasOne<TaskListRow>().WithMany(row => row.Items)
            .HasForeignKey(row => new { row.OwnerId, row.AccountAlias, row.ListId }).OnDelete(DeleteBehavior.Cascade);
    }
}
