# Automatic vocabulary expansion

Vocabulary expansion is off by default, including on upgrades. Turn on **Enable vocabulary expansion** in the reasoning model settings, or set `Enrichment:ExpansionEnabled` to `true`, and configure the reasoning endpoint, model and API key. Turning it off pauses expansion and retains published relations and pending work. Enabling it resumes discovery and processing.

Expansion uses the existing enrichment worker,
persistent discovery, task leases, retry allowance and shared text service gate.
Speech uses the same workflow when its model, accent settings and storage are ready.

## Generation and publication

Each `Expand` task analyzes one existing meaning, without a UK/US locale. The LLM
receives the word, POS, meaning and example, plus the eleven supported
[relation types](VocabularyRelations.md#types). It proposes at most twelve common,
direct inflections/derivatives with target spelling, POS, Chinese meaning, English
example and an applicability note. Uncertain candidates must be omitted; an empty
result is a durable completed analysis. Explicit phrase positions are excluded.

The application validates strict JSON structure, required fields, lengths, relation
codes and duplicate word/type pairs. It rejects truncated, oversized, malformed,
credential-reflecting or refused responses. Schema validation does not prove
linguistic correctness: LLM-generated content may need later administrator editing.
No raw provider response, credentials or provider error text is stored or logged.

The destination is the same enabled book configured by `MeaningSubmissions:BookId`.
If it is missing or disabled, expansion waits without spending a model call;
field completion and audio work remain independent. A previously existing target
word is reused without adding/replacing its meanings or memberships. A new word
gets a meaning in the supplement, never in the source textbook. Existing relations
retain their notes, provenance and confirmation state. New relations are confirmed
with `originKind=generated` and the task ID as `originReference`. A self-relation
is allowed for invariant inflections, but not for a same-spelling derivative.

The task records a meaning pair for its source and the newly created meaning,
or for a unique existing definition with compatible POS in an enabled book.
The lookup includes historical rows with the same normalized spelling and uses
the matching row's word ID. An unmatched or ambiguous existing word keeps a
word-level relationship for browsing. Historical generated pairs can be
[recovered from the saved expansion plan](VocabularyRelations.md#link-meanings).

All new words, meanings, relations, meaning pairs, generated-word provenance and completion commit
atomically after source-version, task-lease and configuration checks. A failed
commit rolls them back. Validated plans are persisted before publication, allowing
restart recovery without another model call. A remote outcome lost before staging
may require another call; exactly-once provider billing is not guaranteed.

## Subsequent work

New words automatically enter ordinary IPA/POS/audio discovery. They are marked as
generated and do not recursively generate more words. Existing independent source
words remain eligible for their own analyses. This bounds expansion to one direct
generation from catalog sources, avoiding self-sustaining word-generation loops.

Completed analyses, including empty results, are not repeated on every scan,
restart, or model/credential rotation. Changing source spelling, POS, definition
or example causes discovery to open a new round. Previously published content is
retained; ordinary word edits still invalidate affected relation confirmations.
Relation applicability notes describe a sense but are not machine-readable quiz
grading rules. Existing quiz types and student book-selection behavior do not change.

## Observation and recovery

Use the existing [enrichment APIs](Enrichment.md) and `/#/enrichment`, filtering
`step=Expand`. Expansion has `locale=null`; an accent filter excludes it. The same
task detail, safe failure history and failed-step retry apply. Throttling uses the
shared text gate without consuming failure allowance; transport failures use the
existing service pause/recovery behavior. Invalid semantic/structured results stop
the task rather than publishing partial content.

The model connection remains server-only. Existing administrator authorization and
CSRF rules protect settings and retry; no new public write or model execution API
is introduced. See [deployment and rollback](../development/Deployment.md#vocabulary-expansion-and-model-driven-activation-upgrade).


## Automatic destination preparation

Expansion first reuses the configured submission supplement when that book exists.
If it is absent or unset, the background worker automatically prepares a dedicated
`AI Vocabulary Supplement`, identified by a durable ownership record, not its name.
This does not change submission settings or redirect submission approval. Disabled
configured or managed books remain disabled and pause expansion globally. A deleted
managed book can be replaced automatically. Restart does not create duplicate books
or reset successful expansion tasks. Read-only administration never creates books.
