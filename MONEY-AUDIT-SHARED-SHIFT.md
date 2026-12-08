# Money Audit: one shared drawer per branch per day (issue #42)

A branch has **one shift per business day**: one opening float, one drawer, one Money Audit row. The cashier
opens it; a manager covering the register sells into the same shift; the cashier resumes. Every sale names who
rang it up (`Orders.SubmittedBy`), and the shift keeps who opened it (`CashierName`) and who counted and closed it
(`EndShiftCashierName`).

Expected cash = **opening cash + cash received − change given − approved cash refunds**. Change a customer lets
the store keep stays in the drawer. GCash is reported separately and never counts toward the drawer.

## What went wrong

| Where | Cause | Effect on the audit |
| --- | --- | --- |
| web-pos checkout | Sales Processing always used the staff member's primary branch. A manager assigned to several branches who covered a register at a non-primary branch rang the sales up under their primary branch. | The covered drawer came up **short** by the manager's cash sales. The manager's primary branch showed sales that never went into its drawer, and an **over** if it had a shift. |
| api-pos shift key | The unique key was staff + name + branch + day, so two logins could each open a shift (two floats, two rows) for the same drawer. Both rows counted every payment at the branch. | The opening float and sales were **doubled** in the summary and export. |
| api-pos totals | A shift still open after midnight counted sales up to "now", into the next business day, until the end-of-day sweep closed it. | The next day's sales also showed in the previous day's live row. |

Fixed by: a branch picker in Sales Processing for staff with more than one branch (web-pos), a unique
`(LocationId, BusinessDate)` index and returning the open shift to a second opener (409, with the shift), and
capping every shift at the end of its business day. Approved itemized cash refunds now use the amount actually
handed back (`RefundRequests.RefundAmount`). Covered by `tests/ApiPos.Tests/ShiftCashPostgresTests.cs`
(set `POS_TEST_POSTGRES`).

## Checking shifts recorded before the fix

The queries only read. Run them before deploying migration `OneStartingCashShiftPerBranchDay`, which refuses to
apply while query 1 returns rows.

**1. Two shifts for one branch and day** (doubled float and sales):

```sql
SELECT "LocationId", "BusinessDate", COUNT(*) FROM public."StartingCashEntries" GROUP BY 1,2 HAVING COUNT(*) > 1;
```

**2. Sales rung up under another branch** (on a day that branch had no shift but another of the same
person's branches did):

```sql
WITH sale AS (
  SELECT o."OrderId", o."OrderNumber", o."LocationId", o."SubmittedBy", o."TotalAmount", o."PaymentMethod",
         (p."PaidAt" AT TIME ZONE 'Asia/Manila')::date AS day
  FROM public."Orders" o JOIN public."Payments" p ON p."OrderId" = o."OrderId" AND p."PaymentStatus" IN ('Success','Paid')
  WHERE o."OrderSource" = 'POS' AND o."OrderStatus" NOT IN ('Voided')
)
SELECT s.day, s."LocationId" AS sold_at, ul."LocationId" AS other_branch, su."DisplayName", COUNT(*) AS sales, SUM(s."TotalAmount") AS amount
FROM sale s
JOIN public."PosStaffUsers" su ON su."Id" = s."SubmittedBy"
JOIN public."PosUserLocations" ul ON ul."AuthUserId" = su."AuthUserId" AND ul."LocationId" <> s."LocationId"
WHERE NOT EXISTS (SELECT 1 FROM public."StartingCashEntries" e WHERE e."LocationId" = s."LocationId" AND e."BusinessDate" = s.day)
  AND EXISTS (SELECT 1 FROM public."StartingCashEntries" e WHERE e."LocationId" = ul."LocationId" AND e."BusinessDate" = s.day)
GROUP BY 1,2,3,4 ORDER BY 1 DESC;
```

**3. Counted shifts that are off, with sales by staff assigned to several branches**:

```sql
SELECT e."Id", e."LocationId", e."BusinessDate", e."EndShiftAmount" - e."ExpectedCash" AS variance
FROM public."StartingCashEntries" e
WHERE e."EndShiftAmount" IS NOT NULL AND e."EndShiftAmount" <> e."ExpectedCash"
  AND EXISTS (
    SELECT 1 FROM public."Orders" o JOIN public."PosStaffUsers" su ON su."Id" = o."SubmittedBy"
    WHERE o."LocationId" = e."LocationId" AND (o."CreatedAt" AT TIME ZONE 'Asia/Manila')::date = e."BusinessDate"
      AND (SELECT COUNT(*) FROM public."PosUserLocations" ul WHERE ul."AuthUserId" = su."AuthUserId") > 1)
ORDER BY e."BusinessDate" DESC;
```

## Correcting a record

Nothing here is corrected automatically. For each row the queries return:

1. Match every sale to its receipt and its `Payments` row (amount, channel, `PaidAt`, tender and change) and to the
   drawer it physically went into. If you can't tell which drawer it was, flag the shift for review rather than
   guess.
2. Duplicate shifts (query 1): keep the entry whose opening float was actually in the drawer, normally the
   earliest. Copy any physical count (`EndShiftAmount`, `EndShiftAt`, `EndShiftAuthUserId`, `EndShiftCashierName`)
   onto it if it was recorded on the other entry, then delete the other entry. Record what you did in the audit log.
3. Sales under the wrong branch (query 2): correct `Orders.LocationId` only when the receipt and the staff
   member's own account confirm where the sale was made. Leave `SubmittedBy` unchanged.
4. Never change a physical count. The Money Audit recomputes expected cash and variance from payments, so a
   corrected order or a removed duplicate shows up after a refresh.

## Several employees at one branch (issue #72)

Each branch has an **Allow multiple employees** setting (`Locations.AllowMultipleEmployees`). Bazaars start with
it on and other new branches start with it off. When it is off, the branch takes **one employee per role**, using
the role the Enterprise Portal reports. A second cashier, for example, is refused with a 409 that names the
employee already assigned, and nobody else's assignment changes. Turning the setting off is refused with the
same kind of 409 while two employees share a role. Both checks hold a row lock on the branch, so simultaneous
requests take turns. Migration `AllowMultipleEmployeesPerLocation` turns the setting on for every bazaar and for
any other branch that already has more than one employee. Roles live in the Portal, so that branch keeps its
roster, and a general manager can turn the setting off later if the roster allows it.

Everyone at the branch sells into its one shift. `GET api-pos/starting-cash/{id}/sales` lists every payment the
shift counts, oldest first, with the receipt, time, amount, payment method and **Rung up by** (from
`Orders.SubmittedBy` → `PosStaffUsers`, so a later transfer doesn't change it). A sale with no recorded operator
shows **Unknown employee** and still counts. The list reads the same rows as the shift totals, so each payment is
counted once in both.
