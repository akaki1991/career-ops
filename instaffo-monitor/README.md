# Instaffo → Discord monitor

A .NET 10 Worker Service that continuously checks the **Pool** at
<https://app.instaffo.com/flexsourcer/job-pool>. Playwright for .NET signs in to
Instaffo; collection uses the authenticated, read-only `/flexsourcer/api/v1/job_pool?page=N`
endpoint used by that page. The adapter uses job UUIDs, not titles or list positions.
It never claims jobs or creates sourcing links.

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
log rotation, and `restart: unless-stopped`. No inbound ports are needed.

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
Salary figures marked private by the source retain that label in the embed.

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
| `Monitor__DatabasePath` | `DATABASE_PATH` | `/data/jobs.db` |
| `Monitor__CheckTimeoutSeconds` | `CHECK_TIMEOUT_SECONDS` | `180` |
| `Monitor__MaxPages` | `MAX_PAGES` | `100` |
| `Monitor__DryRun` | `DRY_RUN` | `false` |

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

Read-only end-to-end check, without writing SQLite or sending Discord messages:

```sh
docker compose run --rm --no-deps monitor --check-once
```

Dry run: set `DRY_RUN=true` before starting the service. This **does write job
history and queue events**, but leaves delivery paused. Setting it back to false
delivers the pending queue. Use `--check-once` for a check with no persisted effects.

Run the tests locally:

```sh
dotnet test
```

Tests cover new/unchanged/changed/reappeared classification, deduplication,
transaction validation, persisted retries, delivery acknowledgments, concurrent
dispatch, Discord payload bounds/429 responses, UUID identity, optional source
fields, schema drift, pagination completeness, and pool changes during a scan.
All tests also run in the Docker build on Linux.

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
