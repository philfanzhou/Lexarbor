# Learner progress API

## Book screening

Under `/learning/v1/api/vocabulary/students/{studentId}/screening`, GET returns the latest task and pending notebook candidate count. POST with `{taskId,bookId}` starts a whole-book screening. One active book is allowed per learner. Starting the selected unfinished book resumes it. To change books, include the displayed task ID as `previousTaskId`. Switching pauses the original task and resumes the unfinished task for the selected book, including any issued question. A stale selection returns 409. Completed tasks retain their candidates when another book starts.

POST `/{taskId}/next` with `{}` issues or resumes the first unanswered word. Each word has one target meaning in catalog order. Choices are generated on demand and kept with the issued question. POST `/{taskId}/answers` with its `questionId` and exactly one of `optionId`, `unknown:true` or `skip:true`. Skip is valid only for a word for which the catalog could not produce a question. It increments the separate skipped count. Answer retries keep the first result. Completion occurs when answered plus skipped reaches the task total.

The learner-scoped question audio endpoint also accepts issued screening and recheck question IDs. Both locales use the book and meaning frozen for that learner’s question.

GET `/candidates?page=1` lists up to 50 missed or unknown meanings across the learner's books, excluding meanings already in their notebook. The list returns the global `reviewable` count of unreviewed wrong answers. POST `/reviews/next` issues or resumes the first such question across pages and books, with its owning task and the remaining count including this word. Submit it to that task’s answers endpoint and repeat until the question is null. Initially unknown words remain notebook candidates. A candidate can be checked once by sending its original `questionId` as `reviewQuestionId` to the task's next endpoint. A correct recheck clears the candidate. The existing notebook items endpoint records confirmed additions. Screening does not write daily attempts, memory cards or check-ins.

A trusted backend sends its issued secret in `X-Api-Key` over HTTPS. The key needs the `learning` scope. Lexarbor derives the caller ID from the verified key. The backend authenticates the end user, checks their access to the learner, and supplies the existing student UUID. Teacher actions also carry the authorized actor. Keep keys, caller routing metadata and expected answers inside the backend.

| Method and path under `/learning/v1` | Purpose |
| --- | --- |
| `GET /storage` | Discover the caller's persistent `storeId` |
| `PUT /learners/{uuid}` | Register an existing UUID, idempotently (204) |
| `DELETE /learners/{uuid}` | Delete this caller's learner and all related history, idempotently (204) |
| `POST /api/vocabulary/roster/summary` | Read ordered class roster summaries for up to 100 learners |
| `POST /plan-owners` | Resolve a JSON array of 1–100 plan UUIDs to known `id`, `studentId` pairs |
| `/api/vocabulary/students/{studentId}/plan`, `/plans` and `/api/vocabulary/plans/...` | Read or set plans, adopt, release, end, batch read and report statistics |
| `/api/vocabulary/students/{studentId}/today`, `/questions/next`, `/reviews`, `/reviews/next` | Today's frozen tasks and free reviews |
| `/api/vocabulary/questions/{questionId}/answer`, `/audio` | Submit one answer or request its pronunciation |
| `/api/vocabulary/students/{studentId}/check-ins`, `/overview`, `/error-prone`, `/words`, `/notebook...` | Read calendars and reports, manage notebook entries, photos and family sources |

For example, a caller can register a learner with `PUT /learning/v1/learners/629f852c-c0f8-46a5-9ac7-355c00ba28f3` and fetch `GET /learning/v1/api/vocabulary/students/629f852c-c0f8-46a5-9ac7-355c00ba28f3/plan`. Vocabulary responses use the existing `success` and `data` envelope. Errors include a message and may include a business error code. For a previously issued choice question, post `studentId`, `optionId`, `elapsedMs`, `localDate` and `tzOffsetMinutes` to its answer route. Retry using the original question ID.

## Vocabulary roster summary

Send `{"studentIds":["<student UUID>", "..."]}` to `POST /learning/v1/api/vocabulary/roster/summary` with the usual learning key and store/generation binding. The trusted backend supplies only learners the teacher may access. Supply 1–100 distinct, non-empty UUIDs. An invalid list returns HTTP 400. A learner missing from the caller's store returns HTTP 404 for the batch.

On success, `data` is an array in request order. Each row contains `studentId`, `localDate`, `tzOffsetMinutes`, `vocabularySize` (distinct mastered words), `dueReviews` (due cards), `errorProneTotal` (eligible meanings), `plan`, `checkIns` and `progress`. The server learning calendar sets the date and offset. The calendar uses the check-in report shape, including all-time totals and the eight days ending today. The active plan and its statistics use the overview and plan-statistics shapes. Both fields are null for a learner without an active plan. If an active plan changes version or disappears before its statistics are read, the batch returns HTTP 503 with `VOCAB_STATISTICS_UNAVAILABLE`. A caller can retry the batch or use the individual reports for partial results. Catalog failures also return HTTP 503.

## Student vocabulary notebook

All three paths below are relative to `/learning/v1/api/vocabulary/students/{studentId}/notebook`. They use the same learning scope, caller and student isolation, and store and generation headers as the full notebook. A registered learner can have an empty notebook.

### Home page counts

`GET /summary` counts distinct spelling keys in `words` and all saved meanings in `meanings`, including pending and rejected entries. The remaining counts are meanings added by a teacher, added in the last seven Beijing calendar days (from midnight UTC+08:00 six days before today, inclusive), and currently rejected. One meaning can count towards all three. An empty notebook returns zero for every count. Summary and query refresh pending reviews as on a full notebook read. When review lookup is unavailable they use the stored status.

```json
{"success":true,"data":{"words":1000,"meanings":1048,"teacher":182,"recent":24,"rejected":3}}
```

### Search and filter

For example, `GET /query?keyword=观察&teacher=true&recent=true&page=1` returns meanings matching every supplied condition. A trimmed keyword of up to 100 characters matches a literal substring of the spelling or definition, ignoring English letter case. The optional `teacher`, `recent` and `rejected` filters accept `true` or `false` and default to false. Supply a keyword or at least one true filter.

The positive integer `page` defaults to 1. Each page holds up to 20 meanings, newest addition first and then by ascending item ID. The response gives the match count, actual page and fixed page size. Each item is the same object as in the full notebook, including `learned`, `original`, `reviewComment`, `familySources` and `familySource`. A page past the end returns the last available page. An unmatched search returns HTTP 200 with:

```json
{"success":true,"data":{"total":0,"page":1,"pageSize":20,"items":[]}}
```

Invalid filters, an overlong keyword, a nonpositive or malformed page, or a request such as `GET /query?teacher=false` without a search condition return HTTP 400:

```json
{"success":false,"code":"VOCAB_NOTEBOOK_QUERY_INVALID","message":"Supply a keyword of up to 100 characters or a true filter, valid booleans and a positive page."}
```

### Candidate membership

`POST /membership` reads stored membership without modifying the notebook. Send up to 100 pairs per request, using both keys exactly as Lexarbor issued them. The result contains each requested pair at most once if its saved status is ready or pending. A rejected pair remains eligible to add again.

```json
{"keys":[{"wordKey":"observe","meaningKey":"遵守；奉行"}]}
```

```json
{"success":true,"data":{"included":[{"wordKey":"observe","meaningKey":"遵守；奉行"}]}}
```

An empty array or no matches yields `{"success":true,"data":{"included":[]}}`. A missing array, more than 100 pairs (before deduplication), or a missing or blank key, such as `{"keys":[{"wordKey":"observe"}]}`, returns HTTP 400 with code `VOCAB_NOTEBOOK_MEMBERSHIP_INVALID`.

### Photo import tasks

Use the following paths relative to `/learning/v1/api/vocabulary/students/{studentId}/notebook`. The trusted backend must authorize the student before forwarding any operation.

| Method and path | Request and result |
| --- | --- |
| `POST /photo-tasks` | Send one JPEG or PNG of up to 20 MiB as multipart field `file`. HTTP 202 returns `data.id`, initial state `queued`, and the task URL in `Location`. Recognition continues after the upload request ends. |
| `GET /photo-tasks?page=1` | Lists this student's tasks, newest first, 50 per page. Each summary includes `id`, `state`, UTC `createdAt` and `updatedAt`, `attempts`, `errorCode`, `entryCount` and `addedCount`. |
| `GET /photo-tasks/{id}` | Returns task metadata and ordered `entries`. Each entry contains its zero-based `index`, the existing photo preview `candidate` (including meanings and review note), and a nullable `notebookItemId`. |
| `POST /photo-tasks/{id}/retry` | Requeues a failed task using its saved photo. Returns 202 with the same ID. The attempt count increases when a worker claims it. |
| `PUT /photo-tasks/{id}/entries/{index}` | Adds one entry from a ready task as the student. Returns `data.notebookItemId` and `data.taskDeleted`. |
| `DELETE /photo-tasks/{id}` | Discards a task in any state (204). Items already added to the notebook stay there. |

The vision prompt asks for separate entries for synonyms, alternatives and senses. It expands visible shared phrase fragments, preserves spelling and word order, and excludes struck-out text. It asks the model to copy only clearly aligned Chinese definitions, leave other meanings empty and flag uncertain readings or word order in `review`. Check the candidates against the photo before confirming them.

Each meaning in `entries[].candidate.meanings[]` includes an `inNotebook` boolean. The task detail checks the student's notebook on each read. A ready or pending item with the same `wordKey` and `meaningKey` gives `true`. A missing or rejected pair gives `false`. A meaning added before the photo was uploaded can therefore have `inNotebook: true` while the entry's `notebookItemId` is still null. Candidates without catalog matches have an empty `meanings` array.

Poll the task URL after upload or retry. A worker moves the task from `queued` to `processing`, then to `ready` or `failed`. A failed task keeps its photo and error code until retry or deletion. Codes include `VOCAB_PHOTO_TIMEOUT`, `VOCAB_PHOTO_INVALID`, `VOCAB_PHOTO_NO_ENTRIES`, `VOCAB_CATALOG_UNAVAILABLE` and `VOCAB_PHOTO_IMPORT_UNAVAILABLE`. Invalid input at upload returns 400 before creating a task. An absent student at upload or list returns 404.

To confirm a matched entry, send `{}`. To choose a catalog meaning, send `{"meaningId":"<catalog meaning ID>"}`. To submit a new or corrected definition, send fields such as `{"word":"observe","partOfSpeech":"v.","meaning":"to watch carefully"}`. A new candidate with a usable definition also accepts `{}`. A candidate marked `choose` requires explicit input. A pending submission counts as added when its notebook item is saved.

Repeating an entry write on an open task returns its previously saved notebook item ID. The final successful entry write deletes the task in the same database transaction. Subsequent task requests return 404, including retries after a lost final response. The notebook membership endpoint can confirm an addition after such a disconnect. Wrong-state operations return 409. The synchronous `POST /photo` preview remains available.

## Same-day practice

Use the existing daily next and answer routes. The first encounter with a new meaning uses English-to-Chinese. The first assigned review keeps its usual question selection. Subsequent questions prefer the reverse choice after English-to-Chinese and English-to-Chinese after any other type. Lexarbor generates fresh options for each repeat. If the preferred direction is unavailable, it tries the other direction. A review with no choices can still use another review type. An unavailable target keeps its answered work and stops repeating. A catalog outage leaves progress intact.

Each new meaning gets three questions. Each review meaning, including a fill review, gets two. A slow, wrong or unknown answer changes the order of the remaining questions without adding any. The normal gaps for a new meaning are four and nine other answers. The review gap is ten. A slow correct answer reduces those gaps to three, four and five respectively. A miss or an unknown answer reduces the gap to two. The learning queue can interleave assigned reviews. Short queues can repeat early. Resume the same pending question after an interruption. Repeats expire at the end of the server learning day.

Each answer keeps its own result. FSRS uses one review event per assigned meaning. The first answer establishes that event even if the student leaves. Later answers can revise the same event using the original card and time. A final miss or two or more misses give Again. One recovered miss or any slow correct answer gives Hard. Otherwise the grade is Good. Unknown counts as a miss. Extra reviews leave that event unchanged. Free review, unit practice and legacy extra learning keep their existing rules.

## Daily word count and check-in

In the daily assignment, one answered question counts as one word. Each successful answer submission adds one to `dailyWords.counted`, including repeated, wrong and unknown answers. Retrying the same question ID adds nothing. `dailyWords.target` is the number of assigned questions. With 25 new and 25 review meanings it is 125, regardless of scores. If a catalog target becomes unavailable, only answerable work remains. Group fields still track completed spellings so clients can resume the right queue.

Extra learning words, extra review words and correctly answered unit practice words contribute once per distinct spelling across these additional sources. They never cancel a daily answer. The count can exceed the target. A nonempty day checks in when the count reaches the target or both groups finish. An early check-in leaves unfinished daily work available and extra batches skip unfinished cards. A check-in is never withdrawn. Without a plan or assigned work there is no check-in.

Unit practice and extra review credits are stored per learner, learning day and word in `vocab_daily_credit`, apart from the session or batch. Replacing a unit practice session keeps the day's credits, and a learner without an active plan still earns them, so a plan set up later that day counts them. The unit practice answer checks the day in after its transaction commits, using only a day whose tasks were already prepared, so the answer never waits for the catalog. When today has not been read yet or that step fails, the credit stays recorded and the next read of today completes the day. An extra review answer given after midnight in a batch from the previous day credits the new day and checks it in.

Days on legacy rows keep their original rule and report their group counts. Credits are not backfilled for answers given before learner storage version 10.

## Extra review after check-in

After completing the daily assignment, post `{"mode":"extra-review","extraBatchId":"<uuid>"}` to the learner's `/questions/next` route. The target is twice the plan's per-group count when the batch starts. A 25+25 assignment allows another 50 distinct learned words. Words missed on the last attempt come first, followed by other difficult words from either group, then due cards and the earliest scheduled cards. Paused cards, incomplete new words and unavailable locations are skipped. A short batch reports its actual word count.

Today advertises `extraReviewBatchSize` and the current or latest `extraReviewBatch`. Issuance returns a Review question plus `extraBatch` with `id`, `target`, `required`, `completed` and `completedAt`. An extra-review answer includes the same `extraBatch` fields after the transaction commits. A replay returns the original grade and current progress of the batch that issued the question. Other answers omit this field. Each first answer counts one word towards the batch and credits the day it was answered. Cards already rated in that day's assignment retain their FSRS schedule. The daily assignment stays unchanged. Reuse the batch ID for every subsequent question and retry. Across devices, a second ID resumes the active batch. After completion the same ID returns `extra-batch-completed`; use a fresh ID to start another. With no eligible words the result is `no-reviewable-words` and zero required. An open batch can resume after the next day's check-in. Existing `extra` new-word batches have separate IDs and progress. Both collections are stored in the existing plan-day JSON.

## Review locations

A memory card is reviewed at the catalog location of the new or extra question that created it. Later questions do not change this location, including word-family questions and questions that expired unanswered. The card also records where the word came from: the plan, the notebook, or a notebook item added only through a word family. A notebook word learned at the plan's location still counts as a notebook word. Cards created before learner storage version 6 have no recorded source.

When the saved location cannot produce a question, for example because its book is disabled or the meaning was removed, Lexarbor uses the location of the card's latest answered question for that review only. The saved location stays unchanged. If neither location produces a question, a daily review drops the card from that day's review group and a free review skips it, as before. Include the `vocab_card_location` table when backing up or transferring learner schemas. Without it, reviews fall back to the latest answered location.

## Unit practice

Use `/learning/v1/api/vocabulary/students/{studentId}/unit-practice` as the base path. Register the learner first. A learner can practice a unit without an active daily plan. Each learner has one current session across devices. Starting a replacement removes the previous session and its answers.

Populate the book picker with `GET /api/vocabulary-books/unit-practice` using a catalog-scoped key. It returns enabled books in display order under `data.books` and excludes the book Lexarbor created for automatic vocabulary expansion. A manually imported book remains eligible even if an administrator configures it as the expansion destination. Use `GET /api/vocabulary-books/{bookId}/units` to load the selected book’s units.

| Method and relative path | Request | Result |
| --- | --- | --- |
| `GET` at the base path | No body | The current session, or `data: null` |
| `POST` at the base path | `sessionId` (a fresh client-generated UUID), `bookId`, `unitId`, optional `mode` and `previousSessionId` | Starts round 1. Repeat with the same UUID, scope and mode to resume. To replace a session, supply its UUID as `previousSessionId`. |
| `POST /{sessionId}/answers` | `questionId` and exactly one of `answer` (the full English spelling), `optionId`, `letters` or `unknown: true`, matching the question type | Returns `questionId`, `correct`, the target word and meaning, and `correctOptionId` for a choice. The first submission for a question wins. |
| `PUT /{sessionId}/rounds/{round}` | No body | Starts the next round of outstanding mistakes. Round numbers start at 2 for the first retry. Repeating the current retry round resumes it. |

The start request snapshots distinct word and meaning pairs from the selected unit, including previously learned words. A catalog error or empty unit leaves the current session intact. Reading and answering an existing session work during catalog outages. Practice answers have their own question IDs and never enter daily tasks, FSRS scheduling or review logs. A correct answer adds its word to the [daily word count](#daily-word-count-and-check-in), which can check the day in.

For example, a start request can send:

```json
{"sessionId":"eeeed4a4-706e-44df-944b-370c6a50e909","bookId":"book-1","unitId":"unit-3"}
```

### Practice modes

`mode` is `spelling` (the default when omitted), `choice` or `mixed`. Every response reports the session's `mode`. Retry rounds keep it. Starting with a different mode requires a replacement session.

| Mode | Questions |
| --- | --- |
| `spelling` | The learner reads the Chinese meaning and writes the full English spelling. |
| `choice` | A [`ChineseToEnglish`](LearningQuestions.md#selection-and-response-contract) choice for every target. |
| `mixed` | The catalog `review` draw for every target: `EnglishToChinese`, `ChineseToEnglish`, `FillLetters` or `PartOfSpeechChoice`. Unit practice sends no `relation`, so the three related types do not occur. |

Choice and mixed sessions generate the whole first pass when the session starts. Lexarbor first draws distractors from the selected unit, then from the whole book. A target that still has no question is asked as a spelling question. A catalog outage while generating returns 503 and leaves the current session intact. Each retry round asks the catalog for new questions, so a mixed retry can use a different type than the first pass. If the catalog is unavailable or cannot serve a target, the retry reissues the first-pass question with new option IDs in a new order.

`nextQuestion.type` is `Spelling` or one of those question types. Each question also has `questionId` and `position`. A spelling question has `meaning`, `partOfSpeech` and `spellingHint`, as before modes existed. Other types have `prompt` and follow the [learning-question shapes](LearningQuestions.md#selection-and-response-contract). Choices have four `options` with `optionId` and `text`. `FillLetters` has `pattern`. `PartOfSpeechChoice` also has `anchorWord` and the `partOfSpeech` code. Correct flags and answer words are never sent. Answer a spelling question with `answer`, a choice with one of its `optionId` values and `FillLetters` with `letters`, which holds one letter for each null in `pattern`. `unknown: true` answers any type. A mismatched or malformed answer returns 400.

For example, a choice session starts with:

```json
{"sessionId":"4e0f1f4c-5b0f-4c55-9a43-1f0d6b8c2e10","bookId":"book-1","unitId":"unit-3","mode":"choice"}
```

Use the existing learner question audio endpoint, `GET /learning/v1/api/vocabulary/questions/{questionId}/audio?studentId=…&locale=en-US`, for questions in the current practice round. It resolves the recorded word, book and meaning for that learner. English-to-Chinese prompts allow audio on display. Other types unlock after the server grades that question, including wrong and unknown answers. A locked question returns 409 and an unknown or superseded round ID returns 404. Both English locales follow the daily audio contract.

### Spelling questions

Display the meaning and optional part of speech from `nextQuestion` and ask for the English spelling. When multiple targets have the same prompt, display the optional `spellingHint`, which shows the word length and distinguishes competing spellings. A bracket such as `[≠R/P]` marks one position where the letter differs from both R and P. This keeps at least one letter hidden even when every position is needed to distinguish the target. Submit its opaque `questionId` with the answer. Grading ignores surrounding whitespace and letter case.

### Rounds and progress

Fetch the current session after answering to obtain the next prompt. `total`, `answered` and `firstPassCorrect` refer to distinct meaning targets in the first pass. `roundTotal` and `roundAnswered` describe the current round. A null `nextQuestion` means that round is complete. The end-of-round `mistakes` list contains first-pass misses and marks those corrected during retries. A new retry round gets fresh question IDs for the remaining misses. First-pass question IDs stay valid for the lifetime of the session. A new retry for a target replaces its previous retry question ID.

To add a missed meaning to the notebook, send its returned `target.word` and `target.meaningId` to the existing `POST /learning/v1/api/vocabulary/students/{studentId}/notebook/items` route with an authorized actor after the student selects it.

An invalid body or unknown mode returns 400. An unknown learner, session or question returns 404. A stale replacement or invalid round transition returns 409. An empty unit or disabled book returns 422. A catalog outage during session creation returns 503.

## Migration-aware backends

Bind the discovered store UUID with `X-Learning-Store` and verify the response header of the same name. A store with a published generation requires its UUID in `X-Learning-Generation`. During an operator-controlled rotation a gateway can include the pending UUID in `X-Learning-Pending` while blocking the learner being transferred. A mismatched binding or stale generation returns 409 before executing the operation. Storage discovery is available across generation changes. On delivery errors, retry against the current authoritative store.

## Host configuration

Set `Lexarbor:BaseUrl` to the reachable HTTPS catalog root, `Lexarbor:ApiKey` to a catalog key and `Lexarbor:Integration:ApiKey` to the existing meaning-submissions identity for the notebook integration. The API key issued to the learning backend is separate. Preserve deployment-specific `VocabularyLearning` options, including its `Fsrs` and `ErrorProne` sections, together with the existing catalog, submission configuration and data. If using photo import, preserve the shared reasoning model settings. Back up the complete PostgreSQL database and the deployment's protected key material.

### Photo import traces

The server sends the original JPEG or PNG (up to 20 MB) to the configured vision-capable reasoning model as an image in a chat completion. The model transcribes words, parts of speech and visible definitions. Missing or ambiguous definitions may be empty. The optional candidate field `review` carries a short Chinese note when the model flags unclear handwriting or an uncertain association. When the photo contains distinct entries for the same spelling, the preview keeps each entry. If several entries compete for one catalog meaning or an entry has a review note, the learner chooses the meaning before import. Empty pages return an empty candidate list. Provider or transcription failures return 503. The request uses `Models:Reasoning:TimeoutSeconds` and a fixed 4 MiB model-response limit. Without a configured model the server returns 503 before contacting a provider.

Each notebook photo import that reaches the vision model leaves a trace under `data/photo-import-traces/` (`/app/data/photo-import-traces/` in containers) for troubleshooting. A trace is a JSON file named by its UTC time, such as `20261123T081530123Z-1a2b3c4d.json`, holding the time, learner ID, photo type, size and SHA-256, durations, outcome, the vision model's status and raw answer (in the JSON field `visionModel`), and the candidates returned. A JPEG or PNG photo is kept beside it under the same name. Only the 50 newest traces are kept; older files are deleted as new ones arrive. Typical phone photos make this a few hundred megabytes, and the bound is about 1 GB because a photo can be up to 20 MB. The directory is part of the `/app/data` volume, so volume backups include it; leave it out of backups if the traces are not needed. The model key and request headers are never written. Tracing is always on and cannot fail an import: when the directory cannot be written, the import answers as usual and the host logs a warning.

### Learning days

Daily tasks, check-ins, plan statistics, the overview and plan start dates split time into learning days on the server. Set `VocabularyLearning:TimeZone` (for example `VocabularyLearning__TimeZone=Asia/Shanghai`) to a time zone ID that the host knows, such as `Asia/Shanghai`, `Asia/Tokyo` or `UTC`. When it is unset, a learning day starts at midnight UTC+08:00 with no daylight saving time, as in earlier releases. An unknown ID stops startup with an error naming the setting. The setting applies to every caller of the deployment.

The `localDate` and `tzOffsetMinutes` values that clients send are still required and range-checked, but they do not change the learning day. The overview reports the server's `localDate` and the zone's current `tzOffsetMinutes`, which can change with daylight saving time.

Changing the time zone moves the boundary between learning days. The day in progress can end early or run longer, and dates already stored, such as completed days and plan start dates, keep their values. Change it between learning days and tell learners about the shift.
