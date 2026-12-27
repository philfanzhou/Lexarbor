# Deployment and operations

For a restored database without the original root key, follow [offline disaster recovery](DisasterRecovery.md).

[Application configuration key inventory](Configuration.md)


## Same-day practice storage

[Daily practice](../api/LearnerProgress.md#same-day-practice) uses the existing plan-day JSON. No schema migration is needed. Upgrade all learner writers together. The first read of an older practice day settles meanings that have reached the fixed quota, keeps recorded attempts and preserves existing check-ins. Existing ratings without a saved starting card are left intact. Incomplete new practice entries retain the starting card and rating time until the last question so the same FSRS event can be revised in place. Older writers ignore this state and may request additional repeats. Back up learner data and let active practice days end before rolling back.

## Extra review batches

Upgrade all services writing learner data before enabling `extra-review` in a client. A batch is stored in the existing plan-day JSON. An older writer can discard the review batch fields when it rewrites that day. Back up learner data before rolling back a writer after clients have started batches. See the [learner progress contract](../api/LearnerProgress.md#extra-review-after-check-in).

## Daily word count storage

Learner storage version 10 counts unit practice and extra review words toward the daily check-in. The first authorized learning request upgrades each caller's schema from version 9 in one transaction, like earlier versions. It creates the empty `vocab_daily_credit` table and adds a `word_key` column to `vocab_unit_practice_item`. Targets of sessions started before the upgrade get the lowercase, trimmed saved spelling as their key, so those sessions can be resumed and credited. Nothing else is rewritten: existing plan days, check-in dates and statistics stay as they are, and no earlier answer is credited.

Back up the database before upgrading and run version 10 on all replicas. A host that supports only version 9 rejects version 10. To roll back, restore the matching pre-upgrade backup, or roll forward. Today's response gains `dailyWords`; clients that ignore it keep working. Include `vocab_daily_credit` in learner backups and transfers. Deleting a learner removes their credits. See [Daily word count and check-in](../api/LearnerProgress.md#daily-word-count-and-check-in).

## Book screening storage

Book screening adds learner schema version 8 after the photo task upgrade. Version 9 preserves the selected task and adds pausing and switching. Deploy the version 9 host on all replicas before enabling screening clients. Tasks and their items are covered by the existing caller-schema backup and learner deletion lifecycle.

## Learner photo import storage

Learner storage upgrades each caller's PostgreSQL schema from version 6 to 7 on first access. Back up the database before upgrading and run the same learner storage version on all replicas. The worker discovers existing task queues after startup. An interrupted claim becomes eligible for processing again after ten minutes. Deleting a learner cascades to their tasks.

Pending and failed tasks keep the original image in PostgreSQL for retries. A ready task keeps its candidates and addition progress and releases its database copy of the image. Database backups therefore include outstanding uploads and progress. Deleting a task removes its database record. The separate [diagnostic trace files](../api/LearnerProgress.md#photo-import-traces) follow their own retention policy. See the [photo task API](../api/LearnerProgress.md#photo-import-tasks) for the lifecycle.

## Build the image

The root of the repository is the Docker build context:

```bash
docker build -t lexarbor:latest .
```

The multi-stage build compiles the Vue frontend, publishes the .NET backend, and copies the static files into the Host output. The runtime image exposes HTTP port 5008 and stores durable state in `/app/data`:

- The database lives on a PostgreSQL server, not in the image or under `/app/data`; see [Database](#database).
- `/app/data/appsettings.json` contains the operator-managed application configuration.
- `/app/data/data-protection-root-key` holds the Data Protection root key (unless `LEXARBOR_DATA_PROTECTION_ROOT_KEY` injects one).
- `/app/data/photo-import-traces/` keeps the 50 most recent notebook photo imports (each photo and a JSON trace, up to about 1 GB) for troubleshooting; see [Photo import traces](../api/LearnerProgress.md#photo-import-traces).

Tagged releases publish SBOM-enabled images with build provenance for AMD64 and ARM64 to `ghcr.io/philfanzhou/lexarbor`. For example:

```bash
docker pull ghcr.io/philfanzhou/lexarbor:1.2.3
```

Stable releases also update the `latest`, major, and major/minor tags. Pre-releases such as `v1.2.3-rc.1` publish only their full version tag.

Only tagged releases publish images. A push or merge to `main` runs the same CI but publishes nothing, so no moving or unversioned image name exists; [build the image](#build-the-image) locally when trying an unreleased change.

Because `latest` and the major tags are repointed by later releases, ask the running container which version it actually is rather than relying on the tag it was pulled with. The version is written once at startup:

```bash
docker logs lexarbor 2>&1 | grep -E "Lexarbor starting|Lexarbor build"
```

```text
info: Lexarbor starting, version 1.2.3
info: Lexarbor build, channel release, revision 0123456789abcdef0123456789abcdef01234567
```

Authorized administrators can also read the running build through `GET /admin/system/version` using the existing Cookie or Bearer credentials. The response is `{"success":true,"data":{"version":"1.2.3","revision":null,"channel":"release"}}`; revision is the full SHA when supplied at build time. All responses on this path, including 401/403, use `Cache-Control: no-store`, without ETag, Last-Modified, or 304 responses. Anonymous callers receive no build identity.

The signed-in administration header shows the same identity beside the `Lexarbor` brand — `v1.2.3` (prerelease suffixes preserved), `edge · a1b2c3d`, or 开发版本 — with the full version, complete revision, and channel behind a keyboard-reachable detail opened from the label. A failed or unreadable fetch reads 版本未知 and does not block the page; the frontend asks once per administrator session and again after a browser reload, and never caches the values in web storage.

| Docker build argument | MSBuild property | Local default |
|---|---|---|
| `APP_VERSION` | `Version` | `0.0.0-dev` |
| `APP_REVISION` | `BuildRevision` | empty (reported as `unknown` in logs) |
| `APP_CHANNEL` | `BuildChannel` | `development` |

The release workflow provides the tag version (including prerelease suffixes), the checked-out commit, and `release`. Ordinary `dotnet` and Docker builds use `development` even when a local Git checkout exists. Explicit rebuilds can provide the three build arguments, or the corresponding `dotnet publish -p:Version=... -p:BuildRevision=... -p:BuildChannel=...` properties.

The Host reads its compiled assembly only: no runtime environment variable, persisted configuration, `.git`, Docker socket, or registry lookup is involved. Revision comes from its own metadata, never from the SDK's `+` suffix. Missing/blank versions become `unknown`; missing, duplicate, or invalid revisions become null (`unknown` in logs). Valid revisions are exactly 40 hexadecimal characters and normalize to lowercase. Missing, duplicate, or unrecognized channels fall back to `development`; the only accepted values are `release`, `edge`, and `development`. Each field falls back independently, and missing metadata does not prevent startup.

Version and revision describe the application build, not the image digest. Moving `latest` and major tags can change, and rebuilding one commit may produce a different image. Build inputs are declarations by the builder, not proof of authenticity or uncommitted changes; deploy trusted images. No version state is written to `/app/data`.

## Start the container

```bash
bash scripts/start.sh
```

`scripts/start.sh` creates a `lexarbor-net` Docker network, replaces an existing container with the same name, mounts one data directory, and starts the image. No separate configuration-file mount is required. Its general settings are:

| Environment variable | Default | Purpose |
|---|---|---|
| `LEXARBOR_IMAGE` | `lexarbor:latest` | Image to run |
| `LEXARBOR_CONTAINER_NAME` | `lexarbor` | Container name |
| `LEXARBOR_NETWORK` | `lexarbor-net` | Docker network |
| `LEXARBOR_PORT` | `5008` | Host port mapped to container port 5008 |
| `LEXARBOR_DATA_DIR` | `<repository>/data` | Host directory mounted at `/app/data` |

Run one serving container per deployment. Rate limiting and background scheduling still use process-local state. PostgreSQL coordinates concurrent writes from independent requests. `LEXARBOR_DATABASE_CONNECTION_STRING` is required; see [PostgreSQL configuration](#postgresql-configuration).

### Container user and file ownership

The container runs as an unprivileged user. Nothing it does needs root: it
listens on 5008, which is outside the privileged range, and writes only under
`/app/data`.

How that interacts with the data directory depends on how it is mounted:

| Mount | Who owns `/app/data` | What runs the container |
|---|---|---|
| Host bind mount (what `scripts/start.sh` does) | The host user who owns the directory | `scripts/start.sh` passes `--user "$(id -u):$(id -g)"` |
| Named or anonymous volume | The image's own unprivileged user | The image's default user, no `--user` needed |

A bind mount keeps the host's ownership, so the container must run as the user
who owns that directory — Docker cannot grant a container user rights to a host
directory it does not own. This also means the database and configuration files
are now owned by whoever runs the script, so backing them up no longer needs
`sudo`.

**Upgrading an existing deployment.** A container from an earlier image ran as
root and left `data/vocabulary.db` and `data/appsettings.json` owned by root.
After upgrading, take ownership once before starting:

```bash
sudo chown -R "$(id -u):$(id -g)" ./data
chmod 700 ./data
bash scripts/start.sh
```

Skipping the ownership step leaves the application unable to open its own
database, and it exits at startup with a permission error rather than starting
in a degraded state. The `chmod` tightens the directory itself to owner-only:
the root-key source refuses to resolve a key file under a directory with any
group or other access bits, and a directory created by an earlier deployment or
by hand may still be wider. `scripts/start.sh` performs this normalization on
its own; it is listed for deployments that start the container some other way.
Deployments using a named or anonymous volume rather than a bind mount need no
action: the image ships `/app/data` with the required mode.

### Health status

The image declares a `HEALTHCHECK`, so `docker ps` reports the application's own
readiness rather than only whether the process is alive:

```bash
docker ps --format '{{.Names}} {{.Status}}'
```

```text
lexarbor   Up 2 minutes (healthy)
```

The probe runs the published assembly with `--health-check`, which requests
`/health/ready` on loopback and exits non-zero when it does not answer, so the
container reports unhealthy when the database is unreachable even though the
process is alive. It is not a
`curl` call, because the runtime image ships no HTTP client and adding one would
give any future remote-code-execution a download tool the image currently lacks.

The first check is deferred by 30 seconds, which covers migrations on a first
start. Note that Docker reports an unhealthy container but does not restart it;
`--restart unless-stopped` acts on the process exiting, not on the health status.

On the first container startup, Lexarbor copies the image's built-in `appsettings.json` to `/app/data/appsettings.json`. If that file already exists, Lexarbor loads it without modifying it. Configuration precedence is:

1. image defaults;
2. `/app/data/appsettings.json`;
3. explicitly supplied environment variables;
4. command-line arguments.

Therefore the persistent file controls normal deployments, while an explicit environment variable remains available for secret injection or an emergency override. When `/app/data` is not bound to a host directory or named volume, Docker's image-declared anonymous volume still lets the application run, but a newly created container will not automatically reuse that data.

### Persistent settings writes

The Host loads `<contentRoot>/data/appsettings.json` in every environment with the
same precedence shown above. Outside a container this file is optional: startup
and reading settings do not create it. Container first-start bootstrap continues
to copy the image template. No temporary `.appsettings.json.*.tmp` file is loaded.

The Host settings coordinator writes only catalogued fields in the shared file,
and only what an administrator submitted: it never copies environment or
command-line values into the file, and it never writes the database connection
string or the Data Protection root key. A credential is written only when an
administrator explicitly replaces or clears it. A first save uses the
built-in template, or an empty JSON object when the template is absent. If the
file or directory disappears during this process, the last valid complete file
snapshot is used instead, retaining other settings and saved S3 credentials.
Existing files and templates accept UTF-8, including a BOM, and BOM-marked UTF-16
LE/BE or UTF-32 LE/BE, matching the .NET JSON configuration provider. Settings
saves serialize the complete document as UTF-8 without a BOM.
Unknown sections and keys are preserved by JSON meaning; original formatting is
not preserved. Settings modules prepare and validate a complete candidate before
saving, and publish their runtime snapshot only after the file commit succeeds.

### Restart-only settings from the settings page

The settings page also edits the keys that are read once at startup: the
identity provider and hosted-login registration, the rate-limit numbers and
window, trusted proxies, the database startup and slow-command keys, the audio
upload and recovery limits, the vocabulary learning thresholds, the address and
keys the learning service reaches this Lexarbor with, the log levels,
OpenTelemetry, the submission book and the service instance ID. Such a save is
validated first the way startup validates — including the hosted-login rules, so
a working sign-in cannot be saved into a state that cannot sign in — and is then
written for the next start. Nothing reaches the running process: it keeps the
value it started with, the page marks the key as waiting, and the overview counts
the keys that wait. Restart to apply them:

```bash
docker restart lexarbor
```

A live module judges its own candidate by the values this process runs with, not
by a value waiting for its restart: a rate limit cannot be switched on against
numbers that only the next start will read.

Two things stay offline operations, and the page shows them as read-only with
the reason: the PostgreSQL connection string (the running process is bound to it,
and the page reports the server and database alone, never its credential) and
the Data Protection root key (replacing it signs every administrator out). The
keys of settings that were removed stay listed as tripwires they are. A key
supplied by the environment or the command line is read-only as well, whatever
the file holds. A model connection that an upgrade left under an earlier
release's section (`Enrichment:Text`, `Enrichment:Tts` or `MeaningSubmissions:Ai`)
is shown under this release's key, with the place the file still keeps it; a
successful save of that module then moves it to `Models`, as described in
[the configuration key inventory](Configuration.md#upgrading). See the
[catalog and startup settings contract](../api/SystemSettings.md#configuration-catalog-and-startup-settings).

New data directories use Unix mode `0700`; new configuration and same-directory
temporary files use `0600`. Existing directories retain their ownership and
permissions. The service's existing non-root user must be able to create and
rename files in that directory; a readable but read-only mount can still start
and serve normal business, but cannot save settings. Keep any existing
credential-bearing file owner-only too. Files and directory paths containing
symbolic links, malformed/non-object JSON, duplicate keys (case-insensitive),
and conflicting colon-delimited configuration keys are refused. Damaged files
are never silently replaced with defaults.

All modules share one in-process lock and an opaque strong revision. Missing,
malformed or stale revisions and edits to environment/command-line-covered
fields are rejected before writing. A successful save flushes a temporary file
and atomically renames it over the target. Cancellation before that commit keeps
the original file and runtime snapshot; disconnecting after it still completes
runtime publication. After an interrupted process, restart reads either the
complete old or complete new file. Stranded temporary files may be removed while
the host is stopped. This does not promise durability against every hardware
failure, and does not support multiple hosts writing this file.

For manual configuration changes, stop the host, edit the complete file, and
restart. A disk edit detected while the host is running changes the revision and
blocks online saves until restart, preserving the operator's edit and the
startup validation boundary. Online manual editing racing an unlocked rename
is unsupported. For a permission, disk or JSON failure, fix the file/directory
and reread settings; the old runtime snapshot remains in use. Recover a missing
file by a valid settings save in the running process, or restore the complete
configuration file before starting a new process.

## Service identity

| Environment variable | Configuration key | Default | Purpose |
|---|---|---|---|
| `LEXARBOR_INSTANCE_ID` | `Service:InstanceId` | random per start | Instance identifier reported by the ServiceMantle host identity in structured logs |

The service identifier is fixed at `lexarbor` and is not configurable. Every deployment registers the ServiceMantle host identity at startup, with or without a trusted proxy, so later capabilities (correlated error responses, security headers, redacted logging, health endpoints) have the same identity fields everywhere. The service version is taken from the running assembly and matches the version in the startup log.

`LEXARBOR_INSTANCE_ID` names one running instance for diagnostics. When it is not supplied — or supplied empty — each start generates a fresh random value, so an instance id does not survive a restart. A deployment that wants stable instance ids across restarts, for log correlation or multi-instance fleets, sets the variable explicitly. An invalid value (empty after trimming, longer than 256 characters, or containing control characters) stops the container at startup with a message naming `Service:InstanceId`; the submitted value is not repeated in the message or the logs.

## Database

Lexarbor stores its data in PostgreSQL 16 or later; see
[ADR-011](../adr/ADR-011-postgresql-only-storage.md). The image contains no
database, so a deployment is the Lexarbor container plus a PostgreSQL server.

| Configuration key | Environment variable (`scripts/start.sh`) | Default | Purpose |
|---|---|---|---|
| `ConnectionStrings:Default` | `LEXARBOR_DATABASE_CONNECTION_STRING` | none (required) | PostgreSQL connection string |
| `Database:InitializeOnStartup` | — | `true` | Create a missing database and apply migrations |
| `Database:SlowCommandThresholdMilliseconds` | — | `500` | Log a warning for each database command at least this slow; `0` turns it off |

### PostgreSQL configuration

`ConnectionStrings:Default` is an Npgsql connection string with at least a host
and a database, for example
`Host=postgres;Port=5432;Database=lexarbor;Username=lexarbor;Password=...`.
Pass it as the environment variable `ConnectionStrings__Default` (or
`LEXARBOR_DATABASE_CONNECTION_STRING` with `scripts/start.sh`) rather than
writing the password into the persistent `appsettings.json`. Startup fails with
a fixed diagnostic — never the value — when the setting is missing, cannot be
parsed, has no host or database, or is still a SQLite connection string
(`Data Source=...`).

Unless the connection string sets its own `-c lock_timeout=` in `Options`,
Lexarbor adds `lock_timeout=5s`: a write that waits longer than that for a row
or table lock answers `503` with `Retry-After` instead of holding the request,
the same bound the SQLite releases applied through their busy timeout.

Unless `Options` already names a `jit` setting, Lexarbor also adds `-c jit=off`.
PostgreSQL estimates the catalog-wide enrichment reports, which the
administration page refreshes every 10 seconds, far above their real cost. With
JIT on, it compiles each of them before running it, and on a catalog of about
7,000 words that compilation takes about 1.6 seconds while the query itself
takes less than one. Lexarbor's data is too small for JIT to pay off. The
setting applies only to Lexarbor's own connections, not to other databases on a
shared server. To keep the server's JIT behavior, set it explicitly, for example
`Options=-c jit=on`.

Every text column uses the `"C"` collation, so word ordering and paging are
byte-wise and case folding in comparisons and searches covers ASCII letters
only, exactly as under SQLite. This holds whatever collation the database
itself was created with; no `initdb` locale setting is required.

Startup runs the ServiceMantle PostgreSQL startup gate:

- **A missing database is created.** When the target database does not exist,
  the gate connects to the `postgres` maintenance database with the same
  credentials and creates it, owned by the connecting user. That user then needs
  `CREATEDB`; an operator who creates the database in advance needs no such
  privilege, and an existing database is only observed, never repaired.
- **Migrations run once.** The orchestration takes a PostgreSQL advisory lock
  derived from the service id, so two containers starting together migrate the
  database once. This lock covers startup migrations. The supported deployment has one serving instance.
- **The upgrade check refuses newer schemas.** A database whose
  `__EFMigrationsHistory` records a migration the running build does not know
  stops startup with `migration.version_too_new` instead of being rewritten.
- **Failures are safe.** An unreachable server, rejected credentials and a
  failing migration stop startup with a ServiceMantle error code only — no host,
  connection string, or SQL in the log.

On first startup the database is empty: Lexarbor ships no vocabulary data.
With `Database:InitializeOnStartup=false` the gate is skipped entirely: the
application performs no write at startup, keeps running, and readiness
reports `notStarted` while migrations are pending.

### Slow command log

Each database command that takes at least
`Database:SlowCommandThresholdMilliseconds` (500 ms unless configured) writes
one `Warning` from the `Lexarbor.Database.Diagnostics.SlowCommandLog` category,
event `SlowDatabaseCommand`. Set it with the environment variable
`Database__SlowCommandThresholdMilliseconds`. For example:

```text
Database command completed after 812 ms (threshold 500 ms, LearningDbContext.ExecuteReader): SELECT ... WHERE c.vocabulary_id = @p0 ...
```

- The entry carries the elapsed and threshold milliseconds, the context
  (`VocabularyDbContext` for the catalog and enrichment work,
  `LearningDbContext` for learner progress), the execution method, and the
  command text as sent, with placeholders such as `@p0`. **Parameter values are
  never logged**, and commands run while administrator session storage is read
  or written are not logged at all.
- A command that fails after at least the threshold, such as one that hits the
  `lock_timeout`, logs `failed after` instead of `completed after`; one that is
  canceled, such as when the client disconnects, logs `canceled after`.
- Command text longer than 4000 characters is cut and ends with `[truncated]`.
- Startup migrations and learner schema upgrades go through the same contexts,
  so a long migration step also appears here.
- `0` turns the log off. A value that is not a whole number of milliseconds,
  such as `-1` or `500ms`, stops startup with a message naming the key.
- The elapsed time runs until PostgreSQL starts returning rows; reading a large
  result afterwards is not included.
- Not covered: the few statements Lexarbor sends without Entity Framework, such
  as the learner request gate's lock and generation check and the vocabulary
  cleanup's counts.
- The log stays inside Lexarbor. It does not change the PostgreSQL server. Use
  the server's own `log_min_duration_statement` or `pg_stat_statements` to see
  every database on a shared server.
- To silence it without changing the threshold, set
  `Logging:LogLevel:Lexarbor.Database.Diagnostics.SlowCommandLog` to `Error`.

### Running with Docker Compose

`scripts/compose.yaml` runs Lexarbor and a PostgreSQL 16 server, with the
database on the named volume `postgres-data` and `/app/data` on
`lexarbor-data`:

```bash
export LEXARBOR_DB_PASSWORD='<a long random value without semicolons>'
docker compose -f scripts/compose.yaml up -d
```

`LEXARBOR_IMAGE`, `LEXARBOR_PORT`, and `LEXARBOR_POSTGRES_IMAGE` select the
image, the published port, and the database image. Add further settings, such
as administrator login or an injected `DataProtection__RootKey`, to the
`lexarbor` service's `environment`.

### Backups

The database is no longer a file under `/app/data`. Back it up with `pg_dump`
(for example `pg_dump --format=custom --file=lexarbor.dump lexarbor`), and for
deployments that hold learner data use continuous archiving for point-in-time
recovery. Back up the Data Protection root key (the injected value or
`/app/data/data-protection-root-key`) separately from the dump, and restore the
two together: the key rows inside the database are protected by that root key.

### Recovering from enrichment scheduling timeouts

If rc.2 or rc.3 logs a 30-second timeout during each enrichment discovery sweep,
upgrade the application to `v0.2.0-rc.4` using the same PostgreSQL database and
settings. The worker checks demand by word when selecting failed rounds and can
resume eligible work on the next discovery sweep.

### Upgrading from a SQLite release

Upgrade an installation that still uses SQLite through
[v0.2.0-rc.2](https://github.com/philfanzhou/Lexarbor/releases/tag/v0.2.0-rc.2).
Stop the old service cleanly, back up its data directory and Data Protection
root key, and configure an empty PostgreSQL database for rc.2. Keep the same
data directory and key. Wait for rc.2 to report that it copied and verified
the data. Then start this release against that PostgreSQL database.

This release checks for `data/vocabulary.db` (or the path selected by
`Database:LegacySqlitePath`, passed as `LEXARBOR_LEGACY_SQLITE_PATH` to
`scripts/start.sh`). If the file exists, PostgreSQL must contain the
`imported` outcome recorded by the transition release. A missing marker or
`none` stops startup even with initialization disabled. The check leaves the
old file untouched. A fresh installation needs only PostgreSQL. After the
switch, back up PostgreSQL and the root key together. Returning to an older
SQLite backup loses subsequent writes to PostgreSQL.

### Earlier SQLite upgrade notes

The upgrade notes that follow, and the per-feature upgrade sections later in
this guide, describe the SQLite migration history of earlier releases. They
still apply to an installation moving between those releases; the PostgreSQL
baseline replaces that history, so a PostgreSQL installation has none of these
migrations to apply, and "back up SQLite" there reads as "back up the database"
under [Backups](#backups).

### Rollback journal

The SQLite releases ran the database under SQLite's rollback journal, where a
committing write waited for every open reader and a write waited up to five
seconds for the database before answering `503`. PostgreSQL has no journal
mode to configure: readers and writers do not block each other, and the
five-second bound now applies to row and table lock waits through
`lock_timeout` (see [PostgreSQL configuration](#postgresql-configuration)).

### Meaning-specific phonetic upgrade

`AddMeaningPhonetics` adds nullable UK/US phonetics to each meaning. Existing
values start null; IDs, word-default phonetics, audio assets/bindings, receipts and
old input revisions remain unchanged. Playback deliberately changes: a blank
specific phonetic inherits the default and ignores a retained legacy override.
An explicit different pronunciation with no own audio is missing, not a default
substitute. See the [selection contract](../api/Audio.md#meaning-specific-pronunciation-selection).
No AI, automatic generation, editor or additional configuration is enabled.

Back up the database and matching audio objects before upgrading, using the same
fixed `/app/data` bind mount or named volume when replacing a container. An older
image refuses this migration with `migration.version_too_new`. For an explicit
rollback, stop writes, preserve a backup, and use current migration tooling to
return to `20261031172216_AddMeaningSubmissions` before deploying that image.
Down loses the two specific phonetic values while preserving old data and audio
history; restore the pre-upgrade backup instead when that is the required recovery
point. Old-image direct access to an upgraded database is not supported.

### Vocabulary relation upgrade

`20261116010236_AddVocabularyRelationMeanings` adds the table for confirmed
meaning pairs. Existing word-level links stay available for browsing. Deploy
Lexarbor before enabling the new Study requests. Legacy requests continue to
receive ordinary review questions. Administrators can
[recover proven pairs or confirm them explicitly](../api/VocabularyRelations.md#link-meanings).
To roll back this migration, target `20261114040544_AddBusinessApiKeys` with
current migration tooling after stopping writes and taking a backup. Down
removes meaning pairs and their invalidation triggers.

`20261105011010_AddVocabularyRelations` adds one empty relationship table and its
indexes to the existing SQLite database. It requires no new configuration,
credentials, seed data, storage directory, or external service. Existing book,
word, meaning, and audio rows are preserved. Relationship administration is
available through [administrator APIs](../api/VocabularyRelations.md); no relation
UI is included.

Ship this migration with the corresponding word-edit and cleanup code. Relation
foreign keys protect both words: book cleanup now retains a word referenced by
any relation even when its final meaning is removed. Preview provides separate
orphan, retained, and deletable counts; clients must use `deletableWordCount` for
the estimate. Existing UI versions that use the old orphan count can overestimate
deletions. Backend retention is authoritative. Word renaming atomically invalidates
the affected relation confirmations.

Before upgrading, take the usual consistent database backup; retain the deployment's
Data Protection root key and any audio-object backup needed for full recovery.
Keep the same `/app/data` volume. An older image refuses the upgraded schema with
`migration.version_too_new`. To roll back, stop writes, preserve a backup, and use
the current migration tooling to return to
`20261102063605_AddMeaningSubmissionReviewChecks` before starting the older image. Down drops
all relations and leaves catalog rows as they currently stand; it does not undo
maintenance performed after the upgrade. Restore the pre-upgrade backup when that
earlier data state is required.

### Enrichment task upgrade

`AddEnrichmentTasks` creates four empty task/round/call/wait tables and deletion
triggers in `/app/data/vocabulary.db`. It preserves all existing vocabulary IDs,
phonetics, assets, bindings and permanent upload receipts. This foundation adds
no scheduler, AI/TTS request, manual batch action, HTTP API or browser feature;
existing disabled deployments continue to start without new configuration.
See [the persistence contract](../database/README.md#enrichment-task-persistence)
for per-step budgets, durable waits and final-transaction execution guards.

Use the same fixed `/app/data` bind mount or named volume across container/image
replacement. Back up the complete database, `/app/data/appsettings.json`, matching
root key and private audio bucket consistently. Plans, separate dispatch/failure
counts, all rounds/wait history, lease fences, content epochs and upload receipts
survive restart; restart or a recovered provider does not reset exhausted work.
Expired ownership can be reclaimed, while unknown published results are reconciled
against their permanent upload receipt before another generation attempt. The
service remains single-instance; task leases do not enable a multi-instance
SQLite deployment or exactly-once remote billing.

### Single-target executor stage

The internal single-target executor can now prepare, conditionally fill missing
default fields and generate/publish one explicit accent target. It is registered for
the autonomous worker described below and internal callers. It adds no public
route or normal-operation batch action. Administrator authorization and server-only credentials remain unchanged;
activation now follows model configuration.
See [the execution contract](../api/Audio.md#single-target-enrichment-execution).

The executor itself adds no migration. Its bounded existing plan JSON preserves the full prepared
envelope and optional field-conflict IDs for recovery; old content-only plans are
prepared again before speech. Its own field commit advances the same round input
atomically. Text and per-accent TTS versions remain durable across restarts; changing
the other accent or restarting never replenishes this target's exhausted budget.

Keep the same `/app/data` bind mount or named volume and matching private audio bucket.
Unknown uploads keep their original UUID for permanent-receipt reconciliation before
a new request/key is allowed. Successful publication with lost task completion resumes
without TTS; unpublished results rejected by an expired task lease, upload lease,
changed binding/input or specific-phonetic epoch enter the existing cleanup queue.
Disabling storage waits without supplier requests. Upload admission is shared with
HTTP (default two active/eight queued), and no supplier/S3 I/O holds the writer lock.
Stop execution and preserve consistent database/configuration/object backups before
software rollback; an older executor cannot safely consume the new envelope even
though this stage does not change the schema. Real supplier listening remains separate
from fixed automated fixtures and is not claimed by this stage.

An older image refuses the upgraded schema with `migration.version_too_new`.
For an explicit rollback, stop all writes and generation, preserve a backup, and
use current migration tooling to return to
`20261101125550_AddMeaningPhonetics`. Down removes the four task tables and deletion
triggers, losing plans, budgets, waits and call/round history while retaining
vocabulary and all prior audio data/receipts; no remote object is removed. Restore
a matching pre-upgrade backup instead when historical queue data must be retained.
Never start an old image directly against the upgraded database.

## Data Protection key storage

Data Protection keys live in the PostgreSQL database itself, in the
`service_data_protection_keys` table, as ServiceMantle `sm:v1:` authenticated
envelopes scoped to the `lexarbor` service id. The application name stays
`Lexarbor` and the session purpose stays `Lexarbor.AdminSession.v1`; opaque
administrator sessions keep their meaning. The `AddServiceDataProtectionKeys`
migration creates the table; nothing else in the database changes.
Hosted sign-in is the only login and establishes only the internal session scheme
described below; the retired password-login JWT cookie is not authenticated by
anything. Health probes remain available without credentials.

The envelopes are protected by a **root key** with two sources, in this order:

1. `DataProtection:RootKey` (container variable `LEXARBOR_DATA_PROTECTION_ROOT_KEY`),
   for deployments that inject secrets.
2. Otherwise, a random root-key file created atomically on first start at
   `data/data-protection-root-key` and reused ever after — a single-container
   deployment stays zero-configuration. `DataProtection:RootKeyFile` can point
   the file elsewhere with a fully qualified path; the default is the `data/`
   path above.

The file is resolved through the ServiceMantle standard root-key source, which
enforces a strict privacy contract on the whole path: the key file must be
owner-only (0600 or 0400 on Unix), its parent directory must carry exactly the
owner-only mode bits (0700 — the image ships `/app/data` this way,
`scripts/start.sh` normalizes a bind-mounted directory before starting, and a
first start that has to create the `data/` directory itself — a published
output directory or an empty volume, at any umask — creates it with exactly
these bits), every ancestor of the file must be a real directory (a path
resolving through a symbolic link is refused), and the content must be the
canonical 44-character Base64 form of 32 bytes — the exact shape the file was
already generated in, so existing key files keep protecting their key rings. A
directory or file that is wider than this contract stops startup with the
fixed diagnostic below.

Startup probes the repository with a non-sensitive Protect/Unprotect round-trip
once the startup schema check has verified the database (after initialization,
or after the disabled-initialization check found no unapplied migrations). A
wrong root key, damaged ciphertext, an unreadable or group/other-accessible
root-key file, or a cross-service key row stops startup with a fixed safe
diagnostic — no key material, paths or provider detail. A database that was
never verified — initialization disabled with migrations pending or the file
unreadable — keeps the host serving with readiness not-ready instead; the first
administrator login still fails safe. Losing the root key invalidates
administrator sessions only: vocabulary
data is unaffected and administrators sign in again.

**Upgrade.** The upgrade adds the table and switches the ring; existing
administrator sessions end once (they cannot outlive their access tokens
anyway), so administrators sign in again after the first start. The retired
`data/admin-keys` directory is never read and can be deleted manually once the
upgrade is confirmed. Roll back by deploying the previous image: it ignores the
new table and keeps using its own `admin-keys` directory, which is why that
directory should only be deleted after the deployment is confirmed to stay.

**Security boundary.** A database file that leaks alone no longer exposes the
session encryption keys: the envelopes need the root key as well. The root key
file is protected by filesystem permissions; keep injected root keys in a
secret store. This does not protect against an attacker who obtains both the
database and the root key — for example, an entire copied volume — and it does
not provide root-key rotation tooling. Multi-instance deployments sharing one
database share the key rows; single-instance remains the deployment contract.

**Backup and restore.** Back up the database and the root key (the
injected value or the root-key file) together, and store them separately from
each other. Use the [backup procedure](#backups) above; include the
persistent configuration. Before starting after a historical database restore,
clear `admin_session` as described below. Restoring the database without its
matching root key refuses startup with the diagnostic above.

## Encrypted administrator session storage

The additive `AddAdminSessions` migration creates an empty `admin_session` table
and an expiry/hash index without changing vocabulary data. This release registers
storage, bounded cleanup and an internal session authentication/sign-in service.
Hosted login is the only production sign-in; every administrator session,
including the frontend's, lives in this storage layer.
The table contains SHA-256 handle digests, UTC Unix millisecond deadlines and Data
Protection ciphertext. Token/identity data is bound to each row's digest and deadline.
Only trusted Host callers with independently verified tokens may create sessions.
The access token's verified `exp` determines TTL, with no sliding expiry.

Reads reject exact expiry, explicit revocation, damaged payloads and missing keys.
Store failures are separate safe errors; expiry enforcement works even if the
minute-based cleanup cannot run. Cleanup uses at most 100 rows per batch, logs only
a fixed safe diagnostic on failure and retries next minute. It does not stop an
otherwise healthy host when database initialization is disabled.

Create/replace/revoke share the vocabulary write transaction lock. Replace commits
new creation and old deletion together; two revocations return at most one valid
snapshot. A snapshot already read by a started request is not retroactively revoked.
Precommit cancellation or failure rolls back; after commit begins, losing the result
is an unknown outcome and callers must not automatically replay creation/replacement.
This remains a single-instance guarantee, without upstream/global token revocation.

**Restore procedure:** stop the application, restore the database and the
complete key ring together, then use `psql` to run `DELETE FROM admin_session;`
against the restored database if the table exists, before restarting. Require all
administrator sessions to sign in again. A historical backup can contain sessions
revoked since the backup; clearing the table prevents their resurrection. Protect
both backup and runtime files: an attacker with the database and keys, or runtime
user/root access, can decrypt the payloads.

**Rollback:** an older application ignores this additive table; retain the table
and ring when rolling code back so a later upgrade can read unexpired sessions.
Running the migration Down drops only the session table and forces fresh login;
all vocabulary rows survive. See the [database contract](../database/README.md#encrypted-administrator-session-storage).

## Administrator session authentication

Trusted Host code can use `IAdminSessionSignIn` after independently validating the
access token's signature, issuer, audience, token-to-principal association and exact
`exp`, and any applicable OIDC ID-token checks. This internal interface is not an
HTTP endpoint. It requires an authenticated administrator principal with issuer,
subject and a future `exp`; structural and role checks do not replace token validation.
Only the encrypted server-side payload contains access/ID tokens. Responses and the
session cookie contain no token. Hosted authorization-code login is the only
administrator sign-in and always establishes the server-side session described below.

Each request selects exactly one authentication source:

1. An `Authorization` value starting with `Bearer ` (case insensitive) selects
   Bearer, including empty or invalid values.
2. Otherwise — cookie-bearing or anonymous — the encrypted server-side session
   answers. The retired `lexarborAdmin` password-login JWT cookie is never read
   and never authenticates a request.

Invalid, expired or unreadable selected credentials return 401 without falling back
or mixing roles from another source. Authenticated users without the configured role
receive 403. Challenges remain JSON, with no HTML redirect. `/admin/auth/session`
retains `{success:true,data:{username,roles}}`. Health probes are anonymous. Business routes use the API key policy.
For authenticated cookie requests, all non-safe `/admin` methods must echo the
antiforgery token issued by `GET /admin/auth/csrf` in `X-SignaCore-CSRF`, together
with the antiforgery cookie set alongside it; a missing or wrong pair is answered
with the fixed 401 and the endpoint never runs. Bearer requests are exempt even when
carrying the session cookie. Unauthenticated protected writes return 401.

The session cookie name is fixed, with HttpOnly, Secure, SameSite=Lax, Path=/ and no
Domain. Its Expires/Max-Age never exceeds the independently verified access
`exp`; there is no sliding renewal. The handler rechecks exact expiry and protected
payload integrity on every request and reconstructs only identity/roles, never token
claims. Restart with the same database and key ring preserves unexpired sessions.

Internal sign-in atomically creates the new row and revokes the presented old new
handle, then writes the cookie and deletes the legacy cookie only after confirmed
commit. Precommit failure/cancellation leaves the previous session and browser cookie
intact. A lost result after commit has started is unknown; never automatically retry
or claim that the old row survived. A cookie arriving after its handle was revoked
cannot revive it. Concurrent replacements can create independent new rows: this is
not a global single-session guarantee for a browser. Requests already authenticated
before revocation may finish; future reads of the revoked handle fail.

`POST /admin/auth/logout` atomically revokes any presented new handle (also when
Bearer is selected), deletes both cookies and returns the existing 200 envelope.
A copied handle then fails authentication. Missing/invalid/expired/damaged handles
and repeated logout safely return 200; a logout missing the CSRF header returns
the fixed `400 {"outcome":"csrf_rejected"}` without deleting cookies or revoking
the row. Bearer tokens
remain valid: browser logout never revokes already issued upstream tokens. In
`OidcCode` mode the envelope can additionally carry an optional `data.logoutUrl`
with the standard end-session URL; see
[standard RP-initiated logout](#standard-rp-initiated-logout).

If session reading during authentication or revocation during logout cannot complete,
logout clears both browser cookies and returns a fixed safe 500, or 503 with
`Retry-After: 1` for busy storage. This does **not** confirm that a copied handle was
revoked; it may remain usable after storage recovers. Losing the commit result is
also unknown. No handle, token, ciphertext, SQL or provider exception is logged.

**Authentication rollback:** stop new internal sign-ins, clear the new cookie in the
browser using its exact Path=/ and Secure attributes, and require legacy login again.
Keep the additive table and key ring; do not run migration Down or convert handles to
JWT cookies. The two cookie formats are not interchangeable. A historical database
restore still requires clearing `admin_session` before startup as described above.

## Management audit log

Administrator authentication boundary events are persisted into the
`service_audit_logs` table (created by the additive `AddServiceAuditLogs`
migration) through the ServiceMantle management audit. This is an addition: no
existing table, route or response changes. Lexarbor records exactly three events:

| Action | When | Operator (`operator_source` / `operator_id`) | Outcome |
|---|---|---|---|
| `admin_login.succeeded` | A hosted-login callback completed sign-in | `interactive_admin` / the verified token `sub` | `success` |
| `admin_login.failed` | A login callback failed (bad request, replay, provider error, refused role, exchange failure) | `anonymous` / none | `failure`, or `denied` for the fixed reasons `denied` and `canceled` |
| `admin_login.logout` | Logout revoked a **live** session | `interactive_admin` / the revoked session's `sub` (display name from the session) | `success` |

Every row stores the action, the operator, the target (`admin_session` plus the
subject as target id, or `unknown` for failed logins), the outcome, the UTC
timestamp, and — when available — the trusted client IP and the request's
correlation id. Failed logins carry the fixed failure reason (`denied`,
`sign_in_failed`, `provider_unavailable`, `canceled`) as `reason` metadata; it is
the same fixed value the browser redirect uses. Rows never contain authorization
codes, `state` values, tokens, ID tokens, the client secret, session handles or
provider error descriptions, and sign-in/logout rows are written inside the same
database transaction as their session write — they commit together or not at all.

Operational behavior to rely on:

- **No silent loss.** If the audit write fails, the login or logout fails with the
  existing fixed session-storage 500/503 instead of succeeding without its record;
  a failed login whose audit row cannot be saved answers the same way instead of
  the failure redirect. A request cancelled before commit writes no audit row
  (a cancelled request is not a completed security event).
- **Idempotent logout stays silent.** A logout without a live session (no cookie,
  expired, or repeated) writes no row and keeps its unchanged 200.
- **The table grows and is your responsibility.** Lexarbor ships no retention,
  cleanup or query API for audit rows (the ServiceMantle keyset-pagination query
  surface is not exposed). Every failed callback writes one row, so the table grows
  with traffic; back it up with the database and prune old rows with your own
  SQL tooling when needed. The table's length CHECK constraints use
  `octet_length`.

## Administration response headers

Every routed `/admin/*` response — the authentication routes, the system version
endpoint, the business administration API and the unknown-route catch-all — carries
the ServiceMantle mandatory security-header baseline while its headers are still
unsent:

```text
Cache-Control: no-store
Pragma: no-cache
X-Content-Type-Options: nosniff
X-Frame-Options: DENY
Referrer-Policy: no-referrer
Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'
```

The baseline is not configurable. It applies to every answer these endpoints can
produce — success, validation failure, redirect, 401/403, 429 rate rejections and
exception-generated Problem Details alike — including case and trailing-slash
route variants. Routing happens first, so responses short-circuited before a route
was selected, and transfer-level failures below routing, do not carry the headers.
`/admin/system/version` additionally never carries `ETag` or `Last-Modified`
validators. The baseline is deliberately absent from `/api/*`, `/health*` and the
SPA assets: the administration JSON surface is not cacheable and must not be
framed or sniffed, while the SPA could not function under
`default-src 'none'`. Reverse proxies must not strip or override these headers.

## Administrator sign-in (hosted login only)

The password proxy login has been removed. The SignaCore hosted login page is the
only administrator sign-in: `GET /admin/auth/start` redirects the browser to the
identity provider's authorization endpoint, and the callback exchanges the
one-time code for tokens that never touch the browser. Lexarbor no longer
receives or forwards administrator passwords anywhere. Bearer tokens from the
`Authorization` header keep working for non-interactive administration.

`POST /admin/auth/login` no longer exists and is answered like any other unknown
`/admin/*` route: 401 for anonymous callers, 404 for authenticated administrators.
The `AdminAuthentication:Oidc`, `AdminAuthentication:Gateway`,
`AdminAuthentication:CookieName` and `AdminAuthentication:CookieSecure` sections
are gone, together with the `LEXARBOR_OIDC_{TOKEN_ENDPOINT,CLIENT_ID,CLIENT_SECRET,SCOPE}`,
`LEXARBOR_GATEWAY_*`, `LEXARBOR_ADMIN_AUTH_PROVIDER` and `LEXARBOR_COOKIE_SECURE`
container variables. The old `lexarborAdmin` JWT cookie is not authenticated
anymore (its lifetime was at most one hour, so every issued cookie has long
expired naturally); it is simply ignored — never read and never deleted — so in
the extreme case of a browser that still carries one, the dead cookie remains as
a harmless leftover.

`AdminAuthentication:Provider` remains only as a tripwire: it must be unset or
exactly `OidcCode`. Any other value — for example the removed `Oidc` or `Gateway`
— stops startup with a diagnostic pointing at this document, so an operator
cannot believe password login still exists.

**Upgrading an existing deployment.**

1. Register a Confidential application with your identity provider (SignaCore:
   see below), select per-application access-token audience, and register the
   exact external HTTPS callback `https://<external-host>/admin/auth/callback`
   (and, for the return trip of the standard RP-initiated logout, `https://<external-host>/admin/auth/logout/return`).
2. Configure the hosted-login settings — `LEXARBOR_OIDC_CODE_CLIENT_ID`,
   `LEXARBOR_OIDC_CODE_CLIENT_SECRET`, `LEXARBOR_OIDC_CODE_REDIRECT_URI` and the
   identity variables below — and restart.
3. Remove the retired `LEXARBOR_ADMIN_AUTH_PROVIDER`, `LEXARBOR_COOKIE_SECURE`,
   `LEXARBOR_OIDC_*` (non-`_CODE`) and `LEXARBOR_GATEWAY_*` variables from the
   deployment environment. A persisted `appsettings.json` that still carries
   `"Provider": "Oidc"` or `"Gateway"` must be edited by hand; the startup
   diagnostic names the setting.

| Environment variable | Default | .NET configuration key |
|---|---|---|
| `LEXARBOR_IDENTITY_AUTHORITY` | not supplied | `IdentityService:Authority` |
| `LEXARBOR_IDENTITY_ISSUER` | Authority when Authority is explicitly supplied | `IdentityService:Issuer` |
| `LEXARBOR_IDENTITY_AUDIENCE` | not supplied | `IdentityService:Audience` |
| `LEXARBOR_REQUIRE_HTTPS_METADATA` | required outside Development | `IdentityService:RequireHttpsMetadata` |
| `LEXARBOR_OIDC_CODE_CLIENT_ID` | not supplied | `AdminAuthentication:OidcCode:ClientId` |
| `LEXARBOR_OIDC_CODE_CLIENT_SECRET` | not supplied | `AdminAuthentication:OidcCode:ClientSecret` |
| `LEXARBOR_OIDC_CODE_REDIRECT_URI` | not supplied | `AdminAuthentication:OidcCode:RedirectUri` |
| `LEXARBOR_OIDC_CODE_POST_LOGOUT_REDIRECT_URI` | not supplied | `AdminAuthentication:OidcCode:PostLogoutRedirectUri` |
| `LEXARBOR_OIDC_CODE_SCOPE` | `openid profile` | `AdminAuthentication:OidcCode:Scope` |

When these variables are not supplied, values come from the persistent file and ultimately from the image defaults. The validated access token must contain `role=admin` by default. Override `AdminAuthentication__RequiredRole` to use another role. Missing hosted-login settings do not prevent startup; `GET /admin/auth/start` answers its existing 503 until the configuration is complete, and the startup log states that `AdminAuthentication:OidcCode` is missing or invalid.

`LEXARBOR_REQUIRE_HTTPS_METADATA` decides whether the provider's signing metadata may be fetched over plain HTTP. It is required unless the environment is Development or the authority is a loopback address, so an `http://` authority pointing at another host stops the container at startup with a message naming the setting, rather than starting and answering 500 on every administration request. Loopback is exempt because there is no network path to rewrite, and because the image's placeholder authority is a loopback one: a container that has not been given an identity provider can still start and serve health probes. The keys served from that address decide every administration authorization, so anyone able to rewrite the response can mint an administrator token; setting this to `false` is a statement that the network path to the provider is trusted. It is deliberately absent from the image's `appsettings.json`: writing a value there would freeze it into the persistent file on first start and take the environment out of the decision. Whichever way it resolves, the startup log says so — at information when metadata is required and at warning when it is not.

### Connecting to SignaCore

[SignaCore](https://github.com/philfanzhou/SignaCore) provides the hosted login through its authorization-code flow. Administrators sign in on SignaCore's own page; Lexarbor performs the confidential token exchange server-side and the browser never receives the client secret, the access token or the ID token.

In SignaCore:

1. Register a **Confidential** application for Lexarbor in the administration console, for example with AppId `lexarbor-admin`, and keep its AppSecret.
2. Set the application's access-token audience mode to per-application (`PUT /api/admin/apps/{appId}/audience-mode`). Its tokens then carry `aud` equal to the AppId, and tokens issued to other applications are rejected by Lexarbor. In the shared mode every token carries SignaCore's `Jwt:Audience` (default `SignaCore.Services`), which any other shared-mode service would also accept.
3. Register the exact external HTTPS callback `https://<external-host>/admin/auth/callback` for the authorization-code flow, and optionally `https://<external-host>/admin/auth/logout/return` as the post-logout URI of the standard RP-initiated logout. SignaCore must publish an `end_session_endpoint` in its Discovery document (SignaCore 0.1.x does).
4. Decide who administers Lexarbor. Lexarbor requires `role=admin` in the access token. SignaCore adds that role for its bootstrap administrator (`Admin:Username`) in every application; any other account receives roles only from the application's claims callback, whose response lists them in `roles`.

In Lexarbor:

```bash
export LEXARBOR_IDENTITY_AUTHORITY=https://signacore.example.com
export LEXARBOR_IDENTITY_ISSUER=https://signacore.example.com
export LEXARBOR_IDENTITY_AUDIENCE=lexarbor-admin
export LEXARBOR_OIDC_CODE_CLIENT_ID=lexarbor-admin
export LEXARBOR_OIDC_CODE_CLIENT_SECRET=replace-me
export LEXARBOR_OIDC_CODE_REDIRECT_URI=https://lexarbor.example.com/admin/auth/callback
bash scripts/start.sh
```

- `LEXARBOR_IDENTITY_ISSUER` must equal the `issuer` field of SignaCore's `/.well-known/openid-configuration` exactly. The authorization and token endpoints are read from the same document.
- `LEXARBOR_IDENTITY_AUDIENCE` and `LEXARBOR_OIDC_CODE_CLIENT_ID` are both the AppId, and `LEXARBOR_OIDC_CODE_CLIENT_SECRET` is the AppSecret.
- The Code scope defaults to `openid profile`. SignaCore's hosted login rejects the empty scope that the removed password grant required; do not copy password-grant settings into the Code section.
- A session lasts as long as SignaCore's Code access token (15 minutes), with no refresh: the administrator signs in again when it ends. Disabling an account or removing its role in SignaCore does not end a Lexarbor session that has already started; it ends when the token expires.

When hosted login fails, the browser lands on `/#/login?reason=canceled|denied|sign_in_failed|provider_unavailable` with a fixed classification; the Lexarbor log names the failing stage without tokens or provider bodies.

Server-side calls to SignaCore — discovery, signing keys, the token exchange
and the prepared-logout request — carry the administrator request's correlation
id as an `x-correlation-id` header, so a sign-in or logout can be followed
across both services' logs with one id. SignaCore should treat the header as
log-correlation material only: it is caller-supplied, not authenticated, and
must never be used for authorization, idempotency or replay decisions.

## Pending hosted-login transactions

`PendingAdminLoginStore` is the singleton used by hosted login for one Host instance.
It holds at most 4096 active transactions for five minutes. At capacity it reclaims
expired entries and rejects creation without evicting active entries. Restarting
the Host loses pending logins, so users must start login again; existing persisted
administrator sessions are unaffected. Pending state is not stored in SQLite or
the Data Protection key ring and cannot be recovered across instances/restarts.

Each transaction uses fresh 32-byte random state, nonce, PKCE verifier and browser
binding (canonical 43-character unpadded base64url), with an S256 challenge. The
store indexes only the SHA-256 state hash and stores a browser-binding hash, expiry,
nonce/verifier and validated return target. Creation exposes no verifier; only a
successful internal consume returns it. There are no code/token/secret/identity
fields, and correlation material must never be logged.

HTTP routes use a separate `__Host-Lexarbor.Login.<state>` cookie for
each transaction, with HttpOnly, Secure, SameSite=Lax, Path=/, no Domain and a
five-minute lifetime (in the Testing HTTP test transport the same cookie is issued
as `HttpTest-Lexarbor.Login.<state>` without Secure; see
[plain-HTTP deployments](#plain-http-deployments)).
Parallel starts cannot overwrite a shared binding cookie.
Callbacks validate unique fields and exact issuer before consuming state/browser
binding; only one concurrent consumer succeeds, and the exact deadline is expired.
A wrong browser cannot consume the valid transaction. Clear only that transaction's
cookie with its original attributes. Cancellation/denial also consumes; failures
after consumption never revive the transaction. Cancellation before admission to
mutation leaves the valid pending transaction intact. Creating or rejecting a
pending transaction never changes an existing administrator session.

Return targets default to `/#/books` when omitted and accept only `/books`,
`/books/<id>/words`, `/vocabulary`, `/phrases`, `/import`, `/import/phrase`,
`/import/batch` and the sixteen System settings routes (the
[frontend route table](../frontend/README.md#routes)), optionally with the `/#`
prefix. IDs are 1–128 ASCII letters,
digits, `-` or `_`; inputs are at most 256 characters. The store saves the normalized
`/#/...` target. Queries, extra fragments, percent encoding (including double or
invalid encoding), absolute URLs, double slashes, backslashes, controls, login,
forbidden and unknown routes fail closed. Navigation uses this stored target,
never a new callback-supplied target. Rollback discards only in-memory pending state;
no database, migration or persistence-directory change is needed.

## Authorization-code validation

The Host uses `AdminCodeExchange` for Confidential SignaCore hosted login.
Bearer administration keeps its existing behavior.
Incomplete unused Code settings do not prevent the service from starting.

Its settings are `AdminAuthentication:OidcCode:ClientId`, `ClientSecret`, `RedirectUri`
and `Scope` (default `openid profile`), alongside the existing `IdentityService`
trust settings. The resource audience must exactly equal the client ID
(PerApplication). Scope must contain `openid` and may contain only `profile` in
addition; `offline_access` and refresh are not enabled. Keep the secret in a
protected server configuration source. Container aliases are listed below.

Before activation, register a Confidential SignaCore application, change its
audience to PerApplication, register the exact callback, then enable Code with
`openid`/`profile` and refresh disabled. The callback must be an ASCII HTTPS URI of
at most 500 characters with path `/admin/auth/callback`, no userinfo or fragment.
HTTP callbacks are accepted in every environment under the
[current structural rules](#plain-http-deployments). Use the exact registered URI, including any
query, without rewriting it. Behind a proxy, register the external HTTPS URL and
configure the existing trusted-forwarding boundary.

The service shares the Bearer Discovery/JWKS cache but checks exact issuer and
same scheme/host/port authorization, token and JWKS endpoints independently.
Production endpoints require HTTPS; authorization/token endpoints cannot have
existing query parameters. Exchange is one `client_secret_post` form POST with
PKCE and no scope or Basic credentials, without redirect following or automatic
retry. The backchannel disables HTTP client loggers and cookies, applies a
30-second deadline including response reading, and accepts at most 64 KiB.
Never retry an authorization code: SignaCore can revoke the upstream session on
replay. Only already received tokens may be revalidated after a key refresh.

Both tokens must independently pass RS256/JWKS `kid`, exact issuer, single audience,
separate `JWT`/`at+jwt` type, issue/expiry time, and matching single subject checks;
the ID token must match the pending nonce. Expired tokens fail at exact `exp`.
SMS and password `amr` are both accepted. Only the validated access token can grant
the configured administrator role; ID profile/roles cannot authorize. The internal
result carries tokens only for trusted Host callers and never creates a session.
Failures expose fixed classifications without upstream bodies or raw exceptions;
caller cancellation propagates. The callback first validates and consumes
its browser-bound transaction and must keep all tokens/verifiers/secrets server-side.
No database, migration, persistence directory or public JSON contract changes here.

## Hosted authorization-code login

Register a Confidential SignaCore application first, select PerApplication audience,
register the exact external HTTPS `/admin/auth/callback` URI, enable authorization
code with PKCE S256 and `openid profile`, and supply the administrator role through
the access token — see the upgrade steps above. `AdminAuthentication:Provider`
selects nothing and only accepts being unset or `OidcCode`; any other value stops
startup. The client ID and `IdentityService:Audience` must both be the application ID; issuer
must exactly match Discovery. Set `IdentityService:Authority` to the trusted HTTPS
provider. SignaCore Code access tokens last 15 minutes; the session ends at exact
access-token `exp`, with no refresh. Code scope defaults to `openid profile`.
Do not copy removed password-grant settings into the Code section.

| Container script variable | Configuration key |
|---|---|
| `LEXARBOR_OIDC_CODE_CLIENT_ID` | `AdminAuthentication:OidcCode:ClientId` |
| `LEXARBOR_OIDC_CODE_CLIENT_SECRET` | `AdminAuthentication:OidcCode:ClientSecret` |
| `LEXARBOR_OIDC_CODE_REDIRECT_URI` | `AdminAuthentication:OidcCode:RedirectUri` |
| `LEXARBOR_OIDC_CODE_POST_LOGOUT_REDIRECT_URI` | `AdminAuthentication:OidcCode:PostLogoutRedirectUri` |
| `LEXARBOR_OIDC_CODE_SCOPE` | `AdminAuthentication:OidcCode:Scope` |

These independent overrides never rewrite a pre-existing `/app/data/appsettings.json`.
Protect the secret as server configuration; never put it in frontend settings.
Redirect URIs no longer accept a query string: the official SignaCore client
validates `RedirectUri` and `PostLogoutRedirectUri` as absolute `http` or `https`
URIs — equal inputs in every environment, no loopback exception or origin
allowlist — with a path and without a query, fragment or user info; a registered
static query such as `?registered=1` stops startup and must be removed from the
provider registration and the deployment configuration. The cookie profile
follows the redirect URI's scheme: an `https` redirect keeps the historical
`__Host-Lexarbor.AdminSession` session cookie with `Secure` attributes, while a
plain-`http` redirect issues every cookie without `Secure` and names the session
cookie `Lexarbor.AdminSession` (see
[plain-HTTP deployments](#plain-http-deployments)).
Behind a proxy use the registered external HTTPS URI and trusted client-address
forwarding; the callback is never inferred from untrusted request headers.

Navigate to `GET /admin/auth/start`, optionally
with one `returnUrl` from the route allowlist above. It carries the anonymous
per-IP quota and 429/Retry-After contract. Invalid return targets give 400; missing
Code configuration or full pending capacity gives 503, and failed/untrusted
Discovery gives 502, without creating a login cookie or changing existing sessions.
The deleted `POST /admin/auth/login` and `GET /admin/auth/method` routes are
answered by the unknown-admin-route semantics: 401 anonymous, 404
authenticated. Configuration is validated at startup.

Start uses Discovery's authorization endpoint with unique supported fields, no
`response_mode`. Callback requires unique state/issuer and exactly one code or
allowlisted error, validates browser binding, then atomically consumes the transaction
and clears only its cookie. Success validates both tokens and the access role,
commits the encrypted session, and redirects to the stored local hash target.
Failures immediately redirect to `/#/login?reason=canceled|denied|sign_in_failed|provider_unavailable`
with a fixed classification, never upstream error descriptions. These routes,
like every routed `/admin/*` response, carry the mandatory security-header
baseline described under
[Administration response headers](#administration-response-headers).
Precommit failure or cancellation preserves the existing new/legacy session;
after commit begins an interrupted/lost result is unknown. Never replay the callback:
read `/admin/auth/session` to establish the current state or begin a new login.
Different transactions remain independent; no global single-session guarantee.

The incoming callback necessarily contains a one-time authorization code, and the
prepared-logout return route receives a one-time logout state in its query. Neither
may be copied into response bodies, application logs or analytics. Host filters
suppress framework request URL and HTTP body logging even at Trace; the Code HTTP
clients have no loggers and no redirect following. Configure **every reverse proxy**
to omit the callback and logout-return query strings, and do not enable request/body
analytics for these routes. Routing matches these routes case-insensitively and with
one optional trailing slash, so the masking must cover every accepted form. For
example, in nginx's `http` context (`~*` is a case-insensitive regular expression):

```nginx
map $uri $lexarbor_log_target {
    default $request_uri;
    ~*^/admin/auth/callback/?$ $uri;
    ~*^/admin/auth/logout/return/?$ $uri;
}
log_format lexarbor_safe '$remote_addr $request_method $lexarbor_log_target $status';
access_log /var/log/nginx/lexarbor.access.log lexarbor_safe;
```

The administration UI follows automatically: it shows the SignaCore
navigation, consumes the
prepared-logout `data.logoutUrl` as a
top-level navigation, and renders the callback and logout-return `reason`
values. There is no password form or method probe anymore and Lexarbor never
receives a password. The retired `lexarborAdmin` JWT cookie from the removed modes is not
force-logged-out — it is simply never authenticated and never deleted, and its
lifetime was at most one hour anyway; a browser that still carries one keeps a
harmless leftover.
To roll back, deploy an image that still contains the password proxy: the
opaque-cookie sessions of this release keep working on the old image until
their own exact access-token expiry while their logout degrades to local-only.
Keep the database and key ring; never convert handles to JWTs. Restart discards
pending login and logout-return transactions and requires a fresh start.

### Standard RP-initiated logout

`POST /admin/auth/logout` can also end the browser's SignaCore session through the
standard OIDC RP-initiated logout. The local session always ends first: the
endpoint atomically revokes the presented handle and clears both cookies, and only
when the revoked session really held an ID token does the server build the
end-session redirect URL from Discovery's `end_session_endpoint` — carrying the
server-held ID token as `id_token_hint`, the registered
`post_logout_redirect_uri` and a protected `state` that lands the browser back on
the fixed signed-out SPA result. The ID token and the client secret stay
server-side and never reach the browser, logs or URLs, and the authorize and
end-session redirects carry no `x-client-SKU`/`x-client-ver` telemetry
parameters. There is no server-to-server logout call anymore: SignaCore 0.1.x
publishes the standard end-session endpoint, and the browser performs the
upstream sign-out by following the URL. Callers without a live session snapshot —
no session, an expired, damaged or repeated logout — and concurrent losers of the
revocation race never receive an end-session URL and never fabricate a hint.

On success the 200 envelope adds an optional `data.logoutUrl`: the verified
end-session URL the browser may be navigated to as a top-level navigation. An
authority that publishes no `end_session_endpoint`, or whose Discovery document
cannot be reached, leaves the plain `{"success":true}` envelope — the local
revocation stands either way.
In hosted mode a missing `logoutUrl` means local-only logout: the UI must say that
the identity provider may still hold a session and must never claim SignaCore
signed out. No upstream error text is echoed. Logout responses carry
`Cache-Control: no-store`, and the antiforgery rule still answers its fixed 400
before anything is revoked.

To receive the browser back, set
`AdminAuthentication:OidcCode:PostLogoutRedirectUri`
(`LEXARBOR_OIDC_CODE_POST_LOGOUT_REDIRECT_URI`) to this deployment's exact
`<scheme>://<external-host>/admin/auth/logout/return` URI and register the identical
URI as the application's post-logout URI in SignaCore; the provider matches it
byte-for-byte with no normalization. The value must be an absolute `http` or
`https` URI whose path is exactly `/admin/auth/logout/return`, without a query,
fragment or user info — it is validated at startup, and the `state` the handler
adds never appears in the configured value. When the setting is absent, the
end-session URL carries the `id_token_hint` only: SignaCore shows its own
signed-out page and the browser does not come back to Lexarbor.

`GET /admin/auth/logout/return` is the fixed anonymous return route. The
framework's OpenID Connect handler intercepts it, unprotects the returned `state`
and redirects to `/#/login?reason=logged_out`; a missing, malformed, unknown or
duplicated state answers `/#/login?reason=logout_failed` — one shape for every
failure, never echoing input, never targeting an external site, never
establishing a session. Both answers carry `Cache-Control: no-store` and
`Referrer-Policy: no-referrer`. Declared difference from the retired prepared
logout: the protected state is a self-contained server-independent value, so a
completed return replays to the same signed-out result instead of being one-time,
and it is carried in the redirect itself — no correlation cookie is issued with
the logout response. The `reason` values extend the existing bounded enum; the
current frontend ignores unknown reasons harmlessly until the UI rollout consumes
them.

Guarantees and limits: a normal flow ends both the Lexarbor session and the current
browser's SignaCore session; every failure path still ends the Lexarbor session.
Already issued access tokens are **not** revoked by logout — they stay valid
downstream until their exact `exp` (15 minutes in Code mode). Other applications'
local sessions are untouched, refresh-token revocation is not part of this flow,
and when the end-session URL cannot be built the upstream session may survive
until SignaCore's own idle/absolute limits end it. A lost local revocation commit
remains unknown and is never retried or compensated.

## Plain-HTTP deployments

The hosted administrator login accepts plain-`http` redirect URIs again: the
official SignaCore client (0.1.16) treats `http` and `https` redirect URIs as
equal inputs in every environment — no environment name, loopback form or origin
allowlist is involved — so an isolated test network that reaches the
administration UI directly over HTTP needs zero extra configuration. Point
`AdminAuthentication:OidcCode:RedirectUri` (and `PostLogoutRedirectUri`) at the
exact registered `http://` origins and register the identical URIs in SignaCore as
usual; the provider still matches them byte-for-byte.

The cookie set follows the redirect URI's scheme. An `https` redirect keeps the
byte-for-byte historical contract: the `__Host-Lexarbor.AdminSession` session
cookie and the `Secure` attribute on every hosted-login cookie. A plain-`http`
redirect issues every cookie without `Secure` and names the session cookie
`Lexarbor.AdminSession` — the `__Host-` prefix demands `Secure`, which a
plain-HTTP deployment cannot set — with the framework carrier cookies (correlation and nonce) following the same profile. Handles, the protected payload format, the
database and the Data Protection key ring are untouched, but the cookie names of
the two profiles do not collide: switching a deployment between the schemes
requires signing in once again.

Plain HTTP provides no confidentiality or integrity: the one-time authorization
code, the cookie handles and every response travel unencrypted on that network.
Public deployments should use TLS — a deployment recommendation, not a code
enforcement. An `http://` identity authority additionally keeps the existing
`IdentityService:RequireHttpsMetadata` decision (required outside Development
unless explicitly overridden); nothing here relaxes token validation.

The retired Testing-only opt-in stays removed: a leftover
`AdminAuthentication:HttpTestOrigins` value — or the
`LEXARBOR_HOSTED_LOGIN_HTTP_TEST_ORIGINS` variable — still stops startup with a
fixed English diagnostic; the capability above is the replacement and needs no
setting at all.

## Logging

Console logging runs through the ServiceMantle Serilog pipeline. Every
structured property is sanitized before it reaches the console — authentication,
cookie and API-key header names are redacted to `[REDACTED]`, and the mandatory
sanitizer cannot be disabled. Message-template literal text remains free text:
code must keep secrets out of interpolated messages, which is why the
application logs structured properties only.

Every event carries the service identity fields `ServiceName=lexarbor`,
`ServiceVersion` (the running build) and `InstanceId` (from `Service:InstanceId`
or a fresh random value per start). The console line format changed from the
default `info: Category[Event]` prefix to Serilog's
`[timestamp LEVEL] message {properties}`.

The existing `Logging:LogLevel` configuration keeps its meaning: `Default`
becomes the pipeline minimum level and every other category becomes a
minimum-level override, exactly as before. A category set to `None` — which an
override cannot express — stays a framework filter rule, which the Serilog
provider honors identically. An invalid level fails startup without echoing the
submitted key or value. The console output format is the only
operator-visible change.

Two product rules remain as framework filter rules and keep working under the
Serilog provider: the request-scoped suppression of Entity Framework diagnostics
while administrator session storage is being read or written, and the
`LogLevel.None` rule for `Microsoft.AspNetCore.DataProtection` (framework
diagnostics there can contain key XML). Remote log sinks (Loki) and OpenTelemetry
log export are not enabled. Slow database commands have their own warning; see
[Slow command log](#slow-command-log).

The sensitive request-header registry uses ServiceMantle's built-in denied list
(`Authorization`, `Proxy-Authorization`, `Cookie`, `Set-Cookie`, `X-Api-Key`,
`X-Auth-Token`). Lexarbor adds no further names: its only custom headers,
the `X-SignaCore-CSRF` antiforgery marker and the test-only client-address
header, carry no secret material.

## Optional OpenTelemetry telemetry

Lexarbor can export traces and metrics through a ServiceMantle OpenTelemetry
pipeline with an OTLP exporter. The capability is **off by default**: with
neither signal enabled, no tracer or meter provider is registered, no exporter
exists and no outbound connection is attempted — the process behaves exactly as
before. The exported resource carries only the service identity
(`service.name=lexarbor`, `service.version`, `service.instance.id`); Prometheus
endpoints, installation-phase metrics and log export are not enabled.

Traces cover ASP.NET Core requests and HttpClient calls; metrics cover the .NET
runtime. The two signals are configured and enabled independently:

| Configuration key | Container variable | Purpose |
|---|---|---|
| `Telemetry:Otlp:Traces:Enabled` | `LEXARBOR_TELEMETRY_OTLP_TRACES_ENABLED` | `true` enables trace export |
| `Telemetry:Otlp:Traces:Endpoint` | `LEXARBOR_TELEMETRY_OTLP_TRACES_ENDPOINT` | OTLP collector endpoint (`http` or `https`) |
| `Telemetry:Otlp:Traces:Protocol` | `LEXARBOR_TELEMETRY_OTLP_TRACES_PROTOCOL` | `Grpc` (default) or `HttpProtobuf` |
| `Telemetry:Otlp:Traces:AuthenticationHeaderName` | `LEXARBOR_TELEMETRY_OTLP_TRACES_AUTHENTICATION_HEADER_NAME` | Header carrying the collector credential |
| `Telemetry:Otlp:Metrics:Enabled` | `LEXARBOR_TELEMETRY_OTLP_METRICS_ENABLED` | `true` enables metric export |
| `Telemetry:Otlp:Metrics:Endpoint` | `LEXARBOR_TELEMETRY_OTLP_METRICS_ENDPOINT` | OTLP collector endpoint (`http` or `https`) |
| `Telemetry:Otlp:Metrics:Protocol` | `LEXARBOR_TELEMETRY_OTLP_METRICS_PROTOCOL` | `Grpc` (default) or `HttpProtobuf` |
| `Telemetry:Otlp:Metrics:AuthenticationHeaderName` | `LEXARBOR_TELEMETRY_OTLP_METRICS_AUTHENTICATION_HEADER_NAME` | Header carrying the collector credential |

Endpoint rules: the collector endpoint must be an absolute `http` or `https`
URI with a host, carrying no query, fragment or user info. The transport scheme
is the deployment's decision: a plain-HTTP endpoint is accepted and belongs on a
trusted network only. The `Telemetry:Otlp:{Traces,Metrics}:AllowInsecureLoopbackForTesting`
key from earlier releases no longer exists; a leftover value is simply not read.

The authentication **header value** never travels through configuration: set
the header name with the keys above and provide the value as the environment
variable `LEXARBOR_TELEMETRY_OTLP_AUTHORIZATION`. It is read once at startup
into the shared fixed resolver of each configured signal, is not written to the
configuration snapshot, and does not appear in logs or exceptions. A configured
header name without an environment value refuses startup with a fixed
diagnostic instead of exporting silently without authentication.

Delivery follows ServiceMantle's bounded semantics (queue size, batch delay
and export timeout); delivery, retry and completeness are the SDK's
responsibility. The hosted-login callback and the prepared-logout return route
carry one-time authorization codes and states, so spans of those routes have
their URL query attributes redacted before export.

## Rate limits and client addresses

Lexarbor can apply a per-client-address ceiling to `GET /admin/auth/start`,
including case and trailing-slash equivalents. It is disabled by default and
can be switched online at `/#/settings/rate-limits`. Only sign-in initiation consumes this
budget. Audio upload concurrency and queue admission use their own settings.

| Configuration key | Default | Purpose |
|---|---|---|
| `RateLimits:AdminLogin:PermitLimit` | `10` | Login attempts per window, per client address |
| `RateLimits:AdminLogin:WindowSeconds` | `300` | Login window length |
| `RateLimits:AdminLogin:Enabled` | `false` | Enables the login ceiling |

An enabled policy requires `PermitLimit` in `1..10000` and `WindowSeconds` in
`10..600`. Disabled policies may retain invalid numeric settings. The settings
page displays them and refuses to enable the policy until they are corrected
offline and the host is restarted. The persistent file keeps its existing
values on upgrade. An environment variable such as
`RateLimits__AdminLogin__Enabled=true` or a command-line argument overrides
that file.

ServiceMantle uses process-local sliding windows with six segments and no
queue. IPv4-mapped IPv6 addresses share their IPv4 bucket. Requests without an
address share one unknown bucket. A refusal returns `429` with
`application/problem+json`, `errorCode: rate_limit.exceeded`, and a matching
`x-correlation-id`. `Retry-After` uses the configured window when the lease
supplies no retry metadata.

### Behind a reverse proxy

The login ceiling partitions on the address the connection reports. Behind a reverse proxy that
is the proxy for every request, which turns a per-client limit into a shared one — and a
shared login limit is itself a way to lock the administrator out. Name the hops to fix it:

| Configuration key | Default | Purpose |
|---|---|---|
| `Network:TrustedProxies` | empty | Proxy addresses allowed to set `X-Forwarded-For`, for example `172.18.0.2` |
| `Network:TrustedNetworks` | empty | Proxy ranges in CIDR form, for example `172.18.0.0/16` |
| `Network:ForwardLimit` | `1` | Trusted hops in front of Lexarbor; must be 1–10 |

Nothing is trusted until one of these is set, and forwarded headers are ignored entirely
until then. That default is deliberate: `X-Forwarded-For` is client-supplied, and honouring
it from an unknown source would let any caller mint a fresh partition key per request and
pass the ceiling without ever reaching it. A degraded shared limit is a visible operational
problem; a bypassable limit is an invisible security one. Set `ForwardLimit` to the real
number of trusted hops — raising it further hands the extra steps back to the client, whose
own header content occupies the left of the list.

Trusted forwarding is provided by `ServiceMantle.Web` v0.2.0. Configure the proxy to
send matching `X-Forwarded-For` and `X-Forwarded-Proto` lists, one entry per hop;
asymmetric headers are ignored. Invalid addresses, CIDR ranges, or hop limits fail
startup. Forwarding remains disabled with the default empty trust lists. This
integration supplies the trusted client address used by the login ceiling.
Startup logs report the login ceiling and the configured forwarding trust.

## Business API key upgrade

1. Back up the SQLite database and the deployment configuration. Record the
   old `MeaningSubmissions:Integration:Subject` if a submission client is active.
2. Upgrade Lexarbor. `AddBusinessApiKeys` creates an empty `business_api_key`
   table and a unique index on the digest. Existing vocabulary, audio and
   submission rows retain their IDs and data. If automatic startup migrations
   are disabled, apply this migration before serving traffic.
3. Sign in as an administrator. Issue a key per catalog client and a key with
   `meaning-submissions` for the previous submission caller, using its exact
   old `Subject` as the caller ID. Install the keys in the clients' backend
   secret stores over a trusted channel. Enable both scopes on a key when its
   client needs both.
4. Switch clients to send `X-Api-Key` on their existing business routes.
   Requests without a key return `401` as soon as the upgraded service starts.
   Coordinate the upgrade and client switch in the same maintenance window.
   Check an authenticated catalog request and, if used, submission lookup and
   question generation before restoring consumer traffic.
5. Remove the old `MeaningSubmissions:Integration` configuration, client JWT
   signing setup, and `RateLimits:PublicApi` settings from the persistent file,
   environment and launch arguments. The upgraded host ignores those settings,
   including invalid values. It preserves unrelated persistent configuration.

The SQLite database contains key digests and metadata. Include it in normal
backups and restrict access as you would to other persistent data. A restored
backup reinstates the key revocation state recorded at the time of the backup.
Revoke or replace any key whose state may have changed after that backup.
Downgrading requires the pre-upgrade backup, or migrating down with this version
of the tools to `20261108102126_AddEnrichmentTakeover` before starting the older
image. The Down migration drops the keys table. Restore the earlier client and
server authentication configuration if rolling back.

See [Business API keys](../api/BusinessApiKeys.md) for permissions and rotation.

## Health and smoke checks

```bash
curl http://localhost:5008/health/ready
curl http://localhost:5008/health/live
curl -i http://localhost:5008/admin/vocabulary-books
curl -i http://localhost:5008/api/vocabulary-books/all
```

The health endpoints are provided by ServiceMantle and are anonymous and unmetered.
`GET /health/live` answers `{"status":"live"}` whenever the process serves. `GET
/health/ready` and `GET /health` answer the readiness snapshot:

```json
{
  "status": "ready",
  "phase": "completed",
  "migrationStatus": "succeeded",
  "databaseStatus": "reachable",
  "errorCode": null
}
```

Readiness means: this process's startup initialization succeeded (or, when
`Database:InitializeOnStartup` is `false`, a one-time startup check found no
unapplied migrations) and one bounded read-only database probe just answered. An
unreadable or wedged database answers 503 with
`"errorCode":"vocabulary.database_unreachable"`; unapplied migrations answer 503
with `"migrationStatus":"notStarted"`. The response never contains a path,
version, connection string or exception text. This is a breaking change from the
previous always-healthy `{"success":true,"data":{"status":"healthy"}}` envelope:
external monitors that parsed the old envelope must read the new fields or use
`/health/live`. The container `HEALTHCHECK` now probes `/health/ready`, so a
container whose database is unreachable turns unhealthy.

Health returns 200. The bare administration and catalog requests return 401. Repeat the catalog request with a valid `catalog` key to receive a success envelope. `data.books` is empty on a new instance.

The administrator shared-word replacement API requires no configuration or database migration. Changes affect the shared word in every book, including disabled books. The conflict check normalizes historical spelling with .NET Unicode casing and whitespace rules at request time; it does not rewrite stored rows or indexes. It may scan the catalogue while holding the existing write transaction, so larger catalogues can take longer to edit. The administration word detail drawer is the dependent UI: its save confirms every referencing book, disabled ones included, before sending the full three-field replacement, and rolling back the frontend removes that entry point. Take a consistent SQLite backup before maintenance: rolling back application code removes the new API but does not restore previous spelling or phonetics. Restore prior data from the backup when needed, and roll back any dependent UI before the API. Disconnecting after submitting a write does not undo a commit; query state after an unknown result instead of blindly replaying it.

The book-owned meaning replacement API needs no configuration or schema migration. The same detail drawer edits one meaning at a time, scoped to its book, word, and meaning identifiers; a save that never answers re-reads the current detail instead of replaying. Back up SQLite consistently before maintenance. Rolling back application code removes the endpoint but does not restore edited definitions or examples; use a pre-operation backup for data recovery, and roll back dependent UI before the API. If a write response is lost, query current state before deciding on another write; disconnecting cannot promise that an admitted transaction was reversed.

Administrator vocabulary GET routes include disabled-book and unassigned vocabulary for maintenance. These are read-only `REPEATABLE READ` snapshots; no configuration, schema migration, startup cleanup, or persistence-directory change is required. Rolling back the API removes these new reads without changing stored data. Back up the SQLite database consistently before any separate editing or cleanup operation; read requests themselves do not alter it.

## Vocabulary cleanup and recovery

Only authorized administrators can preview and commit book-scoped cleanup. Preview is read-only; commit may permanently remove meanings, words which lose their last reference, and optionally the book. Disabled books still count as references. A synthetic or real book left by an older release can be removed explicitly through this API; startup never cleans it automatically.

The administration frontend is the dependent UI for this API: 教材管理 offers 清空内容 and 删除教材及内容, the book word list removes the current page's checked words or one row, and the word detail drawer deletes a single meaning. Every entry previews first, shows the estimated counts, and requires the exact book name for a whole-book delete; the plain book delete keeps refusing a referenced book, so it never becomes a silent cascade. The frontend re-queries current state after an unknown commit outcome and never replays one; rolling back the frontend removes these entry points while the API remains.

Take a database backup using the backup procedure above before destructive maintenance. Code rollback removes the API but does not restore deleted records: restore the pre-operation backup for recovery. Roll back dependent UI before the API. No configuration, schema migration, new persistent table, or volume change is required.

Recheck the current scope and exact book name before delete. Preview is only an estimate and concurrent imports can change final counts. If the connection drops or the response is lost, query current state before deciding on another operation. In particular, repeating clear can erase newly imported data. There is no automatic retry, idempotency key or undo; disconnecting after admission does not cancel an already committed write.


## Audio schema upgrade and rollback

The audio reference-model migration is additive and enables no audio endpoint or
object-store access. It adds independent asset and recovery tables, word/meaning
bindings and a composite ownership index; existing vocabulary, authentication,
audit and Data Protection rows remain unchanged. See the
[audio database model](../database/README.md#audio-reference-model) for constraints,
source revisions and read consistency.

Back up the SQLite database before upgrading. When audio object storage is later
enabled, also retain an independent backup of its private bucket; previously
published objects must survive replacement or unlinking to keep historical
SQLite backups useful. The new migration and its Down never access S3.

The existing startup gate refuses an image that does not know this migration.
Directly switching to an older image while retaining the newer migration history
therefore stops with `migration.version_too_new`. To return to the previous schema,
stop audio activity, back up SQLite and the audio bucket, explicitly migrate Down
to `20261001125645_AddServiceAuditLogs` with the current tooling, and then deploy
the matching old image. Down discards audio bindings and recovery metadata by
removing only the three audio tables and their new ownership index. Keep the
pre-Down database backup; do not delete any audio object as part of image rollback.

## Optional audio object storage

Audio storage is disabled by default. Existing persisted configuration without an `Audio` section still starts without S3 credentials or S3 calls. Storage infrastructure, administrator metadata queries, conditional HTTP uploads/deletion, administrator playback, bounded failed-upload recovery and book-authorized public playback are available. Internal TTS adapters are available as foundations; their registration does not enable automatic scheduling or a learning webpage UI. Configure a private bucket and verify integration before enabling audio; administrator UI availability is documented separately in the frontend guide.

When `Audio:Enabled=true`, invalid local settings fail startup with a fixed English diagnostic. Startup does not probe S3, list buckets, or create buckets. An offline S3 service affects audio operations only; existing health, vocabulary and quiz APIs remain available. The audio client has a bounded timeout and honors caller cancellation, and it returns fixed errors without retaining SDK exception details, credentials, object content, internal addresses, or signed URLs. A missing object returns no stat result; other S3 failures are storage-unavailable errors. Upload streams remain owned by the caller; the host disposes its dedicated SDK/HTTP clients on shutdown.

| Configuration key | `scripts/start.sh` variable | Default / allowed values |
|---|---|---|
| `Audio:Enabled` | `LEXARBOR_AUDIO_ENABLED` | `false` |
| `Audio:InternalEndpoint` | `LEXARBOR_AUDIO_INTERNAL_ENDPOINT` | Empty; absolute HTTP(S) origin, no credentials/query/path prefix |
| `Audio:PublicEndpoint` | `LEXARBOR_AUDIO_PUBLIC_ENDPOINT` | Empty; absolute HTTP(S) URL, optional directory prefix ending in `/` |
| `Audio:AccessKey` | `LEXARBOR_AUDIO_ACCESS_KEY` | Empty; server-side credential |
| `Audio:SecretKey` | `LEXARBOR_AUDIO_SECRET_KEY` | Empty; server-side credential |
| `Audio:Region` | `LEXARBOR_AUDIO_REGION` | `us-east-1`; 1–63 lowercase letters, digits or hyphens |
| `Audio:Bucket` | `LEXARBOR_AUDIO_BUCKET` | `lexarbor-audio`; 3–63 lowercase letters, digits or hyphens, alphanumeric endpoints |
| `Audio:KeyPrefix` | `LEXARBOR_AUDIO_KEY_PREFIX` | `audio/`; 1–4 directory segments of lowercase letters/digits/hyphens, each 1–32 characters, each starting alphanumeric |
| `Audio:PlaybackTtlSeconds` | `LEXARBOR_AUDIO_PLAYBACK_TTL_SECONDS` | `900`; 60–3600 |
| `Audio:MaxUploadBytes` | `LEXARBOR_AUDIO_MAX_UPLOAD_BYTES` | `5242880` (5 MiB); 1–20971520 (20 MiB) |
| `Audio:MaxConcurrentUploads` | `LEXARBOR_AUDIO_MAX_CONCURRENT_UPLOADS` | `2`; 1–8 |
| `Audio:MaxQueuedUploads` | `LEXARBOR_AUDIO_MAX_QUEUED_UPLOADS` | `8`; 0–8 |
| `Audio:OperationTimeoutSeconds` | `LEXARBOR_AUDIO_OPERATION_TIMEOUT_SECONDS` | `60`; 1–120 per operation |
| `Audio:RecoveryBatchSize` | `LEXARBOR_AUDIO_RECOVERY_BATCH_SIZE` | `20`; 1–100 records per batch |
| `Audio:RecoveryIntervalSeconds` | `LEXARBOR_AUDIO_RECOVERY_INTERVAL_SECONDS` | `60`; 10–3600, delay after each batch |
| `Audio:RecoveryLeaseSeconds` | `LEXARBOR_AUDIO_RECOVERY_LEASE_SECONDS` | `300`; 30–900, strictly greater than operation timeout |
| `Audio:RecoveryRetrySeconds` | `LEXARBOR_AUDIO_RECOVERY_RETRY_SECONDS` | `60`; 10–3600, first failed attempt |
| `Audio:RecoveryMaxRetrySeconds` | `LEXARBOR_AUDIO_RECOVERY_MAX_RETRY_SECONDS` | `3600`; retry floor–86400, exponential retry cap |
| `Audio:RecoveryRecheckSeconds` | `LEXARBOR_AUDIO_RECOVERY_RECHECK_SECONDS` | `86400`; 3600–604800, repeat checks after observed deletion |

The [conditional upload API](../api/Audio.md#conditional-mp3-upload) enforces these upload and queue settings without changing existing global rate limits. Total multipart overhead is bounded to 64 KiB. Admission occurs before body reading; a full queue or timed-out wait returns 429 with Retry-After. Body reads and object transfers each have the operation timeout. Publication requires a valid five-minute database lease; network IO runs outside SQLite write transactions. Failed/cancelled transfers retain their known object location and immutable failure receipt for the recovery worker. Use HTTPS for production endpoints. Credentials stay in the host and must never be copied into browser configuration or logs. Environment overrides retain the existing precedence, and `start.sh` forwards these values without rewriting the persisted configuration or changing `/app/data` ownership/permissions.

The Host provides a runtime-generation manager used by the
[administrator S3 settings API](../api/SystemSettings.md#audio-storage-s3).
It prepares a full locally validated configuration and
clients without probing S3, then publishes only after the shared configuration
coordinator commits the file. An operation reference holds one credential-free
snapshot and its matching object store; retired clients are released after the
last reference ends, including on host shutdown. Credentials remain inside the
Host and disabled candidates retain them for later enablement. Advanced upload,
queue, timeout and recovery parameters remain restart-only; upload admission
continues to be one host-wide instance. Construction, file IO and client disposal
run outside the short reference/publication lock. A failed or cancelled
pre-commit candidate leaves the previous generation intact; cancellation after
file commit cannot prevent publication. Already issued URLs are not revoked.

Conditional upload now acquires one operation reference before admission and body
parsing: HTTP size/timeout limits, reservation bucket/prefix and the object client
use that same generation until completion or cancellation. Initially disabled
hosts can upload after an administrator settings save; closing audio rejects new uploads
with 503 while old uploads finish. All generations share the startup admission
instance, including valid advanced limits configured while disabled. A timed-out
provider call that ignores cancellation retains its client until it actually ends.

Internal destination changes (`InternalEndpoint`, `Bucket`, `KeyPrefix`) reserve a
short coordination gate before reading **any** asset or upload-operation record.
Published, historical, unbound, unpublished and cleanup records all prevent a
change, as do active references from current or retired generations. Rejection
returns a safe 409 from the settings API, without
changing the file, generation or historical locations. New operations wait for a
permitted destination commit (or discard); the short state lock is not held during
SQLite reads, file IO or S3 calls. Failed/cancelled commits release waiters onto the
old generation. This protects first-upload races within one host; it does not
coordinate multiple hosts or direct database writes. Never delete records online
to bypass this guard; destination migration is a separate operational task.

Administrator and public playback acquire one asynchronous operation reference
before lookup and authorization. Enabled state, TTL, Stat and signing clients are
consistent for the whole request, including both public accents. Closing audio
rejects new playback with safe 503 while existing playback finishes; reopening
works even if the Host originally started disabled. Credential or PublicEndpoint
rotation leaves old requests on their old client and legal public path prefix.
Cancellation or timeout stops waiting, but an uncooperative Stat/signing provider
keeps its client until its actual call ends. Retain old remote credentials until
old operations finish; issued URLs remain valid only as allowed by S3 and their
expiry, and are not immediately revoked by disabling audio.

Metadata queries and conditional unbinding now acquire one runtime reference per
request, held through their database work. Queries remain readable while disabled
and report their captured enabled state. Closing audio rejects new unbind requests
with 503 while already started deletes retain their original decision. These paths
do not call S3, delete objects, or remove historical asset/upload records; unbinding
does not release the destination guard. Failed configuration preparation or file
commit preserves the enabled state and all bindings.

Recovery now also uses the runtime manager. An initially disabled worker waits
for an enabled settings publication instead of exiting. Each bounded batch acquires one
configuration/client reference; disablement prevents subsequent batches and
re-enablement wakes recovery. A batch already started uses its old generation
through every Delete and Stat. Non-cooperative provider calls retain the old
client even after batch timeout or host cancellation, until actual IO ends.
Enabled credential rotations do not skip the configured batch interval; retry,
lease/fence and failed-upload never-published cleanup semantics remain unchanged.
The separate explicit specific-audio invalidation queue uses the same generation.
S3 configuration can be saved through the protected settings API without restart.
Keep old remote credentials valid until all
old operations end; revocation can still make an older operation fail.

Provision a separate **private** audio bucket and credentials limited to reading, writing and deleting known audio objects in that bucket/prefix. Do not use the image bucket, grant global bucket-list permissions, or reuse image-cleanup rules. The adapter rejects other buckets and keys: an accepted key consists of the configured prefix followed by a lowercase random UUID without separators and `.mp3`. SHA-256 belongs to the upload's independently computed content hash; an S3 ETag is not a SHA-256 hash. Changing buckets or key prefixes requires an explicit data migration; historical object locations are not silently rewritten.

For example, `InternalEndpoint=http://seaweedfs:8333/` and `PublicEndpoint=https://audio.example.com/s3/` let the host upload on its internal network while clients use a public address. Signatures are generated for the public origin, then prefixed with `/s3/`; the reverse proxy **must preserve the signed Host (including a non-default port)** and strip exactly that prefix before forwarding to S3. Do not redirect signed requests or rewrite their query. An arbitrary proxy arrangement is not guaranteed; run the actual integration check. Avoid logging full signed query strings in proxies, telemetry or browser analytics. Signed links are credentials until expiry; disabling a book or removing a binding cannot revoke an already issued link immediately.

Keep S3 objects and a consistent SQLite backup together. Existing manual replacement/removal and the phonetic migration retain published objects, so an older database backup can still reference them. Retain matching remote backups for the required restore window. Restarting or upgrading Lexarbor does not scan or clear the bucket. Failed-upload recovery deletes only known objects that have never been published and have no valid upload lease. A separate exact specific-phonetic invalidation authority can delete a published specific object after every current reference is released; it never authorizes arbitrary historical objects. Normal automatic upgrades and the newer-schema refusal still apply.


### Failed-upload recovery

When audio is enabled, a background worker starts after database initialization and
runs one bounded batch immediately, then waits the configured interval after every
batch, including failures. Audio disabled means no recovery database or S3 calls.
Storage outage never stops the host or its existing health/business routes; logs
contain only fixed messages and counts, without provider exceptions, keys, URLs or
credentials. The worker shares the upload repository's conditional state transitions,
not a process lock, so multiple hosts/workers cannot claim the same live cleanup lease.

Expired Reserved/Transferring uploads receive the fixed immutable 503 receipt.
Cleanup requires at least **24 hours since reservation**, no valid upload lease,
no first-publication stamp, a due retry and a fresh database owner/fencing token.
Only then does Remove followed by Stat run outside SQLite transactions, under one
operation deadline per object. Cleanup ownership lasts longer than that deadline.
Failures restore the previous state and persist exponential retry time capped by
RecoveryMaxRetrySeconds. There is no immediate retry loop or finite retry-count
cutoff that silently loses an object. Successful/absent objects become CleanupObserved
and are checked again after RecoveryRecheckSeconds, permanently retaining the key
and original receipt: a timed-out remote Put can appear after an earlier deletion.
Shutdown cancels network waits; incomplete claims expire and are recovered after
restart. A stale worker cannot publish or change another owner's cleanup result.

Before restoring SQLite, pause Lexarbor and preserve both the database (including
all audio assets and upload-operation recovery records) and the private S3 bucket.
Restore a consistent database backup, keep its original bucket/prefix configuration,
and restart the new service; pending operations resume from their persisted leases
and retry times. Ordinary replaced, logically removed or vocabulary-cleanup published objects
remain retained. Explicitly invalidated specific objects are the limited exception
below and require a matching remote backup for historical restoration. Do not manually discard CleanupObserved records, change buckets/prefixes
without migration, apply a general orphan-object purge, or configure a bucket lifecycle
rule that removes published audio. Recovery cannot recreate files removed outside
Lexarbor. No new permanent local directory, full-bucket scan, image-bucket access,
or automatic historical published-object collection is introduced.

### Specific-audio invalidation recovery

`AddAudioInvalidations` creates an empty durable deletion-authority table and
seven safety triggers. It does not retroactively authorize deletion, change a
manual DELETE, edit a phonetic or start AI/TTS. The shared phonetic-edit
boundary supplies exact authority in the same transaction as the edit/unbind.
Only an authorized old specific binding is eligible, and every remaining default
or other binding defers deletion. Claiming permanently blocks new references to
the old asset; asset metadata, deletion tombstones and upload receipts are retained.

The existing recovery worker runs up to `RecoveryBatchSize` failed-upload records
and up to `RecoveryBatchSize` specific invalidations each interval. It uses the same
captured S3 client for the whole batch, UUID-MP3 controlled paths, operation timeout,
lease expiry, capped exponential retries and periodic observed-key rechecks.
Delete/Stat run outside writer transactions. A lost Delete response is reconciled
by Stat; unknown/cancelled outcomes never report completion. Cleanup retries are
independent of generation settings and its five-failure budget. Turning enrichment
off does not cancel authority. Turning audio off persists it without DB/S3 recovery
calls; saved re-enablement resumes processing. Retained invalidation records also
protect InternalEndpoint/Bucket/KeyPrefix changes, including observed tombstones.

Reuse the same bind mount or named volume at `/app/data` across container/image
replacement. The full `vocabulary.db` keeps authority, leases, retries, observations
and receipts; no new directory or settings section is needed. Stop writes or use a
consistent SQLite backup, and independently back up the matching private objects.
An explicitly invalidated published specific object may no longer exist for an old
database backup. Database restoration and migration Down cannot recreate that MP3;
restore its matching remote backup when historical playback is required. Ordinary
manual unbinding/replacement still retains published objects. No bucket scan or
general history purge is permitted.

For explicit rollback, stop writes and recovery, preserve the pre-Down backup,
then use current tooling to migrate to `20261101163649_AddEnrichmentTasks` before
running the matching older image. Down loses only this queue and its safety
triggers, including deletion tombstones and retry/observation progress; it preserves
prior vocabulary/audio/enrichment data and permanent upload receipts and makes no
S3 calls. The newer-schema startup gate remains in force. Prefer restoring a
matching pre-upgrade database/object backup when queue history must be preserved.
See [the database contract](../database/README.md#specific-audio-invalidation-recovery).

### Public learning playback

The [catalog audio endpoint](../api/Audio.md#public-book-authorized-playback) requires an API key with `catalog` scope. Every request requires an enabled book and matching word/meaning membership, checked together with the selected audio in one SQLite snapshot. Storage IO begins after the snapshot ends. Disabling a book prevents later authorization; a request already authorized and already signed URLs may still play until their S3 expiry. Links are short lived (default 900 seconds) and responses are `no-store`. Clients should fetch on playback and refresh after expiry, handle missing/stale and safe 503 responses, and avoid logging or persisting the URL.

Deploy a reachable public S3 endpoint serving private MP3 objects and supporting signed GET and Range. For a prefixed proxy preserve signed Host and strip the prefix. Lexarbor adds no download proxy, fixed public access, learning UI or global CORS permission; configure S3/proxy CORS for actual origins only when the client uses cross-origin fetch/WebAudio. The private storage integration exercises the catalog HTTP mapper with a real MP3, Range, expired/renewed signatures, permission denial, missing objects and disable/re-enable behavior.

### Online request-limit settings

Administrators can read the effective switch and save it at `/#/settings/rate-limits`, with its numbers beside it. Environment or command-line overrides are read-only. Saves use the shared opaque revision and atomic `/app/data/appsettings.json` writer, take effect for subsequent requests without restarting, and survive restart. Turning a policy off and on does not reset a live bucket. Read-only files/directories or unsafe targets return 503 without publishing the candidate. See [System settings API](../api/SystemSettings.md) for If-Match conflicts, persistence, sources, and uncertain network outcomes. Numeric quotas are saved for the next start from the same page.

### Online S3 settings page

Open the Audio storage (S3) category at `/#/settings/audio-storage` to
configure the server access address, browser playback address, Region, private
Bucket, KeyPrefix and credential actions. Save creates
`<contentRoot>/data/appsettings.json` when absent (`/app/data/appsettings.json` in
the container), preserves other sections, and activates the saved configuration
without restarting. The page shows effective values and configuration sources;
environment and command-line overrides are read-only. Advanced upload, queue,
timeout, recovery and signing settings are edited on the same page as
[restart-only keys](#restart-only-settings-from-the-settings-page).

Existing credentials are represented only by presence flags. Leave new-value
inputs blank to keep them, enter a replacement, or choose explicit clear. Disabling
does not clear credentials or delete audio. Incomplete settings can be saved while
disabled; enabling validates the complete local candidate. No connection probe or
bucket provisioning happens during save. Historical assets or active operations
block InternalEndpoint/Bucket/KeyPrefix changes with 409; migrate separately.

Save failure never displays success. Read-only files and write failures preserve
the prior file/runtime and return 503. For 412/428 or a deployment conflict, reload
settings, compare the retained nonsecret draft and explicitly save again. If the
response is lost, the page clears secret inputs and rereads effective state without
repeating PUT. Reload/restart reads the persisted result. Check actual upload and
administrator/public playback to establish remote connectivity. See the
[frontend settings guide](../frontend/README.md#audio-storage-s3) and
[API contract](../api/SystemSettings.md#audio-storage-s3).

## Online review and enrichment configuration

Administrators can GET and conditionally PUT `/admin/enrichment/settings` using the
shared settings ETag and Cookie/CSRF or administrator Bearer authentication. See
[the API contract](../api/SystemSettings.md#review-assistant-and-enrichment) for
exact fields, bounds, defaults and credential operations. System settings exposes
the contract in four categories of the settings surface: the review assistant, the
reasoning model (推理模型), speech generation, and
background policies. See [the frontend guide](../frontend/README.md#review-and-autonomous-enrichment).
Configure one vision-capable OpenAI-compatible reasoning model for photo import, review and text work, and one speech model for pronunciation. Photo import uses the reasoning model timeout. Both model timeouts default to 120 seconds. Existing explicit timeout values take precedence. See the [configuration key inventory and upgrade rules](Configuration.md).
Environment/command-line overrides remain read-only. Keys remain only in
server configuration; responses expose presence, never values or fingerprints.

Enrichment capabilities start automatically from complete model configuration.
The default speech model is `speech-2.8-hd`. Each locale's voice and speed start empty. Legacy field/audio switches are ignored. A missing
section keeps old deployments bootable. Saving commits local configuration and performs no supplier probe. The hosted
scheduler observes model configuration and automatically discovers work;
no manual start or range is needed. Audio-only configuration still requires
pronunciation planning. Configure an explicitly supported provider/model and each
required locale; an incomplete locale waits without blocking the other. OpenAI
compatibility alone makes no pronunciation-control guarantee. The page does not
preselect voice/speed. Read-only deployment overrides show their source/reason;
shared S3/rate-limit/admin updates require rereading after a 412 conflict. Password
drafts are cleared before save, reread, navigation or sign-out; unknown save results
use GET only and never automatically replay credentials.

Speech styles are optional per locale: `Models:Speech:Uk:Style`, `Emotion`,
`Pitch`, `Volume` and the corresponding `Us` keys. Defaults are empty style/emotion,
zero pitch and volume one. Environment equivalents use double underscores, such as
`Models__Speech__Uk__Emotion`; deployment overrides remain read-only online.
Styles persist in the existing protected settings file. Default style additions
preserve existing configuration versions; changed styles advance only their locale.
No business database migration or new storage path is required. Back up the whole
configuration file, including private version metadata, as before.

The administrator speech page offers explicit, potentially billable draft previews.
They work before background generation is ready and do not require a text client
or S3. The server still needs outbound access to an allowed speech endpoint and a
valid saved or request-local credential. Preview audio is returned directly and
never persisted. Admission is process-local: one active preview and six attempts
per rolling minute, independent of background task failure budgets. See the
[preview contract](../api/SystemSettings.md#speech-styles-and-draft-previews).
Saved styles affect future generation; existing audio is not automatically replaced.

The registered pronunciation planner uses the shared reasoning snapshot and its
configured timeout for both headers and body reads. It accepts only bounded validated
JSON plans; missing configuration waits without dispatch and an uncertain/invalid plan
cannot fall back to an unprepared TTS request. The planner performs no persistence or
speech call and does not start a worker. See [pronunciation preparation](../api/Audio.md#pronunciation-preparation)
for limits, safe result categories and required downstream pronunciation constraints.
No new configuration keys, database tables, migrations or storage paths are introduced.

The scheduler sends successful plans through the registered speech adapters only
when model configuration and dependencies allow execution. Configure `https://api.minimax.io/v1` or `https://api.minimax.cn/v1`, or the explicitly
supported official OpenAI base `https://api.openai.com/v1`, or opt into
[MiniMax through New API](Configuration.md#minimax-through-new-api). Set each locale's voice
and speed. See the [speech support matrix](../api/Audio.md#speech-adapters) before
choosing a model: MiniMax uses complete-target IPA controls and accepts speed 0.5–2;
OpenAI instruction support is model-specific, and unknown compatible endpoints stop
safely. The separate executor/scheduler must record calls, enforce failure budgets
and publish audio under current execution authority. Fixed protocol tests do not
replace real MiniMax/OpenAI listening acceptance. OpenAI's listed Speech models are
scheduled to shut down on 2027-01-06; this foundation does not migrate to Realtime.

Successful saves publish immutable review/enrichment snapshots only after atomic
file replacement. Later review calls use the new endpoint/model/key; calls already
started retain their captured snapshot. Shared rate-limit/S3 saves preserve these
settings and vice versa. The same 0600 file contains private HMAC comparison
metadata and independent opaque text/UK-TTS/US-TTS versions. Back up and restore the
complete `/app/data/appsettings.json`, using the fixed bind mount or named volume
across image replacement. HTTP ETags are not durable task versions. Do not copy
private metadata into logs, UI responses or task history. Old configuration without
version metadata still starts. Before workers start, enabled deployments atomically
establish missing/changed persistent versions; failures retain safe waiting
(`configurationReady: false`). Disabled deployments and GET do not create a file.
Effective environment changes advance only affected versions at enabled startup;
no deployment credential is copied into the file. Unavailable storage cannot silently
enable generation.

This feature adds no SQLite table or migration. Rolling back removes the new
settings API/runtime consumer, not the saved file; preserve a pre-change
configuration backup to restore prior settings. Unknown enrichment/private metadata
is ignored by earlier images. Database version-gate and backup procedures remain
unchanged.

## Meaning submissions

Meaning submissions are off unless a supplementary book is configured. See the [API](../api/MeaningSubmissions.md) and [ADR-009](../adr/ADR-009-meaning-submissions.md).

| Setting | Description |
|---|---|
| `MeaningSubmissions:BookId` | ID of an existing, enabled book that receives approved submissions. Unset: submissions and approval answer `503`, and the review page shows a warning |
| `Models:Reasoning:Endpoint` / `Model` | Optional OpenAI-compatible base URL (for example `https://api.example.com/v1`) and model; both set enables review advice |
| `Models:Reasoning:ApiKey` | Optional server-only bearer key; set it through the protected review/enrichment settings API (0600 persistent file), or an environment override (`Models__Reasoning__ApiKey`, read-only online) |
| `Models:Reasoning:TimeoutSeconds` | 1–300, default 120 |
| `MeaningSubmissions:Ai:AutoReviewEnabled` | Default false; online `reviewAssistant.autoReviewEnabled` explicitly authorizes automatic decisions |

Grant the `meaning-submissions` scope to the submission client. See [Business API key upgrade](#business-api-key-upgrade) to migrate the former JWT client.

The upgrade adds the `meaning_submission` table only (migration `AddMeaningSubmissions`); every existing row and table is unchanged. Back up SQLite before upgrading. An older image does not start on the upgraded database: the startup version gate stops with `migration.version_too_new`. To roll back, either restore the backup, or use the current migration tooling to return to `20261021010701_RemoveTextbookAudio` (Down drops the table together with every submission) and then deploy the older image. The review advice sends only the submission's word, part of speech, definition and example to the configured endpoint.

## Textbook recording removal

Textbook recording catalog management, MP3 uploads, upload-policy reads,
administrator previews and public playback are removed. The former
`/admin/vocabulary-books/{bookId}/units/{unitId}/audio-tracks` and
`/api/vocabulary-books/{bookId}/units/{unitId}/audio-tracks` routes, including their
subroutes, now use the existing unknown-route responses: public requests return
404; administrator requests require the existing administrator authorization and
then return 404. The administration webpage no longer offers recording entries or
accepts `/books/{bookId}/audio` as a hosted-login return target. Word and meaning
pronunciation, storage settings, admission limits and recovery remain available.

Before deploying this version, stop every old instance and in-flight upload, then
back up SQLite using its backup API (or stop the service and include any retained
WAL), the persistent configuration, the Data Protection root key and the private
S3 bucket. Export any recording metadata or upload receipts needed later. Do not
run old and new versions against the same database during this upgrade.

Startup automatically applies `RemoveTextbookAudio`, which drops
`textbook_audio_track`, `textbook_audio_upload_operation` and their triggers and
indexes. It preserves vocabulary, books, units, pronunciation bindings and
operations, and **every shared `audio_asset` row**, including published recordings,
unpublished uploads and their object locations. It neither contacts S3 nor deletes
any object. Retained assets continue to block changes to the storage destination;
the application no longer recovers retired recording uploads. Any later archival
or cleanup must be a separate, deliberate operation using the pre-upgrade export;
never infer deletion safety from missing vocabulary bindings or scan-and-delete a
bucket. Previously issued S3 playback links remain valid until expiry.

`Audio:MaxTextbookUploadBytes`, `Audio:MaxTextbookDurationSeconds`,
`LEXARBOR_AUDIO_MAX_TEXTBOOK_UPLOAD_BYTES` and
`LEXARBOR_AUDIO_MAX_TEXTBOOK_DURATION_SECONDS` are no longer supported. Remove
these obsolete settings from deployment overrides; retained JSON keys are ignored.
The pronunciation `Audio:MaxUploadBytes` limit is unchanged.

Historical migrations remain in the repository so both fresh installations and
existing databases can reach the current schema. A migration downgrade recreates
empty recording tables and their constraints and triggers; it cannot recover
removed rows. For a full rollback, stop the service and restore the pre-upgrade
database, matching root key and configuration before starting the older version.
Clear `admin_session` after restoring a historical database as described above.


### Specific-phonetic edit upgrade

`AddMeaningPhoneticEpochs` adds an empty per-meaning/accent epoch table and a
zero-initialized captured epoch column on upload operations. Existing vocabulary,
IDs, default/specific phonetics, bindings, source revisions, upload receipts and
queue history are preserved; the migration contacts no provider or S3 service.
There is no new setting, directory, public editor or running generator in this
foundation. The shared edit boundary is available to the later administrator
editor and executor/scheduler; activation now follows model configuration; see the vocabulary expansion upgrade below.

A real specific edit immediately releases only the matching old specific binding,
records exact cleanup authority and persists preparation/audio work in one SQLite
transaction, regardless of generation/configuration/storage readiness. Clearing
resumes default selection and cancels specific work. Equivalent submissions create
no new work. Epochs prevent old uploads or task executions from becoming valid
after A→B→A, and final background publication checks both independent leases.
Cleanup retries never restore the binding or consume generation failures. New
playback cannot select it, but already issued URLs/downloads cannot be revoked.

Reuse the same bind mount/named volume at `/app/data` when replacing containers or
images. A lost notification or restart retains pending work, epochs and deletion
state in the full database. Back up SQLite consistently with persistent settings
and matching private audio objects; a deleted specific MP3 cannot be recovered by
restoring SQLite alone. The newer-schema gate still rejects older images.

For a deliberate downgrade, stop writes, uploads, generation and recovery, retain
pre-Down database/object backups, then use current tooling to migrate to
`20261101185722_AddAudioInvalidations` before deploying its matching older image.
Down loses the independent epochs and captured upload epochs while retaining edited
phonetics, tasks, deletion authority/tombstones and permanent receipts. Never resume
interrupted old executions across Down; prefer restoring a matched pre-upgrade
backup. Neither Down nor image rollback reconstructs deleted MP3 objects. See
[the persistence contract](../database/README.md#atomic-specific-phonetic-edits).


### Autonomous enrichment worker upgrade

`AddEnrichmentScheduler` adds durable discovery cursors, shared service gates and
independent probe history to `/app/data/vocabulary.db`; existing catalog/audio
IDs, task rounds, failure/request counts and receipts are preserved. Configuration
initialization and database startup finish before hosted work starts. A configured text model starts work automatically; speech also needs a configured
TTS model, per-accent settings and storage. Legacy `Enrichment:FieldsEnabled` and
`Enrichment:AudioEnabled` values no longer gate work. With models configured, approvals/imports/edits wake a bounded queue only after commit, and
periodic bounded discovery covers lost notifications, historical work and R03
specific regeneration. No manual scope selection or full-library start is needed.

Administrator-only settings control target/TTS concurrency (`Enrichment:Concurrency`,
default 1, range 1–8), independent text concurrency (`Enrichment:TextConcurrency`,
default 1, range 1–2), discovery batch size (20) and scan interval (30 seconds). New arrivals have priority
with reserved historical discovery/execution capacity. Pending work is retained
when a model is unconfigured; it resumes after configuration is restored.
With only the text model configured, audio targets wait; with storage disabled, field completion
can continue independently while audio-only work and TTS probes wait.

The default service policy is five consecutive transport/timeout/5xx failures before
pause, independent probes at 60 seconds doubling to 600 seconds, and throttling at
8 seconds doubling to 120 seconds (longer `Retry-After` wins). These existing
`Enrichment` settings remain configurable. UK/US share one TTS service gate;
review AI and enrichment text are independent. A relevant service configuration
correction releases a blocked service, while accent voice/speed and legacy switch values
do not reset shared outage state. An internal durable TTS service version is stored
with the existing private version metadata; no credential or digest is exposed.

Keep the same fixed `/app/data` bind mount or named volume and matching private
audio bucket across restart/image replacement. The container smoke checks exact
retention of cursor, throttle/pause/probe state alongside specific-edit tasks and
permanent upload receipts across two container recreations. Restart, scanning and
provider recovery do not reset failure counters. Eligible technical failures can
receive the single bounded recovery described below. Real MiniMax and supported
OpenAI-compatible listening acceptance remains separate.

Dictionary-notation parsing itself needs no new configuration. The automatic
recovery upgrade below can reopen eligible legacy preparation and locally rejected
Audio plans once without a manual retry. Related TTS corrections
refresh new preparation rounds for their own accent. Successful conditional manual
audio unbinding wakes discovery after commit; it retains the old object and receipt.
Preparation now checks configured speech capabilities before marking a plan ready;
fields-only enrichment remains independent of TTS availability.

For explicit Down, stop workers/writes, back up database/configuration/objects,
then use current tooling to migrate to `20261101194034_AddMeaningPhoneticEpochs`.
This loses only scheduler cursor/service/probe history; prior tasks/receipts remain.
The newer-database gate and matching-backup recovery policy still apply. See
[database persistence](../database/README.md#autonomous-scheduler-persistence) and
[the execution behavior](../api/Audio.md#autonomous-enrichment-scheduling).

## Administrator enrichment observation

[Enrichment observation and single-step retry](../api/Enrichment.md) require the
existing administrator Cookie+CSRF or Bearer contract; no extra public endpoint,
credential, worker, or storage path is introduced. GET does not enqueue or execute
work. Disabled deployments with no persisted tasks still report missing current
requirements. Request counts, consumed failure allowance, service pause/throttle,
old-object cleanup, and replacement generation are independent states.

The protected `/#/enrichment` page exposes these observations, paged histories,
configuration/data links and an explicit retry of one still-missing failed step.
It requires no migration, new secret, background worker, supplier connection from
the browser or manual batch start. The navigation, settings and word/meaning
details link to it; see [the frontend behavior](../frontend/README.md#autonomous-enrichment).
Hosted login adds only exact `/enrichment` (normalized to `/#/enrichment`) to its
existing local return allowlist. Query/fragment/trailing-slash/encoded variants
are rejected; an unusable browser redirect is omitted at login start. Current
authentication policies, custom administrator roles and CSRF remain unchanged.

The retry endpoint uses the existing SQLite round/retry-key tables without a
schema migration. Its expected-round condition and any required preparation
refresh commit together; retained old rounds and retry receipts survive a restart
or a container replacement that reuses `/app/data`. It does not enable a disabled
service or replenish exhausted work merely because a provider recovered. Continue
to preserve consistent configuration/database/object backups and use the same
fixed directory or named volume. No new Down procedure is needed for this API.

## Administrator specific-phonetic editing

The detail drawer now uses the existing meaning PUT for optional UK/US specific
phonetics and per-accent epoch/source/own-asset conditions. Old three-field
requests preserve specifics. The [API contract](../api/MeaningPhonetics.md)
describes clear/inherit and atomic conflict behavior. No schema migration, new
configuration, worker or secret is added. Existing task and cleanup rows persist
in `/app/data/vocabulary.db`; continue reusing the same named volume or fixed
directory and take a consistent database/configuration/object backup. Application
rollback cannot restore edited text, detached bindings or deleted objects; use a
pre-operation backup for data recovery and keep the existing newer-schema gate.

A phonetic change immediately stops new selection of the old specific binding,
then independently queues safe cleanup and regeneration. It never deletes default
or still-referenced audio. With generation/storage disabled or an accent not
configured, the edit still commits and work waits durably. Clearing restores the
default without generating another specific value. Already signed links and
client downloads cannot be revoked. Re-read after a lost save response; do not
replay automatically. Status and cleanup visibility use the
[administrator observation API](../api/Enrichment.md).

## Enrichment release acceptance

Use the [release and acceptance notes](EnrichmentAcceptance.md) before enabling
providers or replacing an image. They describe the approved playback-selection
change, automatic specific detach/exact deletion, persistent retry budgets and
waiting, complete-volume/configuration retention and matched-backup rollback.
Automated supplier fixtures and same-volume snapshots are separate evidence from
real MiniMax/OpenAI listening, which is still pending maintainer authorization.

## Submission review outcome upgrade

The `AddMeaningSubmissionReviews` migration adds nullable submission metadata and
an append-only AI conclusion table. It enables no automatic supplier request and
needs no new setting or secret. Manual requests remain compatible, including
bodyless rejection. See [the API contract](../api/MeaningSubmissions.md#review-outcome-metadata).
Reuse the same `/app/data` volume so original proposals and permanent conclusions
survive replacement. Later catalog edits or deletion do not remove those records.

Stop writes/workers and back up the database, complete persisted configuration,
data-protection material and matching objects consistently before upgrading or
Down. Down removes only this migration's comments/reviewer/AI-verdict columns and
conclusion table; original submissions, states/result locations and catalog rows
remain. The explicit AI revise distinction is lost on Down. Restore a matched
pre-upgrade backup to recover data, and retain the `migration.version_too_new`
gate: never launch an older image against the newer schema. Automated persistence
checks use synthetic data and do not establish AI correctness or real listening.


## Automatic submission review upgrade

Automatic review defaults to off. Configure the existing supplementary book and
review endpoint/model, then explicitly enable `reviewAssistant.autoReviewEnabled`
in the protected shared settings API/page. Environment/CLI override
`MeaningSubmissions__Ai__AutoReviewEnabled` is read-only online. Endpoint/model
still enable ordinary manual advice independently; empty keys remain supported
for authorized self-hosted endpoints. Automatic model names are limited to 200
characters. Incomplete settings can be saved and pause automatic work. Enabling
accepts the risk of AI mistakes entering the shared catalog without confirmation.
Correct mistakes using the existing vocabulary editor.

After migration/configuration completes the worker recovers every pending
integration proposal, including older/disabled-period backlog. It never reviews
imports or administrator catalog edits. A 20-item bounded batch, one concurrent
request and five-second rescan recover lost wakeups. Failures retry indefinitely
at 8–120 seconds, respecting longer valid Retry-After; there is no manual handover
or coupling to enrichment pauses. Disable/cancellation pauses safely, and
configuration repair/restart resumes. The admin submission summary exposes only
fixed safe pause/failure codes, complete pending count and UTC retry/failure times.
It does not expose credentials, endpoint, model answer or review explanation.

`20261102052837_AddAutomaticMeaningSubmissionReview` adds one empty scheduling table
in the unchanged `/app/data/vocabulary.db`, preserving all old data and immutable
AI history. The whole database includes expiring lease fences, retry times and
bounded validated application input. Keep the same bind mount/named volume across
replacement, and consistently back up database, `/app/data/appsettings.json`, root
key and matching private audio objects. A validated application failure resumes
its exact staged attempt/model/time without a new supplier call. Unknown remote
answers retry with a new attempt; exactly-once remote billing is not guaranteed.

An older image is refused by `migration.version_too_new`. To roll back, stop all
writers, back up, then use current migration tooling to return to
`20261102043902_AddMeaningSubmissionReviews` before deploying the previous image.
Down drops only automatic scheduling/staged application state; proposals,
permanent conclusions and catalog outcomes remain. Any staged unapplied conclusion
is lost by Down; restore the full matching pre-upgrade backup when that is the
required recovery point. Never point an older image directly at the upgraded DB.


## Administrator review history upgrade

The submission page now provides an AI history tab and administrator-source filter,
original/AI/model/time/application comparison, and a single-record checked marker.
No extra configuration or credential is required. Only administrators can read or
check history; cookie writes retain CSRF validation. Unapplied conclusions are
explicitly identified. Incorrect catalog content is corrected through the existing
vocabulary editor, with the existing relearning effect for changed definitions.
Checking does not approve, undo or change any vocabulary, and automated retries do
not require manual intervention.

`20261102063605_AddMeaningSubmissionReviewChecks` adds an empty independent check
table in the same `/app/data/vocabulary.db`; all old rows and permanent conclusion
triggers remain unchanged. Keep the same volume across recreation. Back up the
whole database with configuration/root key and matching audio objects consistently.
For explicit rollback stop writers, preserve the backup, then migrate with current
tooling to `20261102052837_AddAutomaticMeaningSubmissionReview`. Only checked facts
are lost by this Down; permanent history, original text and automatic retry state
remain. Recover lost checks from a matched backup. The existing older-image
`migration.version_too_new` refusal still applies.


## On-demand learning-question rollout

The [learning-question routes](../api/LearningQuestions.md) use the `catalog`
and `meaning-submissions` API key scopes, respectively. The submission route
also requires the supplementary-book configuration. Correct answers belong in the trusted consumer's snapshots, not
in an unfiltered browser response.

Validate the providing PR from its source/build before merge. After merge, record
the first supporting revision or image using actual build/release identity and
share it with the Study task. Study implementation and isolated integration
checks can use that merged build; changing a running environment requires
compatible Lexarbor first, then the updated Study consumer. This task performs
no production deployment and does not claim an image tag is already deployed.
Rolling back the application removes only the added routes; no data rollback
or migration is needed, and the three legacy question routes remain compatible.

### Vocabulary expansion and model-driven activation upgrade

`AddVocabularyExpansion` rebuilds `enrichment_target` to allow accent-free `Expand`
tasks and adds `enrichment_generated_word` provenance. Existing target IDs, rounds,
calls, waits, catalog entries and audio receipts are preserved. The rebuild copies
dependent task history to temporary backup tables and restores it with the original
IDs, values and constraints. Foreign-key enforcement stays enabled. The rebuilt
table, restored history, deletion triggers and EF migration-version record commit
in the same transaction, so a failed upgrade can restart without a partial schema.

The tested release baseline is `v0.1.8` (commit
`55ab685939b065eaa4b8940a7f96ceb78bdd3a5b`), whose last migration is
`20261102063605_AddMeaningSubmissionReviewChecks`. Startup applies
`AddVocabularyRelations` followed by `AddVocabularyExpansion`; no export/import,
manual SQL or empty replacement database is needed. Regression tests populate all
24 release application tables and compare every persisted column and row after
upgrade and repeated startup, including sessions, encrypted key records, audit
logs, audio receipts, active leases and review history. They also inject failures
after the table rebuild and immediately before recording the migration version,
verify rollback, and retry successfully. Migration does not rewrite configuration
files or remote audio objects. Keep the same volume, root key and storage settings.

**Behavior change:** complete `Models:Reasoning` configuration now automatically
starts field completion, even if old `FieldsEnabled` or `AudioEnabled` values are false. Word expansion also requires `Enrichment:ExpansionEnabled=true` (default false). Speech additionally requires its own complete configuration, accent settings and storage. The independent submission automatic-review policy is unchanged.

Expansion uses an existing `MeaningSubmissions:BookId` supplement when present.
If the configured book is absent or unset, the enabled worker automatically creates
a dedicated expansion supplement. Disabled destinations pause expansion without
calling the model and do not block other enrichment. Existing words and
relations are reused without overwriting their content. Generated words receive
normal IPA/POS/audio work but do not recursively expand. Students must select
the supplement to include its new entries in their learning scope.

Back up `/app/data` and the matching private audio objects before upgrading.
An explicit Down to `20261105011010_AddVocabularyRelations` deletes expansion task
history and generated-word provenance, retains published words/meanings/relations,
and preserves pronunciation tasks. Re-upgrading after Down can analyze those words
again because provenance was removed. Restore the matching backup for a complete
rollback of published content. Do not start an older image against the new schema.

## Automatic text batching upgrade

The `AiRequestBatching` migration is additive. Startup upgrades from both `v0.1.8`
and `v0.1.9-rc.2` preserve existing vocabulary, learning data, submission history,
audio bindings and task state. The upgrade tests compare populated pre-upgrade
rows and exercise interruption/restart. Keep the normal consistent database,
configuration, root-key and audio backup before upgrading. Older images reject a
newer schema; restore a matching backup when rolling back the application.

No batch switch or new model configuration is required. Preparation and automatic
submission review start at six independent items and remain capped at six.
Expansion starts at one source word (one sense per word) and grows to at most two
only after three consecutive full successes each taking less than 60 seconds.
Invalid, partial, oversized responses and timeouts return expansion to one. Slow
or unsuccessful requests reset its growth streak; a late success from a request
started before a backoff cannot override it. A failed member stays single for the
rest of its round. The expansion policy is durable across restart and starts at
one for a new model configuration or the first upgrade to this policy. Preparation
and review retain their existing incremental batch recovery. Within one word, text scheduling selects preparation and fields before dependent
audio, so disabled audio cannot hide pending text work. Inputs and responses
remain bounded to 64 KiB, review authorization is unchanged, and single pending
items dispatch without waiting for a full batch.

Text and TTS service leases cover the configured provider timeout plus 60 seconds
for staging and completion. Text batch completion retries a rolled-back busy or
locked SQLite transaction at most twice, with 100/200 ms delays outside the writer
lock. It reuses the validated response and original member guards; it never sends
another provider request or charges the same completion twice. On cancellation or
failure anywhere after service admission, batch, single-target, expansion and
probe executors independently attempt to
release that service lease. A received provider response still determines service
throttling/failure state; a local persistence error is not a provider failure.
If cleanup also fails, lease expiry remains the fallback. Unfinished calls retain
the existing target-lease recovery path; historical unknown batches remain visible
in statistics rather than being rewritten as successful.
An interrupted probe remains unknown and does not heal a paused service.
An unexpired lease left by an older or abruptly stopped process is still respected
until its owner completes or it expires; an upgrade does not delete that ownership.

Fields and audio targets waiting for preparation retry after two minutes instead
of 30 seconds. This reduces dependency-wait writes; once preparation succeeds,
dependent work can resume on its next due attempt. The short retry for a changed
preparation configuration remains one second. No schema migration, manual queue
reset, journal-mode change or new setting is required for these recovery changes.

Due work drains continuously between discovery sweeps. The planner reserves
separate bounded queues for expired/open-call recovery, ready publication/audio,
text preparation and vocabulary expansion. It deduplicates words before applying each lane's limit,
filters dependencies that cannot advance, and reserves capacity for recent and
historical work. One word remains reserved across preparation and publication.
An expansion still waiting in its queue yields to preparation or ready work for
the same word when the queues refill. Each running job owns its own scoped
database context. A finished text request
frees its slot immediately, so another slow request cannot hold up that slot or
ready audio. Persisted target and service leases remain authoritative on restart.

Before starting text work, one read-only capacity check accounts for active request
leases, legacy scalar leases and shared cooldowns. Occupied capacity is checked
again within five seconds or at the earlier lease deadline; this worker's request
completion and runtime configuration changes trigger immediate re-evaluation.
The atomic service gate remains the final admission check. Losing an admission
race keeps undispatched work in its original text queue instead of sending it
through publication or writing a per-target throttle/dependency wait.

While preparation and expansion both have demand, preparation receives at least
three completed requests before an expansion. After each expansion, the next one
also waits for preparation request time totaling at least three times that
expansion's elapsed request time, including timeouts. This favors draining existing
field/audio work when expansion is slow. It is a process-local scheduling budget,
not a strict instantaneous latency or throughput guarantee; restart begins with
preparation priority. Expansion can run immediately when no preparation is queued
or running and may fill both text slots when `TextConcurrency` is two. If
preparation arrives while both slots are occupied, in-flight expansions finish
normally and preparation receives the next free slot. No second expansion is
dispatched while preparation is pending or running. Both requests still use the
shared service admission, cooldown and per-word reservation rules. Automatic
submission review has its own scheduler.

The original expansion batching update needed no migration or new setting. The recovery and conservative sizing update below adds durable metadata without a queue reset.
Each member is validated and staged independently; valid saved members survive
restart and are not requested again when another member fails. The 64 KiB bounds,
per-source candidate limit, task failure budgets and provider timeouts remain in
effect. Measure successfully completed source tasks and generated words over
comparable windows; larger batches do not imply a fixed throughput increase.

`Enrichment:TextConcurrency` controls enrichment preparation/expansion requests
independently (default 1, allowed 1–2). The admin setting is `textConcurrency` in
the background policy section. Raising it to 2 is optional; upgrade keeps one text
request at a time. Automatic submission review retains its independent service
gate. TTS retains one audio file per request and uses `Enrichment:Concurrency`
(1–8), subject to upload admission and shared throttling. A concurrent successful
request never shortens an already established throttle window. Changing the
concurrency policy does not invalidate prepared plans or reset failure budgets.

Structured `Autonomous dispatch`, `Autonomous text batch`, and
`Autonomous target execution` information logs record lane, item count, oldest
selected round update age, validated member count, outcome, timeout flag, provider
request duration, completion-transaction duration, next batch limit, and target
execution duration. They omit words, target IDs, prompts, responses, endpoints and
credentials. Queue age measures time since the selected round's last update, not
end-to-end word latency. Request/commit durations are logged after a confirmed
batch completion and include local validation/transaction retries respectively;
uncertain completions remain visible through existing durable counters. Compare
completed members and published audio per minute over comparable observation
windows after deployment; batch size or request count alone does not measure
throughput. This scheduling update adds no database migration or journal-mode
change.

The enrichment progress summary uses indexed lookups for default and
meaning-specific targets. A null-safe join in earlier builds could make SQLite
choose an automatic index without the word key, repeatedly scanning many
unrelated default targets for each demand. The resulting long read snapshot
could delay writer commits under the rollback journal until the database busy
timeout, affecting both page searches and background task completion. The fix
uses the existing partial unique indexes; it requires no migration, journal-mode
change, timeout increase, or concurrency adjustment. Reports still use one
consistent read-only snapshot. When checking performance, distinguish report
query time, database completion time, and external AI request time.

## Preparation-pending wait reason upgrade

`AddPreparationPendingWaitReason` rebuilds `enrichment_round` and `enrichment_wait`
to allow the new automatic dependency wait reason. Existing rounds, calls, waits,
indexes and foreign keys are preserved; dependent history is copied to temporary
backup tables and restored in the same transaction as the migration-version
record, so a failed upgrade can restart without a partial schema. Startup applies
it to a `v0.1.9-rc.3` database without export/import, manual SQL or an empty
replacement database.

The new reason is written only when an applicable `Fields` or `Audio` target waits
for its own `Prepare` target. A genuine current configuration gap still reports
`ConfigurationMissing`, and disabled storage still reports `StorageDisabled`;
those remain in the administrator attention filter. `PreparationPending` is
excluded from `attentionOnly` and the task-activity `actionRequired` count, because
the preparation worker completes it without operator action. The API also projects
legacy `ConfigurationMissing` waits on `Fields`/`Audio` targets as
`PreparationPending` once current configuration is ready, so an upgraded database
does not keep showing stale dependency waits in the attention list.

Back up `/app/data`, the persistent configuration and the matching root key before
upgrading. An explicit Down converts every `PreparationPending` row back to
`ConfigurationMissing` before restoring the old CHECK constraints, preserving all
other columns; stop writes and preserve a backup first. An older image refuses the
newer schema with `migration.version_too_new`; restore the matching backup when
rolling back the application. No remote audio object, configuration file or
public route changes.


## Automatic recovery and pronunciation normalization upgrade

`v0.1.10-rc.2` adds `20261108025122_AddAutomaticEnrichmentRecovery`. Keep a
consistent database/configuration/root-key/audio backup before upgrade. Startup
adds `enrichment_recovery`, `ai_request_batch_policy` and three round metadata
columns. Existing task states, requests, failure counts, saved plans, audio bindings
and catalog text are retained. The migration marks completed fields as unnecessary
only when a successful current preparation records a phrase for the same source
revision. Previously failed members are marked for single-item requests. Migration
itself calls no external service.

After startup the existing worker admits at most five eligible source words per
scan for one automatic recovery round per target/input/configuration, with a
maximum of five failures. This may resume provider calls for eligible old failures;
existing feature switches, service gates, concurrency and storage prerequisites
continue to apply. Recovery is durable and atomic with its successor/dependent
rounds. Crashes or repeated deployment do not create a fresh allowance. One
omitted writable field candidate (`fields.candidates_missing`) receives one retry
that re-runs preparation in the same transaction; a second omission stays manual.
Credentials, billing, provider-side capability rejection and content conflicts
stay manual.
See the [observation contract](../api/Enrichment.md#bounded-automatic-recovery).

Original words stay unchanged. Speech preparation normalizes letter-to-letter
hyphens to spaces, dotted uppercase initials to separate letters, Unicode
apostrophes to straight apostrophes, and repeated spaces. Apostrophes are retained;
`re-sign` never becomes `resign`. Meaning-dependent abbreviations and teaching
templates are expanded in the existing preparation request. Proposed default IPA
is checked against the final spoken text before fields are written, and MiniMax's
pronunciation rule uses exactly that spoken text. This prevents field publication
from turning a previously accepted plan into a local speech rejection; it does not
silently discard a catalog pronunciation constraint.

For explicit downgrade, stop writers and use current migration tooling to return
to `20261107002212_AddPreparationPendingWaitReason`, then deploy the older image.
Down removes only the new recovery/sizing metadata and uses native SQLite column
drops to retain task-call/wait history and triggers. Downgrading discards the
one-recovery receipts and growth streaks; upgrading again can therefore reauthorize
recovery. Prefer restoring the matching pre-upgrade backup for rollback. An older
image refuses the newer database with `migration.version_too_new`.

## Preventive pronunciation and text request handling

The preventive repair strategy needs no new migration or operator configuration.
It applies to newly discovered words from their first request, and the normal
bounded recovery scan also admits failures exhausted under the previous strategy
once. The private `.repair-v3` receipt survives restart; deployment itself does
not repeatedly reset attempts. The strategy also separates dotted uppercase
initials that run directly into the next word (`I.M.Pei` → `I M Pei`) and admits
one exhausted `fields.candidates_missing` retry. Existing successful catalog/audio
work is retained. No bulk retry, direct database edit or audio regeneration is
required.

The admin reasoning settings support live per-task model and effort overrides for field and pronunciation preparation, vocabulary expansion, automatic submission review, manual review advice, and photo recognition. An empty task model inherits the shared model. All five use the shared endpoint, credentials and timeout. The default effort (`auto`) retains the following behavior. Select `provider` to omit the effort parameter or select an explicit effort supported by the chosen model. New requests use saved settings immediately.

For the exact `MiniMax-M3.1-Flash` model on the official `api.minimax.io` or
`api.minimax.cn` `/v1` endpoint, or with `Models:Reasoning:Provider=MiniMaxViaNewAPI`,
enrichment requests explicitly use
`reasoning_effort=low` and a `max_completion_tokens` budget of 4096–8192 according
to workload size. MiniMax otherwise defaults this model to maximum reasoning;
reasoning tokens also consume the output budget. The model-specific parameters
are not sent to other endpoints/models or review requests. See the
[official request reference](https://platform.minimax.io/docs/api-reference/text-openai-api).
The existing request timeout and 64 KiB response bound still apply.

Expansion initially requests at most 12 candidates with short definitions, examples
and usage notes. After one failed attempt it requests at most six candidates without
examples; after two it requests at most three. Counts persist in the round, so restart
does not restore the larger request. Recovery starts with the reduced request.
Only complete, validated responses are published; a truncated answer is never
treated as successful or as an empty candidate list. The ordinary single-target
path and batch path use the same limits and failure classification.

Pronunciation uses normalized affixes, titles, unit abbreviations and initialisms.
One complete supplied IPA is bound locally after validating the spoken target,
and a new proposed IPA is checked before publishing fields. This avoids repeated
model transcription mismatches without overwriting a catalog reading or applying
headword IPA to an expanded teaching template. Distinct unresolved alternatives
remain bounded failures. Synthetic tests verify the protocol and durable workflow;
real pronunciation quality and throughput still require observation after deployment.


### Automatic takeover of a legacy vocabulary database

`AddEnrichmentTakeover` adds the `enrichment_destination` ownership record and
three first-scan counters on `enrichment_discovery`. Existing catalog, bindings,
rounds, calls and histories are preserved. Existing discovery cursors seed the new
counters so an interrupted scan resumes from its current position. Startup applies
the migration before the worker starts. No new setting or manual SQL is required.

When text configuration is complete, expansion reuses an existing configured
submission book. If that ID is absent after a database restore, or unset, the
worker creates `AI Vocabulary Supplement` in a serialized transaction and records
its identity independently of its display name. Restart and concurrent admission
reuse that record; deletion allows automatic replacement. An existing disabled
book is never automatically enabled or bypassed. Re-enable it to resume expansion.
The submission target setting and submission/approval behavior are unchanged.
Changing the startup-only submission target still requires a restart.

A shared destination check runs at most once every 30 seconds while configuration
is unchanged. An unavailable destination excludes expansion from scheduling;
existing pending work stays persisted without generating per-item waiting writes.
Repeated identical configuration/storage waits also share one history entry.
Publication still validates the destination inside its transaction. If an automatic
destination was deleted after a result was staged, its validated candidates can be
published to the replacement without another model request; the original staged
receipt remains unchanged. Disabled destinations are never bypassed.

The first historical scan waits 500 ms to 5 seconds between bounded pages, backing
off according to the preceding scheduling duration, independent
of provider response time; pages are capped at 50 words and 50 meanings even if the
configured discovery size is larger. Discovery uses bounded serialized transactions;
provider calls remain outside them and keep the configured concurrency/rate limits.
After both initial high-water marks finish, normal scan intervals apply. A restart
continues unfinished cursors. New-arrival notification and historical lanes remain
independent. The admin page reports first-scan progress, destination readiness,
actual speech calls and the last successful provider call; existing audio is reused.

Back up `/app/data` and matching audio objects before upgrading. Downgrading this
migration removes only destination ownership and first-scan metadata; generated
books and vocabulary remain. Restore a matched backup if the removed ownership
must be recovered. Older-image schema-version refusal still applies.

## Enrichment wait history upgrade

`CoalesceEnrichmentWaits` shrinks `enrichment_wait`. Earlier versions added one row
each time a worker polled a busy local permit or another automatic wait, roughly
once a second for every queued target. A large backlog could leave hundreds of
thousands of rows. Startup applies the migration in one transaction:

- It finds each run of consecutive waits for one round with the same reason and
  error code. It covers polling reasons only: `Disabled`, `ConfigurationMissing`,
  `PreparationPending`, `StorageDisabled`, `ServicePaused`, and `Throttled`
  without an error code.
- It keeps the first row of each run and moves that row's next attempt to the run's
  latest. It deletes the other rows of the run.
- It keeps every supplier throttle that has an error code, every `Retry` and every
  `LeaseExpired` row. Rounds, calls, assets and the current round state are not
  changed.

The statement reads the whole table once. On a deployment with about 340,000 wait
rows, expect it to take seconds. The table's disk space is reused by later writes.
Run `VACUUM (FULL) enrichment_wait` during a quiet period only if the space must
return to the operating system. It locks the table while it runs.

The removed rows cannot be restored. Back up the database before upgrading if the
complete polling history matters. Down does nothing. An older image refuses the
newer schema with `migration.version_too_new`. To roll back the application,
restore the matching backup.

## Enrichment call index upgrade

`IndexEnrichmentCallsByTarget` adds the index
`IX_enrichment_call_target_id_started_at_unix_ms`. Loading one enrichment task,
the administration task detail and the audio upload confirmation read a
target's provider calls. Before this index, each of those reads scanned the
whole `enrichment_call` table, so it slowed down as calls accumulated. The
migration changes no rows. On a table of about 20,000 calls the index builds in
well under a second. Writes to `enrichment_call` wait while it builds. Down drops
the index. An older image still refuses the newer schema with
`migration.version_too_new`, so roll back by restoring the matching backup.

## Learner progress

Before connecting a learning backend, configure the catalog and submission clients, match its scheduler settings and verify the authenticated store binding. Include every learner schema in backup and restore rehearsals. See [Learner progress](../api/LearnerProgress.md).

Learning days start at midnight UTC+08:00 unless `VocabularyLearning:TimeZone` names another time zone. Upgrading without the setting keeps the existing day boundary. See [Learning days](../api/LearnerProgress.md#learning-days) before changing it.

The first authorized learning request after upgrading migrates that caller's learner schema to version 3 in a transaction. The migration adds the latest unit practice session and its targets. Existing learners, daily plans, memory cards, pending questions, store UUID and generation are preserved. Include both new tables in learner backups and transfers. An older learning host that supports only version 2 rejects version 3. Restore a matching pre-upgrade database backup when rolling back.

Unit practice modes migrate the learner schema from version 3 to version 4 on the first authorized learning request. The migration adds the session `mode` and the generated questions of each practice item. Existing sessions become `spelling` sessions and keep their answers. A host that supports only version 3 rejects version 4, so roll back by restoring a matching pre-upgrade backup. Choice and mixed sessions call the catalog's learning-question route with the learning service's catalog-scoped key, as daily learning does; the catalog must support the `types` field.

Learner storage version 5 keeps each learning fact in one place. On the first authorized learning request for a caller, Lexarbor migrates that caller's schema from version 4 in one transaction:

- Plans read their scope only from `segments`. A plan written before multi-book scopes gets its book and units copied there, and the `book_id` and `unit_ids` columns are dropped.
- Notebook items read their word-family sources only from `vocab_notebook_family_source`. A single source still held in the item's `family_*` columns is copied into that table, and the columns are dropped. A deferred constraint trigger now enforces the rules of the dropped item check when a transaction commits: a family-only item has a source, only a ready item has sources, and a source names a different word. A violation reports `CK_vocab_notebook_item_family`.
- `vocab_issued_question` gains `ix_vocab_issued_question_plan_open` for the open daily questions of a plan, `ix_vocab_issued_question_student_open` for a learner's open free-review question and `ix_vocab_issued_question_student_card` for the questions of one card.

API routes, JSON fields, plan scopes, notebook contents and daily tasks are unchanged. Only legacy rows are rewritten. Dropping columns changes table metadata only. The index builds take most of the time and grow with the number of issued questions. While they run, that caller's learning requests wait. The upgrade continues even if the request that started it is abandoned or times out, it has no command timeout, and later requests wait for the same upgrade. If it fails, the transaction rolls back, the schema stays at version 4, and the next request retries it.

Before upgrading:

1. Back up the complete PostgreSQL database and stop the old version. Lexarbor runs as a single instance. A host still running version 4 code would write the dropped columns.
2. Optionally, check for legacy plan rows whose `unit_ids` value is not valid JSON. The migration cannot convert them and stops with an error. The version 4 host cannot read these plans either. Run this query in each learner schema (`SELECT nspname FROM pg_namespace WHERE nspname LIKE 'learn\_%'` lists them); it should return no rows:

   ```sql
   SELECT id FROM vocab_plan
   WHERE segments IN ('', '[]', 'null') AND book_id ~ '[^[:space:]]'
     AND unit_ids IS NOT NULL AND unit_ids <> '' AND NOT pg_input_is_valid(unit_ids, 'jsonb');
   ```

3. Optionally, on a large schema, build the indexes beforehand so that the upgrade does not block learning requests while they build. Use the same names, run outside a transaction, and set `search_path` to the learner schema:

   ```sql
   CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_vocab_issued_question_plan_open
       ON vocab_issued_question (plan_id, kind, issued_at, id) WHERE answered_at IS NULL;
   CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_vocab_issued_question_student_open
       ON vocab_issued_question (student_id, kind, issued_at, id) WHERE answered_at IS NULL;
   CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_vocab_issued_question_student_card
       ON vocab_issued_question (student_id, word_key, meaning_key, issued_at DESC, id DESC);
   ```

   The upgrade keeps valid indexes with these names. It drops and rebuilds an index that a failed concurrent build left invalid.

A host that supports only version 4 rejects version 5. To roll back, restore the matching pre-upgrade backup.

Learner storage version 6 records where each memory card is reviewed. The first authorized learning request migrates the caller's schema from version 5 in one transaction, with the same upgrade behavior as version 5. It adds a nullable `source` column to `vocab_issued_question`, which changes table metadata only. It also creates `vocab_card_location` and fills it once. Each existing card gets the location of its earliest answered new or extra question. A card without one gets the location of its latest answered question. A card with no answered question gets no row. Filled rows have a null `source`, because earlier versions did not record sources. The fill reads each card's questions through `ix_vocab_issued_question_student_card`, so its duration grows with the number of cards.

Some existing cards had been reviewed at a location that later questions had moved away from. After the upgrade they are reviewed at the location they were learned at again. Include `vocab_card_location` in learner backups and transfers. Back up before upgrading. A host that supports only version 5 rejects version 6. To roll back, restore the matching pre-upgrade backup. See [Review locations](../api/LearnerProgress.md#review-locations).
