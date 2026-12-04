using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Lexarbor.Learning.Database.Entities;

[Table("vocab_screening")]
public sealed class ScreeningTask
{
    [Key, Column("id")] public Guid Id { get; set; }
    [Column("student_id")] public Guid StudentId { get; set; }
    [Column("is_current")] public bool IsCurrent { get; set; }
    [Column("book_id")] public required string BookId { get; set; }
    [Column("book_name")] public required string BookName { get; set; }
    [Column("started_at")] public DateTimeOffset StartedAt { get; set; }
    [Column("total")] public int Total { get; set; }
    [Column("answered")] public int Answered { get; set; }
    [Column("skipped")] public int Skipped { get; set; }
}

[Table("vocab_screening_item")]
public sealed class ScreeningItem
{
    [Key, Column("question_id")] public Guid QuestionId { get; set; }
    [Column("task_id")] public Guid TaskId { get; set; }
    [Column("position")] public int Position { get; set; }
    [Column("word_id")] public required string WordId { get; set; }
    [Column("meaning_id")] public required string MeaningId { get; set; }
    [Column("word")] public required string Word { get; set; }
    [Column("meaning")] public required string Meaning { get; set; }
    [Column("word_key")] public required string WordKey { get; set; }
    [Column("meaning_key")] public required string MeaningKey { get; set; }
    [Column("choices", TypeName = "jsonb")] public string? Choices { get; set; }
    [Column("outcome")] public string? Outcome { get; set; }
    [Column("retry_id")] public Guid? RetryId { get; set; }
    [Column("retry_choices", TypeName = "jsonb")] public string? RetryChoices { get; set; }
    [Column("retry_outcome")] public string? RetryOutcome { get; set; }
}
