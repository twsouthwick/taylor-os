namespace TayOs.Today;

public static class TodayModule
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds The Today Paper: the edition built from saved sources, Copilot's curation job through <c>IChatClient</c> and
        /// its daily schedule in the <c>today</c> schema. Mail, calendar and News are read through the Core contracts their
        /// modules register; a section shows as disabled when its module isn't added.
        /// </summary>
        public ITayOsBuilder AddToday() => builder
            .AddTodayModel()
            .AddTodayPaperSource()
            .AddTodayPaperCuration()
            .AddTodayPaperSchedule();
    }
}
