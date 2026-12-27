# Offline recovery after loss of all deployment keys

Use this procedure only on a new, isolated PostgreSQL restore when the original Data Protection root key is unavailable. If the matching key exists, use the normal [deployment and backup procedure](Deployment.md). Normal startup still fails closed on an unreadable key ring. No migration, new HTTP route or original key is required.

## Stored settings after adoption

Include `lexarbor_control` in the full restore. Compare its singleton row and revision
with the backup inventory. A backup made before import still needs the legacy inputs.
The plan binds to the settings revision and the recoverable settings. Apply re-seals
known non-secret settings with the replacement root in the same transaction as the
caller rotation. It preserves the administrator role, model choices, submission book,
audio location and voice settings. Unknown fields, comparison keys and credentials
are discarded. Audio is disabled until a new credential is configured and verified.

Recreate deployment overrides and bootstrap inputs. Do not mount the old credential
file. Keep egress blocked until endpoints and issuer are verified. Sign in using the
original role, test denial for another role, then replace storage and provider keys
in System settings. Review pending work before enabling workers and playback.

## Prepare an isolated restore

**Back up the entire database, including every `learn_*` schema.** Each caller's learner identities, schedules, memory cards and progress live in a schema derived from the exact caller ID. A public-only dump omits them. Compare the preview's learning schema count to the backup inventory, including schemas for inactive callers. A never-used learning caller can legitimately have no storage. If an established caller lacks storage, stop and recover the missing schema before any requests can initialize it as empty.

1. Keep an untouched backup. Restore PostgreSQL to the exact migration level of the host build and restore the private audio bucket with its original object keys and metadata. Stop every writer. Isolate the target and disable job processing and external calls until validation is complete.
2. Provision an empty directory on private durable storage, outside the repository, public mounts and logs. Use an absolute path without symlinks, mode 0700 on Unix or an owner-only ACL on Windows.
3. Supply `LEXARBOR_RECOVERY_CONNECTION` for the restored database and `LEXARBOR_RECOVERY_DIRECTORY` for that directory through protected process configuration. Use credentials restricted to this copy. Do not pass a connection string or keys as command arguments. The tool ignores the normal runtime database and key settings.

## Preview and apply

From the published host directory, run the host assembly directly.

```sh
dotnet Lexarbor.Host.dll --recover-keys
dotnet Lexarbor.Host.dll --recover-keys --apply PLAN
```

Review counts, target and snapshot provenance before substituting the plan identifier. The identifier protects against stale state and target mistakes. It does not authorize access. Preview writes no database rows or files. The command refuses an unknown or incomplete migration history and a database with no recovery state. Exit 0 indicates success, 2 invalid arguments or missing inputs, and 1 a refused or failed operation.

The apply transaction removes the old Lexarbor key ring and administrator sessions. It replaces only active business credential hashes, preserving their IDs, caller IDs and exact scopes. Revoked entries remain revoked. It records a management audit event. No learning, vocabulary, submission, review, job, progress, audio binding or S3 data is changed. The tool never starts a listener or migrates the database.

## Restore access and verify

- Protect both new files. Install `data-protection-root-key` at the configured root key file location (default `/app/data/data-protection-root-key` in the container). Remove stale overrides, especially `DataProtection__RootKey`, which would take precedence. The first normal startup creates a new protected ring.
- `callers.json` contains the new key for each active grant along with `Id`, `CallerId`, `Catalog`, `Learning` and `MeaningSubmissions`. Import individual keys only into the corresponding callers' secret stores. Never distribute the entire file. Reconcile any revocations since the backup before distributing. Remove the temporary handoff after acceptance.
- Unset the recovery variables. Rebuild runtime configuration, including OIDC authority, client, callback, new client secret, model credentials, storage endpoint, credentials, bucket and prefix. Preserve the issuer, stable subject IDs and caller IDs. Restore the identity service first. Verify new administrator login after a restart and rejection of the old cookie and API keys. Check each new key has the same allowed and denied operations.
- Compare learner progress, plans, submission ownership, job counts and review history. Compare audio object keys, lengths and checksums with the restored bucket, then play a sample through authorized routes. Reconcile incomplete jobs before restarting workers. Diagnostic photo traces are outside the business recovery set.

## Failure and rollback

Files are created before the database commits. A filesystem and database do not share a transaction. If a write or commit fails or the result is uncertain, protect and quarantine any files, revoke any credentials already distributed, discard the isolated target and restart from an untouched backup and an empty directory. Do not mix outputs from different runs. Keep the new key and database together for subsequent ordinary restarts.
