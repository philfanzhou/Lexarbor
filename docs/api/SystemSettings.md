# System settings

The administrator surface at `/#/settings` shows every configuration key Lexarbor
reads — its effective value, its source, and whether a change applies at once or at
the next start — and edits those a deployment does not own. Each category keeps its
unsaved drafts, and a failed read means **unknown**, never disabled. The surface covers
every category, from sign-in and request ceilings through storage and the models to
vocabulary learning. Live keys are saved through their module endpoints below;
restart-only keys through [startup settings](#configuration-catalog-and-startup-settings).

## Configuration catalog and startup settings

`GET /admin/system/settings/catalog` is read-only. It returns one entry for every key
in the catalog, in display order, together with the groups and sections that arrange
them and a few facts about the running host:

```json
{
  "revision": "\"0123456789abcdef0123456789abcdef\"",
  "storageAvailable": true,
  "fileExists": true,
  "externallyModified": false,
  "fields": [
    {
      "key": "IdentityService:Authority",
      "group": "identity",
      "section": "provider",
      "name": "Identity provider authority",
      "description": "Base address of the identity provider whose Discovery document and signing keys are trusted.",
      "kind": "url",
      "apply": "restart",
      "editable": true,
      "source": "default",
      "reason": null,
      "value": "http://localhost:8080",
      "raw": null,
      "hasValue": null,
      "savedHasValue": null,
      "savedValue": "http://localhost:8080",
      "defaultValue": "http://localhost:8080",
      "pendingRestart": false,
      "minimum": null,
      "maximum": null,
      "nullable": false,
      "options": null,
      "module": null,
      "wire": null,
      "location": null
    }
  ],
  "groups": [{ "id": "identity", "area": "access", "name": "Sign-in and identity", "description": "…" }],
  "sections": [{ "group": "identity", "id": "provider", "name": "Identity provider" }],
  "facts": [{ "id": "httpPort", "name": "HTTP listen port", "value": "5008", "detail": "HTTP/1 only" }],
  "unknownFileKeys": []
}
```

`ETag` equals the opaque `revision` shared with every settings module. A field means:

| Property | Meaning |
|---|---|
| `apply` | `live`: its module publishes it as soon as a save commits. `restart`: read once at startup; a saved value applies at the next start. `readOnly`: the deployment owns it |
| `editable` | Whether a settings request may change it: false for `readOnly` keys and for any key supplied by the environment or the command line |
| `source` | `default`, `file`, `environment` or `commandLine`: where the value in effect comes from |
| `reason` | For a key that is not editable: the fixed English reason |
| `value` | The value in effect now, in its own type. Absent for a secret |
| `raw` | The configured text when it could not be read as the field's type; otherwise null |
| `hasValue` | For a secret: whether one is set |
| `savedHasValue` | For a restart-only secret: whether the next start finds one. Never its value; null for any other key |
| `savedValue` | For a restart-only key: the value the next start reads — the deployment's own value, else the file's, else the default. Never sent for a secret |
| `defaultValue` | The value in effect while the key is absent |
| `pendingRestart` | The next start would read another value than the one in effect |
| `minimum`, `maximum`, `options`, `nullable` | The field's bounds, its choices, and whether a number may be empty |
| `module`, `wire` | For a live key: the module that publishes it and the key's name in that module's request body |
| `location` | For a model connection: the key the persisted file still holds it under, when an upgrade left it in the section an earlier release used; null whenever the file uses the shown key |

`kind` is one of `text`, `url`, `boolean`, `triState`, `integer`, `number`, `secret`,
`list`, `integerList` and `select`. `storageAvailable` is false when the file cannot be
read or written; `externallyModified` is true once the file changed on disk while the
host was running, which pauses online saves until a restart. `unknownFileKeys` names
the leaf paths in the persisted file that the catalog does not describe; their values
are never reported. No secret is serialized in any form: not the effective value, not
the next-start value, not the default. The server and the database of
`ConnectionStrings:Default` are reported alone, never its credential.

The two model connections are shown under the keys of this release, `Models:Reasoning`
and `Models:Speech`; the enrichment module keeps its historical dotted names, which
`wire` carries. The review steps `VocabularyLearning:Fsrs:LearningStepsMinutes` and
`RelearningStepsMinutes` are shown as what configuration makes them: steps that follow
the built-in ones, which no configuration replaces.

`PUT /admin/system/settings/startup` persists restart-only keys for the next start. It
requires the current strong `If-Match` and an object whose names are configuration keys:

```json
{
  "Logging:LogLevel:Default": "Debug",
  "Network:TrustedProxies": ["172.18.0.2", "10.0.0.1"],
  "IdentityService:RequireHttpsMetadata": null,
  "AdminAuthentication:OidcCode:ClientSecret": { "action": "replace", "value": "<new secret>" }
}
```

Numbers, booleans and strings are sent in their own type, lists as arrays of strings
and lists of numbers as arrays of numbers; a list of numbers left empty removes its
key. `null` removes the key from the file, so the next start reads the default;
numbers and booleans always carry a value. A secret accepts the same
`keep`/`replace`/`clear` object as the module endpoints, where `keep` changes nothing.
Only restart-only keys are accepted: live keys belong to their module, read-only keys to
the deployment, and environment/command-line-supplied keys are refused.

The candidate is validated the way startup validates before anything is written, so the
page cannot persist a configuration the host would refuse to start with — or one that
would leave a working sign-in unable to sign in. The rules include the identity
provider's address and the HTTPS metadata requirement, the hosted-login URIs and scope,
the rate-limit bounds of enabled policies, the forwarded-header trust boundary, the
database keys, the audio limits, the learning options' own rules, the address and keys
the learning service reaches this Lexarbor with, log levels, OpenTelemetry values and
the instance identifier. A refusal names keys, never values.

| Status | Result |
|---|---|
| 200 | Committed to the file for the next start; answers the current catalog. Nothing is published: the running process keeps its startup values until it restarts |
| 400 | Malformed body, or an invalid candidate; `fields` names the offending keys |
| 409 | Requested keys are overridden by deployment configuration, with their names in `fields` |
| 412 | Stale shared revision, concurrent save, or offline disk edit |
| 413 | Body exceeds 16384 bytes |
| 428 | Missing `If-Match` |
| 503 | Unsafe/unavailable configuration storage; the file keeps its previous content |

A restart-only value saved here does not reach the live modules: a module's candidate
still holds the values this process runs with, so for example enabling a rate limit is
judged against the numbers currently in effect, not against a saved replacement.

Administrator authorization, Cookie/CSRF, Bearer precedence, security headers and
`Cache-Control: no-store` are the same as for every settings route.

## Request rate limits

`GET /admin/system/settings/rate-limits` returns the following JSON directly
(without a vocabulary response envelope):

```json
{
  "revision": "\"0123456789abcdef0123456789abcdef\"",
  "adminLogin": {
    "enabled": false,
    "permitLimit": 10,
    "windowSeconds": 300,
    "source": "default",
    "editable": true
  }
}
```

`ETag` equals the opaque `revision`, including its quotes. `source` describes the
switch: `default`, `file`, `environment`, or `commandLine`. The latter two sources
have `editable: false`. The
numeric values are the effective startup configuration, including invalid values
when disabled. This endpoint accepts the switch only; the numbers are saved
through [startup settings](#configuration-catalog-and-startup-settings) and apply at
the next start. A disabled policy with invalid numbers cannot be enabled online.

`PUT /admin/system/settings/rate-limits` accepts one boolean field:

```json
{ "adminLoginEnabled": true }
```

Unknown or duplicate fields,
non-booleans, and an empty object are rejected. Supply the current **strong**
`If-Match` value exactly as returned by GET. A successful PUT returns the same
shape as GET and an ETag for that response snapshot. All setting reads and writes
require the existing administrator authorization; anonymous callers receive 401
and non-administrators 403. Session-cookie PUTs require `X-SignaCore-CSRF` and its
antiforgery cookie. An explicit Bearer header takes precedence over a cookie;
an invalid Bearer token cannot fall back to a valid session. Setting responses,
including errors, are `Cache-Control: no-store` and carry the administrator
security headers. Settings APIs do not consume a rate-limit budget.

| Status | Result |
|---|---|
| 200 | File committed and runtime switches published; GET confirms current state |
| 400 | Invalid JSON/fields, malformed or weak If-Match, or invalid enabled quota/window |
| 409 | Requested switch is overridden by environment/command-line configuration |
| 412 | Stale revision, concurrent save, or offline disk edit; refresh before retrying |
| 413 | Payload exceeds 4096 bytes |
| 428 | Missing If-Match |
| 503 | Configuration cannot be safely written; old runtime state remains active |

Failures use fixed English `message` text, with safe field names on an override
conflict. They never echo input. Versions are shared across all setting modules;
a save in another module invalidates an older settings page.

## Persistence and runtime behavior

The login ceiling defaults to disabled. Enabling uses the existing ServiceMantle
named policy and per-client-address sliding-window bucket. Publishing a change
applies to requests that enter the limit pipeline afterwards; an in-flight
request keeps its decision. Disabling skips the policy, consumes no permits,
and does not add that policy's Retry-After. Re-enabling retains a still-live
bucket and does not reset consumed permits. Only `/admin/auth/start` is metered.
Audio upload concurrency and queue admission are separate from this setting.
The retired `publicApi` response field and `publicApiEnabled` switch are removed.

A save modifies only allowed settings in `<contentRoot>/data/appsettings.json`
(`/app/data/appsettings.json` in containers), preserving unrelated JSON fields.
The shared coordinator creates missing directories/files, writes a same-directory
temporary file, flushes it, atomically replaces the target, then publishes one
immutable runtime snapshot. The source template is never overwritten. Unix files
are created as 0600 and new data directories as 0700. Read-only files/directories,
unsafe links, malformed JSON, and write failures keep the old file and runtime;
GET does not create the file. Restart loads the saved switches with the existing
precedence: defaults < persisted file < environment < command line. Offline
edits require restart; online file editing concurrent with page saves is unsupported.

The page disables duplicate submission, keeps nonsecret drafts after failures,
and reads back after saving. A lost PUT response may mean the file was committed:
it displays an unknown outcome and performs GET, never automatically resubmits.
If confirmation fails, retry the read and compare the current state with the draft.
Leaving the page or logging out aborts reads and discards drafts. Drafts live in
memory. Hosted login accepts the System settings routes listed in the
[frontend route table](../frontend/README.md#routes).

These are process-local request ceilings, not distributed quotas or DDoS protection.
Configure trusted proxies correctly and respect 429 Retry-After guidance; see
[Deployment](../development/Deployment.md#rate-limits-and-client-addresses).

## Audio storage (S3)

`GET /admin/system/settings/audio-storage` returns effective values directly:

```json
{
  "revision": "\"0123456789abcdef0123456789abcdef\"",
  "enabled": false,
  "internalEndpoint": "",
  "publicEndpoint": "",
  "region": "us-east-1",
  "bucket": "lexarbor-audio",
  "keyPrefix": "audio/",
  "hasAccessKey": false,
  "hasSecretKey": false,
  "fields": {
    "enabled": { "source": "default", "editable": true, "reason": null },
    "internalEndpoint": { "source": "default", "editable": true, "reason": null },
    "publicEndpoint": { "source": "default", "editable": true, "reason": null },
    "region": { "source": "default", "editable": true, "reason": null },
    "bucket": { "source": "default", "editable": true, "reason": null },
    "keyPrefix": { "source": "default", "editable": true, "reason": null },
    "accessKey": { "source": "default", "editable": true, "reason": null },
    "secretKey": { "source": "default", "editable": true, "reason": null }
  }
}
```

The same administrator, Cookie/CSRF, Bearer precedence, security headers, no-store,
opaque ETag and shared-file revision rules apply. A missing file does not prevent
GET or first configuration. Credential values are never returned, including on
successful PUT; only their presence and source are exposed. `fields` contains the
eight names shown above. Sources are `default`, `file`, `environment`, and
`commandLine`. Deployment overrides have `editable: false` and the fixed safe
reason `Overridden by deployment configuration.`. Advanced upload, queue, timeout,
recovery and signature TTL parameters are not accepted by this API; they are saved
through [startup settings](#configuration-catalog-and-startup-settings) and apply
at the next start.

`PUT /admin/system/settings/audio-storage` requires the current strong `If-Match`
and at least one permitted field or credential operation. For example:

```json
{
  "enabled": true,
  "internalEndpoint": "http://seaweedfs:8333/",
  "publicEndpoint": "https://audio.example.com/s3/",
  "region": "us-east-1",
  "bucket": "lexarbor-audio",
  "keyPrefix": "audio/",
  "accessKey": { "action": "replace", "value": "<new access key>" },
  "secretKey": { "action": "replace", "value": "<new secret key>" }
}
```

Omitted fields retain effective values. Each credential independently accepts
`{"action":"keep"}`, `{"action":"replace","value":"<nonblank new value>"}`,
or `{"action":"clear"}`. Omission means keep. Keep and clear must not include a
`value`, including null or an empty string; replace requires a nonblank string.
Unknown names, duplicates, wrong types, invalid actions and an empty object return
400 without echoing input. Do not submit a masked placeholder as a replacement.
An explicit keep is allowed for an overridden credential; attempting to replace
or clear it returns 409. Other overridden fields are likewise rejected, even
when the submitted value equals the effective one. The 409 override response
contains only a fixed message and safe requested field names.

Disabled configurations can be incomplete. Enabling requires a complete locally
valid candidate, including credentials, endpoints, destination and unchanged
advanced parameters. Saving performs no remote probe, bucket listing or creation:
an offline S3 endpoint or credentials without remote permission can still be
saved. Verify the deployment through actual upload and playback.

A successful PUT returns the GET shape and its ETag after atomic file commit and
runtime publication. Editable retained audio fields are included in the persisted
candidate, preserving credentials even on a first save without a template or after
file loss. Environment/command-line values are not copied into the file. Unrelated
RateLimits, OIDC and unknown JSON fields retain their values. Current runtime
clients are replaced only after successful commit; rejected candidates leave the
file and existing operations intact.

| Status | Result |
|---|---|
| 200 | Complete candidate committed and published immediately |
| 400 | Invalid body, If-Match, enabled configuration, or local client construction |
| 409 | Requested deployment override, or destination change with any audio asset/upload/invalidation record or active operation |
| 412 | Stale shared revision, concurrent save, or offline disk edit |
| 413 | Body exceeds 16384 bytes, including streamed requests |
| 428 | Missing If-Match |
| 503 | Unsafe/unavailable configuration storage; previous runtime remains active |

InternalEndpoint, Bucket and KeyPrefix changes require no asset/upload/invalidation records
and no active audio operations, including retired client generations. Existing
history needs a separate migration; unbinding does not remove this protection.
Credential, region, public endpoint and enabled changes keep old operations on
their captured generation. Disabling blocks new audio operations with the existing
503 behavior while metadata remains readable; re-enabling wakes bounded recovery.
Keep old remote credentials valid until actual old IO ends. Existing signatures
are not immediately revoked. Public audio routes and response fields are unchanged.

Do not log request bodies or store credential drafts in browser storage, URLs or
telemetry. The default Host HTTP logging categories are suppressed; settings errors
never expose paths, original input or SDK exception details. After a lost PUT
response, GET to determine the current state; do not automatically resend the
credential-bearing request. See [Audio API](Audio.md) and
[Deployment](../development/Deployment.md#optional-audio-object-storage) for operational details.

## Review assistant and enrichment

`GET /admin/enrichment/settings` and conditional `PUT` use the same administrator,
Cookie/CSRF, Bearer precedence, shared strong ETag, no-store and atomic file rules
above. Integration/submission tokens have no access. The response has `revision`,
`configurationReady`, `reviewAssistant`, `enrichment`, `tasks`, and a `fields` dictionary.
Dictionary keys use dotted names, such as `enrichment.text.model`; each entry has
`source`, `editable` and a safe override `reason`. Credential fields return only
`hasApiKey`, never `apiKey` or private version metadata. For example, a partial PUT:

```json
{
  "reviewAssistant": {
    "autoReviewEnabled": false
  },
  "enrichment": {
    "text": {
      "endpoint": "https://planner.example.com/v1",
      "model": "planner-model",
      "apiKey": { "action": "replace", "value": "<planner key>" }
    },
    "tts": {
      "endpoint": "https://api.minimax.io/v1",
      "model": "speech-2.8-hd",
      "apiKey": { "action": "replace", "value": "<speech key>" },
      "uk": { "voice": "<supported UK voice>", "speed": 1 },
      "us": { "voice": "", "speed": null }
    }
  }
}
```

Each of `tasks.preparation`, `tasks.expansion`, `tasks.automaticReview`, `tasks.manualReview` and `tasks.photo` accepts a `model` string (up to 200 characters, empty to inherit) and an `effort` choice. All five share the reasoning endpoint, key and timeout. For example, PUT `{"tasks":{"preparation":{"effort":"medium"}}}` with the current revision to change field completion and pronunciation planning. Other tasks keep their settings. The initial `auto` policy selects `low` for completion and expansion on MiniMax M3.1 Flash via official endpoints or explicitly configured New API and otherwise omits the parameter. Select `provider` to omit it explicitly, or `low`, `medium`, `high`, `xhigh` or `max` to send that value. Explicit choices require support from the target model. Saved changes apply to subsequent requests and survive restart. Local format validation has no model setting.

The two model connections are `enrichment.text` (vision-capable reasoning for photo import, review and enrichment) and `enrichment.tts` (speech generation). Both accept `endpoint`, `model`, credential `apiKey` and `timeoutSeconds` (1–300, default 120). The former `reviewAssistant` connection fields are API aliases for the shared reasoning connection. Older clients may send both names when their updates agree. Conflicting values return 400. The automatic-review switch remains separate and defaults to false. A configured text endpoint, model and API key automatically
activate missing IPA/POS completion. To enable [vocabulary expansion](VocabularyExpansion.md), PUT `{"enrichment":{"expansionEnabled":true}}` to `/admin/enrichment/settings` with the current revision. This live setting defaults to false.
A configured speech endpoint, model and key additionally activate audio work,
subject to text preparation, per-accent configuration and audio storage.
No separate field/audio enable switch is required. The legacy `fieldsEnabled`
and `audioEnabled` GET properties are derived, read-only capability indicators;
old PUT/file/environment values are accepted for compatibility but have no effect.
Remove a required model setting to stop its work. Existing content is retained. Each locale has its own voice and nullable speed;
both default to empty. Incomplete configurations can be saved: a missing UK setup
does not invalidate the US setup. Speed accepts 0.1–4 as a configuration bound;
the actual provider/model adapter must enforce its narrower supported range and
pronunciation capabilities. Saving configuration never directly calls a supplier. The hosted scheduler observes
published model configuration and discovers work automatically; no
manual range selection or start action is required. Missing configuration waits.

`enrichment.text.provider` and `enrichment.tts.adapter` independently accept `Auto` (default) or `MiniMaxViaNewAPI`. They map to `Models:Reasoning:Provider` and `Models:Speech:Provider`. Preview drafts use `tts.adapter`. The legacy `enrichment.tts.provider` response reports the resolved protocol and remains informational on PUT. In automatic mode the official endpoint selects `MiniMaxNative` or `OpenAICompatible`. Other speech endpoints require the explicit relay setting. See [relay configuration and credential changes](../development/Configuration.md#minimax-through-new-api). A protocol/provider name does not promise support for arbitrary
models, voices or pronunciation instructions. There is no bypass-preparation or
ignore-pronunciation switch. Unsupported combinations must stop safely in the
provider adapter rather than send an unconstrained request.
The [speech support matrix](Audio.md#speech-adapters) names the implemented models,
endpoint restrictions, pronunciation modes and provider-specific speed ranges.
MiniMax requires a validated complete-target IPA plan; OpenAI-compatible service
names alone never grant instruction support. Saving these settings still performs
no supplier probe. The hosted scheduler uses the adapters only for enabled,
configured targets.

The internal pronunciation preparation client shares `Models:Reasoning` with the review assistant and photo import. It posts to `<endpoint>/chat/completions` with JSON mode
(`response_format.type=json_object`) and validates every field locally; compatibility
does not imply JSON Schema support. See the [preparation contract](Audio.md#pronunciation-preparation)
for bounds, explicit targets and safe failure results. Audio-only mode runs
preparation with no writable field candidates.

Additional `enrichment` fields and defaults:

| Field | Default | Allowed |
|---|---|---|
| `concurrency` | 1 | 1–8; target execution and TTS |
| `textConcurrency` | 1 | 1–2; enrichment preparation/expansion text requests |
| `failureBudget` | 5 | 1–20 |
| `serviceFailureThreshold` | 5 | 1–20 |
| `servicePauseSeconds` / `maxServicePauseSeconds` | 60 / 600 | 1–600 / 1–3600; maximum >= initial |
| `throttleInitialSeconds` / `throttleMaxSeconds` | 8 / 120 | 1–120 / 1–3600; maximum >= initial |
| `discoveryBatchSize` | 20 | 1–1000 |
| `scanIntervalSeconds` | 30 | 1–3600 |

Changing `textConcurrency` does not invalidate prepared plans or change the
independent automatic-review gate. Older clients may omit this additive field;
the admin client shows it read-only with default 1 when an older server omits it.

Omitted fields and credentials are retained. Each `apiKey` supports exactly
keep/replace/clear as in the S3 API. Deployment overrides remain read-only, including
attempts to submit their current value; explicit credential keep is permitted.
GET never creates a file. PUT accepts at least one known field or credential
operation, with a 16384-byte body limit, a maximum JSON depth of 8, strict types and
no duplicate/unknown names. Repeating the same setting through nested and dotted
property names returns 400, including credential `keep` operations; rejection
leaves the file, runtime snapshot, configuration versions and ETag unchanged.
Endpoints must be absolute HTTP(S) URLs without user
information, query or fragment. Errors are fixed English text and never echo input.
Status codes are 200, 400, 409, 412, 413, 428 and 503 with the same meanings as the
S3 settings API, except no storage-destination migration check is involved.

Each operation captures one immutable published snapshot. A successful save affects
subsequent review operations and enrichment consumers without restart; an in-flight
operation retains its model/key snapshot. File, parsing, candidate, cancellation
before commit or concurrency failures publish nothing. After the atomic commit,
publication completes even if the response is lost; GET before deciding to resave.

The HTTP ETag is process-local and must never be used as a task configuration
version. Internal text/UK-TTS/US-TTS random versions survive restart. Only relevant
client settings advance their step/locale version. Changing the shared reasoning connection advances both text and review versions. The automatic-review switch, enrichment enable flags, scan controls and retry/service controls preserve enrichment task failure budgets. A
shared TTS provider/model/endpoint/key change affects both locales; a voice/speed
or style change affects only its locale. Private keyed comparison metadata is atomically
stored with the configuration at 0600; keys and comparison digests are not exposed
in responses or task history. Older files with no metadata still start, but
`configurationReady` is false until startup initialization or an authorized save
establishes it. Before workers start, an enabled deployment atomically initializes
missing/changed metadata without calling suppliers. Disabled legacy deployments do
not create a file. An effective deployment override change invalidates only affected
versions and enabled startup persists their replacements; unwritable metadata keeps
generation waiting. Retain the
whole configuration file, not just visible fields, across container replacement.

### Administrator page

These keys are pages of the settings surface at `/#/settings`: Review assistant
(`/#/settings/review`), the reasoning model (`/#/settings/text`), Speech generation
(`/#/settings/speech`) and Background policies (`/#/settings/background`). The review
assistant page explains the risk beside the default-off automatic-review switch, and
says when the reasoning connection its advice relies on is missing. No voice or speed
is preselected. Each row shows the value in effect and its source apart from the
draft, and a key the deployment supplies says why it is read-only. Missing one locale
can be saved without blocking the other. `configurationReady` means durable version
metadata exists, not supplier availability or completed generation. The speech page
names the implemented speech combinations and links the
[support matrix](Audio.md#speech-adapters); it performs no supplier discovery or
browser-side supplier call. The page uses the selected adapter and service
address and shows only the controls that protocol uses. Explicit
draft previews call the server-side speech adapter as described below.

Each page submits its changed editable values and explicit credential actions.
The shared configuration revision means a concurrent save can cause 412. After
409, 412, or 428, reread the configuration, review the draft, and explicitly save
with the new revision. Fixed
local notices for 400/409/412/413/428/503 never display server error bodies.

Every save attempt clears the current tab's password draft before awaiting a
reply. An unknown or malformed successful response triggers a GET to check the
current configuration. If confirmation fails, the state stays unknown until an
explicit read. Rereading preserves nonsecret edits and adopts server values for
untouched or newly overridden fields. Reading clears password drafts. Navigation and sign-out abort requests and
discard drafts; session guards ignore late successes and authentication failures.
No drafts or credentials enter web storage, URLs or console output.

### Speech styles and draft previews

Each `enrichment.tts.uk` and `enrichment.tts.us` object also accepts:

| Field | Default and bounds | Applied by |
| --- | --- | --- |
| `style` | Empty string; at most 512 characters, allowing ordinary line breaks/tabs but no other control characters | OpenAI instruction-capable models; delivery only, subordinate to input text, accent and pronunciation constraints |
| `emotion` | Empty string (automatic), `calm`, `happy`, `sad`, `angry`, `fearful`, `disgusted`, `surprised` | MiniMax `voice_setting.emotion`; empty omits the parameter |
| `pitch` | Integer -12 to 12, default 0 | MiniMax `voice_setting.pitch` |
| `volume` | 0.1 to 10, default 1 | MiniMax `voice_setting.vol` |

Settings retain both providers' values when switching providers; each adapter uses
only its own style fields. OpenAI `tts-1`/`tts-1-hd` reject a nonempty `style` before
HTTP; clear it when selecting these models. MiniMax 2.8 does not expose `fluent` or
`whisper`. Voice and speed remain explicit, with no new defaults. Saved changes
apply to subsequent generation and do not regenerate existing bound audio.
Default style fields are excluded from the private version digest so upgrading an
unchanged configuration preserves its existing locale versions.

`POST /admin/enrichment/settings/speech-preview` requires the same administrator
policy and cookie CSRF protection as settings PUT, plus the current settings
`If-Match`. It accepts this bounded, strict JSON object (maximum 16 KiB):

```json
{
  "locale": "uk",
  "sample": "sentence",
  "tts": {
    "uk": { "voice": "<supported UK voice>", "speed": 1, "emotion": "calm" },
    "apiKey": { "action": "keep" }
  }
}
```

`locale` is `uk` or `us`; `sample` is `word` (`apple`) or `sentence`
(`Welcome to our English lesson.`). `tts` is a partial object with the same fields
and credential actions as settings PUT; `{}` uses the captured saved configuration.
Omitted fields and a `keep` credential use server-side values; `replace` is used only
for this request, and `clear` cannot generate audio. Deployment-controlled fields
cannot be changed. Arbitrary text, extra fields, duplicate properties and invalid
values are rejected. The endpoint and model allowlists still apply before dispatch.

A successful response is a validated `audio/mpeg` body, at most 5 MiB, with
`Cache-Control: no-store`. It uses one immutable candidate without saving settings,
advancing versions, writing catalog data, creating jobs or uploading to S3. Fixed
samples include complete-target IPA for MiniMax. No text-model request is made;
background audio enablement, durable configuration versions and storage availability
are not prerequisites. A plain-text OpenAI preview does not prove a model can
consume the pronunciation constraints of an actual catalog target.

Errors return `{ "message": "Speech preview could not be generated.", "code": "..." }`.
400 covers invalid parameters/configuration or provider rejection; 409 means a
changed field is deployment-controlled; 412 means the shared revision changed;
413 means the body is too large; 428 means `If-Match` is missing; 429 means local
admission or supplier throttling; 502 means supplier failure or invalid audio.
Authentication retains the existing 401/403 behavior. Raw supplier bodies and
credentials are never returned. There is no automatic retry.

Per application process, preview admission allows one active operation and at
most six admitted attempts in any rolling minute. Rejected admission returns
`Retry-After`. Preview attempts do not consume or reset background task failure
budgets or alter its service-gate state; supplier account quotas are still shared.
Each request uses the selected TTS timeout (1–300 seconds), including body reads.
Cancellation stops waiting and cancels the outbound request, but an already
accepted supplier call may still be billed.

The UI sends the selected locale's unsaved changes and shared TTS changes. It keeps
new password input for a subsequent explicit save; save, reread, navigation and
sign-out retain the existing password-clearing rules. Returned audio stays in a
browser object URL and can be replayed without another supplier call. Parameter
changes cancel pending previews and label completed audio as using old parameters.
Replacement, navigation and sign-out release the audio; late responses from canceled
requests or old sessions are ignored. No preview data enters web storage.

### Acceptance after configuration

Saving settings and `configurationReady` do not establish speech quality. Use the
[acceptance checklist](../development/EnrichmentAcceptance.md) for the supported
provider/model and both configured accents. Preserve the complete server-side file
with private version metadata when replacing a container. Restarting with the same
configuration preserves failure allowance and waiting; a service becoming healthy
alone never resets exhausted steps.


### Automatic submission review setting

`reviewAssistant.autoReviewEnabled` is a boolean (default false), persisted as
`MeaningSubmissions:Ai:AutoReviewEnabled`. It shares the existing ETag and dotted
source/editable metadata. Environment/CLI overrides are read-only online. The
switch is independent of model-driven enrichment and does not reset enrichment
budgets or pauses. Existing manual advice remains controlled by endpoint/model.
Incomplete automatic settings can be saved; the panel reports pause and explains
that configuration repair resumes pending work automatically. Enabling authorizes
AI decisions without confirmation and carries the risk of incorrect shared
catalog entries. See [the automatic review contract](MeaningSubmissions.md#automatic-review-default-off).

The speech group accepts additional subscriptions for the same endpoint in the write-only secret `Models:Speech:AdditionalApiKeys`. Enter comma-separated keys alongside the primary speech key. Background jobs share the configured voices and total worker concurrency. Each distinct subscription has its own admission, backoff and recovery probes. Editing the extra keys takes effect for new requests and preserves existing audio and pronunciation plans. Speech preview uses the primary key. In New API mode background requests also use only the primary key.
