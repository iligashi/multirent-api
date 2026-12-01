# 3. A tenant is a rental company with one or more brands and legal entities

**Status:** accepted · December 2026 · Blueprint §19 Q1 (answered by the owner)

## Context

The blueprint assumes one tenant is one legal rental business. The business owner decided
that a tenant is a **rental company that can run several brands and legal entities**, each
brand with its own storefront (for example a budget brand and a premium brand of the same
group).

## Decision

```text
tenant (the customer of NexoraRent: one subscription, one staff directory)
├── legal_entities   who issues invoices: legal name, tax/VAT number, address, currency
├── brands           what customers see: name, logo, colours, storefront subdomain
│     └── belongs to one legal entity (its invoices are issued by that entity)
├── branches         physical locations, shared by the whole tenant
├── cars             tenant fleet (home branch); bookable from any branch
└── customers        one account per tenant, shared by all its brands (ADR 4)
```

- `tenants` is the isolation boundary. Every isolation rule, the subscription, plan limits
  and the staff directory are per tenant, never per brand.
- `legal_entities` and `brands` are tenant-owned tables with `tenant_id`. Every tenant gets
  one legal entity and one brand when it is created, so single-brand companies never see the
  concept.
- A reservation records the **brand** it was booked through, and the brand's legal entity
  issues the invoice. Finance reports can be filtered by legal entity.
- A brand chooses which branches and cars it offers (`brand_branches`; cars follow their
  branch). By default a brand offers all branches.
- Pickup and return can be at different branches of the same tenant (§19 Q2: shared fleet,
  one-way rentals allowed). Availability is per car across all branches.

## Consequences

- Two extra tables and a `brand_id` on reservations, storefront content and pricing that can
  differ by brand (pricing, extras, blog). These are added in Phase 2, not in the first
  tenancy migration.
- Isolation stays simple: brands of the same tenant are **not** isolated from each other.
  Staff of the tenant see all its brands unless a branch scope limits them.

## Open (to confirm with the owner before Phase 2)

- Can two brands of one tenant price the same car differently? (Assumed yes: pricing rules
  may carry an optional `brand_id`.)
- Does a customer account belong to the tenant (assumed) or to a single brand?
