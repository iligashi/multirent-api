-- SaaS phase 1, customer accounts, step 1 of 3 (expand): customer references next to user_id.
-- See docs/adr/0004-staff-identity-and-customer-accounts.md and docs/saas/data-ownership.md.
--
-- Additive only: the current code keeps reading and writing user_id. CustomerAccountsBackfill
-- (run by `migrate` with the tenancy backfill) copies customers into customer_accounts with the
-- same id, gives staff users with booking history an account of their own, and fills
-- customer_account_id. The cutover step switches the code to it; the contract step drops user_id.
--
-- NULL is a guest (reservations) or nobody; a composite key skips NULLs.

ALTER TABLE reservations ADD COLUMN customer_account_id CHAR(36) NULL AFTER user_id,
  ADD CONSTRAINT fk_reservations_tenant_customer FOREIGN KEY (tenant_id, customer_account_id)
    REFERENCES customer_accounts (tenant_id, id);

ALTER TABLE reviews ADD COLUMN customer_account_id CHAR(36) NULL AFTER user_id,
  ADD CONSTRAINT fk_reviews_tenant_customer FOREIGN KEY (tenant_id, customer_account_id)
    REFERENCES customer_accounts (tenant_id, id);

-- One loyalty account per customer account, as user_id is today.
ALTER TABLE loyalty_accounts ADD COLUMN customer_account_id CHAR(36) NULL AFTER user_id,
  ADD UNIQUE KEY uq_loyalty_accounts_tenant_customer (tenant_id, customer_account_id),
  ADD CONSTRAINT fk_loyalty_accounts_tenant_customer FOREIGN KEY (tenant_id, customer_account_id)
    REFERENCES customer_accounts (tenant_id, id) ON DELETE CASCADE;

-- SET NULL on delete, like user_id, so it cannot be composite: it would clear tenant_id too.
ALTER TABLE notification_log ADD COLUMN customer_account_id CHAR(36) NULL AFTER user_id,
  ADD CONSTRAINT fk_notification_log_customer FOREIGN KEY (customer_account_id)
    REFERENCES customer_accounts (id) ON DELETE SET NULL;
