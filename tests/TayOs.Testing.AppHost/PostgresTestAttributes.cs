using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace TayOs.Tests.Infrastructure;

[TraitDiscoverer(PostgresTraitDiscoverer.TypeName, "TayOs.Testing.AppHost")]
public sealed class PostgresFactAttribute : FactAttribute, ITraitAttribute;

[TraitDiscoverer(PostgresTraitDiscoverer.TypeName, "TayOs.Testing.AppHost")]
public sealed class PostgresTheoryAttribute : TheoryAttribute, ITraitAttribute;

public sealed class PostgresTraitDiscoverer : ITraitDiscoverer
{
    internal const string TypeName = "TayOs.Tests.Infrastructure.PostgresTraitDiscoverer";

    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute)
    {
        yield return new("Category", "Integration");
        yield return new("Database", "Postgres");
    }
}
