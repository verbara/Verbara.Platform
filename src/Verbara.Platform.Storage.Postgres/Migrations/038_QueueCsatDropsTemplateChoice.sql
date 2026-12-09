-- =============================================================================
-- Verbara.Platform — a queue's CSAT settings no longer name a template (038)
-- =============================================================================
-- queue-csat-drops-template-choice (owner ruling 2026-12-09). The queue CSAT
-- config loses its template choice: queue_configs.csat_prompt_id was stored and
-- returned by the admin queue API, but no survey ever read it; the prompt is
-- picked by tenant, channel and locale. This release no longer names the column
-- in any read or write, and this file clears the values left by older releases.
--
-- The column itself stays, so a rollback to an older binary still finds it (its
-- reads see NULL, which it treats as "no template", and its writes keep working).
-- A later release drops it once no supported rollback target names it:
--   ALTER TABLE queue_configs DROP COLUMN IF EXISTS csat_prompt_id;
--
-- Clearing a value does not change whether a queue reads a CSAT config: every
-- row a release has written with a CSAT config also holds csat_sampling_rate.
-- Idempotent: a second run finds nothing to clear.
-- =============================================================================

UPDATE queue_configs SET csat_prompt_id = NULL WHERE csat_prompt_id IS NOT NULL;
