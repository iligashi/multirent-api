-- Branch scopes point at real branches of the same company (ADR 18). The table has existed since
-- migration 007 but nothing wrote to it; rows that name no branch would fail the key, so they go.
DELETE s FROM membership_branch_scopes s
LEFT JOIN branches b ON b.tenant_id = s.tenant_id AND b.id = s.branch_id
WHERE b.id IS NULL;

ALTER TABLE membership_branch_scopes
  ADD COLUMN created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  ADD KEY ix_branch_scopes_tenant_branch (tenant_id, branch_id),
  ADD CONSTRAINT fk_branch_scopes_branch FOREIGN KEY (tenant_id, branch_id) REFERENCES branches (tenant_id, id);
