using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

internal sealed class PrivateAgentDefinition : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public Guid Id { get; set; }
    public int CurrentRevision { get; set; }
    public bool Archived { get; set; }
}

internal sealed class PrivateAgentRevision : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public Guid DefinitionId { get; set; }
    public int Version { get; set; }
    public required string ProtectedConfiguration { get; set; }
}

internal sealed class PrivateAgentDefinitionConfiguration : IEntityTypeConfiguration<PrivateAgentDefinition>
{
    public void Configure(EntityTypeBuilder<PrivateAgentDefinition> entity)
    {
        entity.ToTable("private_agent_definitions");
        entity.HasKey(definition => new { definition.OwnerId, definition.Id });
        entity.HasOne<OwnerRecord>().WithMany().HasForeignKey(definition => definition.OwnerId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class PrivateAgentRevisionConfiguration : IEntityTypeConfiguration<PrivateAgentRevision>
{
    public void Configure(EntityTypeBuilder<PrivateAgentRevision> entity)
    {
        entity.ToTable("private_agent_revisions");
        entity.HasKey(revision => new { revision.OwnerId, revision.DefinitionId, revision.Version });
        entity.HasOne<PrivateAgentDefinition>().WithMany()
            .HasForeignKey(revision => new { revision.OwnerId, Id = revision.DefinitionId }).OnDelete(DeleteBehavior.Cascade);
    }
}
