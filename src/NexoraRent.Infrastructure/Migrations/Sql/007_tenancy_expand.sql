-- SaaS phase 1, step 1 of 4 (expand): tenancy tables and a nullable tenant_id on every
-- tenant-owned table. See docs/adr/0002-0007 and docs/saas/data-ownership.md.
--
-- Additive only: the current code keeps working. Rows it inserts get tenant_id NULL, which
-- TenancyBackfill (run by `migrate` after the SQL files) assigns to the initial tenant until
-- step 3 (enforce) makes the columns NOT NULL.
--
-- Classes (data-ownership.md): [platform] has no tenant_id, [tenant] has tenant_id.

-- [platform] The tenant registry, root of every tenant-owned row.
CREATE TABLE tenants (
  id CHAR(36) PRIMARY KEY,
  slug VARCHAR(63) NOT NULL,
  name VARCHAR(200) NOT NULL,
  status ENUM('provisioning', 'trial', 'active', 'suspended', 'closed') NOT NULL DEFAULT 'provisioning',
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  UNIQUE KEY uq_tenants_slug (slug)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- [tenant] Who issues invoices (ADR 3).
CREATE TABLE legal_entities (
  id CHAR(36) PRIMARY KEY,
  tenant_id CHAR(36) NOT NULL,
  legal_name VARCHAR(200) NOT NULL,
  tax_number VARCHAR(50) NULL,
  address TEXT NULL,
  country CHAR(2) NULL,
  currency CHAR(3) NOT NULL DEFAULT 'EUR',
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  UNIQUE KEY uq_legal_entities_tenant_id (tenant_id, id),
  CONSTRAINT fk_legal_entities_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- [tenant] What customers see: one storefront per brand (ADR 3).
CREATE TABLE brands (
  id CHAR(36) PRIMARY KEY,
  tenant_id CHAR(36) NOT NULL,
  legal_entity_id CHAR(36) NOT NULL,
  slug VARCHAR(63) NOT NULL,
  name VARCHAR(200) NOT NULL,
  status ENUM('active', 'inactive') NOT NULL DEFAULT 'active',
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  UNIQUE KEY uq_brands_tenant_id (tenant_id, id),
  UNIQUE KEY uq_brands_tenant_slug (tenant_id, slug),
  CONSTRAINT fk_brands_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id),
  CONSTRAINT fk_brands_legal_entity FOREIGN KEY (tenant_id, legal_entity_id) REFERENCES legal_entities (tenant_id, id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- [tenant] Host -> tenant and brand (ADR 5). A host belongs to exactly one brand.
CREATE TABLE tenant_domains (
  id CHAR(36) PRIMARY KEY,
  tenant_id CHAR(36) NOT NULL,
  brand_id CHAR(36) NOT NULL,
  host VARCHAR(253) NOT NULL,
  kind ENUM('platform_subdomain', 'custom') NOT NULL,
  verified_at DATETIME NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  UNIQUE KEY uq_tenant_domains_host (host),
  UNIQUE KEY uq_tenant_domains_tenant_id (tenant_id, id),
  CONSTRAINT fk_tenant_domains_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id),
  CONSTRAINT fk_tenant_domains_brand FOREIGN KEY (tenant_id, brand_id) REFERENCES brands (tenant_id, id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- [tenant] Customer logins, one per tenant (ADR 4). Filled when customer auth moves here.
CREATE TABLE customer_accounts (
  id CHAR(36) PRIMARY KEY,
  tenant_id CHAR(36) NOT NULL,
  email VARCHAR(255) NOT NULL,
  password_hash VARCHAR(255) NOT NULL,
  first_name VARCHAR(100) NOT NULL,
  last_name VARCHAR(100) NOT NULL,
  phone VARCHAR(30) NULL,
  avatar_url TEXT NULL,
  is_verified BOOLEAN NOT NULL DEFAULT false,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  UNIQUE KEY uq_customer_accounts_tenant_id (tenant_id, id),
  UNIQUE KEY uq_customer_accounts_tenant_email (tenant_id, email),
  CONSTRAINT fk_customer_accounts_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- [tenant] A staff user's relationship with a tenant (ADR 6).
CREATE TABLE tenant_memberships (
  id CHAR(36) PRIMARY KEY,
  tenant_id CHAR(36) NOT NULL,
  user_id CHAR(36) NOT NULL,
  status ENUM('invited', 'active', 'suspended', 'removed') NOT NULL DEFAULT 'active',
  permissions_version INT UNSIGNED NOT NULL DEFAULT 1,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  UNIQUE KEY uq_tenant_memberships_tenant_id (tenant_id, id),
  UNIQUE KEY uq_tenant_memberships_tenant_user (tenant_id, user_id),
  INDEX idx_tenant_memberships_user (user_id, status),
  CONSTRAINT fk_tenant_memberships_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id),
  CONSTRAINT fk_tenant_memberships_user FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- [tenant] Standard roles held by a membership; role_key names a role defined in code.
CREATE TABLE membership_role_assignments (
  tenant_id CHAR(36) NOT NULL,
  membership_id CHAR(36) NOT NULL,
  role_key VARCHAR(64) NOT NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (tenant_id, membership_id, role_key),
  CONSTRAINT fk_role_assignments_membership FOREIGN KEY (tenant_id, membership_id)
    REFERENCES tenant_memberships (tenant_id, id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- [tenant] Optional branch limits; no rows means the whole tenant.
CREATE TABLE membership_branch_scopes (
  tenant_id CHAR(36) NOT NULL,
  membership_id CHAR(36) NOT NULL,
  branch_id CHAR(36) NOT NULL,
  PRIMARY KEY (tenant_id, membership_id, branch_id),
  CONSTRAINT fk_branch_scopes_membership FOREIGN KEY (tenant_id, membership_id)
    REFERENCES tenant_memberships (tenant_id, id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- [tenant] Pending staff invitations; only a hash of the token is stored.
CREATE TABLE tenant_invitations (
  id CHAR(36) PRIMARY KEY,
  tenant_id CHAR(36) NOT NULL,
  email VARCHAR(255) NOT NULL,
  role_key VARCHAR(64) NOT NULL,
  token_hash CHAR(64) NOT NULL,
  invited_by CHAR(36) NULL,
  expires_at DATETIME NOT NULL,
  accepted_at DATETIME NULL,
  revoked_at DATETIME NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  UNIQUE KEY uq_tenant_invitations_token (token_hash),
  UNIQUE KEY uq_tenant_invitations_tenant_id (tenant_id, id),
  INDEX idx_tenant_invitations_email (tenant_id, email),
  CONSTRAINT fk_tenant_invitations_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id),
  CONSTRAINT fk_tenant_invitations_inviter FOREIGN KEY (invited_by) REFERENCES users (id) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- [platform] Platform roles (P0-P2); grant nothing inside a tenant.
CREATE TABLE platform_staff_assignments (
  user_id CHAR(36) NOT NULL,
  role_key VARCHAR(64) NOT NULL,
  granted_by CHAR(36) NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (user_id, role_key),
  CONSTRAINT fk_platform_staff_user FOREIGN KEY (user_id) REFERENCES users (id) ON DELETE CASCADE,
  CONSTRAINT fk_platform_staff_granted_by FOREIGN KEY (granted_by) REFERENCES users (id) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- [platform] Platform-level actions, including support sessions into a tenant.
CREATE TABLE platform_audit_events (
  id BIGINT AUTO_INCREMENT PRIMARY KEY,
  request_id CHAR(36) NULL,
  actor_user_id CHAR(36) NULL,
  action VARCHAR(120) NOT NULL,
  target_tenant_id CHAR(36) NULL,
  target_id VARCHAR(100) NULL,
  reason VARCHAR(500) NULL,
  change_summary JSON NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  INDEX idx_platform_audit_created (created_at),
  INDEX idx_platform_audit_tenant (target_tenant_id, created_at),
  CONSTRAINT fk_platform_audit_actor FOREIGN KEY (actor_user_id) REFERENCES users (id) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- [tenant] Existing tables: nullable tenant_id, the (tenant_id, id) key that composite foreign
-- keys will reference in step 3, and a foreign key to tenants. Adding a foreign key copies the
-- table; the tables are small, so run `migrate` in a quiet moment rather than at peak.
ALTER TABLE locations ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_locations_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_locations_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE cars ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_cars_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_cars_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE car_images ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_car_images_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_car_images_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE extras ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_extras_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_extras_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE reservations ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_reservations_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_reservations_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE reservation_extras ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_reservation_extras_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_reservation_extras_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE seasonal_pricing ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_seasonal_pricing_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_seasonal_pricing_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE pricing_rules ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_pricing_rules_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_pricing_rules_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE reviews ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_reviews_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_reviews_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE blog_posts ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_blog_posts_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_blog_posts_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE contact_messages ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_contact_messages_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_contact_messages_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
-- settings has no id; its primary key becomes (tenant_id, key) in step 3.
ALTER TABLE settings ADD COLUMN tenant_id CHAR(36) NULL FIRST,
  ADD INDEX idx_settings_tenant (tenant_id),
  ADD CONSTRAINT fk_settings_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE car_expenses ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_car_expenses_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_car_expenses_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE maintenance_types ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_maintenance_types_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_maintenance_types_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE maintenance_records ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_maintenance_records_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_maintenance_records_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE loyalty_accounts ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_loyalty_accounts_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_loyalty_accounts_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE loyalty_transactions ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_loyalty_transactions_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_loyalty_transactions_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE loyalty_rewards ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_loyalty_rewards_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_loyalty_rewards_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE notification_templates ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_notification_templates_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_notification_templates_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE notification_log ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_notification_log_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_notification_log_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE delivery_assignments ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_delivery_assignments_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_delivery_assignments_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE driver_locations ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_driver_locations_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_driver_locations_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
ALTER TABLE admin_audit_log ADD COLUMN tenant_id CHAR(36) NULL AFTER id,
  ADD UNIQUE KEY uq_admin_audit_log_tenant_id (tenant_id, id),
  ADD CONSTRAINT fk_admin_audit_log_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id);
