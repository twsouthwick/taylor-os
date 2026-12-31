namespace TayOs.Today;

public static class TodayModule
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds The Today Paper: the edition built from saved sources, Copilot's curation job through <c>IChatClient</c> and
        /// its daily schedule in the <c>today</c> schema. Source modules register their own scoped section contributors.
        /// </summary>
        public ITayOsBuilder AddToday() => builder
            .AddTodayModel()
            .AddTodayPaperSource()
            .AddTodayPaperCuration()
            .AddTodayPaperRetention()
            .AddTodayPaperSchedule();
    }
}
