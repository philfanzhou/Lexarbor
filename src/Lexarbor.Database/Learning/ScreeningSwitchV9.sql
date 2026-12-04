ALTER TABLE vocab_screening ADD COLUMN is_current boolean NOT NULL DEFAULT false;
UPDATE vocab_screening SET is_current = true WHERE id IN (
    SELECT DISTINCT ON (student_id) id FROM vocab_screening
    ORDER BY student_id, (answered + skipped < total) DESC, started_at DESC, id
);
DROP INDEX ux_vocab_screening_active;
CREATE UNIQUE INDEX ux_vocab_screening_current ON vocab_screening(student_id) WHERE is_current;
CREATE UNIQUE INDEX ux_vocab_screening_open_book ON vocab_screening(student_id, book_id) WHERE answered + skipped < total;
UPDATE learning_schema_version SET version = 9 WHERE version = 8;
