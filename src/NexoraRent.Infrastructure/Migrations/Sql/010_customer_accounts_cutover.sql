-- SaaS phase 1, customer accounts, step 2 of 3 (cutover): customers sign in to their tenant's
-- customer_accounts, and sessions say whose they are. See docs/adr/0004-staff-identity-and-customer-accounts.md.
--
-- MigrationRunner runs the customer backfill right before this file and refuses to start it while
-- a customer has no account or a customer row has no customer_account_id.

-- New reviews and loyalty accounts reference customer_account_id only; user_id stays for the
-- rows written before, until step 3 drops it. Changing a foreign-key column needs the checks off
-- (see 008); only the NULL-ability changes.
SET FOREIGN_KEY_CHECKS = 0;
ALTER TABLE reviews MODIFY user_id CHAR(36) NULL;
ALTER TABLE loyalty_accounts MODIFY user_id CHAR(36) NULL;
SET FOREIGN_KEY_CHECKS = 1;

-- A session belongs to a staff user (users) or to a customer account of one tenant, so user_id
-- (the subject's id; renamed in step 3) no longer references users. subject_type has no default:
-- a session the previous release creates while this one deploys has none, and is refused.
ALTER TABLE refresh_token_sessions
  ADD COLUMN subject_type ENUM('staff', 'customer') NULL AFTER user_id,
  ADD COLUMN tenant_id CHAR(36) NULL AFTER subject_type,
  ADD CONSTRAINT fk_refresh_sessions_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id) ON DELETE CASCADE;
ALTER TABLE refresh_token_sessions DROP FOREIGN KEY fk_refresh_sessions_user;

-- Every session ends once: tokens issued before carry no subject type (ADR 4).
UPDATE refresh_token_sessions SET revoked_at = UTC_TIMESTAMP() WHERE revoked_at IS NULL;
