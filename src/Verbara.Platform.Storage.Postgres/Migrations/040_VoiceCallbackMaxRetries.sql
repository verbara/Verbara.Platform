-- =============================================================================
-- Verbara.Platform — the tenant's voice-rescue retries (040)
-- =============================================================================
-- rescue-callback-follows-the-dial-outcome (design D5; Platform/ADR-0054).
--
-- tenant_auth_config.voice_callback_max_retries: how many times the voice
-- callback rescue calls a dropped caller back after its first call fails busy,
-- unanswered or congested. Calls = 1 + this value; 0 sends the first failure to
-- the supervisor. Range 0..2 (at most three calls), default 2 for every
-- existing and every new row.
--
-- Set by SQL only, like inactivity_close_after_hours (026): no endpoint, DTO
-- or Web field writes it, and neither branch of the application's upsert names
-- it, so a settings save of a cached, pre-UPDATE row cannot write a stale value
-- back. From this release voice_callback_grace_seconds follows the same rule
-- (the store change; no DDL here). An operator sets it with
--   UPDATE tenant_auth_config SET voice_callback_max_retries = 0
--   WHERE tenant_id = '<tenant>';
-- and the change is read within the 60 s settings cache.
--
-- Locks (the runner wraps the file in one transaction): ADD COLUMN with a
-- constant default changes only the catalog (no table rewrite), and the CHECK
-- is validated by one scan of tenant_auth_config (one row per tenant) under the
-- ACCESS EXCLUSIVE lock ADD COLUMN takes. Upgrade with no long transaction open
-- on tenant_auth_config.
--
-- Idempotent: IF NOT EXISTS skips the whole clause, the constraint included,
-- when the column exists. Rollback: an older binary neither reads nor writes
-- the column (its upsert does not name it), so it can stay. To remove it,
--   ALTER TABLE tenant_auth_config DROP COLUMN IF EXISTS voice_callback_max_retries;
-- =============================================================================

ALTER TABLE tenant_auth_config ADD COLUMN IF NOT EXISTS voice_callback_max_retries SMALLINT NOT NULL DEFAULT 2
    CONSTRAINT ck_tenant_auth_config_voice_callback_max_retries
        CHECK (voice_callback_max_retries BETWEEN 0 AND 2);
