using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TayOs.Accounts;

namespace TayOs.Data;

public abstract class ProviderAccountRow : IOwnedEntity
{
    public Guid OwnerId { get; init; }
    public string Alias { get; init; } = null!;
    public string ProviderAccountId { get; init; } = null!;
    public Guid Revision { get; set; }
    public byte[] ProtectedTokens { get; set; } = null!;
    public string[] AccessIds { get; set; } = [];
    public ConnectedAccountAccess Access
    {
        get => new(AccessIds);
        set => AccessIds = [.. value.Ids];
    }
    public AccountConnection Connection { get; init; } = null!;

    public static void Configure<TRow>(EntityTypeBuilder<TRow> entity) where TRow : ProviderAccountRow
    {
        if (typeof(CredentialAccountRow).IsAssignableFrom(typeof(TRow)))
        {
            entity.Ignore(a => a.ProtectedTokens);
        }
        entity.ToTable("accounts");
        entity.Ignore(a => a.Access);
        entity.PrimitiveCollection(a => a.AccessIds).HasColumnName("Access");
        entity.HasKey(a => new { a.OwnerId, a.Alias });
        entity.HasIndex(a => new { a.OwnerId, a.ProviderAccountId }).IsUnique();
        entity.Property(a => a.ProviderAccountId).HasMaxLength(255).AsOrdinal();
        entity.Property(a => a.Alias).HasMaxLength(64);
        entity.HasOne(a => a.Connection).WithOne()
            .HasForeignKey<TRow>(a => new { a.OwnerId, a.Alias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>Base row for a credential provider's own table. There are no delegated tokens in this table.</summary>
public abstract class CredentialAccountRow : ProviderAccountRow
{
    public byte[] ProtectedCredential { get; set; } = null!;
    public bool CredentialRejected { get; set; }
}
