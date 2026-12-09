# Keeping the API awake during business hours (issue #102)

api-pos runs on Render's **free** plan (`render.yaml`), which spins the instance down after about **15 minutes
without inbound requests**. The next request waits for a cold start, and the in-process Probe anomaly scanner
(Isolation Forest) doesn't run while the instance is asleep. `.github/workflows/probe-warmup.yml` keeps it awake
on weekdays while the stores are working.

## Schedule

All times are **Asia/Manila (UTC+8, no daylight saving)**. GitHub Actions cron runs in UTC.

| Manila time | UTC cron | What it is |
|---|---|---|
| 06:00–07:50 Mon–Fri, every 10 min | `*/10 22-23 * * 0-4` | Business hours. In UTC this is 22:00–23:50 **the day before** (Sun–Thu). |
| 08:00–20:50 Mon–Fri, every 10 min | `*/10 0-12 * * 1-5` | Business hours. Same UTC day (Mon–Fri). |
| 05:55 daily | `55 21 * * *` | Existing morning wake-up, a head start before 06:00. Unchanged. |
| 01:55 Sunday | `55 17 * * 6` | Existing wake-up before Sunday retraining. Unchanged. |

The last business-hours ping is 20:50, so the instance stays up until about 21:05 and then sleeps unless something
else calls it. 21:00 itself isn't pinged, and Saturday and Sunday get no business-hours pings. Other callers still
wake the API outside the window and aren't affected by this workflow: real users, the Sunday 02:00 model training
(`probe-model-training.yml`), and the Sales Summary runs at 22:00, 22:30 and 07:00 (`sales-summary-schedule.yml`).

**Why 10 minutes:** it's shorter than Render's 15-minute idle threshold. A single late or skipped run still leaves
the next one inside the window. Two missed runs in a row can let the instance sleep, and the next ping or request
wakes it.

**Checked:** a script stepped through every UTC minute from 2026-12-06 to 2026-12-21, plus the New Year samples
below. It matched the four cron lines against the Manila window: 90 pings on each weekday from
06:00 to 20:50, none on Saturday or Sunday, and none at 21:00. Sample timestamps:

| UTC | Manila | Fires? |
|---|---|---|
| Sun 2026-12-13 21:50 | Mon 05:50 | no |
| Sun 2026-12-13 22:00 | Mon 06:00 | yes, `*/10 22-23 * * 0-4` |
| Fri 2026-12-11 12:50 | Fri 20:50 | yes, `*/10 0-12 * * 1-5` |
| Fri 2026-12-11 13:00 | Fri 21:00 | no |
| Fri 2026-12-11 22:00 | Sat 06:00 | no |
| Thu 2026-12-31 23:50 | Fri 2027-01-01 07:50 | yes, `*/10 22-23 * * 0-4` |
| Fri 2027-01-01 00:00 | Fri 2027-01-01 08:00 | yes, `*/10 0-12 * * 1-5` |

## What a ping does

One read-only `GET {PROBE_API_URL}/health`, using the same step as the existing warm-up: 10 s connect timeout,
60 s per attempt to cover a cold start, and 2 retries 5 s apart. The job times out after 4 minutes. It never calls
training, the Sales Summary endpoint or any authenticated route, and the job has no token permissions
(`permissions: {}`).

- **Secret:** `PROBE_API_URL`, the api-pos base URL. It's already set for the existing warm-up, and GitHub masks it
  in logs.
- **Failure:** after the retries, `curl --fail` exits non-zero, so the run shows as **failed** in Actions. The
  output gives curl's error (for example `The requested URL returned error: 503`), never a credential.

## Limits

Scheduled pings are **best effort**:
- GitHub can start scheduled runs late, especially near the top of the hour, and may drop them when Actions is busy.
- GitHub disables schedules after 60 days without repository activity.
- A Render deploy or restart briefly interrupts the service whatever the pings do.

The 05:55 wake-up gives a head start but can't promise the API is ready at exactly 06:00.

## Usage impact

- **GitHub Actions:** about 90 runs per weekday, or roughly 1,950–2,100 a month, each well under a minute. The
  repository is **public**, so standard GitHub-hosted runners don't use any paid minutes. If it ever becomes
  private, this alone would use about the 2,000 free minutes a month (each job rounds up to a minute). Lengthen the
  interval or move to a paid plan before that happens.
- **Render free instance hours:** the free allowance is **750 hours a month per workspace**, shared by every free
  web service in it. This window keeps api-pos up about 15 hours per weekday, up to **about 345 hours** in a
  23-weekday month. With the existing wake-ups, the Sales Summary and real traffic, budget about **360–400 hours**
  for api-pos. That leaves roughly 350 hours for any other free services in the same workspace, such as
  `pos-probe-gateway` and `pos-probe-ai` from ms-pos-probe if they're there. Check usage on Render → Billing. If the
  allowance runs out, Render suspends **all** free services in the workspace until the month resets.

## Operating it

- **See runs:** Actions → *Probe API warm-up*, or `gh run list --workflow probe-warmup.yml`. Render → api-pos →
  Logs should show a `GET /health` about every 10 minutes during the window.
- **Run now:** Actions → *Probe API warm-up* → *Run workflow*, or `gh workflow run probe-warmup.yml`.
- **Pause:** `gh workflow disable probe-warmup.yml`, or Actions → ⋯ → *Disable workflow*. This also pauses the 05:55
  and Sunday 01:55 wake-ups. Training and the Sales Summary still wake the API themselves.
  `gh workflow enable probe-warmup.yml` turns it back on. To drop only the business-hours pings, remove the two
  `*/10` cron lines.
- **A failed run:**
  1. Open the run. A `(22)` error means the API answered with an error status: check Render → Logs and Events
     for a crash, a failed deploy or a suspended service. `(28)` is a timeout. `(6)`/`(7)` means the host
     couldn't be reached or resolved: check `PROBE_API_URL` and the Render service URL.
  2. A single failure followed by green runs is usually a slow cold start or a Render restart.

## Verification status

The cron lines were checked with the minute-by-minute script above. Still to do after merge, because schedules run
only from the default branch:
1. Start a manual run and confirm it's green.
2. On the first weekday, check that Actions shows runs about every 10 minutes from 06:00 to 20:50 Manila, and that
   Render logs show the matching `/health` requests with no cold start between them.
3. On the following Saturday, check that there are no runs except the 05:55 wake-up.
