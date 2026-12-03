# Emailing the signed Sales Report

On **Sales Report**, a Manager or General Manager clicks **Submit**, signs, and clicks
**Submit report**. api-pos then rebuilds the report for that period and branch scope, checks that it
still matches the figures the signer reviewed, renders the signed PDF, and emails one copy to the
configured owner through the **Gmail API** (HTTPS). Managers use their normal POS login. They never
type an address, and the server never takes a recipient or an attachment from the browser.

The email comes from a **dedicated free Gmail account**. That account authorizes POS once for the
`gmail.send` scope, which lets POS send mail but not read the inbox.

## Settings

Set these as deployment secrets. In Render, use **Environment** with `sync: false` (see
`render.yaml`). Never commit the values. The values below are placeholders.

| Variable | Example (placeholder) | What it is |
| --- | --- | --- |
| `SALES_REPORT_OWNER_EMAIL` | `owner@example.com` | Receives every signed report, one copy each. |
| `GMAIL_SENDER_ADDRESS` | `brenraphaels.pos.reports@gmail.com` | The dedicated sender account. |
| `GMAIL_SENDER_NAME` | `Bren Raphael's POS` | Optional display name. This is the default. |
| `GMAIL_OAUTH_CLIENT_ID` | `1234567890-abc.apps.googleusercontent.com` | OAuth client of the Google Cloud project. |
| `GMAIL_OAUTH_CLIENT_SECRET` | `GOCSPX-xxxxxxxxxxxxxxxx` | Its secret. |
| `GMAIL_OAUTH_REFRESH_TOKEN` | `1//0gxxxxxxxxxxxxxxxx` | The sender's refresh token for `https://www.googleapis.com/auth/gmail.send`. |

If any setting is missing, the signing dialog says what is missing and **Submit report** stays
disabled. Print and Excel keep working. The API log shows only which settings are missing, never
their values.

## One-time sender authorization

1. **Create the sender.** Create a new Gmail account just for POS reports. Turn on 2-Step
   Verification. Don't use it for anything else.
2. **Create a Google Cloud project** while signed in as the sender, at
   <https://console.cloud.google.com/>. Under **APIs & Services → Library**, enable the **Gmail API**.
3. **OAuth consent screen**: choose User type **External** and fill in the app name and support email.
   Add the scope `https://www.googleapis.com/auth/gmail.send` and add the sender as a test user.
   Then set **Publishing status → In production**.
   *Why:* while the app is in **Testing**, Google expires refresh tokens after 7 days and the
   reports would stop sending. An unverified app in production is fine here because only the
   sender account ever signs in. Google shows a "Google hasn't verified this app" warning once;
   choose **Advanced → Go to … (unsafe)**.
4. **Create the OAuth client**: go to **Credentials → Create credentials → OAuth client ID**,
   choose type **Web application**, and add the authorized redirect URI
   `https://developers.google.com/oauthplayground`. Copy the client ID and secret.
5. **Get the refresh token** with the [OAuth 2.0 Playground](https://developers.google.com/oauthplayground):
   - Open ⚙ (settings) and tick **Use your own OAuth credentials**. Paste the client ID and secret.
     Leave **Access type: Offline**.
   - Under **Step 1**, enter the scope `https://www.googleapis.com/auth/gmail.send`, then click
     **Authorize APIs**. Sign in **as the sender** and allow.
   - Under **Step 2**, click **Exchange authorization code for tokens** and copy the **Refresh token**.
6. **Set the six variables** above and redeploy. Run the database migrations
   (`RUN_DB_MIGRATIONS=true`) so the `SalesReportSubmissions` table exists.
7. **Staging check.** Point `SALES_REPORT_OWNER_EMAIL` at a test-owner mailbox. Submit one report
   with a drawn signature and one with a saved signature. Confirm that each arrives once, that the
   PDF opens in Gmail, and that its figures, signer, dates, branch and last page match the
   reviewed report.

Reference: [Sending email with the Gmail API](https://developers.google.com/workspace/gmail/api/guides/sending).

## Limits

- A free Gmail account can send to about **500 recipients a day**
  ([Gmail sending limits](https://support.google.com/mail/answer/22839)). One report is one
  recipient, so this is far above normal use. Gmail API per-user rate limits also apply.
- If Gmail answers with a rate limit, the submission is marked **Failed** (`rate_limited`) and
  nothing is sent. The signed PDF is kept, so the manager can click **Try again** later and send the
  same signed report.

## Delivery states

Each confirmation (one **Submit report** click in one dialog) is a row in `SalesReportSubmissions`
with a unique confirmation key and a reference such as `SR-20261204-3F9A1C`. The reference appears
in the email, the PDF footer and the `X-POS-Submission` header.

| Status | Meaning | What the manager can do |
| --- | --- | --- |
| `Sending` | The send is in progress. | Wait; the dialog checks again. |
| `Sent` | Gmail accepted the message. Its message ID is stored and the PDF copy is dropped. | Nothing. Repeats of the same confirmation never send again. |
| `Failed` | Gmail certainly did not send it (expired or revoked authorization, rate limit, refusal, unreachable before sending). | **Try again** sends the same signed PDF. |
| `Uncertain` | The send went out but no definite answer came back (timeout, broken connection, Google server error), or a send was interrupted for more than 2 minutes. | Ask the owner first. **Send another copy** is a separate, explicit choice. |

The API never logs report figures, signature images, email bodies or credentials. It logs only the
reference, the status and the error code.

## Credential rotation

- **Client secret.** In Google Cloud → **Credentials → your client**, click **Add secret**. Set
  `GMAIL_OAUTH_CLIENT_SECRET` to the new secret and redeploy. After a successful test send, disable
  and delete the old secret. A refresh token keeps working across secret rotation for the same client.
- **Refresh token.** Repeat step 5 to issue a new token, update `GMAIL_OAUTH_REFRESH_TOKEN` and
  redeploy. Then revoke the old access at <https://myaccount.google.com/permissions> (signed in as
  the sender).
- **When Google ends a refresh token.** This happens when the sender's password changes, access is
  revoked, or the token goes unused for six months. Submissions then fail with
  `sender_authorization` ("The Gmail sender's authorization has expired or was revoked"). Nothing is
  sent; issue a new refresh token as above.
- **Changing the owner.** Update `SALES_REPORT_OWNER_EMAIL` and redeploy. The signing dialog always
  shows the address currently configured.
