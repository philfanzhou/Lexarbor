using Lexarbor.Database.Entities;
using Lexarbor.Domain.Exceptions;
using Lexarbor.Domain.Models;
using Lexarbor.Domain.Repositories;
using Lexarbor.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace Lexarbor.Database.Repositories;

public sealed class AudioReadRepository(VocabularyDbContext context) : IAudioReadRepository, IAudioPublicReadRepository
{
    public async Task<AudioTargetPage> SearchTargetsAsync(AudioTargetQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var transaction = await ReadSnapshot.BeginAsync(context, cancellationToken);
            if (query.BookId != null && !await context.VocabularyBooks.AsNoTracking().AnyAsync(row => row.Id == query.BookId, cancellationToken))
                throw new ResourceNotFoundException("Vocabulary book was not found.");
            var wordsQuery = context.Vocabularies.AsNoTracking().Where(word => query.BookId == null
                || context.VocabularyMeanings.Any(meaning => meaning.VocabularyId == word.Id && meaning.BookId == query.BookId));
            if (query.Status is null)
            {
                var page = await ReadPageAsync(wordsQuery, query, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return page;
            }

            var items = new List<AudioTarget>();
            var count = 0;
            var skip = (long)(query.Page - 1) * query.Size;
            void Add(AudioReadSnapshot snapshot, AudioLocale locale)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (query.Locale != null && query.Locale != locale) return;
                var selection = AudioSelectionService.Select(snapshot, locale);
                if (query.Status != null && query.Status != selection.Status) return;
                if (count >= skip && items.Count < query.Size)
                    items.Add(new(snapshot.Word.WordId, snapshot.Meaning?.MeaningId, selection));
                count++;
            }

            // Scan bounded batches rather than materializing the whole catalogue.
            // Both phases and the total share the same deferred read transaction.
            const int batchSize = 200;
            for (var offset = 0; ; offset += batchSize)
            {
                var words = await wordsQuery.OrderBy(word => word.Id).Skip(offset).Take(batchSize).ToListAsync(cancellationToken);
                if (words.Count == 0) break;
                var ids = words.Select(word => word.Id).ToList();
                var bindings = (await ReadBindingsAsync(ids, [], cancellationToken)).ToLookup(b => b.WordId);
                foreach (var word in words)
                {
                    var snapshot = new AudioReadSnapshot(new(word.Id, word.Word, word.PhoneticUk, word.PhoneticUs), null,
                        bindings[word.Id].ToList());
                    foreach (var locale in Enum.GetValues<AudioLocale>()) Add(snapshot, locale);
                }
            }
            var meaningsQuery = context.VocabularyMeanings.AsNoTracking().Where(meaning =>
                (query.BookId == null || meaning.BookId == query.BookId)
                && context.VocabularyAudioBindings.Any(binding => binding.MeaningId == meaning.Id));
            for (var offset = 0; ; offset += batchSize)
            {
                var meanings = await meaningsQuery.OrderBy(meaning => meaning.Id).Skip(offset).Take(batchSize).ToListAsync(cancellationToken);
                if (meanings.Count == 0) break;
                var ids = meanings.Select(meaning => meaning.VocabularyId).Distinct().ToList();
                var words = await context.Vocabularies.AsNoTracking().Where(word => ids.Contains(word.Id)).ToDictionaryAsync(word => word.Id, cancellationToken);
                var bindings = (await ReadBindingsAsync(ids, meanings.Select(meaning => meaning.Id).ToList(), cancellationToken)).ToLookup(b => b.WordId);
                foreach (var meaning in meanings)
                {
                    var word = words[meaning.VocabularyId];
                    var snapshot = new AudioReadSnapshot(new(word.Id, word.Word, word.PhoneticUk, word.PhoneticUs),
                        new(meaning.Id, meaning.PartOfSpeech, meaning.Meaning, meaning.PhoneticUk, meaning.PhoneticUs), bindings[word.Id].Where(binding =>
                            binding.MeaningId == null || binding.MeaningId == meaning.Id).ToList());
                    foreach (var locale in Enum.GetValues<AudioLocale>())
                        if (snapshot.Bindings.Any(binding => binding.MeaningId == meaning.Id && binding.Locale == locale))
                            Add(snapshot, locale);
                }
            }
            await transaction.CommitAsync(cancellationToken);
            return new(items, count, (int)(((long)count + query.Size - 1) / query.Size));
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    // Without a status filter every word contributes one row per requested locale.
    // Meaning overrides follow in meaning/locale order, unique by database constraint.
    // Count both ranges in the same snapshot and evaluate selection only for this page.
    private async Task<AudioTargetPage> ReadPageAsync(IQueryable<VocabularyEntity> words,
        AudioTargetQuery query, CancellationToken ct)
    {
        AudioLocale[] locales = query.Locale is { } locale ? [locale] : Enum.GetValues<AudioLocale>();
        var wordCount = checked(await words.CountAsync(ct) * locales.Length);
        var overrides = from binding in context.VocabularyAudioBindings.AsNoTracking()
                        join meaning in context.VocabularyMeanings.AsNoTracking() on binding.MeaningId equals meaning.Id
                        where (query.BookId == null || meaning.BookId == query.BookId)
                           && (query.Locale == null || binding.Locale == query.Locale)
                        select new { meaning, binding.Locale };
        var total = checked(wordCount + await overrides.CountAsync(ct));
        var start = ((long)query.Page - 1) * query.Size;
        var items = new List<AudioTarget>();
        var pages = (int)(((long)total + query.Size - 1) / query.Size);
        if (start >= total) return new(items, total, pages);

        if (start < wordCount)
        {
            int offset = (int)start % locales.Length;
            var take = (offset + query.Size + locales.Length - 1) / locales.Length;
            var rows = await words.OrderBy(word => word.Id).Skip((int)start / locales.Length).Take(take)
                .Select(w => new { w.Id, w.Word, w.PhoneticUk, w.PhoneticUs }).ToListAsync(ct);
            var bindings = (await ReadBindingsAsync(rows.Select(w => w.Id).ToList(), [], ct)).ToLookup(b => b.WordId);
            foreach (var word in rows)
            {
                var snapshot = new AudioReadSnapshot(new(word.Id, word.Word, word.PhoneticUk, word.PhoneticUs),
                    null, bindings[word.Id].ToList());
                foreach (var language in locales)
                {
                    if (offset > 0) { offset--; continue; }
                    if (items.Count < query.Size)
                        items.Add(new(word.Id, null, AudioSelectionService.Select(snapshot, language)));
                }
            }
        }

        if (items.Count < query.Size && total > wordCount)
        {
            var rows = await (from row in overrides
                              join word in context.Vocabularies.AsNoTracking() on row.meaning.VocabularyId equals word.Id
                              orderby row.meaning.Id, row.Locale == AudioLocale.EnGb ? 0 : 1
                              select new
                              {
                                  word.Id,
                                  word.Word,
                                  word.PhoneticUk,
                                  word.PhoneticUs,
                                  row.Locale,
                                  MeaningId = row.meaning.Id,
                                  row.meaning.PartOfSpeech,
                                  row.meaning.Meaning,
                                  Uk = row.meaning.PhoneticUk,
                                  Us = row.meaning.PhoneticUs
                              }).Skip((int)Math.Max(0, start - wordCount)).Take(query.Size - items.Count).ToListAsync(ct);
            var bindings = (await ReadBindingsAsync(rows.Select(r => r.Id).Distinct().ToList(),
                rows.Select(r => r.MeaningId).Distinct().ToList(), ct)).ToLookup(b => b.WordId);
            foreach (var row in rows)
            {
                var snapshot = new AudioReadSnapshot(new(row.Id, row.Word, row.PhoneticUk, row.PhoneticUs),
                    new(row.MeaningId, row.PartOfSpeech, row.Meaning, row.Uk, row.Us),
                    bindings[row.Id].Where(b => b.MeaningId == null || b.MeaningId == row.MeaningId).ToList());
                items.Add(new(row.Id, row.MeaningId, AudioSelectionService.Select(snapshot, row.Locale)));
            }
        }
        ct.ThrowIfCancellationRequested();
        return new(items, total, pages);
    }

    private async Task<List<AudioBinding>> ReadBindingsAsync(List<string> wordIds, List<string> meaningIds, CancellationToken cancellationToken)
    {
        var rows = await (from binding in context.VocabularyAudioBindings.AsNoTracking()
                          join asset in context.AudioAssets.AsNoTracking() on binding.AssetId equals asset.Id
                          where wordIds.Contains(binding.WordId) && (binding.MeaningId == null || meaningIds.Contains(binding.MeaningId))
                          select new { binding, asset }).ToListAsync(cancellationToken);
        return rows.Select(row => ToBinding(row.binding, row.asset)).ToList();
    }

    private static AudioBinding ToBinding(VocabularyAudioBindingEntity binding, AudioAssetEntity asset)
        => new(binding.WordId, binding.MeaningId, binding.Locale,
            new AudioAsset(asset.Id, new(asset.Bucket, asset.ObjectKey), asset.Sha256,
                asset.ByteLength, asset.ContentType, asset.CreatedAtUnixMs, asset.FirstPublishedAtUnixMs), binding.SourceRevision);

    public Task<AudioReadSnapshot> GetSnapshotAsync(string wordId, string? meaningId,
        CancellationToken cancellationToken) => ReadSnapshotAsync(null, wordId, meaningId, cancellationToken);

    public Task<AudioReadSnapshot> GetPublicSnapshotAsync(string bookId, string wordId, string? meaningId,
        CancellationToken cancellationToken) => ReadSnapshotAsync(bookId, wordId, meaningId, cancellationToken);

    private async Task<AudioReadSnapshot> ReadSnapshotAsync(string? bookId, string wordId, string? meaningId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var transaction = await ReadSnapshot.BeginAsync(context, cancellationToken);
            if (bookId != null)
            {
                var book = await context.VocabularyBooks.AsNoTracking()
                    .SingleOrDefaultAsync(row => row.Id == bookId, cancellationToken)
                    ?? throw new ResourceNotFoundException("Vocabulary book was not found.");
                if (!book.Status) throw new BusinessRuleException("Vocabulary book is disabled.");
                if (!await context.VocabularyMeanings.AsNoTracking().AnyAsync(row => row.BookId == bookId
                    && row.VocabularyId == wordId && (meaningId == null || row.Id == meaningId), cancellationToken))
                    throw new ResourceNotFoundException("Vocabulary audio target was not found.");
            }
            // No tracking: an edit or import on this scoped context must never
            // make later audio reads reuse an older word/meaning instance.
            var word = await context.Vocabularies.AsNoTracking().SingleOrDefaultAsync(row => row.Id == wordId, cancellationToken)
                ?? throw new ResourceNotFoundException("Vocabulary word was not found.");
            AudioMeaningInput? meaning = null;
            if (meaningId != null)
            {
                var row = await context.VocabularyMeanings.AsNoTracking()
                    .SingleOrDefaultAsync(row => row.Id == meaningId && row.VocabularyId == wordId, cancellationToken)
                    ?? throw new ResourceNotFoundException("Vocabulary meaning was not found.");
                meaning = new(row.Id, row.PartOfSpeech, row.Meaning, row.PhoneticUk, row.PhoneticUs);
            }
            var bindings = await (from binding in context.VocabularyAudioBindings.AsNoTracking()
                                  join asset in context.AudioAssets.AsNoTracking() on binding.AssetId equals asset.Id
                                  where binding.WordId == wordId && (binding.MeaningId == null || binding.MeaningId == meaningId)
                                  select new { binding, asset }).ToListAsync(cancellationToken);
            var result = new AudioReadSnapshot(new(word.Id, word.Word, word.PhoneticUk, word.PhoneticUs), meaning,
                bindings.Select(row => ToBinding(row.binding, row.asset)).ToList());
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }
}
