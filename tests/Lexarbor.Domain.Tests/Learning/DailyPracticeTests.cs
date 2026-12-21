using Lexarbor.Learning.Domain.Models;
using Xunit;

namespace Lexarbor.Domain.Tests.Learning;

public sealed class DailyPracticeTests
{
    [Fact]
    public void SlowNewAnswerAddsAFourthPassWithLongerGaps()
    {
        var item = Create(isNew: true);
        item.Record(1, VocabQuestionDirection.EnglishToChinese, ReviewRating.Hard);
        Assert.Equal(5, item.DueAfter);
        Assert.Equal(VocabQuestionDirection.ChineseToEnglish, item.NextDirection);
        item.Record(6, item.NextDirection, ReviewRating.Good);
        Assert.Equal(15, item.DueAfter);
        Assert.Equal(VocabQuestionDirection.EnglishToChinese, item.NextDirection);
        item.Record(16, item.NextDirection, ReviewRating.Good);
        Assert.Equal(32, item.DueAfter);
        Assert.False(item.Complete);
        item.Record(33, item.NextDirection, ReviewRating.Good);
        Assert.True(item.Complete);
    }

    [Theory]
    [InlineData(VocabQuestionDirection.EnglishToChinese, VocabQuestionDirection.ChineseToEnglish)]
    [InlineData(VocabQuestionDirection.ChineseToEnglish, VocabQuestionDirection.EnglishToChinese)]
    [InlineData(VocabQuestionDirection.FillLetters, VocabQuestionDirection.EnglishToChinese)]
    public void ReviewMissShortensTheGapAndRequiresTwoMoreCorrectAnswers(
        VocabQuestionDirection first, VocabQuestionDirection second)
    {
        var item = Create(isNew: false);
        item.Record(1, first, ReviewRating.Good);
        Assert.Equal(11, item.DueAfter);
        Assert.Equal(second, item.NextDirection);
        item.Record(12, second, ReviewRating.Again);
        Assert.Equal(14, item.DueAfter);
        item.Record(15, item.NextDirection, ReviewRating.Good);
        Assert.False(item.Complete);
        item.Record(26, item.NextDirection, ReviewRating.Good);
        Assert.True(item.Complete);
    }

    private static VocabDailyPractice Create(bool isNew) =>
        new() { FirstQuestionId = Guid.NewGuid(), Key = new("word", "meaning"), IsNew = isNew };
}
