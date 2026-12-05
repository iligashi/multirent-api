-- Subscription billing (ADR 21): a base fee plus a fee per active branch, a 14-day trial, and an
-- invoice row for every charge attempt.

-- [platform] The price list. Prices in cents; only new charges use a changed price.
CREATE TABLE billing_plans (
  id CHAR(36) PRIMARY KEY,
  code VARCHAR(50) NOT NULL,
  name VARCHAR(100) NOT NULL,
  currency CHAR(3) NOT NULL DEFAULT 'EUR',
  base_price_cents INT NOT NULL,
  branch_price_cents INT NOT NULL,
  is_active BOOLEAN NOT NULL DEFAULT true,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  UNIQUE KEY uq_billing_plans_code (code)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- Placeholder prices, to be set by the owner before billing goes live.
INSERT INTO billing_plans (id, code, name, currency, base_price_cents, branch_price_cents)
VALUES (UUID(), 'standard', 'Standard', 'EUR', 4900, 1900);

-- [platform, per tenant] One subscription per company. The card is the provider's token and a
-- label; no card number, expiry or code is ever stored.
CREATE TABLE tenant_subscriptions (
  tenant_id CHAR(36) PRIMARY KEY,
  plan_id CHAR(36) NOT NULL,
  status ENUM('trialing', 'active', 'past_due', 'canceled', 'complimentary') NOT NULL,
  trial_ends_at DATETIME NULL,
  current_period_start DATETIME NULL,
  current_period_end DATETIME NULL,
  past_due_since DATETIME NULL,
  cancel_at_period_end BOOLEAN NOT NULL DEFAULT false,
  provider VARCHAR(20) NULL,
  card_token VARCHAR(255) NULL,
  card_label VARCHAR(100) NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  KEY ix_subscriptions_trial (status, trial_ends_at),
  KEY ix_subscriptions_period (status, current_period_end),
  CONSTRAINT fk_subscriptions_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id),
  CONSTRAINT fk_subscriptions_plan FOREIGN KEY (plan_id) REFERENCES billing_plans (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- Companies that exist today are already trading: never charged until a platform admin decides.
INSERT INTO tenant_subscriptions (tenant_id, plan_id, status)
SELECT t.id, p.id, 'complimentary' FROM tenants t JOIN billing_plans p ON p.code = 'standard';

-- [tenant] Every charge attempt, paid or failed, with the prices and branch count it used.
CREATE TABLE billing_invoices (
  id CHAR(36) NOT NULL,
  tenant_id CHAR(36) NOT NULL,
  seq BIGINT NOT NULL AUTO_INCREMENT,
  period_start DATETIME NOT NULL,
  period_end DATETIME NOT NULL,
  branch_count INT NOT NULL,
  base_price_cents INT NOT NULL,
  branch_price_cents INT NOT NULL,
  total_cents INT NOT NULL,
  currency CHAR(3) NOT NULL,
  status ENUM('paid', 'failed') NOT NULL,
  provider VARCHAR(20) NOT NULL,
  provider_reference VARCHAR(255) NULL,
  failure_reason VARCHAR(255) NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (tenant_id, id),
  UNIQUE KEY uq_billing_invoices_id (id),
  UNIQUE KEY uq_billing_invoices_seq (seq),
  KEY ix_billing_invoices_tenant_created (tenant_id, created_at),
  CONSTRAINT fk_billing_invoices_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
