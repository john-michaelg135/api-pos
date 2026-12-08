# Probe: Anomaly alerts (issue #49)

Anomaly alerts replace Probe's old "Unusual activity" panel. The detector and the model trainer were extracted from
ms-pos-probe (`ai-service/app/services/anomaly_engine.py`, `scripts/train_iforest.py`) into api-pos. **POS builds,
trains, deploys and runs them with ms-pos-probe absent and offline**; nothing in api-pos calls or imports it. The
only place that names it is `ml/probe_anomaly/reference/`, which was used once to capture the source's answers as
test fixtures (see [Parity with the source](#parity-with-the-source)).

Alerts are suggestions for review. Nothing here changes an order, a refund, a void or a price.

## Who does what

| Piece | Where | Does |
|---|---|---|
| Detector | `Applications/Probe/Anomaly/ProbeAnomalyEngine.cs` | The source checks, thresholds, wording and dedup keys, in C#. |
| Model scoring | `Applications/Probe/Anomaly/ProbeIsolationForest.cs` | Loads a version 2 artifact and scores orders exactly as scikit-learn does. |
| Scanner | `Applications/Probe/Anomaly/ProbeAnomalyScanner.cs` | Reads POS records, runs the detector, stores new alerts, moves the watermark. |
| Scheduler | `ProbeAnomalyScanBackgroundService` | **The only thing that scans.** Every `PROBE_ANOMALY_SCAN_MINUTES` (default 10; 0 turns it off), first tick 30 s after start. |
| Reader | `ProbeAnomalyAlertService` | Lists, explains and sets the status of stored alerts. Reading never scans. |
| Trainer | `ml/probe_anomaly/train_iforest.py` | Trains one Isolation Forest per sales channel from POS order history and writes the artifact. |

## The checks

Same constants as the source (`ProbeAnomalyEngine`), with Philippine days (UTC+8):

- **Sales**, per channel (walk-in store, bazaar, institutional, online), against the last **90 days**. Robust z-score of
  amount and units (Medium at 3.5, High at 6), size against the typical order (3× / 5×), a sale at an hour the branch
  rarely sells (walk-in and bazaar, 0.5% of at least 100 sales), institutional orders under 20 kg, a short
  downpayment, and the model (`model-outlier`). A channel's baseline is the branch's own with at least 30 orders,
  otherwise the channel across all branches with at least 20.
- **Refunds**: self-approved, oversized against the order, bursts of 3+ in a day.
- **Voids**: bursts of 3+ in a day.
- **Cashier patterns** over 30 days: Senior/PWD discount share (8+ sales, 30%+ and 3× the branch), void and refund
  request rates (10+ sales, 3+ requests, 10%+ and 3× the branch).

Bursts, rates and discount patterns are **aggregate** alerts: they cover several records, so the panel shows the
total and links the latest order only.

## Storage, retries and replays

Migration `AddProbeAnomalyAlerts` (additive) creates:

- `ProbeAnomalyAlerts`: one row per alert. `AlertId` is `ALT-` + the first 12 hex digits of SHA-256 of the dedup key,
  so the same finding always gets the same ID. `DedupKey` is unique. `Details` (jsonb) keeps the explanation,
  findings, figures and model score. `Status` is `New`, `Reviewed` or `Dismissed`, with who changed it and when.
- `ProbeAnomalyScanState`: one row (`anomaly`) with the watermark, the last attempt and success, the last error, the
  number of failures in a row, the model in use and any model problem.

Rules that keep alerts and review decisions safe:

- A scan **only inserts dedup keys it has never stored**. A replay, an overlapping scan or a retry never touches an
  existing alert, so a Reviewed or Dismissed alert stays that way.
- The watermark moves **in the same save** as the new alerts. If the save fails, nothing moves; the change tracker is
  cleared, the failure is recorded, and the next tick reads the same records again.
- **History replay** (day by day over the last 365 days, with 90-day baselines as of each day) runs on the first scan,
  and again when the engine version or the model artifact changes. After it, incremental scans read records changed
  since the watermark.
- The old `ProbeUnusualDismissals` and `ProbeUnusualExplanations` tables are kept, unused, so nothing is lost.

## API (`ProbeController`)

Manager and POS Manager see their assigned branches; General Manager, Admin and CEO see every branch. Every answer
is `Cache-Control: private, no-store`.

| Method | Path | |
|---|---|---|
| GET | `/api-pos/probe/anomaly-alerts?locationId=&page=1&pageSize=10&status=New` | Newest first, up to 50 a page. `status` is `New`, `Reviewed`, `Dismissed` or `All`. Returns `alerts`, `total`, `page`, `pageSize`, `totalPages`, `statusCounts` and `scan` (`lastSuccessAt`, `failing`, `historyReplayed`, `modelArtifactId`). A `page` past the last one answers with the last page, and `page` says which (issue #78). |
| GET | `/api-pos/probe/anomaly-alerts/{alertId}?locationId=` | One alert with `explanation`, `findings`, `figures`, `modelScore` and `link`. The link is set only when the order exists and the viewer may open its branch. |
| PUT | `/api-pos/probe/anomaly-alerts/{alertId}/status` | Header `x-pos-probe-alert: 1`, body `{ locationId, status }`. The status is shared: everyone who sees the branch sees it. |
| GET | `/api-pos/probe/anomaly-model?locationId=` | The model accuracy report Probe shows: `deployed` (and `problem` when not), `artifactId`, `trainedAt`, `trainedUntil`, `trainingDays`, `contamination`, every channel with `trained` and `trainingOrders`, the trainer's `metrics` (`precision`, `recall`, `f1`, `confusionMatrix` as [[normal kept, normal flagged], [unusual kept, unusual flagged]], `labelSource`), and `reviews`: the New, Reviewed and Dismissed counts of this model's own alerts in the viewer's branches, and `scan` (see [Automatic retraining](#automatic-retraining-issue-53)). |
| GET | `/api-pos/probe/model-check` | The same report for every branch, for the retraining workflow. `Authorization: Bearer $PROBE_CRON_SECRET`, no Portal session; 401 otherwise. |

An alert at a branch the viewer can't see answers **404 `Alert not found.`**, the same as an ID that doesn't exist.

The Copilot reads the same table: the New count and the five newest New alerts. If the table can't be read, it says
nothing about alerts rather than "none". An order a person asks about is looked up by its order number in the same
scope, whatever its status (issue #55); see PROBE-INSIGHTS.md.

## Training and deploying a model

From api-pos, with Python 3.12+:

```sh
python -m venv ml/.venv
ml/.venv/Scripts/python -m pip install -r ml/requirements.txt       # numpy 2.3.0, pandas 2.3.0, scikit-learn 1.7.0, psycopg2
ml/.venv/Scripts/python -m ml.probe_anomaly.train_iforest            # last 180 days, read-only, from DATABASE_URL or POSTGRES_*
```

Options: `--as-of 2026-12-01T00:00:00Z` (end of the window), `--contamination 0.01`, `--out-dir DIR`,
`--orders-json FILE` (history exported as JSON instead of the database). Exit code 3 means no channel had the 40
orders it needs; nothing is saved, and rules and statistics still run.

The artifact `iforest_<UTC stamp>.json` goes to `PROBE_ANOMALY_MODEL_DIR` (default `api-pos/probe-models`, which is
copied into the published app). The API picks up the newest file on its next scan without a restart, and a new
artifact triggers a history replay. With no artifact, or a corrupt one, scans still run on rules and statistics, and
`ModelProblem` on the scan state says why.

## Automatic retraining (issue #53)

`.github/workflows/probe-model-training.yml` trains, publishes, deploys and verifies a new model every week, with no
developer running Python, copying a file or deploying by hand. It runs on GitHub, not in the API, so it works while
the Render instance is asleep and costs the API nothing.

### What a run does

| Job | Does | If it fails |
|---|---|---|
| `train` | Python 3.12, `ml/requirements.txt`, then `python -m ml.probe_anomaly.train_iforest --out-dir <empty temp dir> --summary-json …` against `DATABASE_URL` (read-only session). Requires exactly one new `iforest_*.json`, version 2, whose file name, `artifact_id` and summary agree, with at least one trained channel. The file is kept as the workflow artifact `probe-model` (30 days). | Database, dependency or export-check failures stop here. Nothing is published; scans keep the deployed model. |
| `publish` | Commits `probe-models/<artifact_id>.json` to `main` as `github-actions[bot]` (`contents: write`). If `main` moved, it rebases and tries again (3 attempts). If the same file is already there (a retry), it doesn't commit twice. | The summary says **Publication failed**. Use *Re-run failed jobs*: it publishes the same verified file. |
| `deploy` | Triggers Render (the `RENDER_DEPLOY_HOOK_URL` deploy hook if set, otherwise Render's auto-deploy of the push to `main`), then polls `GET /api-pos/probe/model-check` every 30 s for up to 40 min until the API reports `deployed: true` and the new `artifactId`. It then waits up to 15 min more for the scanner to finish its history replay with the model (`scan.historyReplayed`). | **Activation failed**, with the expected and the served artifact IDs. Use *Re-run failed jobs* to redeploy and check the same artifact. A model that is active but whose replay hasn't finished is a warning, not a failure: the next scan finishes it. |

Exit code 3 from the trainer (no channel had 40 orders) is a **skipped** run: the summary says so, nothing is published,
and the deployed model stays. Channels under 40 orders in a successful run are listed as skipped; they keep rules and
statistics.

The run summary shows the training window, the orders loaded, eligible orders and the outcome for every channel, the
artifact ID, the proxy-label precision, recall and F1, the published commit and the deployment outcome. Logs never
contain the connection string (the secret is masked, and so are its host, user and password), the cron secret or any
order record: the summary file holds counts only.

`scheduled` and manual runs share the concurrency group `probe-model-training` without cancelling each other, so two
runs never publish competing artifacts: the second waits for the first.

### The model check

`GET /api-pos/probe/model-check` with `Authorization: Bearer $PROBE_CRON_SECRET` returns the same report as
`GET /api-pos/probe/anomaly-model`, for every branch. A workflow has no Portal session, so this route takes the
scheduler's secret instead, like the morning run (`/api-pos/probe/insights/run`); the Portal-session route is
unchanged. The answer holds counts only, no order, alert or person.

Both reports now include `scan`: `lastSuccessAt`, `failing`, `scannedWithArtifactId` (the model the latest scan used)
and `historyReplayed` (true once the history replay with *this* model finished). The Probe page identifies the
active model by its "Trained" date (the file name is kept off the page on purpose) and, while a new model's replay is
still running, says that more alerts may appear.

### Setting it up (once)

Repository secrets (Settings → Secrets and variables → Actions):

| Secret | Value |
|---|---|
| `PROBE_TRAINING_DATABASE_URL` | A **read-only** Postgres URL for `pos_db` (Neon: a role with `SELECT` only), e.g. `postgresql://probe_trainer:…@ep-….neon.tech/pos_db?sslmode=require`. Exposed to the training step only, as `DATABASE_URL`. |
| `PROBE_API_URL` | Already set for the morning run: the api-pos base URL. |
| `PROBE_CRON_SECRET` | Already set: the same value as on Render. |
| `RENDER_DEPLOY_HOOK_URL` | Optional. Render → api-pos → Settings → Deploy Hook. Set it if auto-deploy is off; with auto-deploy on, leave it unset so one push makes one deploy. |

Deployment permissions: the workflow pushes with the built-in `GITHUB_TOKEN`, so *Settings → Actions → General →
Workflow permissions* must allow the job's `contents: write` (it does for this repository; the workflow asks for it
itself). `main` has no branch protection today. If protection is added, allow `github-actions[bot]` to push, or the
`publish` job fails with **Publication failed** and nothing is deployed. Pushes made with `GITHUB_TOKEN` don't start
other workflows, but Render's GitHub app still sees them, so auto-deploy works. Check that the first run's `deploy`
job reaches **Activated**: that proves the trigger works with these credentials.

### Schedule, manual runs, pausing

- **Schedule:** Sundays 02:00 Asia/Manila = `0 18 * * 6` (Saturday 18:00 UTC). GitHub can start scheduled runs late.
  `probe-warmup.yml` wakes the API at 01:55 on Sundays, but training needs only the database; the `deploy` job's own
  polling wakes the API when it needs it, so a late or failed warm-up doesn't affect the run.
- **Run now:** Actions → *Probe model training* → *Run workflow*. It takes the same path as the schedule. Optional
  `as_of` ends the training window at a given UTC time.
- **Pause / resume:** Actions → *Probe model training* → ⋯ → *Disable workflow* (or `gh workflow disable
  probe-model-training.yml`); *Enable workflow* / `gh workflow enable probe-model-training.yml` turns it back on.
  GitHub also disables schedules after 60 days without repository activity; enabling it again is the same step.
- **Redeploy a model already on `main`:** *Run workflow* with `deploy_only_artifact_id = iforest_…`. It skips
  training, triggers the deploy and runs the same activation check. It refuses an ID that isn't the newest file in
  `probe-models/`, since that is the one the API loads.

### Rollback

The API loads the **newest** `iforest_*.json` by name, so rolling back means removing the newer file(s), not adding
an old one:

1. Find the bad model's commit: `git log --oneline -- probe-models/` (`chore(probe): publish anomaly model iforest_…`).
2. `git revert <commit>` and push to `main` (or open and merge a PR). The previous artifact is now the newest file.
3. Actions → *Probe model training* → *Run workflow* with `deploy_only_artifact_id` set to the previous artifact ID.
   The run deploys and passes only when the API serves that ID.
4. The scanner sees the model change and replays history with the previous model. It only inserts alerts it has never
   stored, so Reviewed and Dismissed alerts keep their status. Alerts the bad model raised stay in the list as
   history; dismiss them if they are wrong.

Tested on a copy of the repository on 2026-12-07: publishing and retrying the same artifact made one commit; the
deploy step refused an ID that wasn't the newest file; after a revert, the previous ID passed it.

### What the figures mean

Precision, recall and F1 in the summary and the report measure **agreement with statistical proxy labels** (an order
whose amount, units or price per unit is a robust z-score of 3.5 or more within its channel). There are no confirmed
fraud labels, so they are a sanity check, not a fraud detection rate. Retraining learns from order history only;
managers' Reviewed and Dismissed decisions stay with the alerts for tracking and aren't used as training labels.

### Artifact format (version 2)

```json
{ "version": 2, "artifact_id": "iforest_…", "feature_names": ["log_total","log_units","log_unit_price","has_discount","hour_sin","hour_cos"],
  "contamination": 0.01, "training_days": 180, "trained_until": "…", "trained_at": "…", "metrics": { … },
  "segments": { "Store": { "n": 516, "threshold_high": …, "scaler": { "mean": […], "scale": […] },
                           "forest": { "offset": …, "max_samples": 256, "denominator": …,
                                       "trees": [ { "left": […], "right": […], "feature": […], "threshold": […], "leaf": […] } ] } } } }
```

`leaf` holds each node's path term (its depth plus the average path length of the samples that reached it, minus 1),
and `denominator` is the number of trees × the average path length for `max_samples`. Scoring: scale, cast to float32,
walk each tree (left when `x[f] <= threshold`), sum the leaf terms, then `score = -(2^(-sum / denominator)) - offset`.
High below `threshold_high`, Medium below 0.

**Tolerance:** the trainer re-scores every training order from the JSON and refuses to save if any differs from
scikit-learn by more than `1e-9`. The C# tests hold the same `1e-9` against scores the source engine produced.

## Parity with the source

Fixtures in `tests/ApiPos.Tests/Fixtures/ProbeAnomaly/`, regenerated with:

```sh
ml/.venv/Scripts/python -m ml.probe_anomaly.reference.make_fixtures              # seeded POS records
<ms-pos-probe>/ai-service/venv/Scripts/python -m ml.probe_anomaly.reference.capture_reference --source <ms-pos-probe>/ai-service
```

The second command is a migration check only; POS never needs it to run. It trains `iforest_fixture.json` with the POS
trainer, scores the held-out orders with the source engine, and runs the source's `scan_history` on both scenarios.

`ProbeAnomalyTests` (16 tests) checks: the same 13 rules-scenario alerts and 3 model-scenario alerts as the source,
with the same keys, risk, reasons and figures; held-out model scores within `1e-9`; the fallback without an artifact
and with a corrupt one; replay and overlapping scans keep review decisions; a failed save keeps the watermark; scope
and 404 parity for Manager, General Manager and CEO; reading never scans.

## Standalone end-to-end run (2026-12-05)

Run from a clean worktree of `feat/49-probe-anomaly-alerts` (commit `111631b`), with ms-pos-probe not running
(nothing on ports 8000, 5020 or 3000) and not on the path, against a throwaway database that was dropped afterwards:

1. `RUN_DB_MIGRATIONS=true POSTGRES_DB=pos_anomaly_e2e PROBE_ANOMALY_MODEL_DIR=<empty dir> PROBE_ANOMALY_SCAN_MINUTES=1 dotnet run`
   with a stand-in Portal for the session check. Migrations applied; the scheduler ran with no model.
2. Loaded the model scenario's 611 orders (180 days, Antipolo Store Branch and Cainta Branch).
3. `ml/.venv/Scripts/python -m ml.probe_anomaly.train_iforest --as-of 2026-12-01T00:00:00Z`: Store 516 and Online 95
   orders, export check difference 0, artifact `iforest_20261204_231409`.
   The API logged `Probe anomaly model iforest_20261204_231409 loaded with channels Store, Online` and replayed history:
   `365 days, 611 orders, 7 alerts found, 7 new`.
4. Inserted the 6 held-out orders as new sales. The next scheduled tick:
   `6 orders and 0 refunds checked, 3 alerts found, 3 new`.
5. `GET /api-pos/probe/anomaly-alerts` as a Manager of Antipolo: 10 alerts, newest first, including
   **`ALT-1d11e1f68c4b`** (High, ORD-20261201-5614), the same ID the fixtures expect.
   `GET /api-pos/probe/anomaly-alerts/ALT-1d11e1f68c4b`: findings `unusual-hour` (Medium) and `model-outlier` (High),
   `modelScore` -0.029240719011773164 (source: -0.029241), link `/order-management?orderId=5614`.
6. `PUT …/ALT-1d11e1f68c4b/status {"status":"Reviewed"}` as the Manager; a General Manager then read `Reviewed`, changed
   by the Manager. The Manager asking for Cainta's alerts got 403.
