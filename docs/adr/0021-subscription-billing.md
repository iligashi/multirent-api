# ADR 21: Subscription billing: a base fee plus a fee per active branch

**Status:** accepted · December 2026 · Phase 4 · answers blueprint §19 Q7 and Q8; Q6 in part

## Context

MultiRent has no way to charge the rental companies that use it. The owner decided (December 2026):

- **Pricing (Q7):** one monthly price per company: a base fee plus a fee for each **active**
  branch on the day of the charge. A company stops paying for a branch by deactivating it.
- **Trial:** a new company gets 14 days free.
- **Overdue (Q8):** 14 days of grace with a warning; then the storefront stops taking new
  bookings, while staff keep working and confirmed rentals run as booked. From 30 days after
  that, a platform admin *may* suspend the company (ADR 9); nothing suspends it on its own.
- **Payment (Q6, in part):** card payments. Stripe does not serve companies registered in
  Kosovo; Paddle (merchant of record, handles VAT and invoices) does and is the intended live
  provider. Until that account exists, billing runs on a **demo provider** that approves or
  declines test cards and moves no money.

## Decision

### Data

- `billing_plans`: the price list (`base_price_cents`, `branch_price_cents`, currency). Migration
  022 adds one plan, `standard`, at **€49 + €19 per active branch**, placeholder prices to be set
  by the owner before going live.
- `tenant_subscriptions`: one row per company: plan, `status`, trial end, current period,
  `past_due_since`, `cancel_at_period_end`, and the saved card as the provider's token and a label
  ("Visa •••• 4242"). **No card number, expiry or code ever reaches the API:** the demo has
  buttons, not a card form, and a live provider collects cards on its own page.
- `billing_invoices`: one row per charge attempt, paid or failed, with the branch count and the
  prices used, so an invoice explains itself after prices change. Numbered `MR-000001`, …

Existing companies are backfilled as `complimentary` (never charged), so the company already
trading is not cut off by a trial it never started. A company the platform creates (ADR 9)
starts `trialing` for 14 days. A company with no subscription row (made by SQL, as in tests) is
treated as complimentary.

### Life of a subscription

| From | When | To |
|---|---|---|
| `trialing` | trial ends, card saved, charge approved | `active` for one month from the charge |
| `trialing` | trial ends without a card, or the charge is declined | `past_due` since the trial's end |
| `active` | period ends, charge approved | `active`, next month |
| `active` | period ends, charge declined | `past_due` since the period's end |
| `trialing` / `active` | cancelled by the owner, at the end of the trial or period | `canceled` |
| `past_due` / `canceled` | the owner saves a card and the charge is approved | `active` from that day |
| any | a platform admin marks it complimentary | `complimentary` |
| `complimentary` | a platform admin ends that | `trialing`, a fresh 14 days |

A charge is for the month ahead: base fee + branch fee × active branches at that moment. Saving
a card while overdue or cancelled charges at once; during the trial it only waits for the trial's
end. A first paid charge moves the tenant from `trial` to `active` (ADR 9 status).

### Standing: what the company may do

Worked out from the subscription and the clock, never stored:

| Standing | When | Effect |
|---|---|---|
| `ok` | complimentary, trialing, active | none |
| `grace` | past due for under 14 days | warning banner in the admin |
| `bookings_paused` | past due 14 days or more, or cancelled | `POST /reservations` (the storefront) answers 403 `bookings_paused`; staff can still book in the admin |
| `bookings_paused` + `may_suspend` | past due 44 days or more | as above; the platform view says suspension is allowed |

### Who does what

- `billing.manage`, a new permission held by **owners only** (not administrators): see the plan,
  invoices and card; save a test card; cancel and resume. Saving a card and cancelling are
  sensitive (ADR 19): they need a sign-in from the last 5 minutes, or the API answers
  `recent_sign_in_required`.
- Every staff member, branch-limited ones included (ADR 18), can read the company's standing
  (`GET /admin/billing/standing`) for the banner; it says nothing about cards or amounts.
- Platform: `platform.tenants.read` sees a company's billing; `platform.billing.manage`, held by
  `platform_owner` and `platform_billing`, turns complimentary on or off with a written reason,
  audited like ADR 9's status changes.

### Routes

| Route | Who |
|---|---|
| `GET /admin/billing` | `billing.manage` |
| `PUT /admin/billing/card` `{ "test_card": "approve" \| "decline" }` | `billing.manage`, recent sign-in, demo provider only |
| `POST /admin/billing/cancel`, `POST /admin/billing/resume` | `billing.manage`, recent sign-in for cancel |
| `GET /admin/billing/standing` | any staff of the company |
| `GET /platform/companies/{id}/billing` | `platform.tenants.read` |
| `PUT /platform/companies/{id}/billing/complimentary` `{ "complimentary", "reason" }` | `platform.billing.manage` |

### Renewals

A background service (`BillingCycle`, every 15 minutes) finds subscriptions whose trial or period
has ended and moves each on in its own transaction, the subscription row locked (`FOR UPDATE`)
so two API instances cannot charge it twice. The charge's idempotency key is the company and the
period's start, for providers that take one.

### Providers

`Billing:Provider` (`Billing__Provider`) picks one:

- `demo`: the default in Development. A test card that always approves or always declines.
  Every page that shows billing says no real money moves. In other environments it runs only when
  set on purpose.
- unset elsewhere: billing is **off**: nothing is charged, the renewal service does not run, and
  every company's standing is `ok`, so no company loses bookings because it could not pay.
- `paddle`: a later change. Paddle runs the renewals itself and tells us by signed webhook; that
  adapter will apply the same transitions as above from its events instead of from the cycle.

## Consequences

- The company already trading keeps working unchanged (complimentary) until a platform admin
  decides otherwise.
- Prices live in the database, so changing them needs no deploy; only new charges use them.
- The demo provider lets the whole flow, including a declined card, grace and paused bookings, be
  shown without a payment account. It must not be mistaken for real billing: the UI says so.
- Not yet: invoice PDFs, emails about failed charges, plan changes, VAT (Paddle will do VAT as
  merchant of record), and the Paddle adapter.
