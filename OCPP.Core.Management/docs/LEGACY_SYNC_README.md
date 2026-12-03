# Legacy → Delta sync (`api/LegacySync`)

Keeps, on demand, **this app's post-migration database** (delta) an exact mirror of the **pre-migration production database** (legacy, last migrated 2 Apr 2026, last migration `20260215010000_OTPLogin`) until the cutover. Then it switches delta to primary. As a fallback, it can plan, and if allowed apply, the **reverse** direction.

Code: `Services/LegacySync/*`, `Controllers/LegacySyncController.cs`, `OCPP.Core.Database/DeltaOperatingMode.cs`. Settings: `ConnectionStrings:LegacySqlServer` and the `LegacySync` section of `appsettings.json`.

## Two modes

Delta is always in one of two modes. The mode is stored in delta itself (`legacysync.ModeHistory`, latest row wins), so Management and OCPI.Core.Roaming read the same value with no redeploy.

| | **Mirror** (legacy is primary) | **Primary** (delta is primary) |
|---|---|---|
| Forward sync (legacy → delta) | Runs when an operator calls `POST run` | Refused (dry runs still work) |
| Delta's own rows and edits in the 23 shared tables | Discarded on the next sync | Kept: this is the real data |
| `SessionLimitMonitorService`, `GunStatusService` (Management) | Paused | Run |
| `OcpiOrphanSessionService`, `OcpiSyncBackgroundService` loop (Roaming) | Paused | Run |
| Reverse apply (delta → legacy) | Refused | Allowed (fallback) |

**Primary is the default** when the mode was never set. Deployments that never use the sync are unaffected.

Switch with:
- `POST mode/mirror?confirm=MIRROR`
- `POST mode/primary?confirm=PRIMARY`

`GET mode` shows the current mode and its history. A switch takes the same database lock as a sync run, so it can't happen in the middle of one on any instance. The jobs pick up a switch on their next tick and log when they pause or resume.

## Why there are no id collisions

In mirror mode delta never keeps anything of its own in the shared tables:
- A row that differs from legacy is overwritten.
- A row legacy doesn't have is deleted.
- A row legacy has is inserted with legacy's key, using `IDENTITY_INSERT` for `Transactions` and `MessageLog`.

After every real forward run, each identity table's seed is set to **legacy's last id** (`IDENT_CURRENT` on legacy), never below delta's own highest remaining id. So delta's next id is exactly the id legacy would have handed out next. At cutover, ids just continue: no floor and no gap.

## No schedule

Nothing runs by itself. Every sync is started by an operator through `POST run` (or the cutover through `POST mode/primary`), and is recorded in `legacysync.RunLog` with the caller's identity. Between runs delta simply lags behind legacy, which is harmless in mirror mode: nobody uses delta's data yet.

## What the sync compares

The databases differ less than it looks. From the EF model snapshot at the last prod deploy compared with today:

| | Tables |
|---|---|
| In both | 23. Every legacy table still exists, with the same keys. |
| Changed | Only `ChargingSessions`, which gained 3 nullable columns: `StopReason`, `StopReasonDetail`, `VehicleId` |
| Delta only | 14: all `Ocpi*`, `SessionInvoice`, `ServiceTicket` |

The sync reads both schemas at runtime and copies the **column intersection**. It never touches delta-only tables (OCPI partners, tariffs, invoices, tickets). Those are delta's own configuration and survive the mirror. `GET preflight` shows the actual differences in your two databases.

## How a forward run works

For each of the 23 tables, parents first (from delta's foreign keys):

1. **Hash both sides.** Each database computes `SHA-256(FOR JSON of the shared columns)` for every row itself, and only key + hash travel.
2. **Classify against legacy.**
   - Equal → in sync.
   - Legacy-only → insert.
   - Different → update.
   - Delta-only → delete.

   The ledger (`legacysync.RowLedger`, the hashes of both sides at the last sync) is only used to report what delta did on its own:
   - `DestinationChangesOverwritten`: delta edited a legacy row.
   - `DestinationOnlyRemoved`: legacy never had the row.

   Both should be 0 once mirroring is steady. A non-zero value means something wrote to delta. `SampleDiscarded` lists keys.
3. **Copy only what changed.** Rows go through a temp table, in batches of 5,000 per transaction (200 for `FileMasters`). If a batch fails, it retries row by row and reports the bad rows (`WriteFailures`).
4. **Deletes** run in a second pass, children first. A delete blocked by a foreign key from a delta-only table is reported as `DeleteBlocked`, and the row stays.
5. **Identity alignment**, as above.

`MessageLog` is copied by key above a high-water mark, at most 500k rows per run, so the backfill spreads over runs. A delta row with the same key is replaced. Once the backfill has caught up, delta rows above the high-water mark are deleted.

Legacy is **only read** during forward runs. Only one run at a time is allowed, enforced in-process and with `sp_getapplock`. The sync refuses to run if both connection strings point to the same database.

## First-time setup

1. Set `ConnectionStrings:LegacySqlServer` (a read-only login is enough unless you want reverse apply). Set `LegacySync:Enabled = true` **on the delta deployment only**.
2. `GET /api/LegacySync/preflight`: column/type differences, row counts, identity state, mode.
3. `POST /api/LegacySync/run?dryRun=true`, then `GET status` until it finishes. `DestinationOnlyRemoved` and `DestinationChangesOverwritten` show how much of delta's current data the mirror will discard.
4. Before switching, check two things:
   - **Your admin login exists in legacy.** Delta's `Users` become legacy's, so a delta-only account is deleted.
   - **Delta-only tables hold test rows that point at shared rows.** For example, `OcpiHostedSession.TransactionId` or a `SessionInvoice` for a test session. After the mirror, those ids mean legacy's rows, or the delete is blocked. Clear that test data first.
5. `POST /api/LegacySync/mode/mirror?confirm=MIRROR`. The jobs pause within one tick.
6. `POST /api/LegacySync/run`, then `GET status` until it finishes. Repeat whenever you want delta refreshed. The first runs can take a while because of the `MessageLog` backfill (500k rows per run).

Side effects while mirroring:
- Anything written to delta's shared tables is temporary, including refresh tokens and OTPs from logging in to delta's Swagger. After a sync you may have to log in again.
- Keep chargers and the user apps on legacy. A charger connected to delta's OCPP server in this mode has its transactions wiped on the next sync.

## Cutover

1. **Stop legacy traffic.** Take the legacy OCPP server and the API that the apps use offline (chargers buffer transactions while offline).
2. `POST /api/LegacySync/mode/primary?confirm=PRIMARY`. This runs a final full sync with no `MessageLog` cap. At the end, still holding the lock, it switches to Primary **only if**:
   - every table synced without error or `WriteFailures`;
   - no table was skipped;
   - nothing new arrived in legacy's `MessageLog` during the run (if it did, legacy is still taking traffic).
3. `GET status`: read `CutoverResult` and `SwitchedToPrimary` on the run. If it didn't switch, delta stays a mirror, so fix the cause and call it again.
4. Point chargers and apps at delta. The jobs resume on their next tick.

`mode/primary?confirm=PRIMARY&finalSync=false` switches immediately without a final sync. Use it when legacy is already gone, or the last sync is known to be current.

Going back from Primary to Mirror is possible (`mode/mirror`), but the next sync discards everything delta did since the cutover. Run a forward dry run first.

## Reverse sync (fallback if the delta build has to be abandoned)

Only meaningful after the cutover: in mirror mode delta has nothing of its own.

`POST reverse/plan` is a dry run of delta → legacy, in either mode. `POST reverse/run?confirm=REVERSE` applies it. It needs Primary mode and `AllowReverseApply = true`, and refuses if the "legacy" connection looks like a post-migration database.

Reverse uses a three-way compare against the ledger, which every forward run keeps current. It can tell "changed in delta since the cutover" from "changed in legacy". `ReverseConflictPolicy = Skip` (the default) never overwrites a legacy change. Delta's post-cutover `Transactions` continue legacy's ids, so they insert into legacy cleanly. If legacy did create rows after the cutover, the same id holds two unrelated rows (detected by `ChargePointId`, `ConnectorId` and `StartTime`). That is reported as `IdentityCollision` and never overwritten.

| Data | Goes back? |
|---|---|
| Rows delta created in the 23 shared tables | Yes, inserted into legacy |
| Changes delta made to rows from legacy | Yes, unless legacy also changed the row |
| `ChargingSessions.StopReason`, `StopReasonDetail`, `VehicleId` | No, legacy has no such columns |
| The 14 delta-only tables (OCPI, invoices, tickets) | **No**, legacy has no tables for them (`preflight` lists them with row counts) |
| `MessageLog` | No |
| Rows deleted in delta | Only if `ReversePropagateDeletes = true` |

Order in a fail-back:
1. stop delta traffic
2. `reverse/plan`
3. review the conflicts
4. `reverse/run`
5. point chargers and apps back to legacy

## Endpoints (Admin JWT)

| | |
|---|---|
| `GET status` | Mode, configuration, the run in progress, last 10 runs |
| `GET mode` | Mode and its history |
| `POST mode/mirror?confirm=MIRROR` | Become a mirror |
| `POST mode/primary?confirm=PRIMARY[&finalSync=false]` | Cutover |
| `GET preflight` | Read-only check of both databases |
| `POST run?dryRun=&tables=` | Forward sync (real runs need Mirror) |
| `POST cancel` | Stops after the current batch |
| `POST reverse/plan`, `POST reverse/run?confirm=REVERSE` | Fallback |

## Settings

| Key | Default | |
|---|---|---|
| `Enabled` | `false` | Master switch for the API (there is no schedule) |
| `ReverseConflictPolicy` / `ReversePropagateDeletes` | `Skip` / `false` | Reverse only. Forward always lets legacy win |
| `AllowReverseApply` | `false` | |
| `BatchSize` / `LargeRowBatchSize` | `5000` / `200` | |
| `AppendOnlyMaxRowsPerRun` | `500000` | Ignored by the cutover's final sync |
| `CommandTimeoutSeconds` | `600` | |
| `Tables.<Name>.Enabled` | `true` | A cutover refuses to switch while any table is skipped |

Each run hashes every row of every table except `MessageLog`. That's fine up to around a million rows per table. If a table grows past that, the next step would be a time window on `UpdatedOn` plus a periodic full scan.
