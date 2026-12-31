import type { TFunction } from 'i18next';

/**
 * A directory changed the account's email address, and nobody has proven the new one yet.
 * Answered by password login and passkey completion as a 403 `{ error, message }`, and by the OIDC and SAML
 * callbacks as `?error=` on the redirect back. A reset mailed to the new address is the way in, so the page links
 * to the forgotten-password page beside the sentence.
 */
export const ADDRESS_CHANGED = 'address_changed';

/**
 * The same situation where no password can sign in at the new address (its domain signs in through the company, or
 * the sign-in rule leaves out password). Answered everywhere ADDRESS_CHANGED is, and by the password reset itself as
 * a 403 `{ error, message }`.
 * The way in is through the administrator, so there is no reset link beside the sentence.
 */
export const ADDRESS_CHANGED_CONTACT_ADMIN = 'address_changed_contact_admin';

/**
 * The sentence the page shows, in the page's language, from the refusal's CODE: the server's own text is never
 * shown (see signInRefusal.ts). `fromCallback` is a return from a company sign-in, which did not confirm the new
 * address; it picks the sentence for ADDRESS_CHANGED only, ADDRESS_CHANGED_CONTACT_ADMIN having one sentence.
 * Returns null for any other code, so a caller falls through to its own handling.
 */
export function addressChangedMessage(t: TFunction, code: string | null | undefined, fromCallback = false): string | null {
  if (code === ADDRESS_CHANGED_CONTACT_ADMIN) return t('addressChangedContactAdmin');
  if (code !== ADDRESS_CHANGED) return null;
  return t(fromCallback ? 'addressChangedExternal' : 'addressChanged');
}
