using Lexarbor.Learning.Domain.Calendar;
using Lexarbor.Learning.Domain.Models;
using Lexarbor.Learning.Domain.Repositories;

namespace Lexarbor.Learning.Domain.Services;

public sealed class VocabularyCheckInService(IVocabularyCheckInRepository repository, TimeProvider clock,
    LearningCalendar calendar)
{
    private const int MinTimezoneOffsetMinutes = -720;
    private const int MaxTimezoneOffsetMinutes = 840;

    public const int MaxRangeDays = 62;
    public const string CheckedIn = "checkedIn";
    public const string Missed = "missed";
    public const string NoPlan = "noPlan";
    public const string Pending = "pending";
    public const string Future = "future";

    public async Task<VocabularyCheckIns?> GetAsync(Guid studentId, DateOnly from, DateOnly to,
        int tzOffsetMinutes = 0, CancellationToken cancellationToken = default)
    {
        if (studentId == Guid.Empty) throw new ArgumentException("Student id is required.", nameof(studentId));
        if (tzOffsetMinutes is < MinTimezoneOffsetMinutes or > MaxTimezoneOffsetMinutes) throw new ArgumentOutOfRangeException(nameof(tzOffsetMinutes));
        if (to < from || to.DayNumber - from.DayNumber + 1 > MaxRangeDays)
            throw new ArgumentOutOfRangeException(nameof(to), $"Send a date range of at most {MaxRangeDays} days.");
        cancellationToken.ThrowIfCancellationRequested();
        var today = LocalDate(clock.GetUtcNow());
        var history = await repository.ReadAsync(studentId, cancellationToken).ConfigureAwait(false);
        if (!history.StudentExists) return null;

        return Project(studentId, history, from, to, today, cancellationToken);
    }

    public VocabularyCheckIns Project(Guid studentId, VocabularyCheckInHistory history, DateOnly from, DateOnly to,
        DateOnly today, CancellationToken cancellationToken)
    {
        var coverage = history.Plans.Select(plan => Coverage(plan, today)).ToList();
        var checkedIn = history.CheckedInDates.ToHashSet();
        string State(DateOnly date) =>
            date > today ? Future
            : checkedIn.Contains(date) ? CheckedIn
            : !coverage.Any(item => item.Covers(date)) ? NoPlan
            : date == today ? Pending : Missed;

        var days = new List<VocabularyCheckInDay>(to.DayNumber - from.DayNumber + 1);
        for (var day = from.DayNumber; day <= to.DayNumber; day++)
        {
            var date = DateOnly.FromDayNumber(day);
            days.Add(new(date, State(date)));
        }

        DateOnly? firstPlanDate = coverage.Count == 0 ? null : coverage.Min(item => item.Start);
        var earliest = new[] { firstPlanDate ?? DateOnly.MaxValue, checkedIn.Count == 0 ? DateOnly.MaxValue : checkedIn.Min() }.Min();
        var streak = 0;
        var lastStreakDay = checkedIn.Contains(today) ? today.DayNumber : today.DayNumber - 1;
        for (var day = lastStreakDay; day >= earliest.DayNumber; day--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = State(DateOnly.FromDayNumber(day));
            if (state == CheckedIn) streak++;
            else if (state == Missed) break;
        }

        return new VocabularyCheckIns(studentId, today, firstPlanDate, checkedIn.Count, streak, days);
    }

    private DateOnly LocalDate(DateTimeOffset instant) =>
        calendar.From(instant);

    private PlanCoverage Coverage(VocabularyCheckInPlan plan, DateOnly today)
    {
        var start = LocalDate(plan.CreatedAt);
        var end = plan.Status == VocabPlanStatus.Active ? today : LocalDate(plan.UpdatedAt);
        if (plan.Reactivation is not { } reactivation) return new(start, end, null, null);
        // The days between completion and reactivation of a restored plan are not covered for continuous plans.
        return new(start, end, LocalDate(reactivation.CompletedAt),
            LocalDate(reactivation.ReactivatedAt));
    }

    private sealed record PlanCoverage(DateOnly Start, DateOnly End, DateOnly? CompletedOn, DateOnly? ReactivatedOn)
    {
        public bool Covers(DateOnly date) => date >= Start && date <= End
            && !(CompletedOn is { } completed && ReactivatedOn is { } reactivated && date > completed && date < reactivated);
    }
}
