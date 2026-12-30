using System.Net;
using TayOs.Models;
using TayOs.Services;
using Xunit;
using static TayOs.Calendar.Tests.CalendarTestHost;

namespace TayOs.Calendar.Tests;

[Trait("Category", "Unit")]
public sealed class CalendarChangeJobTests
{
    private static readonly DateOnly From = new(2026, 8, 1);
    private static readonly DateOnly Until = new(2026, 8, 15);

    [Fact]
    public async Task APreviewSavesTheReviewedChangesWithoutWritingToTheProvider()
    {
        // Arrange
        await using var test = await CreateAsync();
        var destination = test.Connect("destination");
        var source = test.Connect("source");
        var change = new CalendarChangeRequest(new(destination, "dest"), From, Until, new(source, "source"));

        // Act
        var preview = await test.RunAsync(Preview(change), destination);

        // Assert
        Assert.Empty(test.Provider.Writes);
        Assert.True(test.Provider.SawPreviewSource);
        Assert.Equal("Review the exact Synthetic changes before applying.", preview.Outcome.Message);
        Assert.Contains(preview.Outcome.Result.Summaries, step => step.Description == "2026-08-01 to 2026-08-15 UTC (end excluded).");
        Assert.Equal(["first", "second", "third"], preview.Outcome.Result.Summaries.Skip(1).Select(step => step.Id));
        var saved = Assert.Single(test.Store.Plans);
        Assert.Equal((test.Owner, preview.Id, destination, Now.AddMinutes(15)),
            (saved.OwnerId, saved.PreviewId, saved.ConnectionAlias, saved.Expires));
    }

    [Fact]
    public async Task APreviewForADifferentConnectionThanItsJobIsStale()
    {
        // Arrange
        await using var test = await CreateAsync();
        var destination = test.Connect("destination");
        var other = test.Connect("other");
        var change = new CalendarChangeRequest(new(destination, "dest"), From, Until);

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(Preview(change), other));

        // Assert
        Assert.Equal("calendar_preview_stale", Assert.IsType<JobFailedException>(error).ErrorCode);
        Assert.Empty(test.Store.Plans);
    }

    [Fact]
    public async Task AnApprovedPreviewSendsEachChangeOnceWhileHoldingTheOwnerLock()
    {
        // Arrange
        await using var test = await CreateAsync();
        var destination = test.Connect("destination");
        var preview = await PreviewAsync(test, destination);
        var holds = new List<int>();
        test.Provider.AfterWrite = _ =>
        {
            holds.Add(test.Store.OpenHolds);
            return Task.CompletedTask;
        };

        // Act
        var apply = await test.RunAsync(Apply(preview), destination);

        // Assert
        Assert.Equal("Synthetic calendar changes applied.", apply.Outcome.Message);
        Assert.Equal(["first", "second", "third"], test.Provider.Writes);
        Assert.Equal(["Applied", "Applied", "Applied"], apply.Steps);
        Assert.Equal([1, 1, 1], holds);
        Assert.Equal(0, test.Store.OpenHolds);
    }

    [Fact]
    public async Task ApplyRechecksProviderDataBeforeMakingAnyWrites()
    {
        // Arrange
        await using var test = await CreateAsync();
        var destination = test.Connect("destination");
        var preview = await PreviewAsync(test, destination);
        test.Provider.EventChanged = true;

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(Apply(preview), destination));

        // Assert
        Assert.Equal("calendar_preview_stale", Assert.IsType<JobFailedException>(error).ErrorCode);
        Assert.Empty(test.Provider.Writes);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("reconnected")]
    [InlineData("unknown")]
    [InlineData("other-connection")]
    public async Task AnIneligiblePreviewIsRejectedBeforeAnyWrite(string reason)
    {
        // Arrange
        await using var test = await CreateAsync();
        var destination = test.Connect("destination");
        var other = test.Connect("other");
        var preview = await PreviewAsync(test, destination);
        if (reason == "expired")
            test.Clock.Advance(TimeSpan.FromMinutes(15));
        else if (reason == "reconnected")
            test.Reconnect(destination);
        else if (reason == "unknown")
            preview = Guid.NewGuid();

        // Act
        var error = await Record.ExceptionAsync(() =>
            test.RunAsync(Apply(preview), reason == "other-connection" ? other : destination));

        // Assert
        Assert.Equal("calendar_preview_stale", Assert.IsType<JobFailedException>(error).ErrorCode);
        Assert.Empty(test.Provider.Writes);
    }

    [Fact]
    public async Task AnotherOwnersPreviewIsStaleEvenWhenTheStoreReturnsIt()
    {
        // Arrange
        await using var test = await CreateAsync();
        var destination = test.Connect("destination");
        var preview = await PreviewAsync(test, destination);
        var other = await test.OpenOtherOwnerAsync();

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(Apply(preview), destination, owner: other));

        // Assert
        Assert.Equal("calendar_preview_stale", Assert.IsType<JobFailedException>(error).ErrorCode);
        Assert.Empty(test.Provider.Writes);
    }

    [Theory]
    [InlineData("transport", "Outcome unconfirmed", "Synthetic did not confirm the outcome. Reconcile it with a fresh preview; do not replay.")]
    [InlineData("unconfirmed", "Outcome unconfirmed", "Synthetic did not confirm the outcome. Reconcile it with a fresh preview; do not replay.")]
    [InlineData("rejected", "Failed", "An event changed.")]
    public async Task AFailedWriteStopsTheApplyWithoutRetryingAndRecordsItsOutcome(string failure, string state, string message)
    {
        // Arrange
        await using var test = await CreateAsync();
        var destination = test.Connect("destination");
        var preview = await PreviewAsync(test, destination);
        test.Provider.AfterWrite = change => change.Key != "second" ? Task.CompletedTask : throw (failure switch
        {
            "unconfirmed" => new CalendarChangeFailureException("calendar_write_unconfirmed", "The write wasn't confirmed.",
                CalendarChangeFailureKind.OutcomeUnconfirmed),
            "rejected" => new CalendarChangeFailureException("calendar_stale_event", "An event changed."),
            _ => new HttpRequestException("The provider may have applied the change.", null, HttpStatusCode.ServiceUnavailable)
        });

        // Act
        var apply = await test.RunAsync(Apply(preview), destination);

        // Assert
        Assert.Equal(["first", "second"], test.Provider.Writes);
        Assert.Equal(["Applied", state, "Untouched"], apply.Steps);
        Assert.Equal((1, 1), (apply.Outcome.Result.SuccessfulSteps, apply.Outcome.Result.FailedSteps));
        Assert.Equal(message, apply.Outcome.Message);
        Assert.Equal(0, test.Store.OpenHolds);
    }

    [Fact]
    public async Task APreviewThatExpiresDuringTheApplySendsNoFurtherChanges()
    {
        // Arrange
        await using var test = await CreateAsync();
        var destination = test.Connect("destination");
        var preview = await PreviewAsync(test, destination);
        test.Provider.AfterWrite = _ =>
        {
            test.Clock.Advance(TimeSpan.FromMinutes(15));
            return Task.CompletedTask;
        };

        // Act
        var apply = await test.RunAsync(Apply(preview), destination);

        // Assert
        Assert.Equal(["first"], test.Provider.Writes);
        Assert.Equal(["Applied", "Failed", "Untouched"], apply.Steps);
        Assert.Equal("The calendar connections or preview changed. Create a fresh preview.", apply.Outcome.Message);
    }

    [Fact]
    public async Task AnApplyThatLostItsLeaseSendsNothing()
    {
        // Arrange
        await using var test = await CreateAsync();
        var destination = test.Connect("destination");
        var preview = await PreviewAsync(test, destination);
        var applyId = Guid.NewGuid();
        test.Store.LoseLease(applyId);

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(Apply(preview), destination, applyId));

        // Assert
        Assert.Equal("calendar_unavailable", Assert.IsType<JobFailedException>(error).ErrorCode);
        Assert.Empty(test.Provider.Writes);
        Assert.Equal(0, test.Store.OpenHolds);
    }

    [Fact]
    public async Task AnApplyForAnAccountWithoutCalendarChangesExplainsWhyAndSendsNothing()
    {
        // Arrange
        await using var test = await CreateAsync();
        var destination = test.Connect("destination");
        var preview = await PreviewAsync(test, destination);
        test.RemoveCalendarChanges(destination);

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(Apply(preview), destination));

        // Assert
        var failure = Assert.IsType<JobFailedException>(error);
        Assert.Equal("calendar_changes_not_supported", failure.ErrorCode);
        Assert.Equal("Synthetic calendars can't be changed here. No calendar changes were made.", failure.UserMessage);
        Assert.Empty(test.Provider.Writes);
    }

    private static async Task<Guid> PreviewAsync(CalendarTestHost test, string destination) =>
        (await test.RunAsync(Preview(new(new(destination, "dest"), From, Until)), destination)).Id;
}
