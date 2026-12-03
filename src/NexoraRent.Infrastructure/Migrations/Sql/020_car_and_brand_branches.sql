-- A car's home branch and the branches a brand offers (ADR 16). Both are optional: a car without
-- a home branch, or a brand without rows, behaves as before.
ALTER TABLE cars
  ADD COLUMN home_branch_id CHAR(36) NULL,
  ADD KEY ix_cars_tenant_home_branch (tenant_id, home_branch_id),
  ADD CONSTRAINT fk_cars_tenant_home_branch FOREIGN KEY (tenant_id, home_branch_id) REFERENCES branches (tenant_id, id);

CREATE TABLE brand_branches (
  tenant_id CHAR(36) NOT NULL,
  brand_id CHAR(36) NOT NULL,
  branch_id CHAR(36) NOT NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (tenant_id, brand_id, branch_id),
  KEY ix_brand_branches_tenant_branch (tenant_id, branch_id),
  CONSTRAINT fk_brand_branches_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id),
  CONSTRAINT fk_brand_branches_brand FOREIGN KEY (tenant_id, brand_id) REFERENCES brands (tenant_id, id),
  CONSTRAINT fk_brand_branches_branch FOREIGN KEY (tenant_id, branch_id) REFERENCES branches (tenant_id, id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
