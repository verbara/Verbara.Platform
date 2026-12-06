-- =============================================================================
-- Verbara.Platform — the webchat CSAT solicitation (036)
-- =============================================================================
-- csat-reaches-the-customer (design D-webchat, "Pending solicitation keyed by
-- the session").
--
-- When a webchat survey is solicited the Api records it as a
-- csat_pending_dispatches row with channel 'webchat': correlator = the minted
-- responseToken, survey_id, queue_name, conversation_id, expires_at = the
-- token's iat plus its 7-day TTL, and the new session_address column = the
-- conversation's recorded webchat session address (webchat- and 32 hex
-- digits). The visitor's socket asks for its pending survey; the Api answers
-- with the newest unexpired row of the session's own address that has no
-- webchat rating stored for its key. Any replica can answer: the row is in the
-- shared database.
--
--  (a) chk_csat_pending_dispatches_channel widens from email/sms to webchat.
--  (b) session_address TEXT NULL: set only on webchat rows.
--  (c) idx_csat_pending_webchat_session: the per-request read by
--      (tenant, session address), newest first, webchat rows only.
--
-- The mail service and the SMS correlator read only their own channel, so the
-- new rows change nothing for them.
--
-- Locks: ADD COLUMN NULL is metadata-only; the CHECK swap and the partial index
-- take brief locks on a small table.
-- Idempotent: IF NOT EXISTS, and the CHECK is dropped and re-added in one DO
-- block, so a second run leaves the same table.
-- Rollback: an older binary never writes webchat rows nor reads the column.
-- =============================================================================

DO $$
BEGIN
    ALTER TABLE csat_pending_dispatches DROP CONSTRAINT IF EXISTS chk_csat_pending_dispatches_channel;
    ALTER TABLE csat_pending_dispatches
        ADD CONSTRAINT chk_csat_pending_dispatches_channel CHECK (channel IN ('email','sms','webchat'));
END
$$;

ALTER TABLE csat_pending_dispatches
    ADD COLUMN IF NOT EXISTS session_address TEXT NULL;

CREATE INDEX IF NOT EXISTS idx_csat_pending_webchat_session
    ON csat_pending_dispatches (tenant_id, session_address, sent_at DESC)
    WHERE channel = 'webchat';
