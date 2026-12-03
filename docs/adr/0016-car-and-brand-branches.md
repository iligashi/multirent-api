# ADR 16: A car's home branch and the branches a brand offers

**Status:** accepted · December 2026 · follows ADR 3 and ADR 14 · data ownership map

## Context

ADR 3 says a company's fleet has home branches and a brand chooses which branches it offers,
with its cars following their branch; by default a brand offers all branches. ADR 14 made
branches a table each company manages. Neither link exists yet: every brand's storefront lists
every open branch and every available car, so a premium brand run from one town shows the
budget brand's cars and pick-up points of another.

## Decision

### Data (`020_car_and_brand_branches.sql`)

- `cars.home_branch_id`: nullable, composite foreign key to `branches (tenant_id, id)`. No home
  branch means the car is not tied to a branch.
- `brand_branches (tenant_id, brand_id, branch_id)`, primary key over all three, composite
  foreign keys to `brands` and `branches`. **A brand with no rows offers every branch**, so
  single-brand companies and every brand today keep working unchanged.

### What a brand offers

Only a storefront request with a brand (from its host, ADR 11) is narrowed; requests without a
host and staff routes see everything, as before. With a brand:

- `GET /branches` (and `/locations`) lists the open branches the brand offers.
- A car is offered when it has no home branch, or its home branch is offered. Car lists,
  featured cars and car pages show only offered cars; another car's page is a 404.
- `POST /reservations` refuses a car the brand does not offer ("Car not found", as for any
  car not in the store) and pick-up or return branches it does not offer (the message for a
  closed branch). Pick-up and return may still differ (one-way rentals, ADR 3).

`GET /cars/{id}/availability` and the blocked dates read by car id and are not narrowed: a brand's
store never shows the id of a car it does not offer, and the answer is only free or not.

A car's home branch says where it belongs, not where it may be collected: a car offered by a
brand can be picked up at any branch that brand offers. Availability stays per car across all
branches (ADR 3, ADR 13).

### Managing it

- `home_branch_id` on `POST /admin/cars` and `PUT /admin/cars/{id}` (fleet.manage). On a PUT a
  missing key keeps the value and `null` or `""` clears it; other car fields keep their
  "blank keeps" rule. The branch must be the company's and open; a closed branch already set
  stays until changed.
- `GET /admin/brands` (settings.read) lists the company's brands with `branch_ids` (empty means
  every branch).
- `PUT /admin/brands/{brandId}/branches` (settings.manage) replaces the list with
  `{ "branch_ids": [...] }`; an empty list goes back to every branch. Every id must be a branch
  of the company (closed ones are allowed, they are simply not shown); another company's brand
  is a 404. Writes are audited like every admin write.

## Consequences

- A company with one brand, or brands that never set branches, sees no change.
- Closing a branch hides it from every brand at once; its cars stay offered by brands that offer
  the branch, and can be picked up at the brand's other branches.
- Staff branch scopes (Phase 3) can build on the same tables.
