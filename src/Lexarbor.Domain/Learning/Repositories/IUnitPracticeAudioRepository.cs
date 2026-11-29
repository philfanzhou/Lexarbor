namespace Lexarbor.Learning.Domain.Repositories;

public sealed record PracticeAudioTarget(string WordId, string BookId, string MeaningId, bool Unlocked);

public interface IUnitPracticeAudioRepository
{
    Task<PracticeAudioTarget?> FindAudioTargetAsync(Guid studentId, Guid questionId, CancellationToken ct);
}
