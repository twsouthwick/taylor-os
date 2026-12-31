using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Photos;

/// <summary>
/// An account's memories sync: the date its latest attempt was for, when it ran and how it went, the date and time of its latest
/// successful read, and the grant both were made through.
/// </summary>
internal sealed class PhotoMemorySourceRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string AccountAlias { get; init; }
    public Guid Revision { get; set; }
    public DateOnly AttemptedFor { get; set; }
    public DateTimeOffset AttemptedAt { get; set; }
    public DateOnly? SyncedFor { get; set; }
    public DateTimeOffset? SyncedAt { get; set; }
    public PhotoMemoryStatus Status { get; set; }
    public List<PhotoMemoryRow> Photos { get; set; } = [];
}

/// <summary>One photo in an account's memories: its year, its order within that year and the provider's image key.</summary>
internal sealed class PhotoMemoryRow : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string AccountAlias { get; init; }
    public int Year { get; init; }
    public int Position { get; init; }
    public required string PhotoKey { get; init; }
    public string? Placeholder { get; init; }
}

internal sealed class PhotosModel : IDbModelBuilderPlugin
{
    public string Name => "photos";
    public string Schema => "photos";

    public void Configure(ModelBuilder modelBuilder)
    {
        var sources = modelBuilder.Entity<PhotoMemorySourceRow>();
        sources.ToTable("memory_sources");
        sources.HasKey(row => new { row.OwnerId, row.AccountAlias });
        sources.HasOne<AccountConnection>().WithMany()
            .HasForeignKey(row => new { row.OwnerId, row.AccountAlias }).OnDelete(DeleteBehavior.Cascade);

        var photos = modelBuilder.Entity<PhotoMemoryRow>();
        photos.ToTable("memories");
        photos.HasKey(row => new { row.OwnerId, row.AccountAlias, row.Year, row.Position });
        photos.Property(row => row.PhotoKey).HasMaxLength(Images.ImageRef.MaxKeyLength).AsOrdinal();
        photos.Property(row => row.Placeholder).HasMaxLength(Images.ImageRef.MaxPlaceholderLength).AsOrdinal();
        photos.HasOne<PhotoMemorySourceRow>().WithMany(row => row.Photos)
            .HasForeignKey(row => new { row.OwnerId, row.AccountAlias }).OnDelete(DeleteBehavior.Cascade);
    }
}
