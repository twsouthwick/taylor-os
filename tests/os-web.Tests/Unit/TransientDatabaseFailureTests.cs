using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TransientDatabaseFailureTests
{
    private static readonly ITransientFailureDetector Transient = new TransientDatabaseFailureDetector();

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
    public void RecognizesTransientDatabaseFailuresEvenWhenWrapped(Exception exception)
    {
        // Arrange

        // Act
        var transient = Transient.IsTransient(exception);

        // Assert
        Assert.True(transient);
    }

    [Theory]
    [MemberData(nameof(PermanentFailures))]
    public void DoesNotTreatDomainOrPermanentFailuresAsTransient(Exception exception)
    {
        // Arrange

        // Act
        var transient = Transient.IsTransient(exception);

        // Assert
        Assert.False(transient);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.ForeignKeyViolation, "FK_account", true)]
    [InlineData(PostgresErrorCodes.ForeignKeyViolation, "FK_other", false)]
    [InlineData(PostgresErrorCodes.UniqueViolation, "FK_account", false)]
    public void OnlyTheNamedForeignKeyViolationMatches(string code, string constraint, bool expected)
    {
        // Arrange
        IForeignKeyViolationDetector detector = new PostgresForeignKeyViolationDetector();
        var postgres = new PostgresException("Rejected write.", "ERROR", "ERROR", code, constraintName: constraint);

        // Act
        var matches = detector.IsForeignKeyViolation(new DbUpdateException("Save failed.", postgres), "FK_account");

        // Assert
        Assert.Equal(expected, matches);
    }
}
