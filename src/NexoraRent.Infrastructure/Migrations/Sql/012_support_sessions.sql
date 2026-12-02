-- Support sessions (docs/adr/0009-platform-administration-and-support-access.md): the only way
-- platform staff see a company's data. One row per session: who opened it, for which company,
-- why, in which mode, and until when. A session is never extended; a new one needs a new reason.
CREATE TABLE platform_support_sessions (
  id CHAR(36) NOT NULL PRIMARY KEY,
  tenant_id CHAR(36) NOT NULL,
  actor_user_id CHAR(36) NULL,
  mode VARCHAR(10) NOT NULL,
  reason VARCHAR(500) NOT NULL,
  ticket_ref VARCHAR(100) NULL,
  started_at DATETIME NOT NULL,
  expires_at DATETIME NOT NULL,
  ended_at DATETIME NULL,
  UNIQUE KEY uq_support_sessions_tenant_id (tenant_id, id),
  INDEX idx_support_sessions_tenant_started (tenant_id, started_at),
  INDEX idx_support_sessions_actor_open (actor_user_id, ended_at, expires_at),
  CONSTRAINT chk_support_sessions_mode CHECK (mode IN ('read', 'write')),
  CONSTRAINT fk_support_sessions_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id),
  CONSTRAINT fk_support_sessions_actor FOREIGN KEY (actor_user_id) REFERENCES users (id) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- Every request inside a session is a platform audit event, reads included, with its status.
ALTER TABLE platform_audit_events
  ADD COLUMN support_session_id CHAR(36) NULL AFTER target_id,
  ADD COLUMN method VARCHAR(10) NULL AFTER support_session_id,
  ADD COLUMN path VARCHAR(500) NULL AFTER method,
  ADD COLUMN status_code SMALLINT UNSIGNED NULL AFTER path,
  ADD INDEX idx_platform_audit_session (support_session_id, id);

-- A company's own audit log marks the writes made in a support session.
ALTER TABLE admin_audit_log
  ADD COLUMN support_session_id CHAR(36) NULL,
  ADD INDEX idx_admin_audit_support_session (support_session_id);
