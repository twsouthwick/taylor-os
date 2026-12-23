using TayOs.Cards;
using TayOs.Mail;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Testing.Plugin;

/// <summary>
/// A sample Inbox sync or classification that reads no mailbox and changes nothing, contributed by the test plugin
/// rather than the platform's synthetic dashboard handler.
/// </summary>
public sealed class TestSampleMailJobHandler : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        var classify = context.Job.Kind == MailJobKinds.ClassifyMessages;
        string[] steps = classify ? ["Loaded sample inbox messages", "Saved sample suggestions"] : ["Loaded sample inbox messages"];
        var result = context.PartialResult ?? new JobResult([], [], 0, 0);
        for (var index = context.Checkpoint; index < steps.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var summary = new TabSummary($"{context.Job.Id}-{index}", payload.Title, steps[index], payload.Description, payload.Source);
            result = result with { Summaries = [.. result.Summaries, summary], SuccessfulSteps = result.SuccessfulSteps + 1 };
            await context.ReportAsync(index + 1, (index + 1) * 90 / steps.Length, steps[index], result, cancellationToken);
        }

        if (classify)
        {
            const string title = "Review sample follow-up";
            const string description = "Synthetic suggestion only; no provider was contacted.";
            var recommendation = new RecommendationItem($"{context.Job.Id}-review", title, description, Priority: 2, Source: payload.Source)
                .WithCard(Card.Create()
                    .Text(title, heading: true)
                    .Text(description, subtle: true)
                    .Facts(new Fact("Mailbox", payload.Source), new Fact("Suggested step", "Reply"))
                    .Build($"{title}: {description}"));
            result = (result with { Recommendations = [recommendation] }).WithCard(Card.Create()
                .Text("Sample inbox classified", heading: true)
                .Facts([.. result.Summaries.Select((summary, index) => new Fact($"Step {index + 1}", summary.Value))])
                .Text("No provider changes were made.", subtle: true)
                .Build("Sample inbox classified. No provider changes were made."));
        }

        return new JobOutcome(result, "Synthetic run complete. No provider changes were made.");
    }
}
