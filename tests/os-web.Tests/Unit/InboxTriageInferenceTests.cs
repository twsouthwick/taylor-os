using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class InboxTriageInferenceTests
{
    [Fact]
    public void ConversationHtmlKeepsVisibleTextAndDiscardsEmbeddedCode()
    {
        var text = MailHtmlToText.Instance.Convert(
            "<p>Inbox reply</p><img src='https://example.test/tracker'><script>Hidden text</script>");

        Assert.Equal("Inbox reply", text.Trim());
    }
}
