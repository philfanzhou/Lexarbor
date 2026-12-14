using Lexarbor.Domain.Exceptions;
using Lexarbor.Domain.Models;
using Lexarbor.Domain.Repositories;

namespace Lexarbor.Domain.Services;

public sealed class VocabularyRelationService(IVocabularyRelationRepository repository,
    IUnitOfWork unitOfWork, TimeProvider time, IVocabularyExpansionRepository expansions)
{
    public const int MaxBatchSize = 100;

    public async Task<VocabularyRelation> GetAsync(string id, CancellationToken cancellationToken = default) =>
        await repository.GetAsync(Required(id, "Relation ID"), cancellationToken)
        ?? throw new ResourceNotFoundException("Vocabulary relation was not found.");

    public async Task<VocabularyRelationPage> ListAsync(string? wordId, VocabularyRelationQuery query,
        CancellationToken cancellationToken = default)
    {
        if (query.Direction is not ("both" or "incoming" or "outgoing")
            || (query.Type != null && !VocabularyRelationTypes.IsValid(query.Type))
            || (query.Status != null && query.Status is not ("confirmed" or "needs_review"))
            || query.Page is < 1 or > 1_000_000 || query.Size is < 1 or > 100)
            throw new DomainValidationException("The relation query is invalid.");
        if (wordId != null)
        {
            wordId = Required(wordId, "Word ID");
            if (!await repository.WordExistsAsync(wordId, cancellationToken))
                throw new ResourceNotFoundException("Vocabulary word was not found.");
        }
        return await repository.ListAsync(wordId, query, cancellationToken);
    }

    public Task<VocabularyRelationCreation> CreateAsync(VocabularyRelationInput input,
        CancellationToken cancellationToken = default)
    {
        input = Normalize(input);
        cancellationToken.ThrowIfCancellationRequested();
        return unitOfWork.ExecuteWordSetWriteAsync([input.SourceWordId, input.TargetWordId], () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return CreateInsideAsync(input, "manual", null);
        });
    }

    public async Task<VocabularyRelation> GetWithMeaningPairsAsync(string id, CancellationToken cancellationToken)
    {
        var relation = await GetAsync(id, cancellationToken);
        return await WithMeaningPairsAsync(relation, cancellationToken);
    }

    public Task<VocabularyRelation> RecoverMeaningPairAsync(string id, long expectedVersion, CancellationToken cancellationToken)
    {
        ValidateVersion(expectedVersion);
        cancellationToken.ThrowIfCancellationRequested();
        return unitOfWork.ExecuteCatalogWriteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await GetWithMeaningPairsAsync(id, CancellationToken.None);
            if (current.Version != expectedVersion) throw VersionConflict();
            if (current.MeaningPairs is { Count: > 0 }) return current;
            var pair = await expansions.ReadHistoricalMeaningPairAsync(current, CancellationToken.None)
                ?? throw new ConflictException("The expansion record does not establish a current meaning pair.");
            await repository.AddMeaningPairAsync(current.Id, pair, CancellationToken.None);
            var updated = await AdvanceVersionAsync(current, CancellationToken.None);
            return updated with { MeaningPairs = [pair] };
        });
    }

    internal async Task<VocabularyRelation> AdvanceVersionAsync(VocabularyRelation current, CancellationToken cancellationToken)
    {
        var updated = current with
        {
            Version = checked(current.Version + 1),
            UpdatedAtUnixMs = Math.Max(time.GetUtcNow().ToUnixTimeMilliseconds(), current.UpdatedAtUnixMs)
        };
        if (!await repository.ReplaceAsync(updated, current.Version, cancellationToken)) throw VersionConflict();
        return updated;
    }

    public Task<VocabularyRelationBatchResult> CreateBatchAsync(IReadOnlyList<VocabularyRelationInput?> inputs,
        CancellationToken cancellationToken = default)
    {
        if (inputs.Count is < 1 or > MaxBatchSize)
            throw new DomainValidationException($"A relation batch must contain 1 to {MaxBatchSize} items.");
        var normalized = inputs.Select((input, index) =>
        {
            try { return Normalize(input); }
            catch (DomainValidationException error)
            { throw new DomainValidationException(IndexedMessage(index, error)); }
        }).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        var endpoints = normalized.SelectMany(input => new[] { input.SourceWordId, input.TargetWordId }).ToArray();
        return unitOfWork.ExecuteWordSetWriteAsync(endpoints, async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batchId = Guid.NewGuid().ToString();
            var items = new List<VocabularyRelation>();
            var created = 0;
            for (var index = 0; index < normalized.Length; index++)
            {
                try
                {
                    var result = await CreateInsideAsync(normalized[index], "import", batchId);
                    items.Add(result.Relation);
                    if (result.Created) created++;
                }
                catch (ResourceNotFoundException error)
                { throw new ResourceNotFoundException(IndexedMessage(index, error)); }
                catch (ConflictException error)
                { throw new ConflictException(IndexedMessage(index, error)); }
                catch (DomainValidationException error)
                { throw new DomainValidationException(IndexedMessage(index, error)); }
            }
            return new VocabularyRelationBatchResult(items, created, items.Count - created);
        });
    }

    public Task<VocabularyRelation> ReplaceAsync(string id, VocabularyRelationInput input, long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        id = Required(id, "Relation ID");
        input = Normalize(input);
        ValidateVersion(expectedVersion);
        cancellationToken.ThrowIfCancellationRequested();
        return unitOfWork.ExecuteCatalogWriteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await GetAsync(id);
            if (current.Version != expectedVersion) throw VersionConflict();
            await RequireWordsAsync(input);
            var equivalent = await repository.FindAsync(input.SourceWordId, input.TargetWordId, input.Type, CancellationToken.None);
            if (equivalent != null && equivalent.Id != id)
                throw new ConflictException("An equivalent vocabulary relation already exists.");
            var changed = current.SourceWordId != input.SourceWordId || current.TargetWordId != input.TargetWordId
                || current.Type != input.Type || current.UsageNote != input.UsageNote;
            var now = Math.Max(time.GetUtcNow().ToUnixTimeMilliseconds(), current.UpdatedAtUnixMs);
            var updated = current with
            {
                SourceWordId = input.SourceWordId,
                TargetWordId = input.TargetWordId,
                Type = input.Type,
                UsageNote = input.UsageNote,
                Status = input.Confirm ? "confirmed" : changed ? "needs_review" : current.Status,
                ReviewReason = input.Confirm ? null : changed ? "relation_changed" : current.ReviewReason,
                LastConfirmedAtUnixMs = input.Confirm ? now : current.LastConfirmedAtUnixMs,
                UpdatedAtUnixMs = now,
                Version = checked(current.Version + 1)
            };
            if (!await repository.ReplaceAsync(updated, expectedVersion, CancellationToken.None)) throw VersionConflict();
            if (input.MeaningPairs != null)
                await repository.ReplaceMeaningPairsAsync(updated, input.MeaningPairs.OfType<VocabularyRelationMeaningPair>().ToArray(), CancellationToken.None);
            return await WithMeaningPairsAsync(updated, CancellationToken.None);
        });
    }

    public Task DeleteAsync(string id, long expectedVersion, CancellationToken cancellationToken = default)
    {
        id = Required(id, "Relation ID");
        ValidateVersion(expectedVersion);
        cancellationToken.ThrowIfCancellationRequested();
        return unitOfWork.ExecuteCatalogWriteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await repository.GetAsync(id, CancellationToken.None);
            if (current == null) return 0;
            if (current.Version != expectedVersion || !await repository.DeleteAsync(id, expectedVersion, CancellationToken.None))
                throw VersionConflict();
            return 0;
        });
    }

    internal async Task<VocabularyRelationCreation> CreateInsideAsync(VocabularyRelationInput input, string origin, string? reference)
    {
        await RequireWordsAsync(input);
        var current = await repository.FindAsync(input.SourceWordId, input.TargetWordId, input.Type, CancellationToken.None);
        if (current != null)
        {
            if (current.UsageNote != input.UsageNote)
                throw new ConflictException("An equivalent vocabulary relation has different content; update it explicitly.");
            // Replays never confirm an existing relation or overwrite its initial provenance.
            var existing = await WithMeaningPairsAsync(current, CancellationToken.None);
            if (input.MeaningPairs != null && !input.MeaningPairs.ToHashSet().SetEquals(existing.MeaningPairs ?? []))
                throw new ConflictException("An equivalent vocabulary relation has different meaning pairs; update it explicitly.");
            return new(existing, false);
        }
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var relation = new VocabularyRelation(Guid.NewGuid().ToString(), input.SourceWordId, input.TargetWordId,
            input.Type, input.UsageNote, input.Confirm ? "confirmed" : "needs_review",
            input.Confirm ? null : "new_relation", origin, reference, 1, now, now, input.Confirm ? now : null);
        await repository.AddAsync(relation, CancellationToken.None);
        await unitOfWork.SaveChangesAsync();
        if (input.MeaningPairs is not { Count: > 0 } pairs) return new(relation, true);
        var meaningPairs = pairs.OfType<VocabularyRelationMeaningPair>().ToArray();
        await repository.ReplaceMeaningPairsAsync(relation, meaningPairs, CancellationToken.None);
        return new(relation with { MeaningPairs = meaningPairs }, true);
    }

    private async Task<VocabularyRelation> WithMeaningPairsAsync(VocabularyRelation relation, CancellationToken cancellationToken)
    {
        var pairs = await repository.GetMeaningPairsAsync(relation.Id, cancellationToken);
        return relation with { MeaningPairs = pairs.Count == 0 ? null : pairs };
    }

    private async Task RequireWordsAsync(VocabularyRelationInput input)
    {
        if (!await repository.WordExistsAsync(input.SourceWordId, CancellationToken.None)
            || !await repository.WordExistsAsync(input.TargetWordId, CancellationToken.None))
            throw new ResourceNotFoundException("Source or target vocabulary word was not found.");
    }

    private static VocabularyRelationInput Normalize(VocabularyRelationInput? input)
    {
        if (input == null) throw new DomainValidationException("A vocabulary relation is required.");
        var type = Required(input.Type, "Type");
        if (!VocabularyRelationTypes.IsValid(type)) throw new DomainValidationException("The relation type is invalid.");
        var note = string.IsNullOrWhiteSpace(input.UsageNote) ? null : input.UsageNote.Trim();
        if (note?.Length > 2000 || note?.Contains('\0') == true)
            throw new DomainValidationException("Usage note must contain at most 2000 characters and no null characters.");
        if (input.MeaningPairs is { } pairs && (pairs.Count > 100 || pairs.Count > 0 && !input.Confirm
            || pairs.Any(pair => pair == null || !ValidMeaningId(pair.SourceMeaningId) || !ValidMeaningId(pair.TargetMeaningId))
            || pairs.Distinct().Count() != pairs.Count))
            throw new DomainValidationException("Supply up to 100 distinct meaning pairs on a confirmed relation.");
        return input with
        {
            SourceWordId = Required(input.SourceWordId, "Source word ID"),
            TargetWordId = Required(input.TargetWordId, "Target word ID"),
            Type = type,
            UsageNote = note
        };
    }

    private static string IndexedMessage(int index, Exception error) => $"Relation at index {index}: {error.Message}";

    private static bool ValidMeaningId(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0') && value == value.Trim();

    private static string Required(string? value, string name) => string.IsNullOrWhiteSpace(value) || value.Contains('\0')
        ? throw new DomainValidationException($"{name} is required and must not contain null characters.") : value.Trim();
    private static void ValidateVersion(long version)
    {
        if (version < 1 || version == long.MaxValue)
            throw new DomainValidationException("Expected version must be a positive, incrementable integer.");
    }
    private static ConflictException VersionConflict() => new("The vocabulary relation has changed; reload it before editing.");
}
