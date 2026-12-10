# Lalamove courier tracking (issue #31)

Institutional orders ship by Lalamove. Staff book the delivery themselves and paste its tracking link when they ship the order. That stays the default.

With `LALAMOVE_INTEGRATION=true` and sandbox or production credentials set, staff can also link the shipment to its Lalamove booking. Order Management then shows the courier's progress. Courier progress never moves the POS order. Staff still confirm delivery with the recipient, the delivery time and a proof photo, and the balance must be paid.

**Keep the demo deployment on `false`** until the booking check below passes and the enabled workflow has passed end to end in sandbox.

## Self-booked deliveries (issue #106)

Staff who book the rider in the Lalamove app record the delivery with **I booked it myself** in **Confirm Shipment**. They paste the booking's share link and confirm. This works in every mode (`manual`, `unavailable`, `enabled`). It needs no terminal command, no API order ID and no Lalamove credentials, and it never creates a booking. `lalamove-sandbox-booking.mjs` is only a developer fixture for making sandbox test bookings.

- **Link rules (web-pos and api-pos).** The link must be an absolute `https://` URL with a full host name. It must not contain spaces, line breaks, a username or a password, and it can be at most 500 characters. The link is stored as pasted, with its path and query unchanged, in `Orders.ShipmentCourierReference`. These rules check the form only. They don't prove that the booking exists or that the link opens.
- **Older links.** Links saved before these rules, including `http://` ones, are not migrated. They still show, open and carry over to **Confirm delivery**.
- **Manual link or linked booking.** A shipment with a share link and no `CourierBooking` row is a manual booking. The order's **Courier · Lalamove** section says that no live status is available and gives the reason for the current mode. It shows provider status only when an order ID is linked (see below). It never guesses a status from the link.
- **Live status is optional.** With the integration `enabled`, **Link Lalamove booking** asks for the Lalamove order ID, not the share link. POS doesn't derive an ID from the link, read the link's page or book again. If someone pastes the link into the ID field, the form explains which value to enter. If the provider returns an error, the saved link and **Confirm Delivery** are not affected.

- **Linking at shipment.** When the integration is `enabled`, **Confirm Shipment** also has an optional **Lalamove order ID** field. POS ships the order first and then links the ID. If linking fails, the order stays shipped and staff link the booking from the order later.

### Delivered by courier: staff alert

When a linked booking becomes `COMPLETED` (by webhook, lookup or linking) and its institutional order is still **Shipped**, api-pos raises one `pos.courier-delivered` alert. The alert is saved in the same commit as the status. Managers who cover the branch see it in Order Management: *"Delivered by courier: confirm delivery"*. Its link, `/order-management?orderId={id}&action=confirm-delivery`, opens the order with **Confirm Delivery** already showing. The alert never completes the order. A repeat for the same order and booking is skipped, and a rebooked delivery can raise its own alert.

### Event times

Lalamove writes `updatedAt` in Philippine time but marks it `Z`. Lalamove's own sample pairs `timestamp` 1775027436 (07:10:36Z) with `updatedAt` "15:10.00Z", and sandbox events showed in POS 8 hours late. If `updatedAt` is later than the signed send time, it is read as UTC+8. If it still doesn't fit, the send time is used.

### Reported link failure: what was checked (2026-12-10)

The report didn't say which screen or error was involved, so the code paths were checked with sanitized inputs and automated tests that use mocks. No live link or credentials were used.

| Where | Before #106 | Now |
| --- | --- | --- |
| Confirm Shipment field | Accepted `http(s)` links. The server also required `Uri.IsWellFormedUriString`, which can reject share links that contain characters it considers unescaped, even when the browser had accepted them. The error was the same for every case. | HTTPS only, the same rules in the browser and on the server, and a specific message for each problem. The extra well-formedness check was removed, so a link the browser accepts isn't rejected by the server. |
| Link Lalamove booking (order-ID field) | A pasted share link was refused with a short message. | The form says this is the share link, that it's already saved at shipment, and where to find the order ID. |
| Order view after shipping or delivery, `manual` mode | With no booking linked, the Lalamove section was hidden, so nothing showed that the share link had been recorded. | The **Courier · Lalamove** section shows the saved link and explains why there is no live status. It stays after a reload. |
| Opening the link | `target="_blank" rel="noopener noreferrer"`, `href` exactly as saved. | Unchanged. |

**Still missing:** the original link's form (sandbox or production, app share or web), the screen, and the exact error. Also unverified: whether a sandbox share link opens outside the Lalamove sandbox. Re-test with a link from the reporter's own booking, and record the outcome here without the link itself.

## Settings

| Variable | Default | Notes |
| --- | --- | --- |
| `LALAMOVE_INTEGRATION` | off | Only `true` (any case) turns it on. Missing, `false` or anything else is off. |
| `LALAMOVE_ENVIRONMENT` | `sandbox` | `sandbox` uses `rest.sandbox.lalamove.com` with `pk_test_`/`sk_test_` keys. `production` uses `rest.lalamove.com` with `pk_prod_`/`sk_prod_` keys. |
| `LALAMOVE_MARKET` | `PH` | Sent as the `Market` header. |
| `LALAMOVE_API_KEY`, `LALAMOVE_API_SECRET` | none | Kept on the server only. If a key doesn't match the environment, setup counts as incomplete. |
| `LALAMOVE_WEBHOOK_PATH` | `/api-pos/webhooks/lalamove` | Set this only if a proxy changes the path. Lalamove signs the path. |

`GET /api-pos/order-management/courier-tracking/capability` tells web-pos which mode is in effect. It never returns credentials.

| Mode | When | What staff see |
| --- | --- | --- |
| `manual` | Flag missing or false | Today's workflow: a tracking link when shipping, then **Confirm delivery** with proof. |
| `unavailable` | Flag true, setup incomplete | The same manual controls, plus a note that tracking isn't set up. |
| `enabled` | Flag true, setup complete | Manual controls, plus **Link Lalamove booking** and the courier status on shipped institutional orders. |

If web-pos can't load the capability, it shows the manual controls.

## What the API does in each mode

When the flag is off, the API:

- starts without Lalamove credentials;
- never calls Lalamove: the client refuses before building a request, and the reconciler doesn't start;
- answers webhooks `200` and changes nothing;
- keeps saved bookings, links and history, and still shows them read-only.

When the flag is on:

- **Link.** `POST …/orders/{id}/courier-booking/preview` looks the booking up with `GET /v3/orders/{id}` so staff can check its status and stops. `PUT …/orders/{id}/courier-booking` looks it up again and links it. Only shipped institutional orders can be linked. A booking ID that is on another order, current or replaced, is refused. The database enforces this too.
- **Status at link time.** The lookup's status is saved when the booking is linked, so a pickup that happened earlier still shows.
- **Webhooks.** `POST /api-pos/webhooks/lalamove` is public, because Lalamove has no POS session. Every body must carry the configured `apiKey` and a valid `signature`. The signature is the lower-case hex HMAC-SHA256, with the API secret, of `{timestamp}\r\nPOST\r\n{path}\r\n\r\n{JSON of data}`. A bad signature gets `401`. The API applies `ORDER_STATUS_CHANGED`, `DRIVER_ASSIGNED` and `ORDER_REPLACED`, and ignores other events.
- **Once only.** The provider event ID is unique, so a retry or a concurrent redelivery is stored and applied once.
- **No rewinds.** An event older than the newest applied event is recorded but not applied. A booking that is delivered, canceled, rejected or expired isn't overwritten. Lookups only move progress forward.
- **Replacements.** `ORDER_REPLACED` moves the shipment to the new booking ID and keeps the old ID in history. Late events for the old ID are recorded and ignored.
- **Unknown bookings** change nothing, and nothing is stored for them.
- **Reconciliation.** Every two minutes, the API looks up at most 10 shipped orders whose booking isn't final and wasn't checked in the last 5 minutes. The run stops at a `429` or after two failures in a row. Lalamove's limits are 50 lookups a minute in sandbox and 300 in production. Staff can also press **Refresh**, at most every 10 seconds per order.
- **Outages.** If a lookup fails, the last known status and its time are kept, and the order shows *Tracking unavailable*. Manual shipping and **Confirm delivery** keep working.
- **Logs** hold booking IDs, event IDs and error categories. They never hold the secret, signatures, share links or recipient and stop details.

### Effect on the POS order

| Courier status | Order Management shows | POS order |
| --- | --- | --- |
| `ASSIGNING_DRIVER`, `ON_GOING` | The courier stage and its update time | No change |
| `PICKED_UP` | **Picked up by courier** | No change |
| `COMPLETED` | **Delivered by courier — awaiting POS confirmation** | Stays **Shipped** until staff confirm the delivery |
| `CANCELED`, `REJECTED`, `EXPIRED` | The status, flagged **Needs review** | No refund, restock or cancellation. Staff rebook (link the new booking) or use **Failed delivery**. |

## Check before enabling: can staff bookings be linked?

Staff book through the Lalamove app or web, not through POS. The API can track a booking only if the company API credentials can read it. Lalamove treats the share link as opaque, and the lookup needs the separate order ID.

1. In **sandbox**, make a booking through the same channel and account staff use. Then:
   - Call `GET /v3/orders/{orderId}` with the company credentials. Use the order Preview, or `api-pos.http`.
   - In the Partner Portal under **Developers → Webhook**, set the URL to `https://<api host>/api-pos/webhooks/lalamove` for the same environment. Check that a status change on that booking reaches POS. The Partner Portal's **Webhook attempts** list should show `200`.
2. Record the result here: environment, date, outcome. Leave out the keys, the share link and the addresses.

   | Date | Environment | Lookup with company credentials | Webhook received | Notes |
   | --- | --- | --- | --- | --- |
   | Not run yet | | | | No company Lalamove account was available when this shipped. |

3. If staff-made bookings can't be read (`403` or `404` on Preview), leave the flag **false**. Booking through the API (quotation, then place order) is a separate dependency, and nothing here places a booking. Pasting a link or turning the flag on never creates a second, billable delivery.

## Rollout and rollback

**Enable (staging first).**

1. Set `LALAMOVE_ENVIRONMENT`, `LALAMOVE_API_KEY`, `LALAMOVE_API_SECRET`, `LALAMOVE_MARKET`, and then `LALAMOVE_INTEGRATION=true`.
2. Redeploy or restart. Settings are read at startup.
3. Configure the webhook URL (step 1 above).

**Disable mid-delivery.**

1. Set `LALAMOVE_INTEGRATION=false` and redeploy.
2. Orders in transit keep their tracking link, booking and history, and staff complete them by hand.
3. Webhooks are answered `200` and ignored, and the reconciler doesn't run.

**Re-enable.**

1. Set it back to `true` and redeploy.
2. The reconciler looks up open bookings on orders that are still **Shipped**.
3. Orders staff already completed or refunded aren't looked up, and no event reopens them.

## Data

`CourierBookings` has one row per order: the current booking ID, last status and its time, the review flag, last check, and who linked it. `CourierBookingReferences` holds every booking ID the shipment has had, each unique across POS. `CourierBookingEvents` is the history of links, lookups and webhooks, and records whether each one was applied.

Migration: `20261204*_AddCourierBookings`.
