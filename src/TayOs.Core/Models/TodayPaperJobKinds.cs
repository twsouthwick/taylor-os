namespace TayOs.Models;

public static class TodayPaperJobKinds
{
    /// <summary>Copilot's on-demand editorial selection for The Today Paper.</summary>
    public static JobKind CurateTodayPaper { get; } = new("CurateTodayPaper");
}
