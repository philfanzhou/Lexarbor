namespace Lexarbor.Learning.Domain.Repositories;

public sealed record TaskQuestionAudioTarget(string WordId, string BookId, string MeaningId, bool Unlocked);

public interface ITaskQuestionAudioRepository
{
    Task<TaskQuestionAudioTarget?> FindAudioTargetAsync(Guid studentId, Guid questionId, CancellationToken ct);
}
