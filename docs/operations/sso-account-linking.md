# Single sign-on and existing accounts

How a person who already has an account starts to use single sign-on (OIDC), what a tenant's identity provider must
send for that, and what to check before you upgrade to the version that brings this rule. Its CHANGELOG entry names
this page.

## The rule

A single sign-on finds an account by the provider's id for the person (the token's `sub`). An account that already has
that id signs in, whatever the token says about the e-mail address.

The first time a person signs in this way, no account has the id yet. Platform then looks for the account that has the
token's e-mail address, and links it when both hold:

1. The ID token says that the address is verified: `email_verified` is `true`, or the text `"true"`.
2. The address is the account's own. Only the case of the letters A to Z may differ: `Kate@example.com` and
   `kate@EXAMPLE.com` are the same address, `JOSÉ@example.com` and `josé@example.com` are not.

The rule is the same for every role and for an account that is linked to another id. With both points met, the new id
replaces the old one, so a company that creates its people again at its provider keeps their accounts.

If no account has the address, a user is created when the tenant creates users automatically (`oidcAutoCreateUsers`).
That does not need a verified address.

Platform reads the ID token only. It does not call the provider's user-info endpoint. The address is the token's
`email`, as one text value. A blank address, or one sent as a list or under another name, is no account's address: it
links none, with the setting below on or off.

The id is the token's `sub`, a text or an integer with all its digits, and no other claim stands in for it. An account
stored with another identifier (a `nameid`, or a number written with an exponent) is not found by its id: at its next
single sign-on it is linked again by the two points above, and `sub` replaces the stored identifier.

## A provider that does not send the claim

The better answer is at the provider: configure it to send `email_verified` in the ID token.

If it cannot, the tenant can turn on `oidcTrustEmailWithoutVerifiedClaim`, which is off by default. A token **without**
the claim is then enough for point 1. Point 2 still applies. The setting does not apply to a provider that sends the
claim with any value other than true: `false` is the provider's answer, and Platform respects it.

**When it is safe.** With the setting on, the tenant relies on its provider for who holds each address. Turn it on only
if the addresses are assigned by the company, for example from its own directory. Leave it off if people can register
themselves at that provider, or choose or change their own address there.

| Who | Route |
|---|---|
| The tenant's administrator | `PUT /api/v1/admin/auth/config` or `PUT /api/v1/admin/tenant/settings` |
| A Partner, for itself | `PUT /api/v1/partner/settings` |
| A Partner, for a customer | `PUT /api/v1/partner/customers/{customerId}/settings` |
| The host | `PUT /api/v1/management/tenants/{id}/settings` |

```json
{ "oidcTrustEmailWithoutVerifiedClaim": true }
```

A field that you do not send keeps its value. No restart is needed; every replica uses the new value within a minute.

- **It belongs to one provider.** A request that changes `oidcAuthority` while the setting is on turns it off, even if
  the same request sends `true`. To trust the new provider, send `true` again in a second request.
- **Every change is audited**, with who made it: category `auth`, action `auth.oidc_email_trust.enabled` or
  `auth.oidc_email_trust.disabled`.

## When a sign-in cannot be linked

The person returns to the console, at the address the sign-in started from, with this fragment:
`#oidc_refused&code=oidc-email-not-verified&tenant_id=<tenant>`. A console that does not know the code yet shows the
sign-in form with no message. Nothing changes on any account, and it does not count as a failed attempt for lockout.
The answer does not say whether an account exists.

The reason is in the tenant's authentication events, `GET /api/v1/admin/auth/events?eventType=oidc_login_failure`, in
the event's details. The Api also logs warning `7528` with the tenant and the reason. Neither carries the address.

| `reason` | Meaning | What to do |
|---|---|---|
| `email_claim_missing` | The provider did not send the claim | Configure the provider to send it, or turn the setting on |
| `email_not_verified` | The provider sent the claim, and it is not true | Verify the address at the provider. The setting does not help |
| `email_address_differs` | The account found has an address that is not the same, or the token's `email` is blank or not one text value | Correct the address on one side, or have the provider send `email` as one text value |

If more than one applies, the event gives the first in this order. An `oidc_login_failure` with none of these reasons is
another failure of the sign-in.

Each link writes an `oidc_account_linked` event with the user, `email_basis` (`verified`, or `trusted` when the setting
stood in for the claim) and `replaced_subject` (`true` when the account was linked to another id before).

## Before you upgrade

Run this read-only query on the Platform database (`ConnectionStrings:Postgres`). It works on the version you run now
and lists the tenants that have single sign-on enabled:

```sql
SELECT c.tenant_id, c.oidc_authority,
       count(u.user_id) FILTER (WHERE u.oidc_subject IS NOT NULL) AS linked,
       count(u.user_id) FILTER (WHERE u.oidc_subject IS NOT NULL AND u.email_verified) AS linked_confirmed,
       count(u.user_id) FILTER (WHERE u.oidc_subject IS NULL AND u.status = 0) AS not_linked_yet
FROM tenant_auth_config c
LEFT JOIN users u ON u.tenant_id = c.tenant_id
WHERE c.oidc_enabled
GROUP BY c.tenant_id, c.oidc_authority
ORDER BY c.tenant_id;
```

| Column | Meaning |
|---|---|
| `tenant_id` | The tenant |
| `oidc_authority` | Its provider's address |
| `linked` | Accounts already linked, whatever their status. The upgrade changes nothing for those whose stored id is the token's `sub` (see "The rule") |
| `linked_confirmed` | Those for which a provider has sent the claim as true at least once |
| `not_linked_yet` | Active accounts with no link: the people who need point 1 the first time they use single sign-on |

- `linked_confirmed` above 0: a provider of this tenant has sent the claim as true. It may be a former provider, if the
  address changed.
- `linked` above 0 and `linked_confirmed` 0: the provider has not sent the claim as true for any of these accounts. The
  query cannot tell a claim that is missing from one that is `false`. An ID token of that provider, or its
  documentation, can.
- `linked` 0: the query says nothing about the provider. Check a token or the documentation.
- `not_linked_yet` 0: nobody in the tenant is waiting to be linked.

For a tenant with people in `not_linked_yet` whose provider does not send the claim, have the provider send it before
you upgrade. If it cannot, turn the setting on right after the upgrade: it does not exist before. Until then those
people sign in with their password. One who has no password waits; if that person is the tenant's only administrator,
the host turns the setting on through `PUT /api/v1/management/tenants/{id}/settings`.

During a rolling upgrade the rule applies in full once every replica runs the new version. Going back to the previous
version needs no database step; it also brings back that version's behaviour.
