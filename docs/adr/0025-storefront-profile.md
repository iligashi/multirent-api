# ADR 25: Each store shows its own company's profile

**Status:** accepted · December 2026 · Phase 4 · builds on ADR 3 and ADR 5

## Context

Every store is resolved from its host (ADR 5), and its cars, branches and blog are already the
company's own. The rest of the storefront was not: the name, phone, email, address, opening hours
and the about page were hard-coded in the web app for the first company, so every other company's
store showed that company's details.

The company's details already exist as settings (`company_name`, `company_phone`, …), edited on
the admin settings page. Settings are free-form, though, and some are internal
(`turnaround_minutes`, `document_scans_enabled`), so they cannot be published as they are.

## Decision

`GET /api/v1/storefront` returns the profile of the request's store:

```json
{
  "name": "…", "tagline": "…", "about": "…",
  "contact": { "phone": "…", "email": "…", "address": "…", "city": "…", "whatsapp": "38344…" },
  "hours": { "weekday": "…", "weekend": "…" },
  "social": { "facebook": "https://…", "instagram": "https://…", "tiktok": "https://…" }
}
```

- **Only public settings.** `StorefrontProfile.Keys` lists them, and the repository reads only
  those from the database. Any other setting never leaves it for a store.
- **Every value is checked.** Text must be a JSON string; it is trimmed and capped (200
  characters, the tagline 160, the about text 2,000). Social links must be absolute `https:`
  URLs, so a store never links to `javascript:` or `data:`. An email needs an `@` and no spaces.
  A WhatsApp number is reduced to its digits and must have 8 to 15. Anything else is `null`.
- **The name** is the `company_name` setting, which owners change on the settings page; else the
  name of the brand whose host the request came on; else the company's platform name. Brands have
  no settings of their own yet, so every brand of a company shows the same profile.
- **Two new settings**, `storefront_tagline` and `storefront_about`, let a company write its own
  hero line and about text on the settings page.
- Like every storefront route, an unknown or forged host is a 404 (ADR 5).

## Consequences

- The web app renders the name, contact details and about text of the store it serves, with its
  built-in details only as the fallback when the API is unreachable.
- `StorefrontProfileTests` covers the checks; `StorefrontProfileApiTests` covers the route, and
  the cross-tenant matrix proves a store never shows another company's profile.

## Rejected

- **Publishing every setting:** internal settings would leak, and any future one would leak by
  default.
- **Brand-level profiles now:** no company has more than one brand yet. When one does, brands get
  their own settings, and the brand's value wins over the company's.
