# Sage 50 US FatPipe reads

| Sage factory | Desktop job | Normalized read |
|---|---|---|
| CustomerCreditMemoFactory | INVOICE_CREDIT_MEMOS | GET /accounting/invoice_credit_memos |
| VendorCreditMemoFactory | VENDOR_CREDITS | GET /accounting/bill_credit_memos |
| AdvanceReceiptFactory | INVOICE_PAYMENTS | GET /accounting/invoice_payments |
| AdvancePaymentFactory | EXPENSES | GET /accounting/bill_payments |
| CustomerPaymentFactory | CUSTOMER_REFUNDS | GET /accounting/customer_refunds |
| VendorReceiptFactory | EXPENSE_REFUNDS | GET /accounting/expenses?expense_type=refund, API 2023-03-14 or later |

The connector sends Sage transaction GUIDs and posting dates. Payment reads
include stand-alone advances with empty allocation arrays and expose
`additional_fields.is_prepayment` and `additional_fields.unapplied_amount`.
When a payment applies an advance without moving cash, the connector retains
the raw settlement and the payment mappers omit it from the cash movement
reads. The advance retains its original GUID, amount, and posting date.
The application date comes from the settlement. Ambiguous multi-document
settlements retain their native references and signed amounts in
`platform_data` without assigning an amount to a specific invoice or bill.

Vendor refunds use the expense refund subtype. Its Sage reference, signed
total and signed unapplied balance are in `additional_fields`. Use
`expand=platform_data` for the native header and line GUIDs, account references
and posting state. Credit memo reads retain the original invoice or bill line
GUID and link the parent document when Sage resolves it from that reference.

## Backfill

After the updated connector has polled the backend, queue a scoped history
refresh for the authorized lab item from the backend worktree. The older
connector can continue serving its existing jobs while the four new job
types wait for a connector that advertises support.

```sh
yarn rutter refresh "$SAGE50_LAB_ITEM" -t side -d -f --after 1900-01-01 \
  -e INVOICE_CREDIT_MEMOS VENDOR_CREDITS INVOICE_PAYMENTS EXPENSES CUSTOMER_REFUNDS EXPENSE_REFUNDS
```

The two existing payment job types need this backfill too, since an advance
can predate their last completed side refresh. Check ingest job completion
and normalized GETs for the lab item.

## Banking

The archived Bellwether SDK journal and COM ledger reads agree on the dates
and signed cash lines of payroll transfers `PYRL030107` and `PYRL031203`.
Both COM groups are `GENJ`. The available data does not establish a native
transfer marker. Deposit ticket `012607` groups receipts posted on five
different dates. Receipt dates do not establish the deposit date. The
bank-transfer and bank-deposit endpoints remain unsupported. Both returned
HTTP 404 for the local Sage 50 fixture connection.

## Verification

The Azure lab built the final combined connector and MSI
as unsigned x86 .NET Framework 4.8 from the isolated feature checkout.
Reflection against SDK 2026.1.0.207 confirmed the cash and advance fields.
The connector mapping, timestamp filters, duplicate GUID handling, and
allocation logic passed locally against SDK-shaped C# fixtures.

The development backend accepted synthetic connector reports for all six
reads and returned them from the normalized GET endpoints. A poll without
the capability header left the new jobs queued and received an existing job.
A scoped CLI history refresh queued all six jobs. Ingest completed them,
and replay preserved normalized IDs and row counts. The scoped mapper and
queue tests passed, and the backend OpenAPI specs were regenerated.

The approved development connector completed all 12 live Bellwether jobs
against the isolated development backend. The API returned 11 customer
credit memos and 10 vendor credit memos, all with line items. The responses
contained four linked invoices and five linked bills. The payment endpoints
returned 28 invoice payments and nine bill payments. Before lab seeding,
the company held no prepayment or refund records. Its live jobs and GET
requests verified the empty results.

The lab catalog exposes two copies of Bellwether Garden
Supply under the same company GUID. The test targets `bellwethergardensupp`.
The approval probe and sync now resolve the company with the same rule and
require an explicit database when a GUID matches multiple databases.
An x86 SDK probe on the lab VM verified that the resolver selects the
configured database and rejects the ambiguous GUID without a database.

The public .NET SDK seeded seven posted customer prepayments in Bellwether
(`RUTCPAY01`–`RUTCPAY07`). The approved connector synced them with a
three-record ingest limit. The invoice payments API returned all seven IDs
exactly once at a two-record page limit and preserved their unapplied amounts.
The development fixture also exercised three ingest pages (3/3/1) and four
API pages for each of the four prepayment and refund variants.

After KB5132057 restored the lab transaction screens, the Bellwether desktop
created seven vendor prepayments, seven customer refunds, and seven vendor
refunds. The live connector ingested each variant with a three-record limit.
At an API page limit of two, all four cash variants returned all seven records
exactly once with their original amounts, stable IDs, and account links.

A $1 application against a $2 prepayment left a $1 balance for both an invoice
and a bill. Reconciling a customer and a vendor refund against matching credit
memos cleared both balances. An incremental refresh starting after the
original records were saved reflected these changes and excluded the
zero-dollar settlements from payment results.

Sage's vendor payment lines expose some advances and refunds under a
PurchaseInvoice proxy GUID. The connector checks the native bill IDs before
resolving a proxy. It uses the proxy's vendor, reference, posting date and
absolute amount to match a single native cash transaction across advances and
refunds. Unresolved or ambiguous proxies retain their SDK references.
