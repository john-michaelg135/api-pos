# HRMS branch sync: POS stores and bazaars → HRMS workplaces

POS is the source of truth for **stores and bazaars**. HRMS manages every other workplace itself (main kitchen, offices), so the **Commissary is never sent to HRMS**. SCMS still gets every location, Commissary included, as before.

There are three parts:

1. **Read:** HRMS reads the full list from POS. It does this when HR opens the Workplaces screen, and nothing runs on a timer.
2. **Change call:** POS calls HRMS when a store or bazaar is **added, renamed, retyped, closed or reopened**, and when an owner clicks **Sync branches**.
3. **Staff reassignment:** POS calls HRMS when a staff member is assigned to a different store or bazaar, and HRMS moves the linked Employee there (section 5).

POS never deletes a branch; closing one sets `isActive: false`. `branchId` never changes, but `branchName` can.

## 1. Read: `GET /api-pos/integrations/hrms/branches`

Send `Authorization: Bearer <HRMS_SERVICE_KEY>`. This is the same key HRMS already uses for `cashier-sales` (`POS_HRMS_SERVICE_KEY` in HRMS). The `/api-pos/integrations/hrms` routes accept only this key: a staff session or any other key gets `401`.

```json
{
  "generatedAt": "2026-12-08T06:30:00Z",
  "branches": [
    { "branchId": 2, "branchName": "Cainta Branch",   "branchType": "Store",  "isActive": true  },
    { "branchId": 5, "branchName": "Antipolo Branch", "branchType": "Store",  "isActive": true  },
    { "branchId": 7, "branchName": "SM Bazaar 2026",  "branchType": "Bazaar", "isActive": false }
  ]
}
```

- The response lists every Store and Bazaar, closed ones included, ordered by `branchId`. Commissary rows never appear.
- `branchId`, `branchName` and `branchType` mean the same as in the cashier-sales rows, so sales and workplaces join on `branchId`.
- The POS runs on Render's free plan, so the first call after it has been idle can take about a minute. Show the stored list first, and don't block the screen on this read.

## 2. Change call: `POST {HRMS_API_BASE_URL}/api/pos/branches/changed`

POS sends these headers:

```
Authorization: Bearer <HRMS_API_KEY>        (HRMS checks it against POS_SYNC_KEY)
Content-Type: application/json
X-Source-System: POS
X-Correlation-ID: <guid>
```

The body has the change plus the **full list**, in the same shape as the read:

```json
{
  "sentAt": "2026-12-08T06:30:00Z",
  "change": { "branchId": 7, "kind": "closed" },
  "branches": [ /* same array as GET .../branches */ ]
}
```

| `change.kind` | Sent when |
|---|---|
| `added` | A store or bazaar is created, or the Commissary is turned into a store or bazaar |
| `renamed` | A store or bazaar's name changes |
| `retyped` | A Store becomes a Bazaar, or the other way round |
| `closed` | A store or bazaar is switched off, or turned into the Commissary |
| `reopened` | A closed store or bazaar is switched back on |
| `resync` | An owner clicks **Sync branches** in POS (`branchId` is null) |

- When one save changes several things, POS sends one call with the most significant kind: closed/reopened first, then renamed, then retyped.
- POS sends nothing for a Commissary-only edit, an "Allow multiple employees" change or staff assignments.
- **Any 2xx** counts as delivered. Anything else (401, 400, 5xx, or no answer within 20 seconds) is shown to the POS admin as "HRMS sync failed". POS does not retry on its own; the **Sync branches** button and HRMS's read on screen open cover a missed call.
- HRMS can either apply `branches` directly or treat the call as a signal and re-read. Both give the same result.

## 3. Settings

| Where | Setting | Meaning |
|---|---|---|
| POS | `HRMS_SERVICE_KEY` | Existing. HRMS's key for reading POS. |
| POS | `HRMS_API_BASE_URL` | HRMS base address, with no path. |
| POS | `HRMS_API_KEY` | The key POS sends on the change call. Use at least 32 random characters. |
| HRMS | `POS_SYNC_KEY` | Must equal POS's `HRMS_API_KEY`. |

If `HRMS_API_BASE_URL` or `HRMS_API_KEY` is unset, POS sends nothing and reports HRMS as `off`. That is not treated as an error, so POS works without HRMS. Hand keys over privately, never in chat, tickets or commits.

**Rotating the change-call key:** set the new value in HRMS (`POS_SYNC_KEY`) and in POS (`HRMS_API_KEY`) at the agreed moment, then click **Sync branches** to check it works.

## 4. In POS

- After each branch save, api-pos sets `X-Hrms-Sync` to one of:
  - `ok`
  - `failed`
  - `off` (not configured)
  - `skipped` (nothing HRMS uses changed)
- It sets `X-Scms-Sync` as before. A failure never undoes the save.
- **Sync branches** (`POST /api-pos/locations/sync`, owner only) does a full push to SCMS and a `resync` to HRMS together. It returns `{ scms: {...}, hrms: {...} }`, with `502` only when every configured system failed. `POST /api-pos/locations/sync-to-scms` still works as before.
- Code:
  - `Applications/Services/HrmsBranchListService.cs` (the list)
  - `HrmsBranchChange.cs` (what counts as a change)
  - `LocationSyncService.cs` (SCMS and HRMS together)
  - `Infrastructures/Externals/HrmsApiClient.cs`
  - `HrmsIntegrationController.GetBranches`
  - Tests: `tests/ApiPos.Tests/HrmsBranchSyncTests.cs`

## 5. Staff reassignment: `POST {HRMS_API_BASE_URL}/api/pos/staff/reassigned`

When an admin assigns a staff member to a different branch under **Locations → Staff**, POS tells HRMS straight after the save. It uses the same key and headers as the change call.

```json
{
  "sentAt": "2026-12-09T06:30:00Z",
  "portalUserId": "8b1f…",
  "branchId": 5,
  "previousBranchId": 2,
  "assignedAt": "2026-12-09T06:30:00Z"
}
```

- `portalUserId` is the Enterprise Portal user id, the same id HRMS links to an Employee under POS account links.
- `previousBranchId` is null for a first assignment.
- POS sends the call only when the new branch is a **Store or Bazaar** and is not the one the person already had. An assignment to the Commissary is not sent, because HRMS keeps kitchen staff on its own site. Removing an assignment is not sent either, because being unassigned in POS doesn't mean the person stopped working there.
- HRMS changes the linked Employee's workplace and Branch and writes an employment-history entry by "POS", dated the Manila day of `assignedAt`. It answers `200` with what it did:

| `outcome` | Meaning |
|---|---|
| `moved` | The Employee's workplace was changed. |
| `unchanged` | HRMS already had them there. |
| `not-linked` | No Employee is linked to this POS account in HRMS. HR links it under Performance → POS account links. |
| `unknown-workplace` | HRMS doesn't have the branch yet. Click **Sync branches**, then assign again. |
| `closed-workplace` | The branch is closed in HRMS. |
| `not-working` | The linked Employee has left (resigned, terminated or AWOL). HRMS doesn't change their record. |

- POS sets `X-Hrms-Sync` on the assignment response (`ok`, `failed`, `off` or `skipped`), plus `X-Hrms-Outcome` when HRMS answered. A failure never undoes the assignment. POS doesn't retry. HRMS's **Sales at a different branch** item in Needs attention catches a missed move once the person sells at the new branch.
- Code: `HrmsStaffMove.cs` (what counts as a move), `LocationSyncService.NotifyHrmsStaffAsync`, `HrmsApiClient.NotifyStaffReassignedAsync`, `LocationController.AssignUserLocation`.

## 6. Joint test checklist

- [ ] `GET .../hrms/branches` with no key or a wrong key gets 401. With the right key it gets 200, the Commissary is absent, and closed branches show `isActive: false`.
- [ ] Add a store in POS. `X-Hrms-Sync` is `ok`, and the store appears in HRMS.
- [ ] Rename it. HRMS shows the new name.
- [ ] Close it. HRMS shows it as Closed, and its employees appear in Needs attention.
- [ ] Reopen it. It is back in the HRMS dropdowns.
- [ ] Toggle "Allow multiple employees". `X-Hrms-Sync` is `skipped`, and HRMS receives nothing.
- [ ] Assign a cashier who is linked in HRMS to another store. `X-Hrms-Sync` is `ok` and `X-Hrms-Outcome` is `moved`. HRMS shows the new Branch, with an employment-history entry by POS.
- [ ] Assign the same cashier to the same store again. `X-Hrms-Sync` is `skipped`.
- [ ] Put a wrong key in HRMS. The POS save still succeeds, and the admin sees "HRMS sync failed". After fixing the key, **Sync branches** succeeds.
