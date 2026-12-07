# ADR 24: Administrators see billing; only owners manage it

**Status:** accepted · December 2026 · Phase 4 · amends ADR 21

## Context

ADR 21 kept the whole billing page to owners (`billing.manage`): the next charge, the invoices
and the card. An administrator who runs the company day to day could not answer "what did we pay
last month, and what is due next?" without asking the owner.

## Decision

A new permission, **`billing.view`**, held by owners and administrators:

- `GET /admin/billing` and `GET /admin/billing/invoices/{id}/pdf` need `billing.view`.
- Saving a card, cancelling and resuming still need `billing.manage` (owners, recently signed in).
- Without `billing.manage` the overview leaves the card out (`card_label` is null, no test cards)
  and says `can_manage: false`, so the admin app shows the bill read-only.

It is deliberately **not** named `billing.read`: every `.read` permission goes to read-only
support sessions and to the legacy staff role, which reads the whole admin area. The bill is the
company's money, not part of that. Write support sessions do not get it either; the platform sees
billing in its own company dialog, never as a manager: it gets `can_manage: false` and no card,
because it only switches complimentary status. Branch managers do not get it: the bill covers the whole
company, and staff limited to some branches are refused routes that are not branch-aware anyway
(ADR 18). A branch manager can never give it (ADR 23).

## Consequences

- Administrators see the next charge, past invoices and their PDFs, never the card.
- Giving it to another role later is one line in the role table.
- `BillingApiTests`, `PermissionTests` and `SupportSessionTests` cover it.
