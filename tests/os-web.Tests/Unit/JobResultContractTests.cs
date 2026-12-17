using System.Text.Json;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

// Core-owned contracts are covered in tests/TayOs.Core.Tests; JobResult stays in the web app.
[Trait("Category", "Unit")]
public sealed class JobResultContractTests
{
    [Fact]
    public void PersistedJobResultJsonShapeIsUnchanged()
    {
        var result = new JobResult(
            [new TabSummary("s1", "Inbox", "3 read", "Synthetic", "mail")],
            [new RecommendationItem("r1", "Archive", "Synthetic recommendation", 2, "mail")],
            1, 0);

        const string expected =
            """
            {"Summaries":[{"Id":"s1","Title":"Inbox","Value":"3 read","Description":"Synthetic","Source":"mail"}],"Recommendations":[{"Id":"r1","Title":"Archive","Description":"Synthetic recommendation","Priority":2,"Source":"mail"}],"SuccessfulSteps":1,"FailedSteps":0}
            """;
        var json = JsonSerializer.Serialize(result);

        Assert.Equal(expected, json);
        Assert.Equal(result.Summaries, JsonSerializer.Deserialize<JobResult>(json)!.Summaries);
    }
}
