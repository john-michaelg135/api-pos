# Probe: AI insights and anomaly alerts (issue #39)

Probe is a page in web-pos, under OVERVIEW after the Dashboard. It shows what changed at a branch in the last 7 or 30
days, which products or requests need a look, and anomaly alerts for sales, refunds and voids
(issue #49, see `PROBE-ANOMALY-ALERTS.md`). It is ported from CREOMS AI insights
(`fjdvm/epic-crms`, `docs/ai-insights.md`) with rules for POS data. **Suggestions only:** nothing in Probe changes an
order, a refund, stock or a price.

## Who opens it

Decided by **Role**, not by an Enterprise Portal Module grant (`ProbeAccess`, `PortalSessionMiddleware`). The person still
needs a valid POS session; any POS Module the Portal confirms proves who they are.

| Role | Scope |
|---|---|
| Manager, POS Manager | Their assigned branches; primary first. Another branch is 403. |
| General Manager | Every branch, or All branches. |
| Admin, CEO | Every branch. Their visits never cause a model call; they read kept text. |
| Anyone else | 403. |

## Endpoints (`ProbeController`)

All need the session and a Probe Role, and answer `Cache-Control: private, no-store`.

| Method | Path | |
|---|---|---|
| GET | `/api-pos/probe/scope` | Role and the branches the selector offers. |
| GET | `/api-pos/probe/insights?days=7&locationId=` | Newest stored run, minus the caller's dismissed cards, plus their answers. Never computes, never asks a model. |
| GET | `/api-pos/probe/insights/evidence?days=&locationId=&key=` | The records behind a card, read now. |
| POST | `/api-pos/probe/insights` | Header `x-pos-probe-insight: 1`, body `{ action: "dismiss" \| "feedback", days, locationId, key, helpful? }`. |
| GET | `/api-pos/probe/anomaly-alerts?locationId=&page=&pageSize=&status=` | Stored anomaly alerts, newest first. See `PROBE-ANOMALY-ALERTS.md`. |
| GET | `/api-pos/probe/anomaly-alerts/{alertId}?locationId=` | One alert with its explanation and evidence. |
| PUT | `/api-pos/probe/anomaly-alerts/{alertId}/status` | Header `x-pos-probe-alert: 1`, body `{ locationId, status }`. |
| POST | `/api-pos/probe/insights/run` | The morning run. `Authorization: Bearer $PROBE_CRON_SECRET`; no session. |

## The rules

Fixed constants in `Applications/Probe/ProbeRules.cs`; there is no setting.

**Insights** (per branch, and for all branches together). None with fewer than 30 completed sales in the period. Set `PROBE_MIN_ORDERS` (1 to 1000) on the server to change that number, for example to demo with little data; it applies from the next run. Each period covers whole Philippine days and ends at midnight before the run, so today's sales count from tomorrow's run.

| Card | Fires when |
|---|---|
| Stock | A branch's count lasts 5 days or less at the last 14 days' pace (High at 2 or less). |
| Sales | A variation sold 30%+ fewer units than the period before, from 10+ units. All branches: a branch's completed sales fell 20%+. |
| Refunds | 3+ units in refund requests (not rejected), 5%+ of units sold, and 2× the overall rate (High at 3×). |
| Payments | GCash or bank transfer orders still Pending 24+ hours after they were placed (High at 3+). |
| Losses | Approved losses and damage at selling price are 50%+ up and at least ₱500 (High at 2×). |
| Discounts | The Senior/PWD discount share of gross sales rose 5+ points (Watch at 10+). |

**Anomaly alerts** replaced Unusual activity in issue #49: api-pos scans on a schedule, stores each alert with a shared
review status, and the panel reads them. The checks are in `PROBE-ANOMALY-ALERTS.md`.

## The model

The morning run asks one model per period and scope. Anomaly alerts never call a language model: their explanation is
the checks' own text. Groq first (`GROQ_API_KEY`, `GROQ_MODEL`), then Gemini (`GEMINI_API_KEY` or `GOOGLE_GENERATIVE_AI_API_KEY`,
`GEMINI_MODEL`), one try each at temperature 0. All optional: without them the cards show the rules' own next steps.

- **Sent:** the period, the branch name, aggregate figures, and each card's own text and numbers, masked again.
- **Never sent:** customer names, Senior/PWD names or IDs, cashier names, GCash references, or order numbers.
- **Checked:** a sentence that quotes a number (in digits or words) not in its facts, or a link, is dropped.
- **Kept for review:** what was sent, the system prompt and the model, on `ProbeInsightRuns`.

## Morning run

`.github/workflows/probe-insights.yml` calls the run at 22:00 UTC (6:00 am PH), and can be started by hand. Set the
repository secrets `PROBE_API_URL` and `PROBE_CRON_SECRET`, and `PROBE_CRON_SECRET` on the server. A rerun the same
day replaces that day's rows.

## Tables

Migration `AddProbeInsights` (additive): `ProbeInsightRuns`, `ProbeInsightDismissals`, `ProbeInsightFeedback`,
`ProbeUnusualDismissals`, `ProbeUnusualExplanations` (the last two unused since issue #49, kept). Anomaly alerts:
migration `AddProbeAnomalyAlerts`.

## Copilot (issue #46)

A chat drawer on the Probe page only, ported from the CREOMS advisor (`features/ai-insights/advisor`). **Advice only:** it
reads the branch's stored Probe runs and live figures, and can't change anything or send a stock request.

| Method | Path | |
|---|---|---|
| GET | `/api-pos/probe/advisor` | `{ left, cap, configured }`: questions left today. |
| POST | `/api-pos/probe/advisor` | Header `x-pos-probe-advisor: 1`. Body `{ messages: [{ role, text }], locationId?, intent?, restockRef? }` (`intent: "restock"` for Predictive restocking; `restockRef` from the latest `done` that had one). Answers as NDJSON. |

**Stream events**, one JSON object per line: `restock` (the cards, sent first for Predictive restocking, and when the
model calls `restockForecast` to show or refresh the list), `text` (`delta`), `done` (`left`, `model`, and `restockRef`
when this answer showed cards), `cutoff` (the model failed partway; the question is given back) and `error` (`reason`, `retry`).

**Restock follow-ups (issue #96).** The cards an answer showed are kept on its question's row (`Restock`: every listed
item with its inputs, which were shown, when). A follow-up sends that row's id back as `restockRef`; it is read back only
for the same person and the same branch (or the same all-branches view), and the snapshot gives the model those figures
as they were then, each with its inputs and arithmetic, plus the rules the list is worked out by and a note that no
accuracy measure is kept for the forecast (the anomaly model's report is not about it). Anything else (another person's,
another branch's, a new chat) reads as "can't be read back" and the model says so. With an earlier list in the chat,
`restockForecast` shows cards only with `showCards: true`; its result is labelled as worked out now, with the changes
from the earlier list. Stored Probe runs carry the time they were worked out, so their stock isn't mixed with a list's.
An answer that comes out empty gets a fixed line, so cards never stand in for it.

**Predictive restocking** (`ProbeRestockForecast`). The AI predicts and code checks it:

1. Code reads each item that sold at the branch in the last 28 days: daily units, stock on hand and open stock requests
   (Sending, Submitted, Approved, In Transit). The pace uses the same sales as Probe's stock card.
2. The 15 soonest to run out at the plain pace go to the model (the Probe JSON client, Groq then Gemini), which predicts
   each one's sales over the next 10 days (3 days for the request to arrive plus 7 days of cover) with a one-line reason.
3. A prediction is kept only for an item that was sent, answered once, with a whole number from 0.5× to 2× of the plain
   pace over 10 days. A reason that quotes a number not in that item's facts, or a link, is dropped. Anything else uses
   the plain pace, and the card says **Average pace** instead of **AI forecast**.
4. Suggested request = predicted − on hand − already requested, 1 to 10,000. Listed when above 0; the 5 most urgent
   are shown and the rest counted. Items fully covered by open requests are counted, not listed.

Only a Manager or POS Manager gets the **Open a Stock Request** link
(`/stock-management?tab=levels&locationId=&variationId=&request=`); it opens the form filled in and never sends it.

**Chat model** (`ProbeChatModelClient`): the same `GROQ_*` and `GEMINI_*` keys, through their OpenAI-compatible chat
endpoints with streaming and tool calls. A provider that fails before its first text falls through to the next;
temperature 0.2, 900 output tokens, at most 5 rounds of look-ups, 45 seconds, no retries. With no keys, Predictive
restocking still shows the list (average pace) and a typed question gets 503. Prompts and provider errors are never logged.

**Look-ups**: `restockForecast`, `productSales`, `periodFigures`, `refundsFor`, `flaggedOrder`, all read-only and for the
caller's scope. No customer, cashier, reviewer, Senior/PWD or GCash reference is ever sent. Order numbers are sent only
for anomaly alerts in the caller's scope (issue #55), so Copilot can name the order it explains.

**Scope and grounding (issue #55)** (`ProbeAdvisorScope`):

- Every question is classified on the server. A request that is only code (any language or length, POS-themed or not)
  or an unrelated task gets a fixed redirect with one related question to ask instead. The model isn't asked and the
  question doesn't count against the daily cap. A branch question mixed with code is answered for the branch part only,
  and the model is told to decline the rest. "Which product code is running low?" is an inventory question.
- Fenced code a model writes anyway is left out as the answer streams, and earlier answers go back without their code.
- An order reference (`ORD-YYYYMMDD-####`) in the latest message, or for a follow-up the most recent one earlier, is
  looked up fresh in the caller's scope with `ProbeAnomalyAlertService.FindByOrderAsync`, whatever the alert's status.
  Copilot gets the status, findings, figures, what isn't recorded and a `/probe?alert=` link. An order at another branch
  reads exactly like an unknown one. Masking keeps order references and still masks phone numbers next to them.
- The Model accuracy report (`ModelReportAsync`, the same report and scope as the Probe page) is in every snapshot:
  training date and window, metrics against proxy labels, review counts at the branch, and the limits (no model, no
  metrics, no or few reviews, history replay pending, failed read). Copilot never suggests model settings or retraining.

**Daily cap**: 40 questions a person a Philippine day, reserved before the model is asked under a per-person advisory
lock. A failed answer gives the question back. Each answer is kept in `ProbeAdvisorMessages` (migration
`AddProbeAdvisor`, additive) with the look-ups used and the restock review, plus a `probe_advisor.asked` audit entry.
