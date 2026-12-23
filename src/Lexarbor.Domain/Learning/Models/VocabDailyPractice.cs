using System.Text.Json.Serialization;

namespace Lexarbor.Learning.Domain.Models;

/// <summary>One assigned meaning. Positions count answered daily questions, including other meanings.</summary>
public sealed class VocabDailyPractice
{
    public required CardKey Key { get; init; }
    public required Guid FirstQuestionId { get; init; }
    public required bool IsNew { get; init; }
    [JsonInclude] public int Answers { get; private set; }
    [JsonInclude] public int Misses { get; private set; }
    [JsonInclude] public int Streak { get; private set; }
    [JsonInclude] public bool Hesitated { get; private set; }
    [JsonInclude] public int LastPosition { get; private set; }
    [JsonInclude] public int DueAfter { get; private set; }
    [JsonInclude] public VocabQuestionDirection LastDirection { get; private set; }
    public bool Unavailable { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MemoryCard? BeforePractice { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RatedAt { get; set; }

    public static int RequiredAnswers(bool isNew) => isNew ? 3 : 2;

    [JsonIgnore]
    public bool Complete => Unavailable || Answers >= RequiredAnswers(IsNew);

    [JsonIgnore]
    public ReviewRating OverallRating => Streak == 0 || Misses >= 2 ? ReviewRating.Again
        : Misses > 0 || Hesitated ? ReviewRating.Hard : ReviewRating.Good;

    [JsonIgnore]
    public VocabQuestionDirection NextDirection => LastDirection == VocabQuestionDirection.EnglishToChinese
        ? VocabQuestionDirection.ChineseToEnglish : VocabQuestionDirection.EnglishToChinese;

    public void Record(int position, VocabQuestionDirection direction, ReviewRating rating)
    {
        LastPosition = position;
        LastDirection = direction;
        Answers++;
        if (rating == ReviewRating.Again)
        {
            Misses++;
            Streak = 0;
        }
        else
        {
            Streak++;
            Hesitated |= rating == ReviewRating.Hard;
        }

        var normalGap = !IsNew ? 10 : Answers == 1 ? 4 : 9;
        var gap = rating switch
        {
            ReviewRating.Again => 2,
            ReviewRating.Hard => Math.Max(3, normalGap / 2),
            _ => normalGap
        };
        DueAfter = position + gap;
    }
}
