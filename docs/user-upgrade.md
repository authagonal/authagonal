---
layout: default
title: Upgrading a User
---

# Upgrading a User (Passwordless Account Claim)

Some accounts start life without a password:

- a **guest** who opened a share link and was created just-in-time by a federated login,
- a user **JIT-provisioned** by an SSO sign-in or an org invite,
- a directory user pushed in over **SCIM**.

Each is a real Authagonal user (stable id, usually with downstream access already provisioned) that
simply has no local credential. The way in *was* the federation, the link, or the invite.

**Upgrading** such a user lets them set a first-party password and, usually, promotes their relationship
with your product at the same time (guest → standard member, trial → paid, "create your organization").
Authagonal ships this as a first-class, opt-in flow: the person re-registers with the same email, proves
they control the inbox, and their **existing** account is claimed *in place* (same user id, so all their
prior access survives) while your app runs whatever upgrade logic it needs.

> This is deliberately not the same as "reset your password." A password reset assumes a credentialed
> account and emails a reset link. A claim turns a *credential-less* account into a credentialed one and
> re-runs provisioning, so your downstream can react to the promotion.

## When to use it

Enable the claim flow when a downstream product treats "someone registering with a federated identity's
email" as a legitimate upgrade path, the classic case being a share-link guest who decides to create a
real account. If your deployment has no such path, leave it off (the default): every existing email is
then treated as a duplicate, and registration returns the normal enumeration-neutral response.

## 1. Enable it

The claim is gated by a single opt-in option in the `Auth` configuration section (bound to `AuthOptions`):

```json
{
  "Auth": {
    "AllowPasswordlessAccountClaim": true,
    "ClaimAllowedAttributeKeys": ["org_name", "plan"]
  }
}
```

- **`AllowPasswordlessAccountClaim`** (default `false`): turns the flow on.
- **`ClaimAllowedAttributeKeys`** (default empty = allow all non-reserved keys): a whitelist of the
  custom-attribute keys a claim may carry onto the account (see
  [Passing upgrade context](#4-pass-upgrade-context-safely)). List the keys your provisioner expects so a
  claim can't inject arbitrary attributes. Despite its name, the same list also filters the
  `customAttributes` of an ordinary self-service registration.

With the flag off, an existing email is a duplicate. With it on, an existing **credential-less** account
(no `PasswordHash`) is claimable; an account that already has a password is **never** touched: a
re-register can't overwrite a real credential.

## 2. The claim, end to end

The user calls the ordinary registration endpoint with the email of the account they want to claim:

```bash
# 1. The user re-registers with the SAME email as their guest/SSO/invite account.
curl -X POST https://auth.example.com/api/auth/register \
  -H "Content-Type: application/json" \
  -d '{
    "email": "grace@acme.com",
    "password": "a-strong-passphrase",
    "customAttributes": { "org_name": "Acme Inc" }
  }'
# → 201 Created (enumeration-neutral: the same response a brand-new signup returns)
```

The response is `201` with `{ "success": true, "userId": "..." }`. On the claim path the `userId` is a
throwaway value, not the real account id, so the response cannot be used to tell a claim from a brand-new
signup.

Nothing is live yet. The server **stages** the claim and its attributes and emails a fresh
verification link. The user opens it:

```
GET https://auth.example.com/api/auth/confirm-email?token=<from the email>
```

That `GET` only renders a one-click confirmation page (so mail scanners and link prefetchers that fetch
the URL do not consume the token). **Pressing the button** on that page submits
`POST /api/auth/confirm-email` and is what proves the address and runs the upgrade.

The password sent with the registration is **not** installed, and neither are the first and last name: whoever
presses the button need not be whoever registered, and the page shows them neither. Instead the click leads to
choosing a password, on the page a password-reset link opens (`/login/reset-password?p={token}`, good for
[`Auth:PasswordResetExpiryMinutes`](configuration), 60 by default). The form post from the confirmation page
redirects there, not to `/login?email_confirmed=1`, carrying the registration's sign-in on as a mailed reset link
does: its `returnUrl` where that leads back to this server and names no pushed request, and otherwise its
`continue_client`. A `returnUrl` over 2048 characters is left out. The same
`POST` also accepts the token as a query parameter or a JSON body (`{ "token": "..." }`); a JSON caller
gets `{ "message": "Email confirmed successfully.", "appLink": ..., "setPasswordUrl": ... }`, where
`setPasswordUrl` is that page's full address, for the caller to send the person to.

The custom attributes that `Auth:ClaimAllowedAttributeKeys` allows **are** taken from the registration, and the click
applies them. The page does not show them either, so your application must treat their values as typed by whoever
filled in the form, not by the owner of the address: check what matters before your `Try` handler grants anything on
the strength of one.

After choosing it, the user signs in with it. Pressing the confirmation button again gives no second link. If the
page is closed before a password is chosen, the account is still without one, and
[forgot password](auth-api#forgot-password) mails a link to the same page: the server notes on the account that a
claim of its address was confirmed, until a password is set or the address changes. That mail goes only while
`Auth:AllowPasswordlessAccountClaim` is on, the account is active, registering would not be sent to a connection or
refused, and a password can sign in at the address (its domain is routed to no connection, and no sign-in rule leaves
out password). Forgot password answers `200` whether or not it sends a mail. One refusal depends on the address: where a sign-in rule leaves out password, every address at that domain, with or without an account, is answered `403`. An account with no password whose claim
was never confirmed is mailed nothing. Registering again also mails a new link, and is the way on where the
account's custom attributes left no room for the note.

### What the server does

1. **Register**: because the account exists and has no password, the request is treated as a claim. The
   password sent is hashed into `PendingPasswordHash`, which only marks the claim as waiting (no auth path
   reads it, and it never becomes the account's password), and whitelisted `customAttributes` are staged in
   `PendingClaimJson`. The account's security
   stamp is rotated at the same moment, which invalidates any verification link already sitting in an
   inbox. The account is **not** modified otherwise. A verification email is sent even though the
   account's email was already confirmed by its original flow: that prior proof belonged to a *different*
   actor, and the claim needs its own. The link carries a `pc=` digest of what was staged for it.
2. **Confirm**: the confirmation is the ownership proof. The server checks the link is bound to the
   *currently* staged claim, applies the staged attributes, runs **`ReprovisionAsync`** (see
   next section), then discards `PendingPasswordHash`, rotates the security stamp again and sends the person
   to choose a password. If provisioning rejects the upgrade, the staged claim and attributes are discarded
   and the account stays passwordless and re-claimable, so nothing partial persists. On an account whose
   [address a directory changed](scim#a-change-of-address) and nobody has proven, the confirmation first removes the
   earlier second factors, passkeys, company logins and sessions: whoever claims it is taken for somebody new. Where no password can sign in at the address (its domain is routed to a connection, or a sign-in rule leaves out password), such an account cannot be claimed, and a claim made earlier is refused at the click with `address_changed_contact_admin`.

If a second claim is submitted before the first is confirmed, it replaces the staged one and the
first link stops working: confirming it answers `claim_superseded` (JSON `400`, or a redirect to
`/login?error=claim_superseded` from the confirmation page, with the same two parameters). A link with no `pc=` digest, such as one from
an admin "send verification email" action, also fails this way while a claim is staged. In both cases
the user asks for a fresh link by registering again.

The user id never changes, so guest project access, SCIM linkage, group memberships, all of it, survive
the upgrade.

## 3. Do the upgrade downstream

A claim confirm calls `ReprovisionAsync`, which, unlike normal provisioning, re-runs the
[TCC Try/Confirm/Cancel](provisioning) cycle **even for apps the user is already
provisioned into**. That is the whole point: your app was already provisioned this user as a *guest*, so a
plain provision would skip them; reprovision gives you a second Try, now carrying the signup context, so
you can promote them.

Your provisioning `Try` handler distinguishes "first provision" from "upgrade" by whether it already has a
record for that `userId`, and reacts to the context the claim carried (here, `org_name`):

```javascript
// POST {CallbackUrl}/try
app.post('/provisioning/try', async (req, res) => {
  const { transactionId, userId, email, customAttributes } = req.body;
  const existing = await db.members.findByAuthId(userId);

  if (!existing) {
    // First time we've seen this user: a plain new signup.
    stagePending(transactionId, { userId, email, role: 'member' });
    return res.json({ approved: true });
  }

  if (existing.kind === 'guest') {
    // UPGRADE: the guest is claiming a real account. Create their org from the signup context,
    // and stage the promotion (applied in /confirm). Reject to abort the whole claim if it can't proceed.
    const orgName = customAttributes?.org_name;
    if (!orgName) return res.json({ approved: false, reason: 'Organization name is required' });

    stagePending(transactionId, { userId, upgradeTo: 'standard', orgName });
    // Return org_id so Authagonal stamps it on the user's tokens (org_id claim).
    const orgId = deterministicOrgId(userId);
    return res.json({ approved: true, organizationId: orgId });
  }

  // Already a full member: nothing to do, but approve so the claim completes.
  res.json({ approved: true });
});

// POST {CallbackUrl}/confirm: all apps approved; commit the promotion.
app.post('/provisioning/confirm', async (req, res) => {
  const p = takePending(req.body.transactionId);
  if (p?.upgradeTo === 'standard') {
    await db.orgs.create({ id: deterministicOrgId(p.userId), name: p.orgName, ownerAuthId: p.userId });
    await db.members.promote(p.userId, { kind: 'standard' });
  }
  res.sendStatus(200);
});

// POST {CallbackUrl}/cancel: the claim failed elsewhere; drop the staged promotion.
app.post('/provisioning/cancel', (req, res) => { takePending(req.body.transactionId); res.sendStatus(200); });
```

An `approved: false` from any app (or a failed callback) makes the confirm fail with `400 provisioning_rejected`
(a JSON body for API callers, or a redirect to `/login?error=provisioning_rejected&error_description=...` from
the confirmation page) and leaves the account un-upgraded, still passwordless and still claimable. A
non-claim registration that a provisioning app rejects is a `422`; see [TCC Provisioning](provisioning).
An `organizationId` (or extra `customAttributes`) in the approved response is merged onto the user and
rides their tokens.

## 4. Pass upgrade context safely

The `customAttributes` on the register call are how the claim carries signup context (org name, plan,
referral) to your provisioner. They are **staged**, applied only on the verification click, and filtered by
`ClaimAllowedAttributeKeys`. Keep that whitelist tight: it is the boundary that stops someone who merely
*knows* a federated user's email from injecting attributes that would ride the real owner's tokens. An
empty whitelist allows every non-reserved key (convenient for trusted first-party flows); a populated one
drops anything not listed.

Whatever the whitelist says, the filter always applies these limits, and silently drops anything that
breaks them (the registration still succeeds):

- at most 32 attributes, with keys up to 64 characters and values up to 1024 characters;
- at most 12,000 characters for all of them together, as the JSON they are stored as, where a character outside ASCII,
  and punctuation such as `<` or `&`, takes six. An attribute that would go over is dropped, and later ones that still
  fit are kept;
- these reserved keys are never accepted, even if listed in `ClaimAllowedAttributeKeys`: `federated_connection`,
  `org_id`, `roles`, `groups`, `sub`, `iss`, `aud`, `scope`, `client_id`, `sid`, `acr`, `amr`, `email`,
  `email_verified`.

The same filter runs on ordinary (non-claim) self-service registration.

## Security properties

- **Knowing the email is not enough.** The claim only completes when the account's own inbox receives and
  confirms the verification link. An attacker who knows the address never gets the email.
- **One staged claim at a time.** The link is bound to the claim staged for it, so a later claim
  cannot be applied by an earlier link (`claim_superseded`).
- **A real credential is never overwritten.** Only a `PasswordHash`-less account is claimable; a claim
  against a credentialed account is the normal enumeration-neutral duplicate response.
- **Whoever registered does not set the password.** The one typed at registration never signs in; the
  person who receives the mail chooses their own.
- **Nothing is live until confirmed.** The staged attributes aren't applied until the confirmation. A
  rejected upgrade rolls everything back.
- **Attribute injection is bounded** by `ClaimAllowedAttributeKeys`.

## Related

- [TCC Provisioning](provisioning): the Try/Confirm/Cancel contract your handler implements.
- [Self-service SSO](self-service-sso): the JIT flows that create the passwordless accounts in the first place.
