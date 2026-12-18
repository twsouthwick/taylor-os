using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using TayOs.Data;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TransientDatabaseFailureTests
{
    private static NpgsqlException ConnectionLoss() => new("Connection lost.", new IOException("Connection reset."));

    public static TheoryData<Exception> TransientFailures() => new()
    {
        ConnectionLoss(),
        new PostgresException("Serialization failure.", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure),
        new InvalidOperationException("An exception has been raised that is likely due to a transient failure.", ConnectionLoss()),
        new RetryLimitExceededException("Retry limit exceeded.", new InvalidOperationException("Wrapped.")),
        new DbUpdateException("Save failed.", ConnectionLoss()),
        new AggregateException(new InvalidOperationException("Domain."), ConnectionLoss()),
    };

    public static TheoryData<Exception> PermanentFailures() => new()
    {
        new InvalidOperationException("Confirm a completed cleanup preview before queueing cleanup."),
        new NpgsqlException("Protocol error."),
        new PostgresException("Duplicate key.", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation),
        new InvalidOperationException("Wrapped domain failure.", new ArgumentException("Bad alias.")),
        new DbUpdateException("Constraint.", new PostgresException("Duplicate key.", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation)),
        new OperationCanceledException("Stopping.", ConnectionLoss()),
    };

    [Theory]
    [MemberData(nameof(TransientFailures))]
    public void RecognizesTransientDatabaseFailuresEvenWhenWrapped(Exception exception) =>
        Assert.True(TransientDatabaseFailure.IsTransient(exception));

    [Theory]
    [MemberData(nameof(PermanentFailures))]
    public void DoesNotTreatDomainOrPermanentFailuresAsTransient(Exception exception) =>
        Assert.False(TransientDatabaseFailure.IsTransient(exception));
}
