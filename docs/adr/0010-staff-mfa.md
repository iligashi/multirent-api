# 10. Two-factor sign-in for staff

**Status:** accepted · December 2026 · follows ADR 9

## Context

ADR 9 lets platform staff create, suspend and close companies and open support sessions into
any company's data. A stolen staff password is then enough to reach every company. ADR 9 holds
back every platform role besides the owner until staff sign-in has a second factor. Company
staff (owners, managers) handle customer data too and should be able to turn it on.

## Decision

### Authenticator apps (TOTP)

The second factor is a time-based one-time password (RFC 6238): HMAC-SHA1, 6 digits, 30-second
steps, the step before and after accepted for clock drift. Every authenticator app supports it,
and it needs no SMS or email provider. A code is accepted once: the last used step is stored and
a code for that step or an earlier one is refused, so a code seen over a shoulder cannot be
replayed.

### Secrets and recovery codes

- The 160-bit TOTP secret is encrypted at rest with AES-256-GCM, its user id as associated data,
  so a secret copied to another user's row does not decrypt. The key is `MFA_ENCRYPTION_KEY`
  (base64 of 32 random bytes), kept apart from the database and the JWT secrets. Without it the
  API still runs, but nobody can set up or use two-factor sign-in (503), and so nobody reaches
  the platform area.
- Enabling it returns 10 recovery codes, shown once. Only their SHA-256 hashes are stored; each
  works once in place of a code. They can be regenerated with a current code.

### Sign-in

1. `POST /auth/staff/login` checks the password as before. For a user with two-factor sign-in on
   it answers `{ mfa_required: true, mfa_token }`, with no session and no cookie.
2. `POST /auth/staff/login/mfa` takes `{ mfa_token, code }` or `{ mfa_token, recovery_code }` and
   starts the session. The token is random, stored as a hash, valid 5 minutes, for 5 attempts and
   one success. The route has the sign-in rate limit.

A session started this way carries `amr: ["mfa"]` in its access and refresh tokens. A refresh
keeps it; the claims are signed, so they cannot be added.

### Setting it up

All under `/auth/staff/mfa`, for any signed-in staff user, with or without a two-factor session:
`GET` (status), `POST /setup` (a new secret and its `otpauth://` URI, pending until confirmed),
`POST /enable` `{ code }` (returns the recovery codes and starts a two-factor session in place of
the current one), `POST /recovery-codes` `{ code }` and `POST /disable` `{ password, code }`.
Enabling, disabling and new recovery codes are recorded in `platform_audit_events`.

### Where it is required

- Every `/api/v1/platform/*` route and every support session request needs a two-factor session:
  otherwise 403 `{ error: "Two-factor sign-in required", code: "mfa_required" }`, after the
  platform role check, so the answer reveals nothing to non-platform users.
- Company staff may turn it on; it is not required yet. A company setting to require it for
  its staff can come later.

## Consequences

- Production needs `MFA_ENCRYPTION_KEY` before platform staff can work. Losing the key loses
  every enrolled secret; users then sign in with a recovery code or have it reset.
- The platform owner must enroll once after this ships; until then the platform area answers
  `mfa_required` and the admin app sends them to the setup page.
- Resetting a user who lost both their device and their recovery codes is a manual database
  step for now.
- More platform roles (ADR 9) can now be granted.
