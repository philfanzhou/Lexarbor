using Lexarbor.Domain.Exceptions;
using Lexarbor.Domain.Models;
using Lexarbor.Domain.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lexarbor.Domain.Tests;

public class VocabularyBookUnitTests : TestBase
{
    private readonly VocabularyBookUnitService _service;
    private readonly VocabularyService _importService;

    public VocabularyBookUnitTests()
    {
        _service = new VocabularyBookUnitService(
            _bookRepository,
            _meaningRepository,
            _bookUnitRepository,
            _meaningUnitRepository,
            _unitOfWork);
        _importService = new VocabularyService(
            _vocabularyRepository,
            _bookRepository,
            _meaningRepository,
            _bookUnitRepository,
            _meaningUnitRepository,
            _unitOfWork);
    }

    [Fact]
    public async Task CreateAndRead_StoresEightUnitsInUnitOrder()
    {
        var book = await CreateBookAsync();

        for (var number = 1; number <= 8; number++)
        {
            var unit = await _service.CreateAsync(book.Id, number, number == 2 ? " Unit 2 " : null);
            Assert.Equal(book.Id, unit.BookId);
            Assert.Equal(number, unit.Number);
            // Whitespace-only titles count as absent; real ones are trimmed to
            // display text.
            Assert.Equal(number == 2 ? "Unit 2" : null, unit.Title);
        }

        var units = await _service.GetByBookAsync(book.Id);
        Assert.Equal(8, units.Count);
        Assert.Equal(Enumerable.Range(1, 8), units.Select(unit => unit.Number));
    }

    [Fact]
    public async Task Create_DuplicateNumberWithinOneBook_IsRejected()
    {
        var book = await CreateBookAsync();
        await _service.CreateAsync(book.Id, 2, null);

        await Assert.ThrowsAsync<ConflictException>(
            () => _service.CreateAsync(book.Id, 2, "Second try"));
        Assert.Single(await _service.GetByBookAsync(book.Id));
    }

    [Fact]
    public async Task Create_SameNumberInDifferentBooks_Coexists()
    {
        var first = await CreateBookAsync();
        var second = await CreateBookAsync();

        await _service.CreateAsync(first.Id, 6, null);
        var otherBookUnit = await _service.CreateAsync(second.Id, 6, null);

        var firstUnits = await _service.GetByBookAsync(first.Id);
        var secondUnits = await _service.GetByBookAsync(second.Id);
        Assert.Equal(6, Assert.Single(firstUnits).Number);
        Assert.Equal(otherBookUnit.Id, Assert.Single(secondUnits).Id);
        Assert.Equal(2, await _dbContext.VocabularyBookUnits.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_NonPositiveNumberOrMissingBook_IsRejected()
    {
        var book = await CreateBookAsync();

        await Assert.ThrowsAsync<DomainValidationException>(
            () => _service.CreateAsync(book.Id, 0, null));
        await Assert.ThrowsAsync<DomainValidationException>(
            () => _service.CreateAsync(book.Id, -3, null));
        await Assert.ThrowsAsync<ResourceNotFoundException>(
            () => _service.CreateAsync("no-such-book", 1, null));
        Assert.Empty(await _service.GetByBookAsync(book.Id));
    }

    /// <summary>
    /// The domain service is the intended path, but the database has to keep a
    /// cross-book assignment unrepresentable even for a caller that writes past
    /// it, and a rejected save must not leave the other rows of the same save
    /// behind.
    /// </summary>
    [Fact]
    public async Task Membership_WrittenAcrossBooksAtTheDatabaseLevel_IsRejectedEntirely()
    {
        var bookA = await CreateBookAsync();
        var bookB = await CreateBookAsync();
        var unitInA = await _service.CreateAsync(bookA.Id, 1, null);
        var (_, meaningInB) = await _importService.AddOrUpdateAsync(
            new Vocabulary { Word = "apple" },
            new VocabularyMeaning { BookId = bookB.Id, PartOfSpeech = "n.", Meaning = "苹果" });
        var (_, meaningInA) = await _importService.AddOrUpdateAsync(
            new Vocabulary { Word = "banana" },
            new VocabularyMeaning { BookId = bookA.Id, PartOfSpeech = "n.", Meaning = "香蕉" });

        // One legitimate assignment and one that moves book B's meaning into
        // book A's unit, saved together: the composite foreign keys reject the
        // pair and the implicit transaction keeps the legitimate half from
        // surviving on its own.
        await _meaningUnitRepository.AddAsync(new VocabularyMeaningUnit
        {
            UnitId = unitInA.Id,
            MeaningId = meaningInA.Id,
            BookId = bookA.Id
        });
        await _meaningUnitRepository.AddAsync(new VocabularyMeaningUnit
        {
            UnitId = unitInA.Id,
            MeaningId = meaningInB.Id,
            BookId = bookB.Id
        });

        await Assert.ThrowsAsync<ConflictException>(
            () => _unitOfWork.SaveChangesAsync(TestContext.Current.CancellationToken));
        _dbContext.ChangeTracker.Clear();

        Assert.Equal(0, await _dbContext.VocabularyMeaningUnits.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteUnit_RemovesOnlyItsAssignments()
    {
        var book = await CreateBookAsync();
        var unit2 = await _service.CreateAsync(book.Id, 2, null);
        var unit6 = await _service.CreateAsync(book.Id, 6, null);
        var (_, meaning) = await _importService.AddOrUpdateAsync(
            new Vocabulary { Word = "come true" },
            new VocabularyMeaning { BookId = book.Id, PartOfSpeech = "phrase", Meaning = "（梦想等）实现" });
        // Assignments are created through the repository, as the batch import does in production.
        await _meaningUnitRepository.AddAsync(new VocabularyMeaningUnit { UnitId = unit2.Id, MeaningId = meaning.Id, BookId = book.Id });
        await _meaningUnitRepository.AddAsync(new VocabularyMeaningUnit { UnitId = unit6.Id, MeaningId = meaning.Id, BookId = book.Id });
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        await _service.DeleteAsync(book.Id, unit2.Id);

        Assert.Null(await _bookUnitRepository.GetByIdAsync(unit2.Id, TestContext.Current.CancellationToken));
        // The meaning, its word, and the surviving unit's assignment are all
        // still there.
        Assert.NotNull(await _meaningRepository.GetByIdAsync(meaning.Id));
        Assert.Equal(1, await _dbContext.Vocabularies.CountAsync(TestContext.Current.CancellationToken));
        var remaining = await _dbContext.VocabularyMeaningUnits.AsNoTracking().Where(u => u.UnitId == unit6.Id).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(meaning.Id, Assert.Single(remaining).MeaningId);

        await Assert.ThrowsAsync<ResourceNotFoundException>(
            () => _service.DeleteAsync(book.Id, unit2.Id));
    }

    [Fact]
    public async Task Update_KeepsOwnNumberAndNormalizesTitle()
    {
        var book = await CreateBookAsync();
        var unit = await _service.CreateAsync(book.Id, 2, " Old title ");

        // Keeping the unit's own number is a plain replace of the other field,
        // and a whitespace-only title normalizes to null like on create.
        var (updated, meaningCount) = await _service.UpdateAsync(book.Id, unit.Id, 2, "  ");
        Assert.Equal(2, updated.Number);
        Assert.Null(updated.Title);
        Assert.Equal(0, meaningCount);

        var stored = await _bookUnitRepository.GetByIdAsync(unit.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(stored);
        Assert.Equal(2, stored.Number);
        Assert.Null(stored.Title);
        Assert.True(stored.UpdatedAt >= unit.UpdatedAt);

        // A real renumber onto a free number succeeds and carries the title.
        var (renumbered, _) = await _service.UpdateAsync(book.Id, unit.Id, 3, "Unit 3");
        Assert.Equal(3, renumbered.Number);
        Assert.Equal("Unit 3", renumbered.Title);
    }

    [Fact]
    public async Task Update_RenumberOntoAnotherUnit_IsRejectedWithoutRewrites()
    {
        var book = await CreateBookAsync();
        var unit2 = await _service.CreateAsync(book.Id, 2, "Second");
        var unit6 = await _service.CreateAsync(book.Id, 6, "Sixth");

        await Assert.ThrowsAsync<ConflictException>(
            () => _service.UpdateAsync(book.Id, unit2.Id, 6, "Moved"));

        var stored = await _bookUnitRepository.GetByIdAsync(unit2.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(stored);
        Assert.Equal(2, stored.Number);
        Assert.Equal("Second", stored.Title);
        var other = await _bookUnitRepository.GetByIdAsync(unit6.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(other);
        Assert.Equal(6, other.Number);
        Assert.Equal("Sixth", other.Title);
    }

    [Fact]
    public async Task Update_MismatchedPathOrInvalidNumber_IsRejected()
    {
        var bookA = await CreateBookAsync();
        var bookB = await CreateBookAsync();
        var unitInA = await _service.CreateAsync(bookA.Id, 1, null);

        await Assert.ThrowsAsync<ResourceNotFoundException>(
            () => _service.UpdateAsync("no-such-book", unitInA.Id, 2, null));
        await Assert.ThrowsAsync<ResourceNotFoundException>(
            () => _service.UpdateAsync(bookA.Id, "no-such-unit", 2, null));
        await Assert.ThrowsAsync<ConflictException>(
            () => _service.UpdateAsync(bookB.Id, unitInA.Id, 2, null));
        await Assert.ThrowsAsync<DomainValidationException>(
            () => _service.UpdateAsync(bookA.Id, unitInA.Id, 0, null));
        await Assert.ThrowsAsync<DomainValidationException>(
            () => _service.UpdateAsync(bookA.Id, unitInA.Id, -3, null));

        var stored = await _bookUnitRepository.GetByIdAsync(unitInA.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(stored);
        Assert.Equal(1, stored.Number);
        Assert.Null(stored.Title);
    }

    [Fact]
    public async Task Delete_MismatchedPath_IsRejectedWithoutRemoval()
    {
        var bookA = await CreateBookAsync();
        var bookB = await CreateBookAsync();
        var unitInA = await _service.CreateAsync(bookA.Id, 1, null);

        await Assert.ThrowsAsync<ResourceNotFoundException>(
            () => _service.DeleteAsync("no-such-book", unitInA.Id));
        await Assert.ThrowsAsync<ResourceNotFoundException>(
            () => _service.DeleteAsync(bookA.Id, "no-such-unit"));
        // The unit exists, but it belongs to book A: book B's path is refused
        // with a conflict instead of deleting it.
        await Assert.ThrowsAsync<ConflictException>(
            () => _service.DeleteAsync(bookB.Id, unitInA.Id));

        Assert.NotNull(await _bookUnitRepository.GetByIdAsync(unitInA.Id, TestContext.Current.CancellationToken));
    }

}
