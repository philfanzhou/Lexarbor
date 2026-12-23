using Lexarbor.Learning.Domain.Models;
using Xunit;

namespace Lexarbor.Domain.Tests.Learning;

public sealed class DailyPracticeTests
{
    [Fact]
    public void SlowNewAnswerShortensGapWithoutAddingAQuestion()
    {
        var item = Create(isNew: true);
        item.Record(1, VocabQuestionDirection.EnglishToChinese, ReviewRating.Hard);
        Assert.Equal(4, item.DueAfter);
        Assert.Equal(VocabQuestionDirection.ChineseToEnglish, item.NextDirection);
        item.Record(5, item.NextDirection, ReviewRating.Good);
        Assert.Equal(14, item.DueAfter);
        Assert.Equal(VocabQuestionDirection.EnglishToChinese, item.NextDirection);
        Assert.False(item.Complete);
        item.Record(15, item.NextDirection, ReviewRating.Good);
        Assert.True(item.Complete);
        Assert.Equal(ReviewRating.Hard, item.OverallRating);
    }

    [Theory]
    [InlineData(VocabQuestionDirection.EnglishToChinese, VocabQuestionDirection.ChineseToEnglish)]
    [InlineData(VocabQuestionDirection.ChineseToEnglish, VocabQuestionDirection.EnglishToChinese)]
    [InlineData(VocabQuestionDirection.FillLetters, VocabQuestionDirection.EnglishToChinese)]
    public void ReviewMissShortensTheGapWithoutAddingAnswers(
        VocabQuestionDirection first, VocabQuestionDirection second)
    {
        var item = Create(isNew: false);
        item.Record(1, first, ReviewRating.Again);
        Assert.Equal(3, item.DueAfter);
        Assert.Equal(second, item.NextDirection);
        Assert.False(item.Complete);
        item.Record(4, second, ReviewRating.Good);
        Assert.True(item.Complete);
        Assert.Equal(ReviewRating.Hard, item.OverallRating);
    }

    private static VocabDailyPractice Create(bool isNew) =>
        new() { FirstQuestionId = Guid.NewGuid(), Key = new("word", "meaning"), IsNew = isNew };
}
