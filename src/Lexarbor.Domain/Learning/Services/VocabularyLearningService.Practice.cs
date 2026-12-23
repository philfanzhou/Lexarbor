using Lexarbor.Learning.Domain.Models;

namespace Lexarbor.Learning.Domain.Services;

public sealed partial class VocabularyLearningService
{
    private async Task<(MemoryCard Card, bool Created)> RecordMemoryAsync(VocabIssuedQuestion question,
        VocabAttempt attempt, VocabPlanDay? day, CancellationToken cancellationToken)
    {
        var key = new CardKey(question.WordKey, question.MeaningKey);
        var tasks = day?.Tasks;
        var practice = tasks?.Practice.Find(item => item.Key == key);
        var priorRating = practice?.OverallRating;
        var assigned = tasks is { LegacyDay: false } && tasks.QuestionIds.Contains(question.Id)
            && question.Kind is VocabQuestionKind.New or VocabQuestionKind.Review;
        if (assigned)
        {
            if (practice is null)
            {
                practice = new VocabDailyPractice { Key = key, IsNew = question.Kind == VocabQuestionKind.New, FirstQuestionId = question.Id };
                tasks!.Practice.Add(practice);
            }
            practice.Record(tasks!.Practice.Sum(item => item.Answers) + 1, question.Direction, attempt.Rating);
        }

        if (practice is not null && priorRating.HasValue)
        {
            var current = await _cardRepository.FindAsync(question.StudentId, key.WordKey, key.MeaningKey, cancellationToken)
                .ConfigureAwait(false);
            if (current is not null)
            {
                // Extra review records an attempt but cannot revise an assigned grade.
                if (assigned && priorRating != practice.OverallRating)
                    current = await _memoryService.ReviseDailyRatingAsync(current, practice, cancellationToken).ConfigureAwait(false);
                return (current, false);
            }
        }
        return await _memoryService.RecordAsync(question.StudentId, key.WordKey, key.MeaningKey, attempt.Rating,
            attempt.AnsweredAt, question.PlanId, cancellationToken, assigned ? practice : null).ConfigureAwait(false);
    }

    private async Task FinishPracticeAsync(VocabPlanDay day, VocabDailyPractice item, Guid studentId,
        CancellationToken cancellationToken)
    {
        // Once the last answer is recorded, no extra batch can change this event.
        item.BeforePractice = null;
        item.RatedAt = null;
        var tasks = day.Tasks!;
        if (item.IsNew)
        {
            var word = item.Key.WordKey;
            if (tasks.LearnedWords.Contains(word)) return;
            var meanings = tasks.Practice.Where(other => other.Key.WordKey == word).ToList();
            if (meanings.Any(other => !other.Complete)) return;
            // A meaning answered before the upgrade already has a card but no practice entry.
            // An unanswered or expired first question has neither and must still be served.
            var missing = tasks.NewKeys.Where(key => key.WordKey == word).Except(meanings.Select(other => other.Key)).ToList();
            if (missing.Count > 0)
            {
                var existing = await _cardRepository.FindExistingKeysAsync(studentId, missing, cancellationToken).ConfigureAwait(false);
                if (!missing.All(existing.Contains)) return;
            }
            tasks.LearnedWords.Add(word);
            day.NewWordsLearned++;
        }
        else
        {
            var completed = tasks.FillReviews.Contains(item.Key) ? tasks.FillReviewed : day.ReviewedInScope;
            if (!completed.Contains(item.Key)) completed.Add(item.Key);
        }
    }

    private async Task<List<VocabIssuedQuestion>> PickDailyQuestionsAsync(VocabPlan plan, VocabPlanDay day,
        bool learning, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tasks = day.Tasks!;
        if (learning && LearningCompleted(day) >= LearningRequired(day)) return [];
        var position = tasks.Practice.Sum(item => item.Answers);
        var started = tasks.Practice.Select(item => item.Key).Concat(day.ReviewedInScope).Concat(tasks.FillReviewed).ToHashSet();
        var repeats = tasks.Practice.Where(item => !item.Complete && (learning || day.DueInScope.Contains(item.Key)))
            .OrderBy(item => item.DueAfter).ThenBy(item => item.LastPosition).ToList();

        foreach (var item in repeats.Where(item => item.DueAfter <= position))
        {
            var repeat = await RepeatAsync(item).ConfigureAwait(false);
            if (repeat is not null) return [repeat];
        }

        if (learning)
        {
            if (day.NewWordsLearned < tasks.NewRequired && (tasks.NewKeys.Any(key => !started.Contains(key))
                || tasks.NewWords.Select(word => word.WordKey).Distinct().Count() < tasks.NewRequired))
            {
                var fresh = await PickNewWordQuestionsAsync(plan, VocabQuestionKind.New, tasks.NewWords,
                    tasks.UnavailableNewMeanings, tasks.LearnedWords, day.DueInScope.Concat(tasks.FillReviews),
                    tasks.NewRequired - day.NewWordsLearned, day.NewWordsTarget, now, cancellationToken).ConfigureAwait(false);
                if (fresh.Count > 0) return fresh;
                // Keep the slots of words whose first pass is finished but whose repeats are not.
                var open = tasks.Practice.Where(item => item.IsNew && !item.Complete)
                    .Select(item => item.Key.WordKey).Distinct().Count();
                tasks.NewRequired = Math.Min(tasks.NewRequired, day.NewWordsLearned + open);
            }
            var fill = await CreateDailyReviewsAsync(plan, tasks.FillReviews, started, now, cancellationToken).ConfigureAwait(false);
            if (fill.Count > 0) return fill;
            if (LearningCompleted(day) >= LearningRequired(day)) return [];
        }

        // Use assigned reviews to space the remaining new words, without transferring their credit.
        var reviews = await CreateDailyReviewsAsync(plan, day.DueInScope, started, now, cancellationToken).ConfigureAwait(false);
        if (reviews.Count > 0) return reviews;

        // A short queue must drain without waiting for a timer or inventing more words.
        foreach (var item in repeats.Where(item => !item.Complete).OrderBy(item => item.LastPosition))
        {
            var repeat = await RepeatAsync(item).ConfigureAwait(false);
            if (repeat is not null) return [repeat];
        }
        return [];

        async Task<VocabIssuedQuestion?> RepeatAsync(VocabDailyPractice item)
        {
            var first = await _questionRepository.FindByIdAsync(item.FirstQuestionId, cancellationToken).ConfigureAwait(false);
            if (first is null) throw new VocabQuestionNotFoundException(item.FirstQuestionId);
            var direction = item.NextDirection;
            var alternate = direction == VocabQuestionDirection.ChineseToEnglish
                ? VocabQuestionDirection.EnglishToChinese : VocabQuestionDirection.ChineseToEnglish;
            // Tiny books may support spelling alone. Keep those review cards eligible for a second pass.
            VocabQuestionDirection?[] choices = item.IsNew ? [direction, alternate] : [direction, alternate, null];
            foreach (var choice in choices)
            {
                var request = new VocabQuestionSpec(first.WordId, first.BookId, first.MeaningId, first.UnitId,
                    VocabGenerationMode.Review, Choice: choice);
                var (spec, generated) = await GenerateWithUnitFallbackAsync(request, cancellationToken).ConfigureAwait(false);
                if (generated is null) continue;
                var entry = new VocabularyScopeEntry(first.WordId, first.WordKey, first.MeaningId, first.MeaningKey, spec.UnitId);
                var question = BuildIssuedQuestion(plan.StudentId, plan.Id, first.BookId, first.Kind, entry,
                    spec.UnitId, spec, generated, null, now);
                question.Source = first.Source;
                // A same-day drill must never become a first attempt in tomorrow's assignment.
                if (_calendar.From(question.ExpiresAt) > day.LocalDate)
                {
                    var midnight = day.LocalDate.AddDays(1).ToDateTime(TimeOnly.MinValue);
                    question.ExpiresAt = TimeZoneInfo.ConvertTimeToUtc(midnight, _calendar.TimeZone).AddTicks(-10);
                }
                return question;
            }

            // The target is no longer available. Preserve the completed first pass.
            item.Unavailable = true;
            await FinishPracticeAsync(day, item, plan.StudentId, cancellationToken).ConfigureAwait(false);
            return null;
        }
    }
}
