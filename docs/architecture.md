# Architecture

This document expands on the component boundaries of `MikrotikWorker`. The authoritative behaviour is always the source under `src/MikrotikWorker/`.

## Host composition / entry modes

`Program.cs` dispatches specialized CLI modes first, then builds the production web host when none match:

1. **Live package-compatibility audit** — `--audit-package-compatibility-live` **and** `LivePackageCompatibilityAudit:Enabled=true`. Read-only fleet inventory; no upgrade scheduler.
2. **Live OSPF pre-flight**: requires `--audit-ospf-preflight-live` **and** `LivePackageCompatibilityAudit:Enabled=true`. It runs the read-only OSPF usage gate and, when OSPF is in use, builds the migration plan in memory, through `ReadOnlyTikConnection`, which refuses anything except a print.
3. **Fixture package-compatibility audit** — `--audit-package-compatibility`. Non-live catalogue/fixture reporting only.
4. **OSPF-only lab recovery** — OSPF lab recovery runner flag (no firmware upgrade stages). Lab/gated; not the production CSV path.
5. **Production worker host** (`MikrotikWorkerHost`) — default path: Kestrel firmware HTTP, Serilog, CSV watcher, in-memory scheduler, router execution workers, upgrade services.

```mermaid
flowchart LR
  CSV[ScheduledJobs Incoming CSV] --> Watcher[ScheduledJobsWatcherService]
  Watcher --> Processor[ScheduledJobFileProcessor]
  Processor --> Scheduler[InMemoryJobScheduler]
  Scheduler --> Queue[RouterJobExecutionQueue]
  Queue --> Exec[RouterJobExecutor]
  Exec --> API[tik4net API / SFTP]
  Exec --> Upgrade[RouterOsV6UpgradeExecutor]
  Upgrade --> FirmwareHTTP[Kestrel /firmware_files .npk]
  Exec --> CSVWrite[ImportedCsvResultWriter]
  CSVWrite --> Accepted[Accepted CSV]
  Scheduler --> Archive[Accepted to Completed]
```

## Major components

| Area | Types | Responsibility |
|---|---|---|
| Hosting | `MikrotikWorkerHost`, `Worker`, listening options | DI, Kestrel binding, heartbeat |
| CSV ingestion | `ScheduledJobsWatcherService`, `ScheduledJobFileProcessor`, `ScheduledJobCsvParser` | Discover, validate, move, schedule |
| Scheduling | `InMemoryJobScheduler`, `RouterJobExecutionQueue` | Eligibility, capacity, dispatch, import accounting, delayed Connection/Auth/FirmwareTransport requeues |
| Execution | `RouterJobExecutor`, `RouterJobExecutionService`, `AppSettingsRouterCredentialResolver` | Shared credentials, connect, preflight, call upgrade path, complete jobs / schedule retries |
| Upgrade | `RouterOsV6UpgradeExecutor`, package resolvers, verifiers, `RouterboardFirmwareUpgradeService` | Two-stage RouterOS upgrade (staging vs install), OSPF, optional RouterBOARD upgrade |
| Firmware HTTP | Kestrel + static files under `/firmware_files` | Serve **`.npk` only** for `/tool/fetch` |
| Persistence | `ImportedCsvPathStore`, `ImportedCsvResultWriter` | Per-import Accepted CSV result columns |
| Logging | Serilog + `DeviceLogSink` | Application and per-device logs |

## State durability

All job and import tracking is **in memory only**. Process restart discards:

- Pending / dispatched / delayed-retry jobs
- Import batches and path-store registrations
- Held-for-dispatch lists

Filesystem artefacts that survive restart:

- `ScheduledJobs/{Processing,Accepted,Completed,Rejected}`
- `Backups/`
- `Logs/`
- `FirmwareFiles/`

There is **no** automatic resume or replay after restart. Operators re-import CSVs manually when appropriate.

## Concurrency model

Two independent limits:

1. **`ScheduledJobs:MaximumPendingJobs`** — scheduler admission / pending capacity (`SemaphoreSlim`).
2. **`ScheduledJobs:MaxConcurrentRouterJobs`** — execution workers (default and minimum 12).

CSV ingestion is additionally bounded by `MaxConcurrentCsvImports` and a discovery queue.

Future jobs never block eligible jobs. Occupied workers never block the scheduler loop.

## Credentials

Production DI registers `IRouterCredentialResolver` → `AppSettingsRouterCredentialResolver`. Every scheduled job receives the shared `Mikrotik:Credentials` sets; `RouterJobExecutor` tries them in order, moving to the next set only when the router refuses login. When every set is refused, the failure is logged and the job enters the authentication retry loop. CSV rows never carry credentials. No complete credential set yields a failed credential resolution (job fails closed). There is no per-router vault integration in this milestone.

## Related documents

- [CSV import](csv-import.md)
- [Scheduler](scheduler.md)
- [Retries](retries.md)
- [RouterOS upgrade](routeros-upgrade.md)
- [Firmware](firmware.md)
- [Backup and OSPF](backup-and-ospf.md)
- [Standards / historical reports](standards/README.md)
