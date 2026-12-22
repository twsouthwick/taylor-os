namespace TayOs.Models;

public static class TodayPaperJobKinds
{
    /// <summary>Copilot's editorial selection for The Today Paper, on request or on the owner's daily schedule.</summary>
    public static JobKind CurateTodayPaper { get; } = new("CurateTodayPaper");
}
