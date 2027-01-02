# Repository automation

Lexarbor keeps automation under `.github/` and separates workflows by responsibility. No workflow deploys to a server or environment.

## File layout

| Path | Responsibility |
|---|---|
| `.github/workflows/ci.yml` | Backend tests and coverage, frontend type/build/browser checks, container integration, and image vulnerability scanning |
| `.github/workflows/dependency-review.yml` | Reject high- or critical-severity dependency vulnerabilities introduced by a pull request |
| `.github/workflows/security.yml` | CodeQL analysis for GitHub Actions, C#, and JavaScript/TypeScript on changes and weekly |
| `.github/workflows/registry-cleanup.yml` | Weekly deletion of container versions no tag reaches |
| `.github/workflows/release.yml` | Publish and attest the multi-platform GHCR image for a version tag, then create a GitHub Release for that tag |
| `.github/dependabot.yml` | Weekly grouped updates for npm, NuGet, Docker base images, and GitHub Actions |
| `.github/release.yml` | Categories used by GitHub's generated release notes |
| `.github/scripts/` | Repository-owned scripts used by workflows and runnable locally |
| `frontend/e2e/` | Playwright administration UI scenarios with deterministic API fixtures |

Third-party Actions are pinned to full commit SHAs. Dependabot keeps those pins current and preserves the release tag in the adjacent comment. Workflows set read-only permissions by default and grant write access only to the two publishing jobs and the CodeQL result upload. Each publishing job requests only the scopes it needs: `publish-container` holds the registry and attestation scopes, `publish-release` holds `contents: write` alone.

## Continuous integration

CI runs on pull requests targeting `main`, on every push to `main`, on manual dispatches, and as a reusable workflow called from the release workflow. A push to `main` therefore runs CI through its own trigger; the release workflow is tag-only and calls the same CI from its `verify` job before publishing, so a commit is verified once per triggering ref and never built twice for the same push. Its jobs run in parallel:

- Backend: direct/transitive NuGet vulnerability audit, Release build, and formatting verification run once in parallel with the tests. The xUnit tests on Microsoft.Testing.Platform are split across ten matrix shards (`run_backend_test_shard.mjs`): each shard discovers every test case (xUnit UID) from the built test assemblies of both projects, assigns individual test cases deterministically by measured case duration from `.github/scripts/backend-test-shard-weights.json` (the weights file maps each test display name to the minimum unflagged duration observed across passing main runs, excluding the initial database-template wait; missing cases fall back to a fixed per-test estimate, and the runner logs how many cases matched), and runs only its share with repeated `--filter-uid` filters in separate project processes, so every shard gets its own disposable PostgreSQL container and database-creation lock. A 250 ms assignment floor keeps very short cases from concentrating hundreds of UID filters on one shard while still balancing measured duration. The hosted-login integration suite is split across four test classes so its cases run in parallel instead of serially. The required `Backend tests` job collects the ten shards' TRX output and Cobertura coverage from `Microsoft.Testing.Extensions.CodeCoverage`, verifies with `verify_backend_test_shards.mjs` that every assigned test case ran exactly once by matching each shard's TRX test names and method counts against its manifest, recomputing each project's discovery digest from the assigned test identities, that every shard discovered the same test-case set, and that the summed test counts equal the 3,027-test baseline with no skipped or failed tests, merges coverage into a GitHub job summary, and writes the combined artifact. The six-row real Host publish/startup/authorized-HTTP identity matrix (`test-build-identity.py`) runs in its own parallel job. Results remain downloadable for 14 days.
- Frontend: the checks job runs the npm vulnerability audit (`check-npm-audit.mjs`), lint, type checks, and the production build once. Four Playwright Chromium shards download that build and run `playwright test --shard` over the administration scenarios; `playwright.config.ts` keeps `fullyParallel: false`, `workers: 1`, and CI retries, so each spec file keeps its serial order and runs on only one shard. Each shard first discovers the whole test set and its assigned subset through Playwright's JSON reporter (`run_frontend_browser_shard.mjs`), writes a manifest carrying the commit, the installed Playwright version, the discovered set's SHA-256 digest and file counts, and the shard's assigned test identities, then runs Playwright with `PLAYWRIGHT_JSON_OUTPUT_FILE` so the run also writes a JSON report and records that report's SHA-256 in the manifest. The human artifact (HTML report and failure traces) and the verification artifact (manifest and JSON report) are both uploaded with `if-no-files-found: error`. The required `Frontend build and browser tests` job runs `test_frontend_browser_reports.test.mjs` and `verify_frontend_browser_reports.mjs`, which fails closed unless all four shard directories exist, every shard discovered the same 566-test set for the current commit and Playwright version, the assigned identities reproduce the discovery digest exactly once, each shard's JSON report matches its manifest digest, assigned identities and shard number with no failed or skipped outcomes, and the combined report artifact exists. Adding or removing a test changes the discovered total and fails the job until the expected total in `ci.yml` is updated, so silent omissions are rejected. The browser is installed without `--with-deps`, because the runner image already supplies every library Chromium links against and the flag otherwise only adds font packages this suite never renders; the same command therefore works locally. Failure traces, screenshots, videos, and the HTML report remain downloadable for 7 days.
- Audio storage: the `Private audio storage integration` job runs `test-audio-storage.sh`, which starts a disposable local S3 service behind the audio proxy, exercises the real storage probe and decodes the resulting MP3. The required `Backend tests` job lists `audio-storage` in its `needs` and failure condition, so a failing, skipped, or cancelled audio storage run fails the existing required context without adding another required status check.
- Container: image build, health check without a bind mount, the container running as a non-root user and reporting its declared `HEALTHCHECK` as healthy, first-start database/configuration creation, preservation of pre-mounted files, a blocking scan for fixable critical vulnerabilities, and a build of the same AMD64/ARM64 pair the release workflow publishes. The AMD64 image is built once with Buildx and loaded for the startup and vulnerability checks; the multi-platform cache-only build reuses that builder so the ARM64 validation does not rebuild the frontend and backend stages. The image is built with a synthetic version, full revision, and channel that the container test must find in the startup logs, even with conflicting runtime environment variables. The release build-argument chain is exercised on every run.

Superseded runs on the same branch are canceled. Every job has an explicit timeout.

The npm audit fails the frontend job on any advisory of moderate severity or higher. The production dependency tree (`npm audit --omit=dev`) admits no exception. The full tree may carry an advisory listed in `.github/scripts/npm-audit-allowlist.json` only when no patched release exists and the package is reachable from build-time devDependencies alone; each entry names the advisory, the affected package, the reason, and a review date, and an entry past its review date fails the run until it is re-checked. An entry whose advisory no longer appears is reported as a notice so it can be removed.

Compiler warnings fail the backend build under CI, which `Directory.Build.props` enables through the same `CI` variable that sets `ContinuousIntegrationBuild`. A local build still only warns, so an unused variable in a half-finished edit does not stop work. NuGet audit warnings are excluded from that promotion: they report a newly published advisory rather than a defect in this code, and `assert-no-vulnerable-dotnet-packages.ps1` already fails the run for them one step later with the package, version, severity, and advisory listed.

Run the repository-owned checks locally with:

```bash
dotnet test --solution Lexarbor.sln --configuration Release -- --coverage --coverage-output-format cobertura

cd frontend
npm ci
npx playwright install chromium
npm run test:e2e

cd ..
python3 .github/scripts/test-build-identity.py
docker build -t lexarbor:ci .
bash .github/scripts/test-container.sh lexarbor:ci
```

The browser tests mock only the external administration API contract. Backend authentication and HTTP behavior remain covered by the .NET integration tests, while container behavior is exercised against the real published application.

## Security automation

CodeQL uses the extended security query suite for workflow, backend, and frontend code. Dependency Review runs only for pull requests and prevents newly introduced high- or critical-severity vulnerable dependencies. Trivy examines both operating-system and application packages in the final image and blocks fixable critical vulnerabilities.

Dependabot checks four ecosystems every Monday in the `Asia/Singapore` timezone and groups related updates to reduce pull-request noise. Routine version updates stay within the current major version; deliberate platform-major upgrades remain maintainer-led changes. Security updates are still generated independently. Repository vulnerability alerts and Dependabot security updates must also remain enabled in GitHub repository settings.

## Releases and container tags

Push an annotated or lightweight semantic-version tag to start a release:

```bash
git tag -a v1.2.3 -m "Lexarbor v1.2.3"
git push origin v1.2.3
```

Accepted tags are `vMAJOR.MINOR.PATCH` and optional pre-release variants such as `v1.2.3-rc.1`. The release workflow first calls the complete CI workflow. Only after it passes does the workflow:

1. build Linux AMD64 and ARM64 images;
2. publish the versioned image to `ghcr.io/<owner>/<repository>`;
3. attach OCI labels, an SBOM, maximum BuildKit provenance, and a GitHub artifact attestation;
4. create a GitHub Release with generated notes.

The tag without its `v` prefix is passed as `APP_VERSION` → MSBuild `Version` → Host `AssemblyInformationalVersion`. The prerelease suffix is preserved; the SDK's optional `+` suffix is excluded from the logged version. After checkout, `git rev-parse HEAD` supplies the complete 40-character commit as `APP_REVISION` → `BuildRevision` → same-named `AssemblyMetadata`, including the commit behind an annotated tag. `APP_CHANNEL` → `BuildChannel` → same-named metadata explicitly records `release` for a release tag. These values are read together from the running Host assembly and exposed to authorized administrators at `GET /admin/system/version` as well as written to startup logs; see [Deployment](Deployment.md).

Ordinary local .NET and Docker builds default to `0.0.0-dev`, no revision, and `development`. The fixed development placeholder is not a release version file: nothing needs to be bumped before tagging. Runtime settings cannot override this identity. Explicit local build inputs can reproduce the declared identity, so these fields do not prove image authenticity, digest, or uncommitted source contents.

Steps 1 to 3 run in `publish-container` and step 4 in `publish-release`, which depends on it. A release therefore never announces a version whose image failed to publish. Each job names the ref it accepts instead of inferring it from the trigger: both `publish-container` and `publish-release` accept only a tag. A ref added to the trigger later, or a manual dispatch, therefore cannot publish an image or create a release without being named in those conditions as well.

A stable `v1.2.3` publishes `1.2.3`, `1.2`, `1`, and `latest`. A pre-release publishes only its full pre-release version and is marked as a GitHub pre-release. No long-lived registry credential is required because publishing uses the publishing jobs' short-lived `GITHUB_TOKEN`.

GitHub may create the container package as private on its first publication. For anonymous pulls from this public repository, open the package settings once, connect it to this repository if necessary, and change its visibility to public. Package visibility is deliberately not changed by the workflow.

## Tag-only publishing

Only a `v*.*.*` tag publishes. A push or merge to `main` runs CI and nothing else: no image is built or pushed, no package is published, and no GitHub Release is created. Building an image locally is still possible, but the repository publishes no unversioned or moving image name.

The publishing jobs also test the ref themselves rather than trusting the trigger alone, so a trigger added later or a manual dispatch cannot publish without being named in those conditions as well. `publish-container` accepts only a tag, and `publish-release` carries its own `startsWith(github.ref, 'refs/tags/')` test, so a container image and a GitHub Release cannot be created from different refs.

Two properties keep the tag path from producing an unversioned or incorrectly versioned image: `validate-version` rejects anything but a semantic-version tag, and `type=raw,value=latest` carries the tag test explicitly so no non-tag ref can move `latest` onto a development build.

## Registry cleanup

`registry-cleanup.yml` runs weekly and deletes container versions that no tag reaches. It can also be dispatched manually, with a dry run and a retention period as inputs.

Untagged is not the same as unused. A multi-platform image is published as an index, and the platform manifests it points at carry no tags of their own, so the untagged versions sitting alongside a release tag are that image's own AMD64 manifest, ARM64 manifest, and attestation manifests. Deleting untagged versions, which is what a naive retention rule does, would delete the published image's parts and leave the tag resolving to an index whose children are gone.

`prune_registry_versions.py` therefore decides by reachability instead. It starts at every version carrying an ordinary tag, follows each index into its children, and keeps a `sha256-<digest>` referrer tag only while the subject it names is still reachable, so an attestation outlives its image by exactly nothing. Whatever is left over is unreferenced.

Three conditions stop the run rather than widen it, because each one would otherwise read as "nothing is reachable":

- the package reports no versions at all;
- no version carries an ordinary tag;
- a manifest cannot be read, which is not evidence that nothing points at it.

Unreferenced versions younger than the retention period, seven days by default, are held rather than deleted. A client that resolved an index moments ago may still be fetching its parts, and a publish in flight has not been tagged yet; both windows are minutes.

Deletion needs a token permitted to delete versions of this package, which is not something a token advertises. Before deleting anything the script asks about a version id that cannot exist: 404 means the request was authorized and merely found nothing, and 403 means a personal access token with `delete:packages` is required instead of `GITHUB_TOKEN`.

Run it locally against the real package without deleting:

```bash
GH_TOKEN=$(gh auth token) PACKAGE_OWNER=philfanzhou PACKAGE_NAME=Lexarbor   DRY_RUN=true python3 .github/scripts/prune_registry_versions.py
```

## Recommended repository rules

Protect `main` after the new workflows have completed once. Require these checks before merge:

- `Backend tests` (which also gates the `Private audio storage integration` job)
- `Frontend build and browser tests`
- `Container integration and vulnerability scan`
- `Review dependency changes`
- the three CodeQL language analyses

Also require pull requests, dismiss stale approvals if review is used, block force pushes and branch deletion, and keep administrators subject to the rule. These are repository settings rather than version-controlled workflow behavior.
