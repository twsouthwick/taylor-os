using Xunit;

namespace TayOs.Tests.Infrastructure;

// xUnit v2 discovers collection definitions only in the test assembly.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AppHostCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "AppHost integration";
}
