using System.Text.Json.Serialization;
using TayOs.Models;

namespace TayOs.Services;

internal static class CalendarJobResults
{
    private const string CalendarPlanSection = "CalendarPlan";

    extension(JobResult result)
    {
        /// <summary>The calendar preview a PreviewCalendarChanges job saved, which its apply job confirms.</summary>
        public CalendarChangePlan? CalendarPlan => result.GetSection<CalendarChangePlan>(CalendarPlanSection);

        public JobResult WithCalendarPlan(CalendarChangePlan plan) => result.WithSection(CalendarPlanSection, plan);
    }
}

