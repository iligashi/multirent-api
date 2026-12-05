-- The email outbox (ADR 22): an email is written in the same transaction as what it tells, then a
-- background sender delivers it. dedupe_key keeps one event from being emailed twice.

-- [platform, per tenant] Plain-text emails waiting to be sent, sent, or given up.
CREATE TABLE email_outbox (
  id CHAR(36) PRIMARY KEY,
  tenant_id CHAR(36) NULL,
  kind VARCHAR(50) NOT NULL,
  dedupe_key VARCHAR(191) NOT NULL,
  to_email VARCHAR(255) NOT NULL,
  subject VARCHAR(255) NOT NULL,
  body_text TEXT NOT NULL,
  status ENUM('queued', 'sent', 'failed') NOT NULL DEFAULT 'queued',
  attempts INT NOT NULL DEFAULT 0,
  next_attempt_at DATETIME NOT NULL,
  last_error VARCHAR(500) NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  sent_at DATETIME NULL,
  UNIQUE KEY uq_email_outbox_dedupe (dedupe_key),
  KEY ix_email_outbox_due (status, next_attempt_at),
  KEY ix_email_outbox_tenant (tenant_id, created_at),
  CONSTRAINT fk_email_outbox_tenant FOREIGN KEY (tenant_id) REFERENCES tenants (id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
