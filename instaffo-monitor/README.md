# Instaffo → Discord monitor

A .NET 10 application with background workers and a local **My Claimed Jobs** page. It continuously checks the **Pool** at
<https://app.instaffo.com/flexsourcer/job-pool>. Playwright for .NET signs in to
Instaffo; collection uses the authenticated, read-only `/flexsourcer/api/v1/job_pool?page=N`
endpoint used by that page. The adapter uses job UUIDs, not titles or list positions.
It saves current assignments and their exact affiliate links independently of the live pool. Optional automatic claiming fills available slots using the priorities below. Optional replacement can upgrade a lower-priority automatic claim when all five slots are occupied. Both features are **disabled by default**.

## Quick start

Install Docker with Linux-container support and Docker Compose v2. From this directory:

```powershell
Copy-Item .env.example .env
```

Edit `.env` locally:

```dotenv
DISCORD_WEBHOOK_URL=https://discord.com/api/webhooks/YOUR_ID/YOUR_TOKEN
INSTAFFO_USERNAME=your-account-email
INSTAFFO_PASSWORD='your-password'
POLL_SECONDS=20
```

Use single quotes around a password containing `$` or `#` to avoid Compose
interpolation. Then:

```sh
docker compose up -d --build
docker compose logs -f --tail=100 monitor
```

The image build restores locked dependencies, runs the tests, and publishes the
worker. The runtime image includes matching Playwright Chromium and Linux browser
dependencies. It runs as `pwuser` with `init: true`, a 1 GB shared-memory allocation,
log rotation, and `restart: unless-stopped`. The history page is exposed only on this computer at [http://localhost:8080/claimed-jobs](http://localhost:8080/claimed-jobs).

## My Claimed Jobs

Open [My Claimed Jobs](http://localhost:8080/claimed-jobs). Choose **All saved jobs**,
**Currently claimed**, or **No longer claimed**, then search by title or company.
Each result shows the title, company, source claim date, status, location, work
arrangement, and original affiliate URL. **Copy link** copies that exact value;
**Open link** opens it in a new tab. If clipboard access is denied, the app selects
the URL for manual copying. Dates use your browser's local timezone.

The UI stores its antiforgery encryption keys beside the SQLite database in
`<database path>.keys/`. In Compose, this directory uses the same persistent
`/data` volume, keeping existing browser forms valid across container replacements.
Keep that directory with database backups and restrict access like other secrets.
If your browser still has a token whose key was lost before this fix, reload the
page once to obtain a fresh token before exporting.

Every complete assignment sync imports current manual claims, including jobs
outside the automatic eligibility rules. A saved claim becomes inactive only when
a complete successful assignment sync confirms that its claim ID is absent.
Disappearance from the public pool, local expiry estimates, and failed or partial
checks never change claimed status. Saved records and original URLs are retained
indefinitely. The page reads local history and does not trigger Instaffo actions.

If Instaffo does not return an affiliate URL, the assignment is saved with **Link
pending**, and copying/opening stays disabled. Every assignment sync tries to
capture the source's verified `sourcingLink` again. The app never substitutes a
public vacancy URL, guesses a recruiter URL, or selects an ambiguous archived link.

An additive, transactional schema migration preserves existing pool history,
notification queues, and Discord rate-limit deadlines. `claimed_jobs` stores each
remote claim occurrence separately, so even a later manual reclaim cannot erase
the original saved record or link. Use a consistent SQLite backup before upgrading
an existing deployment; do not copy only the `.db` file while WAL writes are active.

## Export the job pool to Excel

On **My Claimed Jobs**, select **Export pool to Excel**. The export uses every
vacancy available at that moment. **Export status** shows progress and provides
the download when the workbook is ready. One export runs at a time and resumes
from its saved progress after a container restart.

The worker fetches public Instaffo job descriptions one at a time, at least one
second apart. When a public description is unavailable, the workbook includes the
saved pool snippet and the reason. The **ყველა მონაცემი** sheet has full details.
The **AI შეფასება** sheet uses the same job IDs and compact fields for analysis.
Both sheets include available salary amounts and the **🔴 not public** label
for nonpublic amounts.

Docker saves the finished workbook in the project's `exports/` folder, which is
mounted at `/exports`. The folder is excluded from Git and from the Docker build
context. The worker must be able to write to the mounted folder. With a native
Linux Docker host, create the folder before startup and make it writable by the
container's `pwuser`. Outside Compose, set `Monitor__ExportDirectory` to a writable
output folder. Export progress is stored next to the monitor database.

## Automatic claiming

### Multiple accounts

The monitor can coordinate an ordered list of accounts in one container. It fills
the primary account's five slots first, then the secondary account's available
slots. When both are full, it compares feasible priority improvements across both
accounts. A release and replacement claim always use the same account. Manual
claims are protected, and SAP exclusions apply to every account.

Claim history is shared for eligibility. A vacancy claimed on either account,
including one later released, is excluded from normal claiming on both. A pending
or uncertain submission pauses new account changes until reconciliation. Each
account has isolated authentication, assignments, availability, and exact affiliate
links. The UI offers an account filter and account slot counts. Discord claim
notifications identify the owning account. Pool alerts are deduplicated across
overlapping pools, and rate-limit pauses are shared.

To configure a second account, create the ignored secret files
`secrets/instaffo_secondary_username.txt` and
`secrets/instaffo_secondary_password.txt`, then use the accounts Compose overlay.
The existing primary credentials remain configured through the normal environment
variables or mounted secrets.

```sh
docker compose -f compose.yaml -f compose.secrets.yaml -f compose.accounts.yaml up -d --build
```

The overlay configures `Monitor__Accounts__0__Id=primary` and
`Monitor__Accounts__1__Id=secondary`. Their `Name` fields are display labels.
Credentials can use each account's `UsernameFile` and `PasswordFile`. Optional
`StorageStatePath` values must point to separate mounted session files. Account
IDs are stable history identifiers. The first account must use `primary`.

Account-specific read-only checks and recovery commands accept `--account`.
Omitting it selects the primary account.

```sh
docker compose run --rm --no-deps monitor --check-account --account secondary
docker compose run --rm --no-deps monitor --check-once --account primary
```

`--check-account` authenticates and reads assignments and the pool without saving
history, claiming vacancies, or sending notifications. The remote worker uses the
existing two/four-second UTC schedule, and full scans use the 20-second schedule.
Secondary pool checks run while the primary is confirmed full. Both accounts'
assignments are synchronized for routing and manual-claim exclusions. Returning a
free slot to the primary makes the next eligible claim prefer that account.

The version-four migration assigns existing records to `primary`, preserves pending
operations and links, and creates a consistent `<database>.pre-accounts.db` backup
before upgrading an existing database. An optional account `HistoryDatabasePath`
imports an older single-account database read-only into that account's history.
Imports preserve original URLs and delivery state, and repeated imports retain
the destination's current claim status. Export requests use the selected account.
Existing export URLs default to the primary account.

The default `AUTO_CLAIM_ENABLED=false` lets you verify saved assignments and the UI
without submitting claims. To enable live automatic claiming intentionally, set
this in the ignored `.env` and recreate the service:

```dotenv
AUTO_CLAIM_ENABLED=true
```

```sh
docker compose up -d --build
```

Automatic claiming considers both existing and newly appearing pool vacancies,
including jobs already saved in SQLite. A job UUID in current assignments or
saved manual/automatic claim history is excluded, including inactive claims.
Claims released before tracking began may be absent from that history.

Remote vacancies qualify in any location, geographic scope, language or category.
All arrangements exclude SAP-specialized roles identified by SAP, SAPUI5, ABAP,
Fiori, or S/4HANA (including S4HANA) in the title or source category, including
English-only roles. An incidental mention in the skills or description does not
classify a role as SAP-specialized. Hybrid and on-site vacancies qualify
when Instaffo categorizes them as Sales and lists Berlin, Munich/München, or
Frankfurt/Frankfurt am Main in Germany. Match country code `DE`, or Germany/
Deutschland when the code is missing. Use the best qualifying arrangement and
listed location for a job with multiple options.

A dedicated loop reads and validates Instaffo's
remote-only pool every two seconds by default, slowing to four seconds daily
from 23:59 UTC until 04:00 UTC. An empty or single-page remote
result needs one request. Multi-page results still verify the first page again.
The remote worker also compares eligible Sales fallbacks from the latest complete
full scan. This cache expires after two full-poll intervals (40 seconds by default)
and is invalidated after a failed or incomplete full scan. Filtered remote results
replace cached remote results. Combined claim candidates never update pool
availability.

A separate loop reads the full pool every 20 seconds, evaluates eligible claims
before bulk persistence, and updates ordinary Discord alerts and availability.
Both loops share the claim coordinator and account-operation gate. The full scan
can fetch while a remote check runs, then waits for the current decision before
changing the account or saving the pool. A failed or incomplete remote scan can
fall back to a validated full scan at most once every 20 seconds. An Instaffo rate
limit pauses both loops. The app checks current assignments before each claim and
journals every submission.

The app ranks eligible jobs by language first. Vacancies that list English
(`English` or `Englisch`) and require no other language rank first. Within each
language group, rank Sales-category roles before non-Sales roles, then remote,
hybrid, and on-site. For non-remote Sales roles, rank Berlin, then Munich, then
Frankfurt. Among otherwise equal non-Sales roles, rank AI, Developer, then other
categories. Exact ties use job UUID. A hybrid or on-site Sales role outranks a
remote non-Sales role in the same language group. An English-only remote non-Sales
role still outranks a Sales role that requires German. This same order applies
to the remote worker's combined fresh remote and valid cached Sales candidates.

Slots stay open when matching jobs run out.

The app counts **all current Instaffo assignments**, including manual claims,
against the five-slot capacity. It refreshes assignments
immediately before each sequential submission. Previously claimed job UUIDs are
excluded from normal claiming. The server remains the final
authority for a manual claim racing with a submission; a conflict causes another
assignment sync before the next candidate.

Each submission is journaled before the POST. A confirmed response saves its exact
URL and notification atomically in SQLite. A timeout, ambiguous response, or crash
leaves the attempt unresolved and blocks new claims. Read-only reconciliation can
recover an assignment that succeeded remotely even when its response was lost.
The app never automatically resubmits an uncertain request. An unresolved attempt
appears on the page immediately; if it persists for two minutes, one operational
alert is queued. Pending alerts are cancelled when reconciliation confirms success.

If an attempt remains unresolved, first verify its actual outcome on Instaffo. If
it succeeded, allow a successful sync to import it. Only if you have verified that
it **was not applied**, stop the worker and explicitly resolve its displayed ID:

```sh
docker compose stop monitor
docker compose run --rm --no-deps monitor --resolve-claim-attempt ATTEMPT_UUID --not-applied
docker compose up -d
```

The database's exclusive instance lock prevents that operator command from racing
with a running worker. Restarting alone does not clear an unresolved attempt.
`DRY_RUN=true` also prevents submissions, even if automatic claiming is enabled.

Live claim writes use the same private claim route and CSRF-header mechanism as
the web client. Tests use a simulated backend; testing does not submit live claims.
The route may change, and successful technical access does not establish platform
permission. Confirm that your FlexSourcer agreement permits automatic claiming
before enabling it.

### Optional replacement

Set `AUTO_REPLACE_ENABLED=true` in the ignored `.env` and recreate the service to
opt in. Replacement also requires `AUTO_CLAIM_ENABLED=true` and `DRY_RUN=false`.
Open slots are filled first. With all five slots occupied, the app can replace
one assignment per complete cycle. It compares the best eligible new vacancy
with the lowest-priority automatic claim that has a saved affiliate link and
current ranking data. Manual and unconfirmed claims are protected. The candidate
must be strictly better using the same language, Sales preference, arrangement, location and category
ranking as slot filling. Existing eligible pool vacancies can trigger an upgrade.
Existing automatic SAP claims have the lowest replacement priority, allowing an
eligible alternative to replace them through the same confirmed replacement flow.
Recovery skips restoration of an excluded SAP vacancy when an upgrade fails.
Among equal release targets, the newest claim
comes first, then claim ID.

The app refreshes the pool and assignments before release. Instaffo processes
release and claim separately, so the new vacancy can be taken between requests.
The app confirms the release before claiming. If the new vacancy is taken, the
app tries once to restore the original vacancy if it is still available and a
slot is free. A failed replacement has a 15-minute cooldown for that pair of
jobs. The original affiliate URL stays in **No longer claimed**. If restoration
creates a new assignment, its affiliate URL is saved separately.

If a replacement is pending, **My Claimed Jobs** shows its step and reference.
A restart resumes reconciliation from SQLite. Turning off replacement stops new
release, replacement claim, and restoration requests. If you have verified on
Instaffo that a pending release did **not** happen and the original assignment
is still held, resolve it locally:

```sh
docker compose stop monitor
docker compose run --rm --no-deps monitor --resolve-claim-replacement REPLACEMENT_UUID --not-released
docker compose up -d
```

If the original assignment is gone, let a complete sync confirm the release.
For an uncertain new claim or restoration, use the existing
`--resolve-claim-attempt` command with the displayed **attempt** reference after
verifying that submission did not succeed.

## Older claims and historical recovery

The original monitor's `jobs` and `outbox` records stored public vacancy URLs, not
recruiter-specific affiliate links. They cannot recover the exact original URL for
a claim that disappeared before claim tracking began.

The upgraded app also saves the read-only sourcing-link archive, refreshed every
15 minutes. Archived links are **not automatically classified as past claims**:
Instaffo can create sourcing links without claiming a job, and link creation dates
are not claim dates. Missing jobs and multiple links can make an old claim
unverifiable. No historical claim or claim date is fabricated from those records.

To inspect unassociated account links saved in that archive:

```sh
docker compose run --rm --no-deps monitor --recovery-report
```

This report reads the local archive only and may contain private affiliate URLs;
do not publish it. Importing an older claim would require separate, verified claim
evidence identifying its original URL and date. Keeping a URL locally does not
guarantee Instaffo will keep its destination available forever.

**First run:** every currently available vacancy has never been stored, so it
queues one red notification per job. For a pool of several hundred jobs, initial
delivery takes time. Discord rate limits pause delivery without losing the queue.

## Discord webhook

In the desired Discord server/channel, open **Edit Channel → Integrations →
Webhooks → New Webhook**, select the channel, and copy its webhook URL. Your account
needs permission to manage webhooks. Use an ordinary text channel. For a forum
thread, include an existing `thread_id` query parameter in the URL.

The worker posts a single embed per event and uses `wait=true` to request Discord's
message ID before marking an event delivered. Mentions are disabled. Empty source
fields are omitted; long fields are shortened to fit Discord's embed limits.
Vacancy and claim alerts show the salary amount when available. If Instaffo
marks it private, the field includes **🔴 not public**.

## Mounted secrets (alternative to credentials in `.env`)

Create `secrets/` and place the values in these files, one value per file:

```text
secrets/instaffo_username.txt
secrets/instaffo_password.txt
secrets/discord_webhook.txt
```

Trailing CR/LF is removed, but other password characters are preserved. Restrict
file permissions to the account running Docker. These files, `.env`, local Compose
overrides, database files, and authenticated browser state are ignored by Git and
excluded from the Docker build context.

Use either of these approaches:

```sh
docker compose -f compose.yaml -f compose.secrets.yaml up -d --build
```

Or copy `compose.secrets.yaml` to the ignored `compose.override.yaml`, which Compose
loads automatically, and use the usual command:

```sh
docker compose up -d --build
```

The optional secret overlay clears credential environment values and mounts Docker
secrets read-only. The worker supports `Monitor__UsernameFile`,
`Monitor__PasswordFile`, and `Monitor__WebhookUrlFile`; a configured file takes
precedence over its environment value. Never add real credentials or session files
to source control. Local Compose secrets are mounted files, not an encrypted secret
vault. Keep their host files private.

## Authentication and MFA

Username/password sign-in is supported and was checked against the site's current
login form. A browser context stays alive between checks, so the worker does not
sign in every 20 seconds. A 401, 403, redirect, malformed response, network failure,
or timeout discards the failed context. A later check creates a fresh one and signs
in again. Authentication failures use a longer backoff; they do not alter job
availability or erase notification history.

For MFA/SSO or a manually authenticated session, capture Playwright storage state
on a desktop with the .NET 10 SDK and PowerShell installed:

```powershell
dotnet build
pwsh src/Instaffo.Monitor/bin/Debug/net10.0/playwright.ps1 install chromium
$env:Monitor__StorageStatePath = "$PWD/state/storage-state.json"
dotnet src/Instaffo.Monitor/bin/Debug/net10.0/Instaffo.Monitor.dll --login
Remove-Item Env:Monitor__StorageStatePath
```

Complete login in the opened browser, then press Enter in the terminal. The command
checks that the pool is accessible before saving cookies/local storage/IndexedDB.
The worker does not bypass MFA, CAPTCHA, or additional access restrictions.

Set this in `.env`:

```dotenv
INSTAFFO_STORAGE_STATE_PATH=/state/storage-state.json
```

Compose mounts `./state` at `/state` read-only. The file must be readable by the
container user. If no username/password is configured, replace expired state by
running `--login` again, then restart the worker. Credentials can also be configured
as a fallback. The worker does not overwrite the mounted state file. Treat storage
state as a password; it grants authenticated account access.

For a storage-state-only setup, omit the username/password environment variables
and use the webhook environment variable, rather than the three-secret overlay.

## Configuration

Environment variables use the .NET configuration separator `__`. The Compose
variables in `.env.example` map to the following settings:

| Worker setting | Compose `.env` variable | Default |
|---|---|---|
| `Monitor__WebhookUrl` | `DISCORD_WEBHOOK_URL` | required unless dry run |
| `Monitor__Username` | `INSTAFFO_USERNAME` | optional with valid state |
| `Monitor__Password` | `INSTAFFO_PASSWORD` | optional with valid state |
| `Monitor__StorageStatePath` | `INSTAFFO_STORAGE_STATE_PATH` | none |
| `Monitor__PollSeconds` | `POLL_SECONDS` | `20` |
| `Monitor__RemotePollSeconds` | `REMOTE_POLL_SECONDS` | `2` |
| `Monitor__RemoteNightPollSeconds` | `REMOTE_NIGHT_POLL_SECONDS` | `4` |
| `Monitor__DatabasePath` | `DATABASE_PATH` | `/data/jobs.db` |
| `Monitor__CheckTimeoutSeconds` | `CHECK_TIMEOUT_SECONDS` | `180` |
| `Monitor__MaxPages` | `MAX_PAGES` | `100` |
| `Monitor__DryRun` | `DRY_RUN` | `false` |
| `Monitor__AutoClaimEnabled` | `AUTO_CLAIM_ENABLED` | `false` |
| `Monitor__AutoReplaceEnabled` | `AUTO_REPLACE_ENABLED` | `false` |
| HTTP UI port | `UI_PORT` | `8080`, bound to `127.0.0.1` only |

`Monitor__MaxBackoffSeconds` defaults to 900 and can be added to the Compose
environment block. A server-provided Retry-After may extend that delay.
`Monitor__BrowserExecutablePath` optionally selects an installed desktop Chromium
executable for local development. Container execution uses the bundled browser.

Polling is sequential. Checks normally start 20 seconds apart. If a check takes
longer, it finishes before the next starts; the worker does not overlap checks or
issue catch-up bursts. Failed checks use exponential backoff and honor source
Retry-After. Discord has an independent delivery loop and persistent retry state.

## Classification and persistence

SQLite is stored in the named `monitor-data` volume at `/data/jobs.db`, with WAL,
foreign keys, busy timeout, and full synchronization. Restarting or rebuilding the
container retains this volume. `docker compose down` retains it too. Removing the
volume intentionally discards history and makes all jobs new on the next run.
Use one worker replica per database and a local Docker volume, not an NFS share.
A process-level file lock prevents a second worker using the same local database.

| Observation | Result |
|---|---|
| UUID has never been stored | 🔴 New job; insert and queue one event |
| Available UUID with identical normalized fields | Update last-seen only |
| Existing UUID with material changes | 🟡 Previously seen job; queue changed revision |
| UUID absent from a complete scan | Mark unavailable; retain history; no removal notification |
| Unavailable UUID is seen again | 🟡 Previously seen job; queue reappearance revision |
| Failed, partial, malformed, or inconsistent scan | No database changes |

The content fingerprint includes title, company, location, arrangement, salary,
experience, skills, languages, source description snippet, requirements, and salary
visibility. Array order and whitespace are normalized. Tracking URLs, first/last
seen times, logos, and transient UI badges do not cause notifications. Source UUIDs
survive title and slug changes. There is no inferred salary period, language level,
experience requirement, or missing job detail.

A complete check validates every page's metadata, expected page length, contiguous
page numbers, total results, unique UUIDs, and a first-page recheck at the end.
Schema changes fail closed. The server does not expose a transactional snapshot;
these guards reject detectable concurrent pool changes, but cannot prove a globally
atomic view of every page. An incomplete check is retried with history intact.

`jobs` stores current details, first/last-seen UTC times, availability, revision,
notification status, and last delivery time. `outbox` stores immutable event details,
attempts, next retry, last error code, sent time, and Discord message ID. Job changes
and outbox inserts commit in one transaction; `(job_id, revision)` is unique. Pending
events survive restarts. Per-job event order is maintained and concurrent delivery
passes are guarded. A Discord rate-limit deadline also survives restarts.

Delivery is **at least once**. Unchanged polls and confirmed sends are deduplicated.
Discord webhooks have no idempotency key: if Discord accepts a message but the
response is lost, or the process crashes before SQLite records the acknowledgment,
a retry can duplicate that message. The event ID in the footer helps identify this
case. Claiming strict exactly-once delivery across Discord and SQLite would be false.

## Checks and operations

Read-only pool check, without writing SQLite, claiming jobs, or sending Discord messages:

```sh
docker compose run --rm --no-deps monitor --check-once
```

Dry run: set `DRY_RUN=true` before starting the service. This **does write pool and claim
history and queue events**, but disables claim submissions and leaves delivery paused. Setting it back to false
delivers the pending queue. Use `--check-once` for a check with no persisted effects.

Run the tests locally:

```sh
dotnet test
```

Tests cover new/unchanged/changed/reappeared classification, deduplication,
transaction validation, persisted retries, delivery acknowledgments, concurrent
dispatch, Discord payload bounds/429 responses, UUID identity, optional source
fields, schema drift, pagination completeness, and pool changes during a scan.
The normal Docker build runs the server and database tests on Linux. To also run
Chromium tests against the simulated Instaffo backend, including the exact-link
clipboard acceptance scenario and mobile layout checks:

```sh
docker build --target browser-tests -t instaffo-monitor:claim-tests .
```

That target runs the complete suite with no browser tests skipped and never uses
your account credentials or Discord webhook.

### HTTP 429 history

The running monitor saves HTTP 429 responses from Instaffo and Discord in the
`rate_limit_events` table in the same mounted SQLite database. Each row contains
the UTC receipt time, service, operation, status, rate-limit response headers,
chosen retry delay in seconds and whether it used the default delay. Discord's
numeric `retry_after` and `global` flag are stored when available. The retry
delay column describes the individual response. An existing shared cooldown can
keep the worker waiting longer. Locally skipped requests create no rows.

Query recent events using a read-only connection to the monitor database.

```sql
SELECT observed_at_utc, service, operation, http_status, retry_delay_seconds,
       used_fallback, response_headers_json, body_retry_after_seconds, discord_global
FROM rate_limit_events ORDER BY observed_at_utc DESC, id DESC LIMIT 25;
```

The table is created when the updated monitor starts. Request URLs, webhook tokens,
cookies, and raw response bodies are excluded. If SQLite cannot save an observation,
the worker logs a warning and still applies its normal retry handling.

Routine logs contain UTC timestamps, counts, event IDs, safe error codes, and retry
delays. They exclude credentials, webhook URLs, API bodies, and browser session
data. For `session_expired_or_access_denied`, verify account access or refresh the
mounted session. For `invalid_pool_json_or_schema`, inspect whether Instaffo has
changed its private web API before updating the parser. A failed extraction never
falls back to treating an empty page as a complete pool.

Stop gracefully with:

```sh
docker compose stop
```

The worker observes cancellation, closes its browser context, stops retry loops,
and leaves unsent events pending. Docker waits up to 45 seconds before forcing a
stop. No secrets are baked into the image or supplied as build arguments.

References: [Playwright .NET Docker](https://playwright.dev/dotnet/docs/docker),
[Playwright authentication](https://playwright.dev/dotnet/docs/auth),
[Discord webhook execution](https://docs.discord.com/developers/resources/webhook#execute-webhook),
[Discord rate limits](https://docs.discord.com/developers/topics/rate-limits).
