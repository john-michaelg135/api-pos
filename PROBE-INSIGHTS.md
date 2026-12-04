# Probe: AI insights and Unusual activity (issue #39)

Probe is a page in web-pos, under OVERVIEW after the Dashboard. It shows what changed at a branch in the last 7 or 30
days, which products or requests need a look, and unusual activity happening now. It is ported from CREOMS AI insights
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
| GET | `/api-pos/probe/unusual-activity?locationId=` | `{ cards, unavailable }`, worked out now, top 5 after dismissals. |
| POST | `/api-pos/probe/unusual-activity` | Dismiss. Header `x-pos-probe-dismiss: 1`, body `{ locationId, key, numbers }`. |
| POST | `/api-pos/probe/unusual-activity/explain` | Header `x-pos-probe-explain: 1`, body `{ locationId, key }`. |
| POST | `/api-pos/probe/insights/run` | The morning run. `Authorization: Bearer $PROBE_CRON_SECRET`; no session. |

## The rules

Fixed constants in `Applications/Probe/ProbeRules.cs` and `ProbeUnusualActivityService.cs`; there is no setting.

**Insights** (per branch, and for all branches together). None with fewer than 30 completed sales in the period. Set `PROBE_MIN_ORDERS` (1 to 1000) on the server to change that number, for example to demo with little data; it applies from the next run. Each period covers whole Philippine days and ends at midnight before the run, so today's sales count from tomorrow's run.

| Card | Fires when |
|---|---|
| Stock | A branch's count lasts 5 days or less at the last 14 days' pace (High at 2 or less). |
| Sales | A variation sold 30%+ fewer units than the period before, from 10+ units. All branches: a branch's completed sales fell 20%+. |
| Refunds | 3+ units in refund requests (not rejected), 5%+ of units sold, and 2× the overall rate (High at 3×). |
| Payments | GCash or bank transfer orders still Pending 24+ hours after they were placed (High at 3+). |
| Losses | Approved losses and damage at selling price are 50%+ up and at least ₱500 (High at 2×). |
| Discounts | The Senior/PWD discount share of gross sales rose 5+ points (Watch at 10+). |

**Unusual activity** (worked out from current records on every request):

| Card | Fires when |
|---|---|
| Returns for one product | 3+ refund requests (Pending or Approved) for one variation at one branch in the last 7 days. |
| Requests waiting | More than 5 refund or void requests waiting at a branch, or the oldest waiting 24+ hours. |
| Voids by one cashier | One cashier filed 3+ void requests in the last 7 days. |
| Stock losses for one product | 3+ loss or damage records for one variation at one branch in the last 7 days. |

## The model

The morning run asks one model per period and scope; Unusual activity asks once per alert and again only when a number
grows. Groq first (`GROQ_API_KEY`, `GROQ_MODEL`), then Gemini (`GEMINI_API_KEY` or `GOOGLE_GENERATIVE_AI_API_KEY`,
`GEMINI_MODEL`), one try each at temperature 0. All optional: without them the cards show the rules' own next steps.

- **Sent:** the period, the branch name, aggregate figures, and each card's own text and numbers, masked again.
- **Never sent:** customer names, Senior/PWD names or IDs, cashier names, GCash references, or order numbers.
- **Checked:** a sentence that quotes a number (in digits or words) not in its facts, or a link, is dropped.
- **Kept for review:** what was sent, the system prompt and the model, on `ProbeInsightRuns` and `ProbeUnusualExplanations`.

## Morning run

`.github/workflows/probe-insights.yml` calls the run at 22:00 UTC (6:00 am PH), and can be started by hand. Set the
repository secrets `PROBE_API_URL` and `PROBE_CRON_SECRET`, and `PROBE_CRON_SECRET` on the server. A rerun the same
day replaces that day's rows.

## Tables

Migration `AddProbeInsights` (additive): `ProbeInsightRuns`, `ProbeInsightDismissals`, `ProbeInsightFeedback`,
`ProbeUnusualDismissals`, `ProbeUnusualExplanations`.

## Copilot (issue #46)

A chat drawer on the Probe page only, ported from the CREOMS advisor (`features/ai-insights/advisor`). **Advice only:** it
reads the branch's stored Probe runs and live figures, and can't change anything or send a stock request.

| Method | Path | |
|---|---|---|
| GET | `/api-pos/probe/advisor` | `{ left, cap, configured }`: questions left today. |
| POST | `/api-pos/probe/advisor` | Header `x-pos-probe-advisor: 1`. Body `{ messages: [{ role, text }], locationId?, intent? }` (`intent: "restock"` for Predictive restocking). Answers as NDJSON. |

**Stream events**, one JSON object per line: `restock` (the cards, sent first for Predictive restocking and whenever the
model calls `restockForecast`), `text` (`delta`), `done` (`left`, `model`), `cutoff` (the model failed partway; the
question is given back) and `error` (`reason`, `retry`).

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

**Look-ups**: `restockForecast`, `productSales`, `periodFigures`, `refundsFor`, all read-only and for the caller's scope.
No customer, cashier, Senior/PWD, GCash reference or order number is ever sent.

**Daily cap**: 40 questions a person a Philippine day, reserved before the model is asked under a per-person advisory
lock. A failed answer gives the question back. Each answer is kept in `ProbeAdvisorMessages` (migration
`AddProbeAdvisor`, additive) with the look-ups used and the restock review, plus a `probe_advisor.asked` audit entry.
