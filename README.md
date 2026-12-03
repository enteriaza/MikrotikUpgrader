# MikrotikUpgrader

.NET 10 worker that upgrades MikroTik RouterOS devices from CSV-driven schedules. It combines:

- CSV ingestion with validation, Accepted-path registration, and in-memory scheduling
- Bounded concurrent RouterOS API workers (tik4net) with connection/authentication retries
- A two-stage upgrade path: fixed **RouterOS 6.49.23** stepping when required, then a dynamic **RouterOS 7** target from `FirmwareFiles/mikrotik/version`
- Mandatory pre-upgrade backup, package fetch via Kestrel-served firmware, reboot/verify, OSPF handling, and in-place CSV result columns
- Windows and Linux **Native AOT** publishing via `tools/Publish-Release.ps1`

**Hardware verification status:** one controlled live upgrade of test router `198.18.0.83` (`mipsbe` / hEX PoE / `960PGS`) from **6.49.19 → 6.49.23** completed successfully on an earlier v6 milestone (historical lab evidence; stepping target is now also 6.49.23). That proves the v6 fetch/reboot path on that architecture; it does **not** prove fleet-wide production readiness for every board, architecture, optional-package combination, or RouterOS 7 transition.

**Out of scope:** multi-instance orchestration, and durable job persistence / automatic crash recovery. RouterBOARD (RouterBOOT) upgrade via `/system/routerboard/upgrade` **is** in scope when post–RouterOS-7 assessment requires it (see upgrade lifecycle below).

**Deployment model:** a single application instance. All job and scheduling state is in memory only. A restart discards in-memory state; retained CSV files under `Accepted/` / `Completed/` are the operator-controlled source for manual re-import (which may repeat work).

Detailed topics live under [`docs/`](docs/). Start with [architecture](docs/architecture.md), [CSV import](docs/csv-import.md), and [build and release](docs/build-and-release.md).

## Repository layout

```text
MikrotikUpgrader/
├── FirmwareFiles/                   # Source packages + v7 target file; copied into build/publish output
│   └── mikrotik/
│       ├── version                  # Plain-text RouterOS 7 target (e.g. 7.23.8)
│       └── *.npk
├── docs/                            # Detailed operational and design documentation
├── tools/Publish-Release.ps1        # Native AOT win-x64 / linux-x64 release script
├── src/MikrotikWorker/              # Production worker (Web SDK host + AOT RIDs)
└── tests/MikrotikWorker.Tests/      # Non-live unit/integration tests (live categories filtered by default)
```

## Runtime layout (beside binaries)

```text
MikrotikWorker/
├── MikrotikWorker.exe
├── appsettings.json
├── FirmwareFiles/
│   └── mikrotik/
│       ├── version                  # Authoritative RouterOS 7 target
│       └── *.npk
├── Backups/                         # Pre-upgrade .rsc / .backup / manifests (not served)
├── Logs/
│   ├── application-YYYYMMDD.log     # Central Serilog application log
│   └── Devices/                     # Per-device mirrored job logs
└── ScheduledJobs/
    ├── *.csv                        # Incoming drop folder
    ├── Processing/
    ├── Accepted/
    ├── Completed/
    └── Rejected/
```

Relative paths resolve from `AppContext.BaseDirectory` (not the process working directory).

## ScheduledJobs CSV

Create a CSV in Microsoft Excel and save it into `ScheduledJobs` (Incoming).

Required columns (case-insensitive, any order):

| Column | Description |
|---|---|
| `datestart` | When jobs become eligible |
| `datestop` | When jobs must stop starting |
| `routername` | Router identity/name |
| `routerip` | IPv4 or IPv6 address (not a hostname) |

These four columns are the **only** supported **input** columns. Every eligible device is upgraded automatically — there is no per-job mode or stage cap. A CSV that still contains the removed `executionmode` column (any letter case) is **rejected** with a validation error; delete the column and re-submit.

After acceptance the worker may append application-owned **result** columns on the same Accepted file (ignored on re-import):

| Column | Written when |
|---|---|
| `UpgradeStarted` | Connect/preflight/policy gates passed; immediately before mutation work |
| `UpgradeCompleted` | Job reaches a terminal scheduler outcome |
| `Result` | Same terminal write (`Success`, `Failed - Connection`, `Cancelled`, …) |

Rows that were **never scheduled** (incomplete activation after cancel) keep blank result fields — no fabricated execution result.

Example input (also available as [`samples/scheduled-jobs-sample.csv`](samples/scheduled-jobs-sample.csv)):

```csv
datestart,datestop,routername,routerip
01/12/2026 08:00:00,02/12/2026 18:00:00,CORE-01,192.168.1.1
01/12/2026 08:00:00,02/12/2026 18:00:00,CORE-02,192.168.1.2
```

See [docs/csv-import.md](docs/csv-import.md) for activation finalization, path registration, and cancel semantics.

#### Automatic upgrade path

The worker always picks the path from the device's current RouterOS version. Nothing in the CSV changes it:

| Current RouterOS | Path |
|---|---|
| 6.x older than `6.49.23` | Step to `6.49.23`, verify, then upgrade to the configured RouterOS 7 target |
| 6.x at or above `6.49.23` | Upgrade directly to the configured RouterOS 7 target |
| 7.x older than the target | Upgrade directly to the target |
| 7.x equal to the target | Nothing to upgrade → `AlreadyUpToDate` (OSPF reconciliation and RouterBOARD check still run) |
| 7.x newer than the target | Never downgrades → `Blocked` |
| Unsupported major version / unreadable version | `Blocked` with the reason |

After the package stage the worker reconciles OSPF (mandatory **OSPFv3 removal**, OSPFv2 target instance `default-v2`, Loopback `/32` in `10.0.0.0/8` as literal router-id), takes a backup before OSPF mutation, and checks RouterBOARD firmware. The RouterOS 7 target comes from `FirmwareFiles/mikrotik/version`. OSPF discovery uses intentional fleet address-plan conventions (management `10.0.0.0/8`, backhaul `/30`/PTP/cost `10`); the migrator is not address-plan-independent. Details: [docs/backup-and-ospf.md](docs/backup-and-ospf.md).

Excel CSV exports depend on regional settings. Configure the application culture to match the exported date representation.

### Culture / timezone

```json
{
  "Csv": {
    "Culture": "en-ZA",
    "TimeZoneId": "Africa/Johannesburg",
    "DateTimeFormats": [
      "dd/MM/yyyy HH:mm:ss",
      "dd/MM/yyyy HH:mm",
      "d/M/yyyy H:mm:ss",
      "d/M/yyyy H:mm",
      "yyyy/MM/dd HH:mm:ss",
      "yyyy/MM/dd HH:mm"
    ]
  }
}
```

- Dates are parsed with `DateTime.TryParseExact` using the configured culture and formats.
- Timezone-naive values are interpreted in `TimeZoneId`, then stored/compared as **UTC**.
- Ambiguous daylight-saving local times use the earlier (standard) offset; invalid DST gaps are rejected.

### Validation rules

- Required headers present
- The removed `executionmode` header is rejected (`ExecutionMode is no longer supported`)
- Non-empty required values
- Valid IPv4/IPv6 literals only
- `datestop` later than `datestart` (invalid window rejected)
- Maintenance window vs submission time (`DateStartUtc` inclusive, `DateStopUtc` exclusive, matching the scheduler):
  - Future window (`datestart` after now): accepted; jobs wait until start
  - Active window (`datestart` ≤ now &lt; `datestop`): accepted; jobs are eligible immediately
  - Expired window (`datestop` ≤ now): rejected
- Identical scheduling window on every row of a file
- Configurable max file size, max record count, and max retained validation error details

Invalid files are moved to `Rejected/` with a sibling `*.error.txt` report (total error count included; excess details may be omitted).

### File lifecycle

```text
Incoming CSV
  → wait until file is ready (exclusive open + stable size)
  → Processing/
  → validate entire file
      → Rejected/ (+ error report)
      → RegisterImport → move to Accepted → register actual Accepted path
      → ScheduleAsync each row (path must already be registered)
      → FinalizeImportActivation
          → when every *scheduled* job is terminal:
                full activation → Completed/
                incomplete activation (cancel mid-schedule) → leave Accepted/ for manual re-import
```

Jobs cannot dispatch until the Accepted CSV path is registered for that `ImportId`. Cancellation after Accepted but before all rows are scheduled reconciles outstanding work so imports are not tracked forever; see [docs/csv-import.md](docs/csv-import.md) and [docs/scheduler.md](docs/scheduler.md).

Terminal outcomes:

- **Succeeded** — the device was upgraded and verified on the configured RouterOS 7 target (including any applicable OSPF migration and RouterBOARD step)
- **AlreadyUpToDate** — the device already ran the RouterOS 7 target and was verified; no package upgrade was needed (success-like)
- **Failed** — credential resolution, connect, disconnect, backup, upgrade, verification or OSPF step failed; also used when `FirmwareUpgrade:Enabled=false` (upgrade administratively disabled) or when no upgrade was attempted
- **Blocked** — a prerequisite or policy prevented the upgrade (assessment blocked, outside window, unsupported/unparseable version, RouterOS 7 target file unavailable, device newer than target — no downgrade). The device was **not** upgraded
- **Skipped** — reserved for documented non-upgrade cases; never used for disabled upgrades
- **Expired** — window ended before execution (`DateStopUtc` exclusive)
- **Cancelled** — abort/shutdown cancelled or interrupted the job

Only **Succeeded** and **AlreadyUpToDate** mean the device is on the target. `Completed` (the file moved to `Completed/`) means all associated in-memory jobs are terminal, **not** that routers were upgraded — check the per-job outcome in the logs.

### Scheduler vs execution workers

| Component | Responsibility |
|---|---|
| `InMemoryJobScheduler` | Future/expired decisions, dispatch eligible jobs, capacity, import batch completion |
| `RouterJobExecutionService` | Bounded connect/disconnect workers (`MaxConcurrentRouterJobs`) |

Eligible jobs are handed off on a bounded channel (sized to `MaximumPendingJobs`). Workers recheck the UTC window immediately before connecting. Future jobs never block eligible ones. Occupied workers never block the scheduler loop.

### Concurrency

```json
"MaxConcurrentRouterJobs": 12
```

Default and **minimum** is **12**. Raise only after considering CPU, memory, socket limits, and router latency. There is no auto-scaling in this milestone.

### Shared RouterOS API credentials

All routers share the same list of credential sets from `appsettings.json`, resolved at execution time by `AppSettingsRouterCredentialResolver` (`IRouterCredentialResolver`). Each job tries the sets in configured order: if the router refuses a login, the next set is tried. If every set is refused, the job logs the authentication failure and enters the authentication retry loop (`JobRetry:AuthenticationRetryDelay`); the next retry starts again from the first set. A connection/transport failure does not move on to the next set — it goes straight to the connection retry. CSV files supply only router addresses (`routerip`) — never credentials. There is no per-router credential store and no required secrets-manager integration in this milestone.

```json
{
  "Mikrotik": {
    "Enabled": false,
    "Credentials": [
      { "Username": "your-router-username", "Password": "your-router-password" },
      { "Username": "fallback-username", "Password": "fallback-password" }
    ],
    "Port": 8728,
    "ConnectionTimeout": "00:00:10",
    "ReconnectInterval": "00:00:30"
  }
}
```

| Setting | Role |
|---|---|
| `Enabled` | When `false`, jobs fail closed without opening API connections. When `true`, at least one complete credential set is required at startup. |
| `Credentials` | Ordered array of `{ Username, Password }` RouterOS API accounts tried for every scheduled router |
| `Port` | Default RouterOS API TCP port (8728) |
| `ConnectionTimeout` | TCP connect + login handshake timeout |

Set real credentials only on the deployment host. Keep placeholders in the repository copy of `appsettings.json` — do not commit production passwords.

The shared account must be allowed to open the RouterOS API (port 8728) and SFTP (port 22 by default) from the worker host. `FirmwareUpgrade:Enabled` defaults to `true` in the shipped `appsettings.json`, so eligible devices continue through the automatic backup → fetch → reboot → verify workflow. Setting it to `false` is an explicit administrative kill-switch: no firmware is fetched or installed, the log states that upgrades are administratively disabled, and every job ends as **Failed** (never Succeeded).

#### Optional OSPF static summary redistribution

Root setting (independent of `FirmwareUpgrade:Enabled` / `MikroTik:Enabled`):

| Setting | Default | Role |
|---|---|---|
| `RedistributeSummaryviaStatics` | shipped `appsettings.json`: **`true`**; options property default if the key is omitted: **`false`** | When `true`, after successful OSPF migration verification and **before** RouterBOARD firmware upgrade, install distance-250 blackhole statics for each plan area-range prefix, reconcile filter chain `ospf-v2-out`, then enable `redistribute=static` on the live OSPFv2 instance with that outbound chain. When `false`, the stage is skipped and performs no route/filter/redistribute mutations. |

This stage does **not** change the earlier OSPF migration’s deliberate routing-filter removal. Filters for this workaround are created only in this optional stage. Configuration verification is performed; Type-5 external LSA content is not independently inspected, and the workaround must not be described as producing Type-3 area-range summaries.

Local overrides (gitignored): place `appsettings.Development.local.json` beside the appsettings files with real credentials for development/live testing. Do not commit that file.

### Firmware compatibility assessment

**Fixed v6 stepping version:** `6.49.23` (code constant `RouterOsUpgradeVersions.V6SteppingVersionText`). It is **not** configured in `appsettings.json`.

**Dynamic RouterOS 7 target:** read from `{FirmwareFiles}/mikrotik/version` (resolved under `AppContext.BaseDirectory`). Example contents: a single line `7.23.8`. Versions are parsed numerically; channel suffixes such as `(long-term)`, `rc`, and `beta` are recognised and ignored for comparison.

| Detected version | Assessment / upgrade behaviour |
|---|---|
| RouterOS 6 older than 6.49.23 | Step to 6.49.23 first, then continue to the validated v7 target when eligible |
| RouterOS 6 equal to 6.49.23 | Skip v6 stepping; proceed directly to v7 when eligible |
| RouterOS 6 newer than 6.49.23 | Skip v6 stepping; **never downgrade** to 6.49.23; proceed directly to v7 when eligible |
| RouterOS 7 older than version-file target | Upgrade directly to the validated v7 target when eligible |
| RouterOS 7 equal to target | No upgrade required |
| RouterOS 7 newer than target | Never downgrade |
| Unparseable / missing package / arch mismatch / no validated v7 target when required | `Blocked` |

Removed configuration keys (do not restore them):

- `FirmwareAssessment:TargetRouterOsVersion`
- `FirmwareUpgrade:TargetRouterOsVersion`
- `FirmwareUpgrade:SecondStageTargetRouterOsVersion`

#### Changing the RouterOS 7 target

1. Edit `FirmwareFiles/mikrotik/version` so it contains exactly one valid RouterOS 7+ version (whitespace trimmed).
2. The host watches the file (`FileSystemWatcher` with debounce/retry). A valid change is applied to **subsequently started** jobs without restarting the application.
3. Running jobs keep the immutable target snapshot captured when they started.
4. Invalid updates (empty, malformed, extra content, non-v7) are rejected; the last successfully validated target remains active.
5. If the file is deleted after a successful load, the last known good target is kept. If no valid target has ever been loaded, RouterOS 7 upgrades do not start (`TargetUnavailable`).

#### Device identity policy

Standard identity: `[ACE|AP|BR|DCL]dd.POPddd.ddd.sss`. Classification is logged for diagnostics. **All device types — including ACE and BR — are eligible for the configured RouterOS 7 target.** Identity retrieval failure must not interrupt the workflow and must not produce a manual-review outcome.

**Package selection** is **target-release driven**. The on-disk catalogue for the stage version/architecture decides what must be installed. Source inventory is diagnostic input (layout and independent candidates), not a mandatory “install everything that was on the source” checklist. Packages discontinued or not distributed for the target architecture are reported and skipped; missing or ambiguous **required target core** packages fail closed.

Supported installation layouts:

| Layout | Target core | Notes |
|---|---|---|
| Combined | `routeros` / `routeros-{arch}` | Bundled components (`bundle=<main>`) are not fetched separately |
| Individual | `system` when the target ships it | No combined `routeros` required solely because the catalogue also has one |
| v6 → v7 | May move from `system` to architecture-matched `routeros` | When `system` is not distributed for the v7 target |

Additional rules:

- Independently installed optionals (`bundle` empty) resolve to `{name}-{version}-{arch}.npk` when still distributed for the target
- Exact package identity + architecture + version required; ambiguous duplicates fail closed
- A stage never mixes RouterOS 6 and RouterOS 7 packages
- Details: [docs/firmware.md](docs/firmware.md)

RouterBOARD (RouterBOOT) current vs upgrade firmware is collected and logged around the upgrade path. After RouterOS 7 package verification (and optional static redistribution), `RouterboardFirmwareUpgradeService` assesses whether RouterBOOT must advance. When assessment returns **UpgradeRequired**, `MikrotikApiClient.UpgradeRouterboardAsync` issues exactly one `/system/routerboard/upgrade`, then reboots and reconnects (using `FirmwareUpgrade:ReconnectInterval` / `RebootTimeout`) until `current-firmware` matches the expected upgrade-firmware value (or the stage fails). Compatibility **assessment** alone does not issue that command; only the dedicated RouterBOARD stage does.

#### Installed-package catalogue compatibility audit (non-live)

Before enabling fleet upgrades, operators can evaluate whether the on-disk catalogue can satisfy **synthetic fixture inventories** (and, later, captured inventories) without uploading packages or rebooting:

```powershell
dotnet run --project src/MikrotikWorker -- --audit-package-compatibility --output Reports/PackageCompatibility
```

Reports (CSV + JSON): catalogue coverage per architecture for fixed **6.49.23** and the dynamic v7 target, plus per-fixture stage results. Fixtures are labelled `SyntheticFixture` and are not live router observations. ACE/BR/AP/DCL/Unknown are all assessed for RouterOS 7 package compatibility. The audit reuses the production package resolver (`bundle` remains authoritative for bundled vs independent packages).

#### Live read-only fleet package compatibility audit

Explicitly authorised inventory collection from real routers. **Read-only only** — no firmware upload, backup, fetch, reboot, package change, or configuration modification.

**Dual gate (both required before any connection):**

1. CLI: `--audit-package-compatibility-live`
2. Config: `LivePackageCompatibilityAudit:Enabled=true` (default `false`)

Credentials alone never authorise live audit. The shared `Mikrotik:Credentials` sets are used (tried in order while a router refuses login); the input CSV must not contain credential columns.

```powershell
dotnet run --project src/MikrotikWorker -- `
  --audit-package-compatibility-live `
  --input path\to\routers.csv `
  --output Reports/LivePackageCompatibility
```

Input CSV columns (case-insensitive, order-independent):

| Column | Required | Notes |
|---|---|---|
| `routerip` | Yes | IPv4/IPv6 only (no hostnames) |
| `routername` | No | Display name in reports |

Defaults: `MaxConcurrentConnections=5`; per-router timeout falls back to `Mikrotik:ConnectionTimeout`. RouterOS commands used: `/system/identity/print`, `/system/resource/print`, `/system/package/print`, and optionally `/system/routerboard/print`. Timestamped CSV/JSON reports are written locally (not served by Kestrel). The live audit uses a dedicated minimal host (no upgrade scheduler, backup, fetch, or reboot services). Fleet completion is based on whether every valid router reached a natural terminal result — a `TotalAuditTimeout` that fires after successful completion cannot retroactively mark the run cancelled. The live audit never upgrades anything regardless of `FirmwareUpgrade:Enabled`.

#### Live read-only OSPF fleet pre-flight

Reports, per router, what the upgrade's OSPF gate would decide, without changing anything. It uses the same dual gate, credentials, input CSV and concurrency settings as the package audit:

1. CLI: `--audit-ospf-preflight-live`
2. Config: `LivePackageCompatibilityAudit:Enabled=true`

```powershell
dotnet run --project src/MikrotikWorker -- `
  --audit-ospf-preflight-live `
  --csv path\to\scheduled-jobs.csv `
  --output Reports/OspfPreflight
```

Use `--csv` to check a ScheduledJobs CSV before you drop it into the `ScheduledJobs` Incoming folder. Only `routerip` and `routername` are read. `datestart`/`datestop` are ignored, so an expired or future window makes no difference, and so are any result columns. The file is opened read-only and is never moved or modified. A plain router list (`routerip`, optional `routername`) can be given with `--input` instead; pass one or the other, not both.

Per router it reads identity and version, then runs the OSPF usage check. OSPF counts as in use when there are active neighbours (any state other than Down) or LSAs originated by another router. When OSPF is in use, the pre-flight also captures the OSPF configuration and builds the migration plan in memory; nothing is persisted or applied. Every command goes through a guard that refuses anything other than a plain `/print` and refuses the `file`, `follow`, `follow-only` and `interval` parameters.

`ospf-preflight-<timestamp>.csv` has one row per input row. The `Disposition` column holds one of the following values:

- `UpgradeWithoutMigration`: OSPF is not in use. The `Warnings` column shows `UnusedOspfConfig` when enabled OSPF entries exist anyway.
- `UpgradeWithMigration`: OSPF is in use and the plan validates. The `Warnings` column flags the planner's automatic fixes, and the matching notes are in `Detail`: `NonPtpBackhaul` (a broadcast/ptmp backhaul kept on its type), `LoopbackMovedToBackbone`, `SiteMatcherCarved` and `SiteAreaRenumbered`. See [docs/backup-and-ospf.md](docs/backup-and-ospf.md#fleet-remediation).
- `BlockedPlanInvalid`, `BlockedCaptureFailed` or `BlockedDetectionFailed`: RouterOS 7 would not be attempted. Planner failure codes are in `FailureCodes`.
- `Unreachable`, `SkippedInput` or `Cancelled`.

`ospf-preflight-<timestamp>-summary.csv` counts routers per disposition, failure code and warning.

For each `BlockedPlanInvalid` router, `ospf-preflight-<timestamp>-blocked/<row>-<identity>.txt` holds the planner errors and the captured OSPF instances, areas, networks or templates, interfaces, addresses and neighbours (no authentication fields).

### Automated two-stage upgrade

`FirmwareUpgrade:Enabled` is `true` by default (administrative kill-switch: `false` makes every job end `Failed` with an "administratively disabled" log entry). Set `AdvertisedBaseUrl` to an HTTP URL **reachable from routers** (not localhost), ending in `/firmware_files`. Place matching architecture packages for **6.49.23** and for the version-file RouterOS 7 target under `FirmwareFiles`.

**Live proof (single test router, earlier milestone):** `198.18.0.83` was upgraded 6.49.19 → 6.49.23 using only `routeros-mipsbe-6.49.23.npk` (verified immediately post-reconnect). Evidence is retained under local `OperationalEvidence/` (gitignored).

High-level sequence for an eligible device older than 6.49.23:

1. Inventory installed packages (`/system/package/print`, including `bundle`)
2. **Mandatory pre-upgrade backup** for the v6 stepping stage (blocking)
3. Resolve/fetch/stage **6.49.23** packages only; reboot; verify exact 6.49.23
4. Classify identity (informational; ACE/BR/AP/DCL/Unknown are all eligible for RouterOS 7)
5. Capture/validate OSPF migration plan (fail-closed); backup again; resolve packages for the **job’s immutable v7 snapshot**; fetch/stage; reboot; verify exact target + package inventory; apply and verify OSPF; RouterBOARD stage per policy

The worker never stops at the v6 stage: a device that verifies on 6.49.23 always continues to RouterOS 7. If the RouterOS 7 target file is unavailable after stepping, the job ends `Blocked` (`CompletedStage=v6-stepping`), never `Succeeded`. `CompletedStage` (`none`, `v6-stepping`, `routeros7`, `ospf-migration`, `routerboard-firmware`) is internal progress tracking only.

Devices already on 6.49.23 or newer RouterOS 6 skip steps 2–3 and never receive 6.49.23 packages. Devices already on RouterOS 7 never receive RouterOS 6 packages.

Backup failure, remote cleanup failure, missing/permanent package errors, or verification mismatches stop that device — no fetch/reboot after a failed backup/cleanup. **Transient** firmware download / `/tool/fetch` interruptions are requeued by the scheduler (shared Connection retry budget); incomplete package sets never reboot. There is no automatic rollback or durable crash recovery: if the worker stops mid-upgrade, inspect the device and re-import the CSV manually.

#### Manual recovery (no persistent job store)

1. Preserve central `Backups/` artefacts and `Logs/Devices/` for the router.
2. Determine whether the device rebooted and which RouterOS version is running.
3. If packages remain staged but the version is unchanged, decide manually whether to reboot once.
4. If the upgrade failed mid-fetch, remove any partial/stale `.npk` files left on the router before retrying.
5. Re-import the CSV only after the operator accepts possible repeat work.

Backups may contain secrets. They are stored under `Backups/` (not under `FirmwareFiles`, not served by Kestrel, not published). Protect the directory with filesystem ACLs. Successful job backups are never auto-deleted from central storage.

#### Windows Firewall / Kestrel reachability

Routers must reach `AdvertisedBaseUrl` on the worker host. On Windows, allow inbound **TCP 8080** to the worker process (or an equivalent scoped rule). For lab hosts serving only the test router, prefer RemoteAddress=`198.18.0.83` and the Private profile. Program-scoped rules for `MikrotikWorker.exe` are preferred for production; test-hosted Kestrel (`testhost`) may need a port rule when running `Category=LiveUpgrade`.

### Per-device logs

`RouterJobExecutor` pushes a `DeviceLogKey` via `DeviceLogScope`. Serilog's `DeviceLogSink` mirrors those events into:

`Logs/Devices/{RouterName}_{RouterIp}.log`

Example: `Logs/Devices/LIVE-TEST_198.18.0.83.log` (name sanitized; IP prevents identity collisions). The `DeviceLogWriter` uses a bounded async queue and opens/closes files per write so the process does not retain a handle per device. Shutdown drains the queue (`StopAsync` / `Log.CloseAndFlushAsync`).

Production device logs are expected to cover job start, connection, inventory/resolution, backup + remote cleanup, fetch/staging, reboot, reconnect, post-upgrade verification, RouterBOARD before/after, and final outcome. Credentials and configuration contents must never appear.

### In-memory scheduler

- Priority queue ordered by eligibility UTC with a single `TimeProvider`-based wake
- Future jobs never block immediately eligible jobs
- Inclusive start (`>= DateStartUtc`), exclusive stop (`>= DateStopUtc` ⇒ expired)
- Bounded by `MaximumPendingJobs`; ingestion waits for capacity and never silently drops rows
- Execution concurrency is separate (`MaxConcurrentRouterJobs`)
- `HeldForDispatch` until Accepted path registration; import closure via `FinalizeImportActivation`

### Connection / authentication / firmware-transport retries

Section `JobRetry` (defaults: **10-minute** delays, **10** unsuccessful attempts). Scheduler-level requeues of the **same** job (same identity and window):

| Category | Budget |
|---|---|
| Connection (connect/login transport) | `ConnectionFailureCount` + `ConnectionRetryDelay` |
| Authentication | `AuthenticationFailureCount` + `AuthenticationRetryDelay` |
| FirmwareTransport (pre-install `/tool/fetch` / incomplete size) | **Shares** Connection count and delay |

There is **no** separate local fetch-retry loop. Permanent package/config errors stay terminal. Cancellation/shutdown are not transport retries. Staging requires fetch status `finished` **and** exact `SizeBytes` (existence alone is insufficient; not a cryptographic hash). Delayed retries are in-memory only — **no automatic resume after process restart**. Details: [docs/retries.md](docs/retries.md), [docs/firmware.md](docs/firmware.md).

### Restart and re-import

- Restart discards all in-memory jobs, delayed retries, import tracking, and path registrations.
- `Accepted/` and `Completed/` CSVs are **not** auto-imported at startup.
- Leftover `Processing/*.csv` files are logged as warnings and left in place (not auto-imported).
- Incomplete activation may leave a CSV in `Accepted/` with partial results; that is intentional (not Completed).

**Manual re-import:** copy or move a CSV from `Accepted/` or `Completed/` (or a verified `Processing/` file) into the Incoming `ScheduledJobs` folder. A new `ImportId` and new jobs are created. Work already performed before a crash or incomplete run may run again.

**Interrupted Processing recovery:** inspect the leftover file, verify it is complete, then move it to Incoming. Do not expect the application to reconstruct partial job state.

## Firmware HTTP server

URL prefix remains `/firmware_files` and maps to the deployed `FirmwareFiles` directory, but the static-file middleware serves **`.npk` files only** (other artefacts under that root, including `mikrotik/version`, are not HTTP-exposed).

```powershell
curl -O http://127.0.0.1:8080/firmware_files/mikrotik/routeros-tile-6.49.23.npk
```

## Logging (Serilog)

Serilog is the **single** logging provider for the Generic Host, Worker Services, ScheduledJobs, Kestrel, and ASP.NET Core infrastructure. Components continue to use constructor-injected `ILogger<T>`.

### Destinations

| Destination | Default |
|---|---|
| Console | Readable template with timestamp, level, source context, message, exception |
| Rolling file | `Logs/application-YYYYMMDD.log` beside the published binaries |
| Per-device files | `Logs/Devices/{RouterName}_{RouterIp}.log` when `DeviceLogEnabled=true` |

Relative `LogDirectory` values resolve from `AppContext.BaseDirectory` (not the process working directory). The log directory is created automatically.

### Defaults

- Daily rolling, UTF-8, shared file access
- Retain 30 files
- 100 MB file size limit with roll-on-size
- Asynchronous bounded file buffer (`AsyncBufferCapacity`, default 10 000; `AsyncBlockWhenFull` avoids silent drops)
- Shutdown calls `Log.CloseAndFlushAsync()` so buffered events are written

Trade-off: under extreme burst load, `AsyncBlockWhenFull` can briefly slow the logging caller instead of dropping events. Do not log CSV contents, firmware payloads, or credentials.

### Configuration

```json
{
  "Logging": {
    "Serilog": {
      "LogDirectory": "Logs",
      "FileName": "application-.log",
      "RollingInterval": "Day",
      "RetainedFileCountLimit": 30,
      "FileSizeLimitBytes": 104857600,
      "RollOnFileSizeLimit": true,
      "MinimumLevel": "Information",
      "WriteToConsole": true,
      "WriteToFile": true,
      "AsyncBufferCapacity": 10000,
      "AsyncBlockWhenFull": true,
      "DeviceLogEnabled": true,
      "DeviceLogDirectory": "Devices",
      "DeviceLogAsyncCapacity": 10000,
      "DeviceLogAsyncBlockWhenFull": true
    }
  }
}
```

Development defaults to `MinimumLevel: Debug`. Override via environment-specific `appsettings` or environment variables (`Logging__Serilog__MinimumLevel`, etc.).

### Levels

| Level | Usage |
|---|---|
| Trace / Debug | Scheduler internals, retries, high-frequency diagnostics |
| Information | Startup/shutdown, imports, scheduling, job eligibility, HTTP requests |
| Warning | Rejected CSV, expired jobs, capacity pressure, HTTP 4xx |
| Error | Failed file operations, unexpected operational errors, HTTP 5xx |
| Fatal | Host cannot continue / unhandled startup failure |

HTTP request logging uses Serilog request middleware (method, path, status, duration). Query strings and bodies are not logged.

### systemd

Console output goes to the service journal when running under systemd. Prefer the rolling file under `Logs/` for persistent operational history. Point `LogDirectory` at a writable path if the service user cannot write beside the binaries.

### Known limitations (v6 milestone)

- Proven on one live `mipsbe` test router; other architectures/boards remain unit/fake-covered unless separately exercised
- No durable job store / crash recovery
- No automatic rollback
- Windows hosts must explicitly allow inbound firmware HTTP from routers
- Firmware packages are fetched with `/tool/fetch` to a bare `dst-path` filename (RouterOS temporary/RAM-disk semantics). The worker does **not** preflight-reject upgrades by comparing NPK size to free flash; genuine fetch/install failures are reported by RouterOS and the existing upload verification path.

## Configuration excerpt

```json
{
  "Logging": {
    "Serilog": {
      "LogDirectory": "Logs",
      "FileName": "application-.log",
      "MinimumLevel": "Information"
    }
  },
  "FirmwareFiles": { "Path": "FirmwareFiles" },
  "ScheduledJobs": {
    "Path": "ScheduledJobs",
    "ScanInterval": "00:01:00",
    "FileReadyCheckInterval": "00:00:02",
    "FileReadyTimeout": "00:02:00",
    "MaximumFileSizeBytes": 52428800,
    "MaximumRecords": 500000,
    "MaximumPendingJobs": 10000,
    "MaxConcurrentCsvImports": 2,
    "MaxValidationErrorsRetained": 100,
    "DiscoveryQueueCapacity": 1024,
    "MaxConcurrentRouterJobs": 12
  },
  "Mikrotik": {
    "Enabled": false,
    "Credentials": [
      { "Username": "your-router-username", "Password": "your-router-password" }
    ],
    "Port": 8728,
    "ConnectionTimeout": "00:00:10",
    "ReconnectInterval": "00:00:30"
  }
}
```

## Build / test / publish

Requires the .NET 10 SDK. `global.json` pins `10.0.403` with `rollForward: latestPatch`, so install **10.0.403 or any later 10.0.4xx patch** into the **system** location (`C:\Program Files\dotnet` on Windows). A user-profile SDK under `%USERPROFILE%\.dotnet` alone is not enough for Visual Studio / Rider MSBuild resolution when `PATH` points at the system `dotnet`.

```powershell
# Example (Windows):
winget install --id Microsoft.DotNet.SDK.10 --exact

dotnet --list-sdks
dotnet restore
dotnet clean
dotnet build MikrotikUpgrader.sln -c Release
dotnet test tests/MikrotikWorker.Tests/MikrotikWorker.Tests.csproj -c Release
dotnet publish src/MikrotikWorker/MikrotikWorker.csproj -c Release
```

### Native AOT release (Windows + Linux)

```powershell
pwsh -NoProfile -File tools/Publish-Release.ps1                 # win-x64 + linux-x64
pwsh -NoProfile -File tools/Publish-Release.ps1 -Platform win-x64
pwsh -NoProfile -File tools/Publish-Release.ps1 -Platform linux-x64
```

Outputs under gitignored `release/{win-x64,linux-x64}/` (executable, `appsettings.json`, full `FirmwareFiles/`). Linux publish from Windows prefers WSL+clang; otherwise falls back to Zig via `StuDev.AotAnywhere`. CsvHelper/Serilog may emit IL2104 trim warnings (non-fatal under AOT). See [docs/build-and-release.md](docs/build-and-release.md).

## Documentation index

| Document | Contents |
|---|---|
| [docs/README.md](docs/README.md) | Documentation map |
| [docs/architecture.md](docs/architecture.md) | Host composition, components, concurrency |
| [docs/configuration.md](docs/configuration.md) | Configuration keys and defaults |
| [docs/csv-import.md](docs/csv-import.md) | CSV format, results, activation/cancel |
| [docs/scheduler.md](docs/scheduler.md) | In-memory scheduler, accounting, closure |
| [docs/retries.md](docs/retries.md) | Connection / authentication / firmware-transport retries |
| [docs/routeros-upgrade.md](docs/routeros-upgrade.md) | Upgrade lifecycle, staging vs install, gates |
| [docs/firmware.md](docs/firmware.md) | Packages, HTTP distribution, staging verification |
| [docs/backup-and-ospf.md](docs/backup-and-ospf.md) | Backup gate, OSPFv2/v3, Loopback, management, backhaul |
| [docs/build-and-release.md](docs/build-and-release.md) | Build, test, Native AOT |
| [docs/deployment.md](docs/deployment.md) | Windows/Linux deployment |
| [docs/troubleshooting.md](docs/troubleshooting.md) | Failure diagnosis |
| [docs/standards/README.md](docs/standards/README.md) | Historical audits and remediation reports |

## Dependencies

- **tik4net** — native RouterOS API
- **CsvHelper** — CSV parsing / in-place result updates
- **SSH.NET** — SFTP (`SftpClient`) for backup file download (config keys remain `ScpPort` / `ScpTimeout` for historical naming)
- **Serilog.AspNetCore** — host/ASP.NET Core logging integration (console + file sinks)
- **Serilog.Sinks.Async** — bounded asynchronous file writes
- **StuDev.AotAnywhere** (SDK) — optional Zig-assisted linux-x64 AOT from Windows
