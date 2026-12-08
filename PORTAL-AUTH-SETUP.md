# POS location APIs and Enterprise Portal

The location-management APIs validate the `pos_session` cookie with the
Enterprise Portal on every request. The portal must have POS registered with
the deployed and local callbacks, and `PORTAL_SYSTEM_SECRET` must match that
registration.

The staff-assignment list reads active users with at least one active POS
module grant from the portal PostgreSQL database. Configure `PORTAL_DATABASE_URL`
with a database role that has `SELECT` access only to `User`, `Role`,
`AccessGrant`, `Module`, and `System`. Each directory query also runs in a
read-only transaction. Do not use an owner credential.

## Local development

Set these in `api-pos/.env` (the file is git-ignored):

- `PORTAL_URL=http://localhost:3000`
- `PORTAL_SYSTEM_NAME=POS`
- `PORTAL_SYSTEM_SECRET` to the same local POS integration secret configured in
  `web-pos/.env.local`
- `PORTAL_DATABASE_URL` to the read-only connection for the local/mirror Portal
  database
- `NEON_AUTH_BASE_URL` to the same Neon Auth URL the local Portal uses

Run api-pos on port 5005 and web-pos on HTTPS port 3002. The Next.js API routes
forward only the HttpOnly `pos_session` cookie to api-pos.

## Deployment

Set `PORTAL_SYSTEM_SECRET` and `PORTAL_DATABASE_URL` as secret environment
variables on the api-pos host. Set `NEON_AUTH_BASE_URL` to the deployed
Portal's Neon Auth URL. Set `PORTAL_URL` to the deployed Portal origin
and `PORTAL_SYSTEM_NAME=POS`. Set `API_POS_URL` on web-pos to the api-pos
origin. Keep the secret and database credential out of source control and
browser-prefixed environment variables.

## Manager PIN password check

Before Order Management reveals a manager's PIN, api-pos confirms their
account password with Neon Auth, the service the Portal signs users in with
(`POST {NEON_AUTH_BASE_URL}/sign-in/email`, sent with the Portal's origin so
Neon Auth trusts it). The email comes from the Portal's validation of the
current `pos_session`, so a manager can unlock only their own PIN. A correct
password opens a Neon Auth session, which api-pos signs out straight away. The
password is never stored or logged. Five wrong passwords lock the reveal for
that manager for 15 minutes. If `NEON_AUTH_BASE_URL` is missing, the reveal
answers "Unable to verify your password" and never returns a PIN.

## Remembered Portal answers and Server-Timing (issue #68)

Every API call checks the `pos_session` handle with the Enterprise Portal. To keep
pages fast, api-pos remembers the Portal's answer for one session and Module for
**30 seconds**, the same window web-pos uses for page loads.

- Only a grant (200) or a refusal (403) is remembered. An ended session
  (`invalid_handle`), a Portal outage, a credential problem or a malformed answer
  is never remembered, so it is asked again on the next call.
- A revoked Module or a Role change at the Portal therefore takes effect within
  30 seconds.
- A refusal is remembered for 10 minutes, not 30 seconds (issue #70). The Portal
  writes every refusal to System Logs as "Denied a System request", so asking
  again every 30 s flooded the logs. Keeping a "no" longer can only keep access
  closed longer. Background checks (location selector, bell, Dashboard, Probe,
  Starting Cash) use the 10-minute refusal. A route for one Module (someone
  opening that Module) trusts a refusal for only 30 seconds, so a newly granted
  Module works as soon as web-pos shows it after a browser refresh. Signing in
  again also clears it (new handle, nothing remembered).
- Routes that accept any of several Modules skip a Module still remembered as
  refused, and, once the session's Role is known from a grant in the last 30 s,
  every Module that Role can never use (for example Location Management and the
  Dashboard for a Cashier). Those answers were thrown away anyway, so the same
  Module is chosen; the Portal is simply asked less.
- Calls that ask the same question at the same moment share one Portal call.
  Routes that accept any of several Modules (`/locations/mine`, the Dashboard,
  Probe, Starting Cash, the bell) ask them all at once and then read the answers
  in the usual order, so the same Module and Role are chosen as before.
- The handle is kept only as a SHA-256 hash, in memory, per api-pos process.

| Setting | Default | Meaning |
|---|---|---|
| `PORTAL_VALIDATION_CACHE_SECONDS` | `30` | How long a grant is reused. `0` turns it off; values above `60` are treated as `60`. |
| `PORTAL_DENIAL_CACHE_SECONDS` | `600` | How long a refusal is reused. `0` turns it off; values above `900` are treated as `900`. |
| `SERVER_TIMING_ENABLED` | `true` | Adds a `Server-Timing` header to every response: `portal` (Portal check, `cached` or `asked`), `db` (EF Core query time and count) and `app` (time until the response starts). `false` turns it off. |

To read the timings, open DevTools → Network, pick a request and open **Timing**
(web-pos forwards the header from api-pos).
