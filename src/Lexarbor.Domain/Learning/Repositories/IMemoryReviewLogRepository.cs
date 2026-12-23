using Lexarbor.Learning.Domain.Models;

namespace Lexarbor.Learning.Domain.Repositories;

public interface IMemoryReviewLogRepository
{
    Task ReviseAsync(MemoryReviewLog log, CancellationToken cancellationToken);

    Task AddAsync(MemoryReviewLog log, CancellationToken cancellationToken = default);
}
