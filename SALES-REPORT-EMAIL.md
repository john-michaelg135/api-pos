# Emailing the signed Sales Report

The POS also emails the all-locations Sales Summary to the owner automatically every day at 10 PM; see
[Daily automatic Sales Summary](#daily-automatic-sales-summary-10-pm).

On **Sales Report**, a Manager or General Manager clicks **Submit**, signs, and clicks
**Submit report**. api-pos then:

1. rebuilds the report for that period and branch scope,
2. checks that it still matches the figures the signer reviewed,
3. renders the signed PDF, and
4. hands it to a small **Google Apps Script** running in a dedicated Gmail account, which emails one
   copy to the owner.

Managers use their normal POS login. They never type an address, and the server never takes a
recipient or an attachment from the browser.

No Google Cloud project, OAuth client or payment info is needed. Setup takes about 10 minutes.

## Setup

1. **Make the sender account.** Create a new free Gmail account just for POS reports, for example
   `brenraphaels.pos.reports@gmail.com`. Don't use it for anything else.
2. **Make a secret.** Generate a random string of at least 32 characters, for example
   `openssl rand -base64 36`, or any password generator set to 40 characters. Treat it like a password.
3. **Add the script.** While signed in as the sender account:
   - Open <https://script.google.com> and click **New project**. Name it `POS Sales Report mailer`.
   - Replace everything in `Code.gs` with the contents of
     [`deploy/sales-report-mailer.gs`](deploy/sales-report-mailer.gs).
   - At the top of the file, set `SECRET` to the string from step 2 and `OWNER_EMAIL` to the
     owner's address. Click **Save**.
4. **Deploy the script as a web app:**
   - Click **Deploy → New deployment**, open the ⚙ next to "Select type" and choose **Web app**.
   - Set **Execute as: Me** and **Who has access: Anyone**, then click **Deploy**.
   - Click **Authorize access** and pick the sender account. Google shows "Google hasn't verified
     this app" because it's your own script: choose **Advanced → Go to POS Sales Report mailer
     (unsafe)**, then **Allow**.
   - Copy the **Web app URL**. It looks like `https://script.google.com/macros/s/…/exec`.
   - To check it, open that URL in a browser. It should show `{"ok":true,"ready":true}`.
5. **Set three values on Render** (Environment, `sync: false`; see `render.yaml`) and redeploy:

   | Variable | Example (placeholder) |
   | --- | --- |
   | `SALES_REPORT_OWNER_EMAIL` | `owner@example.com` (the same as `OWNER_EMAIL` in the script) |
   | `SALES_REPORT_MAILER_URL` | `https://script.google.com/macros/s/AKfycb…/exec` |
   | `SALES_REPORT_MAILER_SECRET` | the string from step 2 |

   `SALES_REPORT_SENDER_NAME` is optional. It's the display name and defaults to `Bren Raphael's POS`.
   Keep `RUN_DB_MIGRATIONS=true` so the `SalesReportSubmissions` table is created.
6. **Test it.** For the staging check, set the owner to a test mailbox in both places. Submit one
   report with a drawn signature and one with a saved signature. Confirm that each arrives once,
   that the PDF opens in Gmail, and that the figures, signer, dates, branch and last page match the
   reviewed report.

If a setting is missing or invalid, the signing dialog says so and **Submit report** stays
disabled. Print and Excel keep working.

## Why it's safe

- **The secret:** the script sends only when the server presents it.
- **The recipient:** the script sends only to its own `OWNER_EMAIL`, so even someone who has the
  URL and the secret can't send mail anywhere else.
- **No duplicates:** the script remembers each submission reference (for example
  `SR-20261204-3F9A1C`). If the same reference comes again, it returns the first email's Gmail
  message ID instead of sending another copy.
- **Logs:** api-pos never logs report figures, signature images, email bodies or the secret. It logs
  only the reference, the status and an error code.

## Limits

A free Gmail account can send to about **100 recipients a day** from Apps Script. One report is one
email, so this is plenty. When the limit is reached, the submission is marked **Failed**
(`rate_limited`), nothing is sent, and the signed PDF is kept, so **Try again** works the next day.

## Delivery states

Each confirmation (one **Submit report** click in one opening of the dialog) is a row in
`SalesReportSubmissions` with a unique confirmation key.

| Status | Meaning | What the manager can do |
| --- | --- | --- |
| `Sending` | The send is in progress. | Wait; the dialog checks again. |
| `Sent` | Gmail accepted the message. Its message ID is stored and the PDF copy is dropped. | Nothing. Repeating the same confirmation never sends again. |
| `Failed` | Certainly not sent (wrong secret, recipient mismatch, daily limit, Gmail error, mailer unreachable). | **Try again** sends the same signed PDF. |
| `Uncertain` | The script ran but no definite answer came back (timeout, broken connection), or a send stalled for more than 2 minutes. | **Check status**, or send again. The script still won't send a second copy for a reference it already sent. |

## Daily automatic Sales Summary (10 PM)

Every day at **10:00 PM Asia/Manila (14:00 UTC)**, including weekends and days with no sales, the POS
submits one email to the same owner address through the same mailer. Nobody has to be signed in or
have a browser open. The attachment is the **Sales Summary a General Manager sees with All Locations
selected**, built by the same report calculation.

- **Reporting window:** the Manila date from 12:00 AM up to, but excluding, 10:00 PM. A sale at
  9:59:59 PM is in; a sale at 10:00 PM is not. This is an evening snapshot: later activity still
  belongs to that date in the full-day Sales Summary.
- **Email:** subject `[Auto-submitted] Sales Summary | All Locations | December 7, 2026`. The first
  sentence says the POS submitted it automatically for all locations and that it covers activity up to the
  10:00 PM cutoff. The attachment is `Sales-Summary_All-Locations_2026-12-07.pdf`.
- **PDF:** report name, All Locations, date, cutoff, submission reference and
  **Automatically submitted by POS**. It has no signer name and no signature image.
- **Reference:** one per date, `SR-YYYYMMDD-AUTO` (for example `SR-20261207-AUTO`). Retries, other
  workers and restarts reuse it, so the mailer's reference check never delivers a second copy.
- **Manual submissions are separate.** A General Manager can still review, sign and submit the same
  date. That is its own row with its own reference, signature checks and wording.

### Setup

It turns on by itself once the three values above are set. Two more steps:

1. Generate another random string of at least 32 characters. On Render, set it as
   `SALES_REPORT_CRON_SECRET`, then redeploy. `SALES_REPORT_SCHEDULE_ENABLED` defaults to `true`; set it to
   `false` to stop the daily email.
2. In GitHub (**api-pos → Settings → Secrets and variables → Actions**), add `SALES_REPORT_CRON_SECRET` with
   the same value. Add `POS_API_URL` (the api-pos base URL) too, unless `PROBE_API_URL` is already set.
   Then run **Actions → Daily Sales Summary → Run workflow** once. It answers with `"enabled": true`.

The free Render instance sleeps, so the API's own one-minute timer can't be relied on at 10 PM. The
workflow `.github/workflows/sales-summary-schedule.yml` wakes it at 10:00 PM and checks again at 10:30 PM
and 7:00 AM. GitHub sometimes starts scheduled runs late. That only changes when the email goes out: a
late run still reports that date up to its own 10 PM cutoff, and the generation and delivery times are
recorded separately.

The first email after enabling is for the next 10 PM cutoff, never a date already past. If the API was
down for several nights, it catches up each missed date (up to 7 days back), oldest first, each with its own
date and cutoff.

### Delivery states and recovery

Each date is one row in `SalesReportSubmissions` with `Source = 'Scheduled'` and `ScheduledFor` set to the
Manila date (unique, so two workers can't both create it). The generated PDF and email are saved
**before** the mailer is called, and every retry sends those same bytes.

| Status | Meaning | What happens |
| --- | --- | --- |
| `Pending` | Recorded; the PDF hasn't been generated yet. | Generated and sent on the next pass after 10 PM. |
| `Sending` | Generating or sending now. | If it stays this way for 2 minutes (the instance restarted), it becomes `Uncertain`, or `Failed` if no PDF was made yet. |
| `Sent` | Gmail accepted it. The message ID and `SentAt` are stored, and the PDF copy is dropped. | Nothing more. |
| `Failed` | Not sent: `report_failed` (the report couldn't be read), `render_failed` (the PDF couldn't be made) or a mailer code. A failed read or render never sends an empty report. | Retried automatically every 10 minutes, up to 6 attempts. |
| `Uncertain` | The mailer may have sent it (timeout or lost answer). | Resent with the same reference. The script returns the first message instead of sending again. |

`GeneratedAt`, `LastAttemptAt`, `SentAt`, `Attempts`, `ErrorCode` and `Error` record what happened and when.

**To check or recover a run:**

- General Managers see the latest runs on **Sales Report → Daily auto-submission**, with **Try again** on a
  failed or uncertain one. Try again ignores the automatic retry limit and keeps the original reference.
- Run the workflow by hand (**Run workflow**). It retries anything due and answers with each run's
  date, reference and status.
- In the database:
  `SELECT "ScheduledFor", "Reference", "Status", "Attempts", "ErrorCode", "Error", "GeneratedAt", "LastAttemptAt", "SentAt" FROM "SalesReportSubmissions" WHERE "Source" = 'Scheduled' ORDER BY "ScheduledFor" DESC;`
- `rate_limited` means Gmail's daily limit was reached; Try again the next day. `report_failed` usually
  means the database was unreachable; it is retried automatically. `recipient_mismatch` means
  `OWNER_EMAIL` in the script and `SALES_REPORT_OWNER_EMAIL` on Render differ.

## Changing things later

- **Owner's address:** change `OWNER_EMAIL` in the script and click **Save**. Then
  **Deploy → Manage deployments → ✎ → Version: New version → Deploy**. Then change
  `SALES_REPORT_OWNER_EMAIL` on Render and redeploy. Until both match, submissions fail with a
  recipient mismatch and nothing is sent.
- **Rotating the secret:** put a new `SECRET` in the script, save, and deploy a new version as above.
  Then update `SALES_REPORT_MAILER_SECRET` on Render and redeploy.
- **Editing the script:** always use **Manage deployments → New version**. That keeps the same URL.
  **New deployment** creates a different URL that Render doesn't know about.
- **Stopping all sending:** archive the deployment (**Manage deployments → Archive**), or remove
  `SALES_REPORT_MAILER_URL`.
