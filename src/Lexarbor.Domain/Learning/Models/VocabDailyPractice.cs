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

    private int MinimumAnswers => !IsNew ? 2 : Hesitated ? 4 : 3;

    [JsonIgnore]
    public bool Complete => Unavailable || Answers >= (IsNew ? 8 : 4)
        || Answers >= MinimumAnswers + Misses && Streak >= 2;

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

        var gap = rating == ReviewRating.Again ? 2 : !IsNew ? 10 : Answers switch
        {
            1 => 4,
            2 => 9,
            _ => 16
        };
        DueAfter = position + gap;
    }
}
