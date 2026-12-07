ALTER TABLE vocab_unit_practice_item ADD COLUMN word_key text;
UPDATE vocab_unit_practice_item SET word_key = lower(btrim(word, E' \t\n\r\f\013'));
ALTER TABLE vocab_unit_practice_item ALTER COLUMN word_key SET NOT NULL;
CREATE TABLE vocab_daily_credit (
    student_id uuid NOT NULL REFERENCES learner_identity(id) ON DELETE CASCADE,
    local_date date NOT NULL,
    word_key text NOT NULL,
    source smallint NOT NULL CHECK (source IN (1, 2)),
    credited_at timestamptz NOT NULL,
    PRIMARY KEY (student_id, local_date, word_key)
);
UPDATE learning_schema_version SET version = 10 WHERE version = 9;
