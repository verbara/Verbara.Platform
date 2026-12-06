-- =============================================================================
-- Verbara.Platform — one CSAT rating per conversation and survey on every
-- survey channel (037)
-- =============================================================================
-- csat-reaches-the-customer (design D-one-rating, Platform #703). Migration 035
-- keyed survey_responses on (tenant_id, conversation_id, survey_id, channel) for
-- email and SMS only. Now that Platform asks every surveyed webchat visitor for
-- a rating and the voice survey records the caller's key press, the same key
-- covers webchat and voice too: at most one rating per conversation, survey and
-- channel, whatever the channel. PostgresSurveyResponseStore inserts with an
-- untargeted ON CONFLICT DO NOTHING, so the first capture is kept and a later or
-- concurrent one stores nothing.
--
-- Upgrade over existing duplicates: of the webchat or voice rows sharing a key,
-- the first captured (COALESCE(captured_at, submitted_at), then response_id) is
-- kept and the others are deleted, the rule 035 applied to email and SMS (the
-- owner accepted it on 2026-12-03). The RAISE NOTICE below gives the number
-- removed to a client that shows notices (psql), and the API writes it to its
-- log when it applies this file at start-up. Audit records of the removed
-- ratings are kept. Nothing references a survey_responses row by id.
--
-- The widened index ux_survey_resp_one_rating replaces 035's
-- ux_survey_resp_one_per_dispatch: one key for the four channels. Non-CSAT rows
-- (no channel) are untouched: the index is partial.
--
-- One DO block, so the steps are atomic even when a tool applies the file
-- outside a transaction (the runner wraps it in one anyway). The SHARE ROW
-- EXCLUSIVE lock keeps writers out between the delete and the index build, so
-- no duplicate can slip in after the DELETE; reads continue. Idempotent: a
-- second run finds no duplicate, the widened index already there and the old
-- one already gone.
-- Rollback: an older binary writes through the same untargeted ON CONFLICT, so
-- it keeps working against the widened index.
-- =============================================================================

DO $$
DECLARE
    removed integer;
BEGIN
    LOCK TABLE survey_responses IN SHARE ROW EXCLUSIVE MODE;

    DELETE FROM survey_responses r
    USING survey_responses keep
    WHERE r.channel IN ('webchat', 'voice')
      AND keep.tenant_id = r.tenant_id
      AND keep.conversation_id = r.conversation_id
      AND keep.survey_id = r.survey_id
      AND keep.channel = r.channel
      AND (COALESCE(keep.captured_at, keep.submitted_at), keep.response_id)
          < (COALESCE(r.captured_at, r.submitted_at), r.response_id);
    GET DIAGNOSTICS removed = ROW_COUNT;
    RAISE NOTICE '037_SurveyResponseOneRatingPerConversation: removed % later webchat or voice rating(s)', removed;

    CREATE UNIQUE INDEX IF NOT EXISTS ux_survey_resp_one_rating
        ON survey_responses (tenant_id, conversation_id, survey_id, channel)
        WHERE channel IN ('email', 'sms', 'webchat', 'voice');

    DROP INDEX IF EXISTS ux_survey_resp_one_per_dispatch;
END
$$;
