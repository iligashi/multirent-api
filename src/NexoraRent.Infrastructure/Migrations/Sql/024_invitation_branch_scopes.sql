-- Invitations limited to some branches (ADR 23): whoever accepts starts with exactly these
-- branches, so a branch manager can invite into their own branches and nowhere else.

-- [tenant] The branches an invitation gives; no rows means the whole company.
CREATE TABLE invitation_branch_scopes (
  tenant_id CHAR(36) NOT NULL,
  invitation_id CHAR(36) NOT NULL,
  branch_id CHAR(36) NOT NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (tenant_id, invitation_id, branch_id),
  KEY ix_invitation_scopes_branch (tenant_id, branch_id),
  CONSTRAINT fk_invitation_scopes_invitation FOREIGN KEY (tenant_id, invitation_id) REFERENCES tenant_invitations (tenant_id, id),
  CONSTRAINT fk_invitation_scopes_branch FOREIGN KEY (tenant_id, branch_id) REFERENCES branches (tenant_id, id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
