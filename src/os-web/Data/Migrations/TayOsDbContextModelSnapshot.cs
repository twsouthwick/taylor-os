using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TayOs.Data.Migrations;

[DbContext(typeof(TayOsDbContext))]
public sealed class TayOsDbContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder
            .HasAnnotation("ProductVersion", "10.0.0")
            .HasAnnotation("Relational:MaxIdentifierLength", 63);

        modelBuilder.Entity("TayOs.Data.DataProtectionKeyRecord", entity =>
        {
            entity.Property<string>("FriendlyName")
                .HasMaxLength(256)
                .HasColumnType("character varying(256)");
            entity.Property<string>("Xml")
                .IsRequired()
                .HasColumnType("text");
            entity.HasKey("FriendlyName");
            entity.ToTable("data_protection_keys");
        });

        modelBuilder.Entity("TayOs.Data.OwnerRecord", entity =>
        {
            entity.Property<Guid>("Id").HasColumnType("uuid");
            entity.Property<DateTimeOffset>("CreatedAtUtc").HasColumnType("timestamp with time zone");
            entity.Property<uint>("xmin")
                .IsConcurrencyToken()
                .ValueGeneratedOnAddOrUpdate()
                .HasColumnType("xid");
            entity.HasKey("Id");
            entity.ToTable("owners");
        });

        modelBuilder.Entity("TayOs.Data.MailboxAccount", entity =>
        {
            entity.Property<Guid>("OwnerId").HasColumnType("uuid");
            entity.Property<string>("Alias").HasMaxLength(64).HasColumnType("character varying(64)");
            entity.Property<string>("Provider").IsRequired().HasMaxLength(32).HasColumnType("character varying(32)");
            entity.Property<string>("DisplayName").HasMaxLength(256).HasColumnType("character varying(256)");
            entity.Property<DateTimeOffset>("CreatedAtUtc").HasColumnType("timestamp with time zone");
            entity.Property<DateTimeOffset?>("LastUsedAtUtc").HasColumnType("timestamp with time zone");
            entity.Property<bool>("IsSelected").HasColumnType("boolean");
            entity.Property<uint>("xmin")
                .IsConcurrencyToken()
                .ValueGeneratedOnAddOrUpdate()
                .HasColumnType("xid");
            entity.HasKey("OwnerId", "Alias");
            entity.HasIndex("OwnerId", "IsSelected")
                .IsUnique()
                .HasFilter("\"IsSelected\" = true");
            entity.ToTable("mailbox_accounts");
        });

        modelBuilder.Entity("TayOs.Data.PreparedMailboxOperationRecord", entity =>
        {
            entity.Property<Guid>("OwnerId").HasColumnType("uuid");
            entity.Property<string>("OperationId").IsRequired().HasMaxLength(64).HasColumnType("character varying(64)");
            entity.Property<TayOs.Services.MailboxOperationType>("Type")
                .IsRequired()
                .HasMaxLength(32)
                .HasColumnType("character varying(32)")
                .HasConversion<string>();
            entity.Property<string>("MailboxAlias").IsRequired().HasMaxLength(64).HasColumnType("character varying(64)");
            entity.Property<string>("Folder").IsRequired().HasMaxLength(256).HasColumnType("character varying(256)");
            entity.Property<List<string>>("MessageIds")
                .IsRequired()
                .HasColumnType("text")
                .HasConversion(
                    value => JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
                    value => JsonSerializer.Deserialize<List<string>>(value, (JsonSerializerOptions?)null) ?? new List<string>());
            entity.Property<string>("DestinationFolderId").HasColumnType("text");
            entity.Property<string>("TargetFolderId").HasColumnType("text");
            entity.Property<DateTimeOffset>("ExpiresAtUtc").HasColumnType("timestamp with time zone");
            entity.Property<string>("Summary").IsRequired().HasMaxLength(1024).HasColumnType("character varying(1024)");
            entity.Property<TayOs.Data.PreparedOperationStatus>("Status")
                .IsRequired()
                .HasMaxLength(32)
                .HasColumnType("character varying(32)")
                .HasConversion<string>();
            entity.Property<DateTimeOffset>("CreatedAtUtc").HasColumnType("timestamp with time zone");
            entity.Property<uint>("xmin")
                .IsConcurrencyToken()
                .ValueGeneratedOnAddOrUpdate()
                .HasColumnType("xid");
            entity.HasKey("OwnerId", "OperationId");
            entity.HasIndex("OwnerId", "ExpiresAtUtc");
            entity.HasIndex("OwnerId", "MailboxAlias");
            entity.ToTable("prepared_mailbox_operations");
        });

        modelBuilder.Entity("TayOs.Data.MailboxAccount", entity =>
        {
            entity.HasOne("TayOs.Data.OwnerRecord", null)
                .WithMany()
                .HasForeignKey("OwnerId")
                .OnDelete(DeleteBehavior.Cascade)
                .IsRequired();
        });

        modelBuilder.Entity("TayOs.Data.PreparedMailboxOperationRecord", entity =>
        {
            entity.HasOne("TayOs.Data.MailboxAccount", null)
                .WithMany()
                .HasForeignKey("OwnerId", "MailboxAlias")
                .HasConstraintName("FK_prepared_mailbox_operations_mailbox_accounts")
                .OnDelete(DeleteBehavior.Cascade)
                .IsRequired();
        });
    }
}
