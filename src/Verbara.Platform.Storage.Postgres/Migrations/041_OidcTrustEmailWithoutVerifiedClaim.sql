-- =============================================================================
-- Verbara.Platform — the tenant's trust in a provider that omits email_verified (041)
-- =============================================================================
-- sso-links-only-verified-emails (design D4; Platform/ADR-0056).
--
-- tenant_auth_config.oidc_trust_email_without_verified_claim: whether an ID
-- token with no email_verified claim is enough for single sign-on to link an
-- existing account that has the token's address. It never applies to a claim
-- that is present and not true. Default false for every existing and new row.
--
-- Written by the application's upsert (the settings routes own it), unlike the
-- SQL-only columns of 026 and 040.
--
-- Locks (the runner wraps the file in one transaction): ADD COLUMN with a
-- constant default changes only the catalog (no table rewrite) under a brief
-- ACCESS EXCLUSIVE lock. Upgrade with no long transaction open on
-- tenant_auth_config.
--
-- Idempotent: IF NOT EXISTS skips the clause when the column exists. Rollback:
-- an older binary neither reads nor writes the column, so it can stay. To
-- remove it,
--   ALTER TABLE tenant_auth_config DROP COLUMN IF EXISTS oidc_trust_email_without_verified_claim;
-- =============================================================================

ALTER TABLE tenant_auth_config
    ADD COLUMN IF NOT EXISTS oidc_trust_email_without_verified_claim BOOLEAN NOT NULL DEFAULT false;
