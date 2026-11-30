using Lexarbor.Learning.Domain.Calendar;
using Lexarbor.Learning.Domain.Models;
using Lexarbor.Learning.Domain.Repositories;
using Lexarbor.Learning.Domain.Services;
using Xunit;

namespace Lexarbor.Domain.Tests.Learning;

public sealed class VocabularyCheckInCalendarTests
{
    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(9999, 12, 31)]
    public async Task CalendarIncludesTheFirstAndLastRepresentableDay(int year, int month, int day)
    {
        var date = new DateOnly(year, month, day);
        var instant = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var plan = new VocabularyCheckInPlan(Guid.NewGuid(), VocabPlanStatus.Active, instant, instant,
            new VocabularyPlanReactivation(instant, instant));
        var service = new VocabularyCheckInService(new History(new(true, [plan], [date])),
            new Clock(instant), new LearningCalendar(TimeZoneInfo.Utc));

        var result = await service.GetAsync(Guid.NewGuid(), date, date, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(1, result.CurrentStreak);
        Assert.Equal(new VocabularyCheckInDay(date, VocabularyCheckInService.CheckedIn), Assert.Single(result.Days));
    }

    private sealed class History(VocabularyCheckInHistory history) : IVocabularyCheckInRepository
    {
        public Task<VocabularyCheckInHistory> ReadAsync(Guid studentId, CancellationToken cancellationToken) =>
            Task.FromResult(history);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
