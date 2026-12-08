# PropertyCare CRM — Dataverse Validation Plugins

Server-side validation and data integrity plugins for property maintenance cases, tenancies, and scheduled visits in Microsoft Dataverse.

`CaseGuard` validates PropertyCare case relationships, checks active tenancy dates on creation, and sets the initial SLA response deadline (`pc_responseby`). `RecordGuard` protects tenancy date ranges (no overlaps, no unit changes when cases exist, no shrinking dates past existing visits) and visit schedules (valid time range, 30-day advance booking window, within tenancy dates, and automatic actual-minutes calculation on completion). Both plugins use early-bound entities (`CrmEarlyBound`) and reject invalid requests with `InvalidPluginExecutionException`.

| Plugin class | Responsibility | Registration |
| --- | --- | --- |
| `Plugins.CaseGuard` | PropertyCare case context, active tenancy check, and SLA deadline | `incident` Create + Update |
| `Plugins.RecordGuard` | Tenancy integrity and Visit schedule/completion rules | `pc_tenancy` Create + Update, `pc_visit` Create + Update |

**Registration footprint:** 1 assembly (`PropertyCare.Dataverse.Plugins.dll`), 2 plugin types, 6 synchronous `PreOperation` steps, and 3 pre-images (`PreImage`).

## Contents

- [Project structure](#project-structure)
- [Architecture](#architecture)
- [Business rules](#business-rules)
- [Build prerequisites](#build-prerequisites)
- [XrmToolBox registration](#xrmtoolbox-registration)
- [Update filtering attributes](#update-filtering-attributes)
- [Pre-image configuration](#pre-image-configuration)
- [Deployment and updates](#deployment-and-updates)
- [Testing](#testing)
- [Troubleshooting](#troubleshooting)
- [Caveats and remaining work](#caveats-and-remaining-work)

## Project structure

The `Plugins` project targets **.NET Framework 4.6.2** (`PropertyCare.Dataverse.Plugins.dll`, signed with `Key.snk`) and links early-bound classes from `PropertyCare.Entities`:

```text
Plugins/
├── Common/
│   └── Helper.cs          # Merge, EntityReference comparison, UTC/Egypt date conversion, Fail()
├── Plugins/
│   ├── CaseGuard.cs       # Case (incident) Create/Update handler
│   └── RecordGuard.cs     # Tenancy (pc_tenancy) and Visit (pc_visit) Create/Update handler
├── PluginBase.cs          # Base IPlugin implementation and ILocalPluginContext wrapper
└── Plugins.csproj
```

## Architecture

Both handlers inherit from `PluginBase` and override `ExecuteCdsPlugin(ILocalPluginContext)`. They obtain `IPluginExecutionContext` and `CurrentUserService` (`IOrganizationService`) from the local context.

```mermaid
flowchart LR
    A[Create or Update request] --> B[Synchronous PreOperation step]
    B --> C[Merge Target over PreImage on Update]
    C --> D{Business rules pass?}
    D -->|No| E[Throw InvalidPluginExecutionException]
    D -->|Yes| F[Write calculated fields to Target]
    F --> G[Dataverse saves the row]
```

`Helper.Merge<T>(target, preImage)` copies all attributes from `PreImage` (preserving the record ID) and overlays every attribute in `Target`. An explicit `null` in `Target` therefore clears the prior value in the merged entity before validation.

All steps run on **PreOperation (stage 20), Synchronous**, allowing `CaseGuard` and `RecordGuard` to write calculated fields (`pc_responseby`, `pc_actualminutes`) directly into `Target` before Dataverse commits the row, without making an extra `service.Update` call. A synchronous failure rolls back the transaction.

## Business rules

### CaseGuard (`incident`)

`CaseGuard` executes on `Create` and `Update` of `incident`.

- **Scope:** Immediately returns when the merged `pc_IsPropertyCare != true`. Ordinary (non-PropertyCare) cases are skipped, and toggling `pc_IsPropertyCare` is not blocked.
- **Required fields:** PropertyCare cases require non-whitespace `Title`, plus `CustomerId`, `pc_Property`, `pc_Unit`, and `pc_Tenancy`.
- **Relationship validation** (runs on `Create`, or on `Update` when `customerid`, `pc_property`, `pc_unit`, or `pc_tenancy` is present in `Target`):
  - Retrieves `pc_Unit` (`pc_property`) and verifies `unit.pc_Property` matches `current.pc_Property`.
  - Retrieves `pc_Tenancy` (`pc_unit`, `pc_resident`, `pc_startdate`, `pc_enddate`) and verifies `tenancy.pc_Unit` matches `current.pc_Unit` and `tenancy.pc_Resident` matches `current.CustomerId`.
- **Active tenancy check (`Create` only):** When `tenancy.pc_StartDate` is present, converts `DateTime.UtcNow` to Egypt local date (`Egypt Standard Time`) and rejects the Case if today is before `pc_StartDate.Date` or after `pc_EndDate.Date` (when `pc_EndDate` is set).
- **SLA response deadline (`Create` only):** If `pc_responseby` is not already in `Target`, sets `target["pc_responseby"]` to `DateTime.UtcNow.AddHours(hours)`:

| Priority (`PriorityCode`) | Response deadline (`pc_responseby`) |
| --- | --- |
| `High` | Current UTC time + 4 hours |
| `Normal`, missing/`null`, or other | Current UTC time + 24 hours |
| `Low` | Current UTC time + 72 hours |

> **Intentionally omitted for simplicity:** EGP-only currency enforcement, default `pc_EstimatedHours`, immutable lookup lock on Update, `pc_FirstResponseOn` future check, `pc_ResponseBy` edit lock, and `pc_EscalateCase` Custom API gating.

### RecordGuard (`pc_tenancy` and `pc_visit`)

`RecordGuard` routes by `context.PrimaryEntityName` on `Create` and `Update`.

#### Tenancy (`pc_tenancy`)

On `Update`, returns immediately unless `pc_unit`, `pc_startdate`, or `pc_enddate` is present in `Target`.

- **Required fields & date order:** `pc_Unit` and `pc_StartDate` are required. If `pc_EndDate` is set, `pc_EndDate.Date` cannot be earlier than `pc_StartDate.Date`.
- **Overlap prevention:** Queries `pc_tenancy` (`TopCount = 1`, `ColumnSet(false)`) for the same `pc_Unit`, excluding `tenancy.Id` when `tenancy.Id != Guid.Empty`:
  ```text
  existing.pc_unit      = proposed.pc_unit
  existing.pc_tenancyid != tenancy.Id           // Update (when Id != Guid.Empty)
  (existing.pc_enddate IS NULL OR existing.pc_enddate >= proposed.pc_startdate.Date)
  existing.pc_startdate <= proposed.pc_enddate.Date   // skipped if proposed pc_enddate is null
  ```
  Intervals are inclusive and apply across all tenancy statuses.
- **Unit lock when Cases exist (`Update` only):** If `pc_Unit` changed compared to `PreImage`, queries `incident` for `pc_tenancy = tenancy.Id` and blocks the change if any Case exists.
- **Protect scheduled Visits (`Update` only):** When `pc_startdate` or `pc_enddate` is in `Target`, queries `pc_visit` inner-joined to `incident` (`pc_tenancy = tenancy.Id`) and rejects the update if any Visit with both timestamps falls outside `[tenancyStart, tenancyEnd]` in Egypt local date.

#### Visit (`pc_visit`)

On `Update`, returns immediately unless `pc_case`, `pc_scheduledstart`, `pc_scheduledend`, or `pc_visitstatus` is present in `Target`.

- **Required fields & schedule order:** Requires `pc_Case`, `pc_ScheduledStart`, and `pc_ScheduledEnd`. Normalizes timestamps via `Helper.AsUtc` and requires `endUtc > startUtc`.
- **Advance booking window:** On `Create`, or on `Update` when `pc_scheduledstart` is in `Target` (so completing an older Visit does not fail):
  - Rejects `startUtc < DateTime.UtcNow` (`"Visit cannot be scheduled in the past."`).
  - Rejects `startUtc > DateTime.UtcNow.AddDays(30)` (`"Visit cannot be scheduled more than 30 days ahead."`).
- **Tenancy period alignment:** On `Create`, or on `Update` when `pc_case`, `pc_scheduledstart`, or `pc_scheduledend` is in `Target`, retrieves the linked Case's `pc_Tenancy` (fails if null) and the Tenancy's `pc_StartDate`/`pc_EndDate`. If `pc_StartDate` is present, requires both `Helper.EgyptDate(startUtc)` and `Helper.EgyptDate(endUtc)` to fall within `[pc_StartDate.Date, pc_EndDate.Date]`.
- **Auto-calculate actual minutes:** If merged `pc_VisitStatus == pc_VisitStatus.Completed` and `pc_ActualMinutes` is null, sets `target["pc_actualminutes"]` to `(int)Math.Round((endUtc - startUtc).TotalMinutes)` when positive. Existing manual values are preserved.

## Build prerequisites

1. Target Dataverse environment containing `incident` plus the PropertyCare custom tables (`pc_property`, `pc_unit`, `pc_tenancy`, `pc_visit`) and columns referenced by `PropertyCare.Entities`.
2. Visual Studio / MSBuild with **.NET Framework 4.6.2** targeting pack and restored NuGet packages (`Microsoft.CrmSdk.CoreAssemblies`).
3. Build `Plugins.csproj` (e.g., Debug or Release) to generate:
   - `Plugins\bin\Debug\PropertyCare.Dataverse.Plugins.dll` (or `bin\Release\...`)
   - `Plugins\bin\outputPackages\Plugins.1.0.0.nupkg`

> **MSBuild CLI note:** When building `Plugins.csproj` outside Visual Studio from a terminal, pass `/p:Platform=AnyCPU /p:BaseNuGetRuntimeIdentifier= /p:RuntimeIdentifier=` so `Microsoft.NuGet.targets` matches the `net462` assets entry in `obj/project.assets.json`.

## XrmToolBox registration

### 1. Register or update the assembly

1. Open **XrmToolBox → Plugin Registration** and connect to your Dataverse environment.
2. **First-time registration:** Click **Register → Register New Assembly**, select `PropertyCare.Dataverse.Plugins.dll`, set **Isolation Mode = Sandbox** and **Location = Database**, select `Plugins.CaseGuard` and `Plugins.RecordGuard`, and click **Register Selected Plugins**.
3. **Updating an existing assembly:** Select `PropertyCare.Dataverse.Plugins`, click **Update**, browse to the rebuilt DLL, and click **Update Selected Plugins**.

### 2. Configure the 6 steps

All steps use **Stage = PreOperation (20)**, **Execution Mode = Synchronous**, **Run in User's Context = Calling User**, **Deployment = Server**.

| # | Step name | Event Handler | Message | Primary Entity | Filtering Attributes | Pre-image |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | `PropertyCare - CaseGuard - Create - incident` | `Plugins.CaseGuard` | `Create` | `incident` | None | None |
| 2 | `PropertyCare - CaseGuard - Update - incident` | `Plugins.CaseGuard` | `Update` | `incident` | `C1` (6 cols) | `PreImage` / `C1` |
| 3 | `PropertyCare - RecordGuard - Create - Tenancy` | `Plugins.RecordGuard` | `Create` | `pc_tenancy` | None | None |
| 4 | `PropertyCare - RecordGuard - Update - Tenancy` | `Plugins.RecordGuard` | `Update` | `pc_tenancy` | `T1` (3 cols) | `PreImage` / `T1` |
| 5 | `PropertyCare - RecordGuard - Create - Visit` | `Plugins.RecordGuard` | `Create` | `pc_visit` | None | None |
| 6 | `PropertyCare - RecordGuard - Update - Visit` | `Plugins.RecordGuard` | `Update` | `pc_visit` | `V1-Filter` (4 cols) | `PreImage` / `V1-Image` (5 cols) |

> Do not leave leftover `pc_costapproval` steps registered on `RecordGuard`; they invoke the plugin with no handler branch.

## Update filtering attributes

### C1 — Case (`incident`): 6 columns

```text
customerid,pc_ispropertycare,pc_property,pc_tenancy,pc_unit,title
```

### T1 — Tenancy (`pc_tenancy`): 3 columns

```text
pc_unit,pc_startdate,pc_enddate
```

### V1-Filter — Visit (`pc_visit`): 4 columns

```text
pc_case,pc_scheduledend,pc_scheduledstart,pc_visitstatus
```

## Pre-image configuration

Create one **Pre Image** under each of the 3 **Update** steps with **Name = `PreImage`** and **Entity Alias = `PreImage`** (clear **All Attributes** and select the columns below):

| Parent Update step | Image type | Name & Alias | Columns |
| --- | --- | --- | --- |
| `CaseGuard` Update (`incident`) | Pre Image | `PreImage` | `customerid,pc_ispropertycare,pc_property,pc_tenancy,pc_unit,title` |
| `RecordGuard` Update (`pc_tenancy`) | Pre Image | `PreImage` | `pc_unit,pc_startdate,pc_enddate` |
| `RecordGuard` Update (`pc_visit`) | Pre Image | `PreImage` | `pc_actualminutes,pc_case,pc_scheduledend,pc_scheduledstart,pc_visitstatus` |

> **Why `V1-Image` includes `pc_actualminutes`:** `pc_actualminutes` is excluded from the Update filter (editing minutes alone does not re-run validation), but it **must** be present in `PreImage` so completing a Visit preserves any manually entered minutes instead of overwriting them.

## Deployment and updates

1. Rebuild `Plugins.csproj` and update the existing assembly in **Plugin Registration** (do not unregister and recreate the assembly, as that drops all child steps and images).
2. In Power Apps, open your unmanaged solution and ensure **Add existing → More → Developer → Plug-in assembly** and all 6 **Plug-in steps** (with their 3 `PreImage` records) are included.
3. Publish customizations, export the solution, and import into downstream environments.

## Testing

### Verification status

- **Build:** Verified via MSBuild (`Plugins.csproj` built `PropertyCare.Dataverse.Plugins.dll` and `Plugins.1.0.0.nupkg` with 0 errors).
- **Live Dynamics 365 UI negative checks (observed):**
  - `CaseGuard`: Wrong Property/Unit mismatch, Tenancy/Resident mismatch on Create & Update (`PreImage`), and expired Tenancy rejection all displayed the expected `Business Process Error`.
  - `RecordGuard` (`pc_tenancy`): Form validation blocked `End Date < Start Date`; plugin blocked overlapping Tenancies on Create and shrinking Tenancy dates past a scheduled Visit on Update.
  - `RecordGuard` (`pc_visit`): Plugin blocked `End <= Start` on Create and `> 30 days ahead` on Update.
- **Pending checks:** Confirm positive auto-population of `pc_ResponseBy` (Case `Response` tab) and `pc_ActualMinutes` (Visit `Completed` with blank minutes), plus non-PropertyCare Case skip and Tenancy Unit-change block when Cases exist.

### CaseGuard acceptance matrix

| Scenario | Expected result |
| --- | --- |
| Valid PropertyCare Create (`Priority = High / Normal / Low / null`) | Save; `pc_responseby` populated (+4h / +24h / +72h UTC) |
| Missing `Title`, `Customer`, `Property`, `Unit`, or `Tenancy` | Reject (`Title, Customer, Property, Unit, and Tenancy are required.`) |
| `Unit` belongs to another `Property` (Create or Update) | Reject (`Selected Unit does not belong to the selected Property.`) |
| `Tenancy` belongs to another `Unit` or `Customer` (Create or Update) | Reject (`Tenancy must match both the Unit and the Resident (Customer).`) |
| Create Case on expired or future `Tenancy` | Reject (`Cannot open a Case for an inactive or expired Tenancy.`) |
| Update unrelated Case field (e.g., `Category`, `Description`) | Step skipped; saves cleanly |
| `pc_IsPropertyCare != true` | Skips all PropertyCare validation; saves cleanly |

### RecordGuard acceptance matrix

| Area / scenario | Expected result |
| --- | --- |
| Tenancy: `EndDate < StartDate` | Reject (`Tenancy End Date cannot be before Start Date.`) |
| Tenancy: overlapping dates on same `Unit` (Create or Update) | Reject (`Another Tenancy already overlaps this Unit's dates.`) |
| Tenancy: update own dates without overlapping another Tenancy | Allow (self-exclusion by `pc_tenancyid`) |
| Tenancy: same dates on a different `Unit` | Allow |
| Tenancy: change `Unit` when linked Cases exist | Reject (`Cannot change Unit because this Tenancy already has Cases.`) |
| Tenancy: shrink dates excluding an existing scheduled Visit | Reject (`Tenancy dates cannot exclude an existing scheduled Visit.`) |
| Visit: `ScheduledEnd <= ScheduledStart` | Reject (`Visit End time must be after Start time.`) |
| Visit: `ScheduledStart` in the past (Create or start rescheduled) | Reject (`Visit cannot be scheduled in the past.`) |
| Visit: `ScheduledStart` > 30 days ahead (Create or start rescheduled) | Reject (`Visit cannot be scheduled more than 30 days ahead.`) |
| Visit: schedule within 30 days but outside Case's Tenancy dates | Reject (`Visit schedule must fall within the Tenancy dates.`) |
| Visit: Update `VisitStatus = Completed` with `ActualMinutes` blank | Save; `pc_actualminutes` auto-calculated from `(endUtc - startUtc)` |
| Visit: Update `VisitStatus = Completed` with existing `ActualMinutes` | Save; existing `pc_actualminutes` preserved |

## Troubleshooting

| Symptom | Check |
| --- | --- |
| `Case PreImage is missing.` / `RecordGuard PreImage is missing.` | Ensure the Update step has an image with **Entity Alias = `PreImage`** |
| Old errors (e.g., EGP currency or Estimated Hours) appear | Update the assembly in Plugin Registration with the latest DLL |
| `pc_responseby` or `pc_actualminutes` not populated | Verify the step stage is **PreOperation** (not PostOperation) and mode is **Synchronous** |
| Unregister step throws 404 (`Does Not Exist`) in XrmToolBox | Press **Refresh (F5)** in Plugin Registration; unregister child `PreImage` before the step if needed |
| `Egypt Standard Time` or overlap discrepancies | Verify Tenancy dates are date-only/consistent and caller has read access to conflicting Tenancies |

## Caveats and remaining work

1. **Visibility & concurrency:** Overlap checks run under `CurrentUserService` (`Calling User`). Callers must have read access to potentially conflicting Tenancies, and simultaneous concurrent requests are not serialized by a database lock.
2. **Event scope:** Updating `pc_Unit.pc_Property` or `pc_Tenancy.pc_Resident` later does not retroactively revalidate existing Cases.
3. **Custom escalation / cost approval:** No server-side validation currently runs on `pc_costapproval` or `pc_EscalateCase`; add handlers to `RecordGuard` or dedicated plugins if server enforcement is needed later.
