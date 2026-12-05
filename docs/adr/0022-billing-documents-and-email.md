# ADR 22: Invoice PDFs and an email outbox for failed charges

**Status:** accepted · December 2026 · Phase 4 · follows ADR 21

## Context

ADR 21 bills companies but leaves two gaps. An owner sees each charge as a row on the billing
page and cannot download it as a document. And when a renewal fails, nobody is told: the owner
learns from the admin banner, which they only see when they sign in. The API sends no email at
all yet: notifications are WhatsApp links staff open themselves, and invitations are links the
inviter passes on.

## Decision

### Invoice PDFs

- `GET /admin/billing/invoices/{invoiceId}/pdf` (`billing.manage`, owners only) and
  `GET /platform/companies/{id}/billing/invoices/{invoiceId}/pdf` (`platform.tenants.read`).
  Another company's invoice, or an unknown one, is 404. `Cache-Control: no-store`.
- Drawn with the PDF writer the rental invoice uses (no new dependency): who bills
  (`Billing:Seller:Name`, `:Address`, `:Email`; "MultiRent" by default), the company billed (its
  first legal entity's name, tax number and address when it has one, ADR 3), the period, the
  active branches, a line for the base fee and one for the branches, the total, and PAID or
  PAYMENT FAILED. A failed charge says nothing was collected; a demo charge says no real money
  was charged.
- It is a receipt of our records, not a tax invoice. Once Paddle is the live provider it issues
  the tax invoices as merchant of record, and this PDF stays as the company's view of its charges.

### The email outbox

- `email_outbox` (migration 023): recipient, subject, plain-text body, status
  (`queued`, `sent`, `failed`), attempts, next attempt, last error. An email is written **in the
  same transaction** as the change it tells about, so a rolled-back change sends nothing and a
  mail server that is down delays the email instead of losing it.
- `dedupe_key` is unique: one email per owner per event (the failed invoice, or the trial's end),
  however often the change is retried.
- `EmailDispatcher` runs every 30 seconds and sends due emails one by one, each under a row lock
  that other instances skip (`FOR UPDATE SKIP LOCKED`). A failure is tried again after 1 minute,
  5, 30 and 2 hours, then marked `failed`. Logs carry the email's id and outcome only, never an
  address, a subject or a body.
- **Plain text only.** Company names and other stored text go into the body as text, so nothing
  a company typed can become markup or a link; a subject is always one line.

### Transports (`Email:*`, e.g. `Email__Transport`)

| `Email:Transport` | What happens | Default |
|---|---|---|
| `smtp` | `Email:Smtp:Host`, `:Port` (587), `:Username`, `:Password`, `:EnableSsl` (true, STARTTLS), from `Email:From` | when a host is set |
| `pickup` | each email is written as an `.eml` file to `Email:PickupDirectory` (the temp folder's `multirent-mail`) | Development |
| `none` | nothing is queued or sent | elsewhere without a host |

Links point at `Email:AppUrl`, or the first `CLIENT_URL`. Without either, billing emails are not
queued (they would have nowhere to send the owner). The SMTP password comes only from
configuration and is never logged.

### What is emailed now

The renewal cycle (ADR 21) emails each active **owner** of the company, in English and Albanian:

- **A renewal charge failed:** the amount, the invoice number, the date online bookings pause
  (14 days after the company fell behind) and a link to the billing page.
- **The trial ended without a card:** the first month's amount, the same date and link.
- **A renewal is due with no card to charge** (none saved, or one saved with another provider):
  the amount due, the same date and link.

A charge the owner makes themselves on the billing page (pay now, a new card) is not emailed:
they see the result at once.

## Consequences

- Owners hear about a failed payment without signing in, in time to avoid paused bookings.
- The outbox is ready for the emails ADR 17 left open: staff invitations and owner invitations
  can be queued the same way instead of copied by hand.
- `System.Net.Mail` speaks STARTTLS, not implicit TLS (port 465); a provider that needs 465 calls
  for MailKit, behind the same `IEmailTransport`.
- Still to come: an email when bookings actually pause, an outbox view for the platform, and
  invoice PDFs attached to receipts.
