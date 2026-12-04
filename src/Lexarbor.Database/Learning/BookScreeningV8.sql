CREATE TABLE vocab_screening (
    id uuid PRIMARY KEY,
    student_id uuid NOT NULL REFERENCES learner_identity(id) ON DELETE CASCADE,
    book_id text NOT NULL,
    book_name text NOT NULL,
    started_at timestamptz NOT NULL,
    total integer NOT NULL CHECK (total > 0),
    answered integer NOT NULL DEFAULT 0,
    skipped integer NOT NULL DEFAULT 0,
    CHECK (answered >= 0 AND skipped >= 0 AND answered + skipped <= total)
);
CREATE UNIQUE INDEX ux_vocab_screening_active ON vocab_screening(student_id) WHERE answered + skipped < total;
CREATE INDEX ix_vocab_screening_recent ON vocab_screening(student_id, started_at DESC);
CREATE TABLE vocab_screening_item (
    question_id uuid PRIMARY KEY,
    task_id uuid NOT NULL REFERENCES vocab_screening(id) ON DELETE CASCADE,
    position integer NOT NULL,
    word_id text NOT NULL,
    meaning_id text NOT NULL,
    word text NOT NULL,
    meaning text NOT NULL,
    word_key text NOT NULL,
    meaning_key text NOT NULL,
    choices jsonb,
    outcome text,
    retry_id uuid UNIQUE,
    retry_choices jsonb,
    retry_outcome text,
    UNIQUE (task_id, position),
    UNIQUE (task_id, word_id)
);
CREATE INDEX ix_vocab_screening_unanswered ON vocab_screening_item(task_id, position) WHERE outcome IS NULL;
UPDATE learning_schema_version SET version = 8 WHERE version = 7;
