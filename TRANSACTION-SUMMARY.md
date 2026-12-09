# Provisional Transaction Summaries (issue #98)

A branded summary of a confirmed sale that the cashier can view, print, or save as a PDF. **It is not a BIR sales invoice.** Every page says so, along with "For transaction reference only. Please ask the cashier for your sales invoice." This work does not make the POS BIR-compliant, and nothing here should describe it that way.

## Endpoints

| Method | Path | Used by |
| --- | --- | --- |
| POST | `/api-pos/order-entry/orders/{orderId}/transaction-summary` | Checkout (Sales Processing Module) |
| POST | `/api-pos/order-management/orders/{orderId}/transaction-summary` | Order history (Order Management Module) |
| GET | `…/orders/{orderId}/transaction-summary/versions/{version}` | Either page: an earlier version as issued |

- The caller must be a Cashier, Manager, or administrator, and the order must be in one of their branches. An order outside those branches answers `404`, the same as an order that doesn't exist.
- Orders that are not confirmed yet (`Pending`, `Awaiting Stock`) answer `409`.
- Every answer is sent with `Cache-Control: no-store`. The service never logs the document's contents.
- No endpoint changes a sale, a payment, stock, or an order number. A failed or repeated call is safe to retry.

## Versions and snapshots

The `TransactionSummarySnapshots` table stores each issued version as JSON.

- **First issue (v1)** records the item names, business details, and branch details as they are at that moment. Amounts always come from the recorded sale: `OrderItem.UnitPrice` and `OrderItem.Subtotal`, `Order.TotalAmount`, the successful `Payments`, and approved `RefundRequests`.
- **Reprint:** while the sale's payment, refund, and void state is unchanged, the POST returns the stored version and writes nothing.
- **New version:** a later payment, a refund, or a void adds a new version. The new version keeps v1's names and details and refreshes only amounts and status. Earlier versions are never rewritten.
- **Concurrent issue:** if two terminals issue at once, they get the same version. A unique index on (`OrderId`, `Version`) enforces this.
- **Sales from before this feature:** when the first summary is issued more than 12 hours after the sale, the document says its names and details were recorded at issue time, not at the time of sale.
- **Audit:** each new version writes an audit entry (`transaction_summary_issued`) under Order Management.

## Payment state shown

The document shows one of: **Paid**, **Partially paid**, **Unpaid**, **Payment pending**, **Partially refunded**, **Refunded**, **Voided**, or **Cancelled**.

- A charge sale with no payment shows as Unpaid.
- A sale marked paid with no payment record shows the amount paid as *unavailable*. It is never assumed.
- Cash tendered and change appear only when they were recorded.
- GCash references show only their last four characters. Proof images are never included.
- A Senior/PWD ID shows only its last four characters.
- When the line amounts don't add up to the recorded total, the difference appears as "Other recorded charges" or "Other recorded adjustments", so the summary still reconciles with the sale.

## Business configuration (environment variables)

| Variable | Default | Shown |
| --- | --- | --- |
| `TXN_SUMMARY_TRADE_NAME` | `Bren Raphael's` | Always |
| `TXN_SUMMARY_REGISTERED_NAME` | unset | Only when set |
| `TXN_SUMMARY_TIN` | unset | Only when set |
| `TXN_SUMMARY_BUSINESS_ADDRESS` | unset | Only when set |
| `TXN_SUMMARY_BRANCH_ADDRESSES` | unset | JSON keyed by location id: `{"8":"1 Ayala Ave, Makati City"}`. A missing branch address shows as unavailable. |
| `TXN_SUMMARY_NON_VAT_VERIFIED` | `false` | `true` adds the **NON-VAT** status and **THIS DOCUMENT IS NOT VALID FOR CLAIM OF INPUT TAX** |

Set `TXN_SUMMARY_NON_VAT_VERIFIED`, the registered name, and the TIN only after the accountant confirms them. The document never shows invented permit numbers, ATP or serial ranges, or a BIR logo.

## Not built yet (pending business confirmation)

- **Recording a separately issued BIR invoice reference.** The ticket asks to confirm the workflow first: who records it, whether it can be edited, and its format.
- **Rollout.** The accountant and RDO need to confirm the wording and the invoicing workflow before live use. Record that decision here when it is made.
