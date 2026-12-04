# ADR 19: Sensitive actions need a recent sign-in

**Status:** accepted · December 2026 · Phase 3 · follows ADR 6, ADR 10 and ADR 17

## Context

ADR 6 marks some actions as sensitive: role grants, ownership transfer, exports, domain changes
and refunds over a threshold. They need more than a permission: a session left open on a shared
desk, or a stolen access token, should not be enough to make someone an owner. Of these actions,
only role grants exist so far (ADR 17).

## Decision

### A recent sign-in

- A staff access token issued right after the password was checked carries `auth_time`: sign-in
  (with its two-factor step) and re-authentication below. Turning two-factor sign-in on starts a
  new session without one: it proves only the new code, which someone holding a stolen session
  could set up. An access token from a refresh has none, and neither do customers',
  which have no sensitive actions.
- A sign-in is **recent** for 5 minutes after `auth_time` (a minute of clock skew is allowed).
- `POST /auth/staff/reauthenticate` with `{ "password" }`, and `code` or `recovery_code` when
  two-factor sign-in is on, answers `{ "accessToken" }`: the same session, now recent. The refresh
  token is unchanged, so the next refreshed token is not recent again. A wrong password is 400
  `wrong_password`, a missing code 400 `code_required`, a wrong one 400 `invalid_code`. It is
  rate-limited like sign-in. Customers are refused.

### What needs it

Every staff change that touches an owner (all need `staff.owners.manage` already, ADR 17):

- inviting an owner, revoking or replacing an owner's invitation;
- granting or taking away the owner role;
- suspending, reactivating or removing an owner, or changing their roles.

Without a recent sign-in they are refused with 403 `recent_sign_in_required` ("Confirm your
password to change an owner"); the admin app asks for the password and sends the change again.
Refusals that do not depend on it (changing yourself, not being an owner, branches on an owner)
come first.

Ownership transfer, exports, domain changes and large refunds will use the same check when they
are built (Phase 3–4).

### A second approver: not yet

A second approver ("four eyes") fits ownership transfer and exports, which do not exist yet. It
needs pending requests, their expiry and an approver's screen. It will come with the first of those
features, not as a separate step.

## Consequences

- Making someone an owner needs the password typed in the last 5 minutes, even in a long session.
- A stolen access token, or one from a refresh, cannot change owners.
- The check is per request and reads only the token; nothing is stored.
