namespace TayOs.Services.News;

public sealed class FeedInputException(string message, bool transient = false, int? status = null) : Exception(message)
{
    public bool IsTransient { get; } = transient;
    public int? Status { get; } = status;
}
