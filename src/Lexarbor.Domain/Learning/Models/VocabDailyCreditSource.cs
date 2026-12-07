namespace Lexarbor.Learning.Domain.Models;

/// <summary>Where a word credited to the daily word count came from. Stored as its number.</summary>
public enum VocabDailyCreditSource : short
{
    UnitPractice = 1,
    ExtraReview = 2,
}
