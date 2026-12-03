# Emailing the signed Sales Report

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
