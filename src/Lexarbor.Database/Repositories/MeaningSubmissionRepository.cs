using Lexarbor.Database.Entities;
using Lexarbor.Domain.Models;
using Lexarbor.Domain.Repositories;
using Lexarbor.Domain.Services;
using Mapster;
using Microsoft.EntityFrameworkCore;

namespace Lexarbor.Database.Repositories;

public sealed class MeaningSubmissionRepository : IMeaningSubmissionRepository
{
    private readonly VocabularyDbContext _context;

    public MeaningSubmissionRepository(VocabularyDbContext context)
    {
        _context = context;
    }

    public async Task<MeaningSubmission?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        var entity = await _context.MeaningSubmissions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
        return entity == null ? null : ToModel(entity);
    }

    public async Task<List<MeaningSubmission>> GetByIdsAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken = default)
    {
        var entities = await _context.MeaningSubmissions.AsNoTracking()
            .Where(item => ids.Contains(item.Id))
            .ToListAsync(cancellationToken);
        return entities.Select(ToModel).ToList();
    }

    public async Task<MeaningSubmission?> FindReusableAsync(
        string normalizedWord,
        string normalizedPartOfSpeech,
        string meaning,
        CancellationToken cancellationToken = default)
    {
        var candidates = await _context.MeaningSubmissions.AsNoTracking()
            .Where(item => item.NormalizedWord == normalizedWord
                           && item.NormalizedPartOfSpeech == normalizedPartOfSpeech
                           && item.NormalizedMeaning == meaning
                           && item.Status != MeaningSubmissionStatus.Rejected)
            .OrderByDescending(item => item.Status == MeaningSubmissionStatus.Pending)
            .ToListAsync(cancellationToken);
        return candidates
            .Select(ToModel)
            .Where(item => item.Status == MeaningSubmissionStatus.Pending || item.DefinitionKept)
            .OrderByDescending(item => item.CreatedAt)
            .FirstOrDefault();
    }

    public async Task<(List<MeaningSubmission> Items, int TotalCount)> PageAsync(
        MeaningSubmissionStatus status,
        int page,
        int size,
        CancellationToken cancellationToken = default,
        string? reviewerKind = null)
    {
        var query = _context.MeaningSubmissions.AsNoTracking().Where(item => item.Status == status);
        if (reviewerKind != null)
            query = reviewerKind == "unknown" ? query.Where(item => item.ReviewerKind == null) : query.Where(item => item.ReviewerKind == reviewerKind);
        var total = await query.CountAsync(cancellationToken);
        var offset = ((long)page - 1) * size;
        if (offset > int.MaxValue) return ([], total);

        // Pending work is reviewed oldest first; reviewed history reads newest first.
        // Ordered by id as well, so equal timestamps page stably.
        var ordered = status == MeaningSubmissionStatus.Pending
            ? query.OrderBy(item => item.CreatedAtUnixMs).ThenBy(item => item.Id)
            : query.OrderByDescending(item => item.ReviewedAtUnixMs).ThenBy(item => item.Id);
        var entities = await ordered.Skip((int)offset).Take(size).ToListAsync(cancellationToken);
        return (entities.Select(ToModel).ToList(), total);
    }

    public async Task AddAsync(MeaningSubmission submission, CancellationToken cancellationToken = default)
    {
        await _context.MeaningSubmissions.AddAsync(ToEntity(submission, new MeaningSubmissionEntity()), cancellationToken);
    }

    public async Task UpdateAsync(MeaningSubmission submission, CancellationToken cancellationToken = default)
    {
        var entity = await _context.MeaningSubmissions.FindAsync([submission.Id], cancellationToken);
        if (entity != null)
        {
            ToEntity(submission, entity);
        }
    }

    public async Task<MeaningSubmissionAiReviewRecord?> GetReviewByAttemptIdAsync(string attemptId, CancellationToken cancellationToken = default)
    {
        var row = await _context.MeaningSubmissionAiReviews.AsNoTracking().SingleOrDefaultAsync(r => r.AttemptId == attemptId, cancellationToken);
        return row == null ? null : new(row.Id, new(row.AttemptId, row.SubmissionId, row.Verdict,
            row.PartOfSpeech, row.Meaning, row.PhoneticUk, row.PhoneticUs, row.Comment, row.Model,
            DateTimeOffset.FromUnixTimeMilliseconds(row.ReviewedAtUnixMs)), row.Applied);
    }

    public async Task AddReviewAsync(MeaningSubmissionAiReviewRecord record, CancellationToken cancellationToken = default)
    {
        if (!UnitOfWork.OwnsWriteContext(_context))
            throw new InvalidOperationException("AI review records require their submission writer context.");
        var review = record.Review;
        await _context.MeaningSubmissionAiReviews.AddAsync(new()
        {
            Id = record.Id,
            AttemptId = review.AttemptId,
            SubmissionId = review.SubmissionId,
            Verdict = review.Verdict,
            PartOfSpeech = review.PartOfSpeech,
            Meaning = review.Meaning,
            PhoneticUk = review.PhoneticUk,
            PhoneticUs = review.PhoneticUs,
            Comment = review.Comment,
            Model = review.Model,
            ReviewedAtUnixMs = review.ReviewedAt.ToUnixTimeMilliseconds(),
            Applied = record.Applied
        }, cancellationToken);
    }

    public async Task<List<CatalogMeaningMatch>> SearchCatalogAsync(
        string normalizedKeyword,
        int wordLimit,
        CancellationToken cancellationToken = default)
    {
        var enabledWords = _context.Vocabularies.AsNoTracking()
            .Where(word => _context.VocabularyMeanings.Any(meaning =>
                meaning.VocabularyId == word.Id
                && _context.VocabularyBooks.Any(book => book.Id == meaning.BookId && book.Status)));
        var words = await enabledWords
            .Where(word => word.NormalizedWord == normalizedKeyword || word.NormalizedWord.StartsWith(normalizedKeyword))
            .OrderByDescending(word => word.NormalizedWord == normalizedKeyword)
            .ThenBy(word => word.NormalizedWord.Length)
            .ThenBy(word => word.NormalizedWord)
            .ThenBy(word => word.Id)
            .Take(wordLimit)
            .Select(word => new { word.Id, word.Word, word.NormalizedWord, word.PhoneticUk, word.PhoneticUs })
            .ToListAsync(cancellationToken);
        var ids = words.Select(word => word.Id).ToList();
        var meanings = await (
                from meaning in _context.VocabularyMeanings.AsNoTracking()
                join book in _context.VocabularyBooks.AsNoTracking() on meaning.BookId equals book.Id
                where book.Status && ids.Contains(meaning.VocabularyId)
                orderby book.DisplayOrder, book.BookName, book.Id, meaning.NormalizedPartOfSpeech, meaning.NormalizedMeaning
                select new { meaning.VocabularyId, meaning.Id, meaning.BookId, book.BookName, meaning.PartOfSpeech, meaning.Meaning, meaning.PhoneticUk, meaning.PhoneticUs, Key = meaning.NormalizedMeaning.ToLower() })
            .ToListAsync(cancellationToken);
        return words.SelectMany(word => meanings
                .Where(meaning => meaning.VocabularyId == word.Id)
                .Select(meaning => new CatalogMeaningMatch(
                    word.Id, word.Word, word.NormalizedWord, word.PhoneticUk, word.PhoneticUs,
                    meaning.BookId, meaning.BookName, meaning.Id, meaning.PartOfSpeech, meaning.Meaning, meaning.Key,
                    AudioSelectionService.GetPronunciation(
                        new(word.Id, word.Word, word.PhoneticUk, word.PhoneticUs),
                        new(meaning.Id, meaning.PartOfSpeech, meaning.Meaning, meaning.PhoneticUk, meaning.PhoneticUs)))))
            .ToList();
    }

    public async Task<List<Vocabulary>> GetCatalogWordDistractorsAsync(
        string excludeNormalizedWord,
        string excludeNormalizedMeaning,
        int count,
        CancellationToken cancellationToken = default)
    {
        // A word qualifies when one of its meanings sits in an enabled book and
        // none of its meanings anywhere is the asked definition: such a word
        // would answer the question too.
        var entities = await _context.Vocabularies
            .FromSqlInterpolated($"""
                SELECT v.*
                FROM vocabulary AS v
                WHERE lower(trim(v.word)) <> {excludeNormalizedWord}
                  AND EXISTS (
                      SELECT 1
                      FROM vocabulary_meaning AS m
                      INNER JOIN vocabulary_book AS b ON b.id = m.book_id
                      WHERE m.vocabulary_id = v.id AND b.status)
                  AND NOT EXISTS (
                      SELECT 1
                      FROM vocabulary_meaning AS same
                      WHERE same.vocabulary_id = v.id
                        AND lower(trim(same.meaning)) = {excludeNormalizedMeaning})
                ORDER BY random()
                LIMIT {count * 4}
                """)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return entities
            .DistinctBy(entity => entity.Word.Trim().ToLowerInvariant(), StringComparer.Ordinal)
            .Take(count)
            .Adapt<List<Vocabulary>>();
    }

    public async Task<List<VocabularyMeaning>> GetCatalogMeaningDistractorsAsync(
        string excludeNormalizedWord,
        string excludeNormalizedMeaning,
        int count,
        CancellationToken cancellationToken = default)
    {
        var entities = await _context.VocabularyMeanings
            .FromSqlInterpolated($"""
                WITH per_word AS (
                    SELECT
                        m.*,
                        row_number() OVER (PARTITION BY m.vocabulary_id ORDER BY random()) AS word_rank
                    FROM vocabulary_meaning AS m
                    INNER JOIN vocabulary_book AS b ON b.id = m.book_id
                    INNER JOIN vocabulary AS v ON v.id = m.vocabulary_id
                    WHERE b.status
                      AND lower(trim(v.word)) <> {excludeNormalizedWord}
                      AND lower(trim(m.meaning)) <> {excludeNormalizedMeaning})
                SELECT id, vocabulary_id, book_id, part_of_speech, phonetic_uk, phonetic_us, meaning,
                       normalized_part_of_speech, normalized_meaning, example, created_at, updated_at, insertion_order
                FROM per_word
                WHERE word_rank = 1
                ORDER BY random()
                LIMIT {count * 4}
                """)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return entities
            .DistinctBy(entity => entity.Meaning.Trim(), StringComparer.Ordinal)
            .Take(count)
            .Adapt<List<VocabularyMeaning>>();
    }

    private static MeaningSubmission ToModel(MeaningSubmissionEntity entity) => new()
    {
        Id = entity.Id,
        Source = entity.Source,
        Word = entity.Word,
        PartOfSpeech = entity.PartOfSpeech,
        Meaning = entity.Meaning,
        Example = entity.Example,
        Status = entity.Status,
        ResultBookId = entity.ResultBookId,
        ResultWordId = entity.ResultWordId,
        ResultMeaningId = entity.ResultMeaningId,
        ResultWord = entity.ResultWord,
        ResultMeaning = entity.ResultMeaning,
        ResultPartOfSpeech = entity.ResultPartOfSpeech,
        ReviewComment = entity.ReviewComment,
        ReviewerKind = entity.ReviewerKind,
        AiReviewVerdict = entity.AiReviewVerdict,
        CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(entity.CreatedAtUnixMs),
        UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(entity.UpdatedAtUnixMs),
        ReviewedAt = entity.ReviewedAtUnixMs is { } reviewed ? DateTimeOffset.FromUnixTimeMilliseconds(reviewed) : null
    };

    private static MeaningSubmissionEntity ToEntity(MeaningSubmission model, MeaningSubmissionEntity entity)
    {
        entity.Id = model.Id;
        entity.Source = model.Source;
        entity.Word = model.Word;
        entity.PartOfSpeech = model.PartOfSpeech;
        entity.Meaning = model.Meaning;
        entity.Example = model.Example;
        entity.Status = model.Status;
        entity.ResultBookId = model.ResultBookId;
        entity.ResultWordId = model.ResultWordId;
        entity.ResultMeaningId = model.ResultMeaningId;
        entity.ResultWord = model.ResultWord;
        entity.ResultMeaning = model.ResultMeaning;
        entity.ResultPartOfSpeech = model.ResultPartOfSpeech;
        entity.ReviewComment = model.ReviewComment;
        entity.ReviewerKind = model.ReviewerKind;
        entity.AiReviewVerdict = model.AiReviewVerdict;
        entity.CreatedAtUnixMs = model.CreatedAt.ToUnixTimeMilliseconds();
        entity.UpdatedAtUnixMs = model.UpdatedAt.ToUnixTimeMilliseconds();
        entity.ReviewedAtUnixMs = model.ReviewedAt?.ToUnixTimeMilliseconds();
        return entity;
    }
}
