# 12. Rental drivers, their documents and pick-up checks

**Status:** accepted · December 2026 · follows ADR 6 and ADR 9

## Context

Before handing over keys, a rental company must know who will drive and that they may: old
enough, licensed long enough, documents valid for the whole rental. The owner set defaults for
Kosovo (docs/saas/README.md, "Rental documents and driver checks"): what is collected, who sees
it, how long it is kept. Those documents are the most sensitive customer data the system holds,
so they get their own permissions, their own audit and their own retention.

## Decision

### Data

`rental_drivers` holds the drivers of one reservation, primary and additional, keyed
`(tenant_id, id)` with a composite foreign key to the reservation:

- the driver: full name and date of birth;
- the driving licence: number, issuing country, category, first issued, expiry;
- the identity document: type (`kosovo_id` or `passport`), number, expiry;
- the last check: result (`passed` or `failed`), the reasons it failed, who checked and when;
- retention: `retention_hold` (a damage, fine or legal case is open) and `purged_at`.

Scans and photos are not stored. The defaults allow them only when a company turns them on, in
private storage with signed links; that comes with file storage (blueprint ADR-0009).

### Checks

A driver is checked each time their documents are saved, against the rental's dates:

| Rule | Default |
|---|---|
| Age at pick-up | at least 21 |
| Licence held at pick-up | at least 2 years |
| Licence category | includes B |
| Licence valid | until the return date |
| Identity document valid | until the return date |

The result, every failed rule and the checking staff member are stored. A reservation becomes
`active` (keys handed over) only if it has a primary driver and every driver passed; otherwise
the status change is a 409 that names the problem. Staff can no longer create a booking directly
as `active`: it is created `confirmed`, the drivers are checked, then it is activated. Companies
may later tighten the rules, never loosen them.

### Access

- `customers.documents.read` to see drivers and documents; `customers.documents.manage` to
  record, change, remove and hold them. Owners and administrators have both; no other standard
  role has either.
- Read-only support sessions never get `customers.documents.read` (ADR 9 gives them every
  `.read` permission of the administrator, so it is removed explicitly). Write-mode sessions keep
  it and are audited like every support request.
- Every view is audited, not only changes: the driver routes are marked so `admin_audit_log`
  gets a row for a successful GET too, written before the response is sent.

### Retention

A daily job removes the personal fields (name, birth date, document numbers and dates) of
drivers whose rental closed (`completed`, `cancelled`, `rejected` or, since ADR 13, `expired`) more than a year ago, unless
`retention_hold` is set. The check result, who checked and when stay with the rental, and
`purged_at` records the removal. The job uses only the reservation's own dates, so it runs the
same for every company.

## Consequences

- Handing over keys needs the drivers recorded first; the admin's reservation page has the form.
- A read-only support session can no longer show driver documents, by design.
- Reading documents leaves a trail, so a company can answer "who looked at this licence".
- Scans and per-company rule settings are later steps; the table has room for both.
