# Instant page revisits (issue #94)

When you return to a POS page you visited recently, web-pos shows the data from that visit right away. It then checks with this API in the background. This page covers the contract on both sides, what is covered so far, and the known gaps.

## Who keeps what

- **api-pos keeps nothing new.** Every read is still authorized and computed for the current session. A GET or HEAD under `/api-pos` that returns JSON is sent with `Cache-Control: private, no-store`, unless its endpoint sets its own header (`PrivateNoStoreMiddleware`). Browsers, proxies and CDNs therefore never hold a copy. Reads that go through the web-pos `/api-pos/*` rewrite used to carry no header.
- **web-pos keeps the only copy** (`lib/revisit-cache.ts`). It is held in the tab's memory only, never in localStorage, IndexedDB, the URL or logs. It holds at most 60 answers, removing the least recently used. A full page load starts empty. Each kept answer is keyed by:
  - the Portal user, Role and granted Modules
  - every parameter of the request: branch, tab, status, channel, search, page and page size
- **Writes stay authoritative.** Kept data is for display only. Sales, payments, refunds, voids, order decisions, stock losses, receipts and stock requests are all validated here as before. The #66 repeat-request protection is unchanged.

## Pages enabled in this release

| Page / data | Revisit display age | Visible-page check | Warned as possibly out of date after |
|---|---|---|---|
| Stock Management → Stock Levels (levels) | 15 s | every 15 s ±10%, on focus, on reconnect | 30 s without an answer, a failed check, or offline |
| Stock Levels open-request chips | 15 s | same | same |
| Order Management (the page on screen, its counts and the read-ahead neighbours) | 15 s | same | same |
| Branch directory used by Stock Management | 60 s (used to start the picker and hide switched-off branches; read again on every visit) | none | — |

If a kept answer is older than its display age, the page waits for the server as on a first visit. While a check runs, the rows stay on screen and a small line says "Checking for changes…". If a check fails or the browser is offline, the last good rows stay on screen with an amber note giving the last update time and a Retry button. The page is never cleared to empty on a passing failure. A 401 clears everything kept in the tab, and a 401 or 403 removes the data on screen.

**Not enabled yet:** Sales Processing, Product Management, Location Management, Sales Reports and Probe. They read fresh on every visit, as before. The following always read live and are never kept: the notification bell and unread count, Starting Cash, payment and GCash checks, active sale state, authorization, and an order read by ID from a notification link.

**Known gap:** a decision on a listed order (approve, void, refund) starts from the row on screen. As before, the server re-checks the order's current state. If another terminal decided first, the server answers with a conflict, and the page reloads to show that decision. web-pos does not re-read the order's detail before opening the dialog.

## What invalidates what

Every write that succeeds, or whose outcome is unknown, invalidates the resources it can change. Unknown outcomes are no answer, a 5xx or a 409. A refused write (any other 4xx) changed nothing and invalidates nothing. Pages showing an invalidated resource read it again at once and keep their rows meanwhile. Other tabs of the same browser hear the invalidation through a `BroadcastChannel`, which carries resource names only.

| Write (api-pos path) | Invalidates |
|---|---|
| `inventory/*` (losses, adjustments, receipts), `transfers/*` (deliveries received) | stock levels, request counts |
| `stock-requests*` (file, cancel) | request counts |
| `order-entry/*`, `order-management/*`, `orders/*`, `sales/*`, `payments/*` | orders, stock levels (sales take stock; some refunds and voids restock) |
| `locations*` | branch directory, stock levels |
| `product-catalog*` | stock levels |
| `notifications/*`, `probe*`, `manager-pin*` | nothing |
| anything else | everything (a new endpoint is never missed) |

Signing out clears every kept answer in all tabs and removes the data on screen.

## Changes from other sessions: event coverage

No existing event covers all of these changes, so nothing here relies on one:

- The staff-notification WebSocket (`pos-staff` channel; see [STAFF-NOTIFICATIONS.md](STAFF-NOTIFICATIONS.md)) only nudges the bell. Not every sale, receipt, stock write or order decision raises an alert: alerts go only to some people, and low-stock alerts fire once per episode. It is not a transaction or inventory change stream.
- IMS stock-request decisions, SCMS deliveries, CREOMS online sales and sales on other terminals reach an open page through the 15 s visible-page check, a focus or a reconnect. A hidden tab is not polled. Browsers throttle background timers. A failed check is shown on the page rather than hidden. These are best-effort bounds, not a guaranteed delay.
- A change made in another tab of the same browser is seen at once, through the cross-tab invalidation.

A narrow change-signal endpoint (for example, a per-branch stock or order version) would make checks cheaper and faster. Propose it only after the load measurements below.

## Access

A page is shown only after the web-pos route guard has admitted it. That guard re-checks the Portal on client-side navigation, with its existing 30 s answer reuse. Kept data is no older than 15 s, which is less than that window, so it does not lengthen access. A 401 or 403 on a background check removes the data. A different user, Role or set of Modules in the same tab reads under a different key, and anything kept for the previous one is dropped.

## Switching it off

Set `NEXT_PUBLIC_POS_REVISITS_DISABLED` on web-pos and rebuild (`NEXT_PUBLIC_*` values are compiled into the build):

- `all`: turns everything off.
- A list such as `orders,stock-levels` turns off only those resources.

A switched-off resource keeps nothing and does not poll, so its page reads fresh on every visit as before #94. Writes still reload the page on screen. Open tabs pick up the change only after they reload.

## Measuring

Use `Server-Timing` (`portal`, `db`, `app`) together with the browser's Network panel, and compare client-side sidebar navigation separately from full reloads. For each enabled page, record at least three visits before and after the change. Note the following:

- time to first usable content on a revisit (target: within 100 ms of the route being ready)
- time until the fresh answer is shown
- requests per visit
- requests per minute while the page stays visible: about 2 per 15 s on Stock Levels, and 1 to 3 per 15 s on Orders (the page plus any read-ahead neighbours)
- the behaviour after a change made from a second session

If background checks raise API or database load out of proportion, tune `REVISIT_POLICIES` in web-pos or switch a resource off.
