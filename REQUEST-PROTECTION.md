# Repeated-request protection (issue #66)

A cashier double-taps **Complete Payment**, a terminal loses a response, or two managers act on the same order at
once. Each case has its own guard. A short cooldown only answers the first one.

## Order, refund and void decisions: exactly once

`Applications/RequestProtection/OrderDecisionRunner.cs` runs these decisions:

- approve / reject order
- status change (ship, cancel)
- COD and institutional delivery confirmation
- request / approve / reject refund, on **both** `order-management/orders/{id}/…-refund` and `refunds/{id}/…`
- request / approve / reject void

For each decision, in one transaction:

1. **Lock the order row** (`SELECT … FOR UPDATE`). A second terminal waits, then sees the first one's result. Refund
   decisions on the Refunds routes lock the parent order too, so the two refund entry points can't both decide.
2. **Check the operation key.** The terminal sends an `Idempotency-Key` header (a UUID kept for one decision
   attempt).
   - If the key is already recorded, the answer is the recorded result (HTTP 200, `Idempotent-Replayed: true`),
     after role, branch and (for PIN decisions) the manager PIN are checked again.
   - If the key was used with another action, order or inputs, the answer is **422**. PINs are never part of the
     stored input hash.
3. **Apply the decision** through the existing service, effects included (stock, refund rows, history). If the
   order is no longer in the expected state, everything rolls back and the answer is **409**:
   `{ message, conflict: true, currentStatus, paymentStatus, order }` (refunds: `{ …, refund }`).
4. **Write the operation record** (table `OperationRecords`), then commit everything together.

None of this depends on the rate-limit middleware, so it holds with `RATE_LIMIT_ENABLED=false`.

**Complete Payment** keeps its existing guard (issue #28):
- `attemptId` in the body.
- The unique GCash evidence index: one final payment per order.

On top of that:
- A recorded attempt sent again with a *different* reference is refused (409, `field: "reference"`).
- After a lost response, the terminal asks `GET order-management/orders/{id}/complete-payment/{attemptId}`:
  `{ settled, paymentStatus, orderStatus, order }`. That GET is not throttled.

## Short-window throttles

`[RateLimit]` answers **429** with `Retry-After` and `{ message, retryAfterSeconds }`. A 429 is only how long to wait,
not the outcome.

- **Per target.** The decisions above use `Target = "orderId"` (or the refund `id`), so a manager can approve order A
  and then order B straight away.
- **Shared.** Counts live in the API database (`RateLimitBuckets`, one atomic `INSERT … ON CONFLICT` per request).
  Every replica sees one allowance, and a restart keeps a running cooldown.
- **Outage.** If the database can't be reached, each replica falls back to its own memory for 30 s at a time and
  logs a warning.
- **Retries pass.** On actions with `HonorsOperationKey`, a retry carrying the key that opened the cooldown goes
  through to its recorded result.

Settings (render.yaml):

| Variable | Default | |
|---|---|---|
| `RATE_LIMIT_ENABLED` | `true` | `false` turns throttles off |
| `RATE_LIMIT_STORE` | `shared` | `memory` = per process |
| `RATE_LIMIT_POLICY_TRANSACTION_WINDOW_SECONDS` | `5` | per manager, action and order |
| `RATE_LIMIT_POLICY_REPORT_SEND_WINDOW_SECONDS` | `30` | new manual Sales Report sends, per signer |

## Manual Sales Report sends

- A confirmation key already on record is answered first, and never counts toward the cooldown.
- A genuinely new send counts against the signer's cooldown. The confirmation key holds the cooldown, so two
  concurrent clicks of one confirmation both pass and the unique index keeps one submission and one email.
- During the cooldown the status lookup still answers.
- An uncertain mailer answer is never re-sent automatically (unchanged).
- The 10 PM scheduled Sales Summary doesn't go through this path.

## PROBE generation capacity

Copilot answers and the morning insight run share `PROBE_GENERATION_CAPACITY` slots across replicas (table
`ProbeGenerationLeases`, taken under a transaction-scoped advisory lock).

- **Busy Copilot.** When every slot is taken, Copilot answers **503** `{ limit: "busy", retryAfterSeconds }` *before*
  reserving a question, so it uses none of the daily 40.
- **Daily cap.** The daily cap stays **429** `{ limit: "daily" }`.
- **Busy morning run.** The run gets 503 + `Retry-After`, and the workflow's curl retries.
- **Release.** A slot is released on success, failure and cancellation. A running generation renews it. If a worker
  dies, its slot expires after `PROBE_GENERATION_LEASE_SECONDS`.
- **Reads.** Reading stored insights never takes a slot.
