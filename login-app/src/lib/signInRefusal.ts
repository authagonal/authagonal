import i18n, { type TFunction } from 'i18next';
import type { SignInMethodOption } from '../types';

/**
 * An organization's sign-in rule refused the sign-in because the method is not one it allows.
 * Answered by the JSON ways in (login, passkey completion, forgot and reset password, registration) as a 403
 * `{ error, error_description, allowedMethods }`, and by the OIDC and SAML callbacks as `?error=` on the redirect back.
 */
export const SIGN_IN_METHOD_NOT_ALLOWED = 'sign_in_method_not_allowed';

/**
 * The method is enabled but the account is not the organization's own (a tenant or hosted-domain pin did not
 * match). Only the callbacks give it: password and passkey carry no account to pin.
 */
export const SIGN_IN_ACCOUNT_NOT_MANAGED = 'sign_in_account_not_managed';

export function isSignInRefusal(code: string | null | undefined): boolean {
  return code === SIGN_IN_METHOD_NOT_ALLOWED || code === SIGN_IN_ACCOUNT_NOT_MANAGED;
}

/** A method as a person reads it in a sentence: a connection by its display name, the other two translated. */
function methodLabel(t: TFunction, method: SignInMethodOption): string {
  if (method.type === 'password') return t('signInMethodPassword');
  if (method.type === 'passkey') return t('signInMethodPasskey');
  return method.name;
}

/**
 * "A, B or C" in the page's language; plain commas where the runtime has no list formatting for it. Plain `en`
 * is formatted as `en-GB`, which has no comma before the "or", as the server's own sentence has none.
 */
function joinOr(language: string, items: string[]): string {
  // The language whose strings are shown, not the browser's tag: a `zh-CN` or `ko-KR` browser reads English,
  // and the list must be joined in English too.
  const shown = i18n.services?.languageUtils?.toResolveHierarchy(language)
    .find((l: string) => i18n.hasResourceBundle(l, 'translation')) ?? 'en';
  try {
    return new Intl.ListFormat(shown === 'en' ? 'en-GB' : shown, { style: 'long', type: 'disjunction' }).format(items);
  } catch {
    return items.join(', ');
  }
}

/**
 * The sentence the page shows for a refusal, in the page's language, from the refusal's CODE.
 *
 * The server's `error_description` is never shown: on a callback return it arrives in the query string and is
 * attacker-chosen text (see LoginPage), and on the API answer it is English only. The code is a closed set
 * and the page has its own translation of each. `allowed` (the API answer's `allowedMethods`) names the
 * methods the rule leaves; a callback return has none, and the sentence then says "a method your organization
 * allows", as the server's own wording does for an empty list.
 *
 * Returns null for any other code, so a caller falls through to its own handling.
 */
export function signInRefusalMessage(
  t: TFunction,
  language: string,
  code: string | null | undefined,
  allowed?: SignInMethodOption[] | null,
): string | null {
  if (code === SIGN_IN_ACCOUNT_NOT_MANAGED) return t('signInAccountNotManaged');
  if (code !== SIGN_IN_METHOD_NOT_ALLOWED) return null;
  const names = (allowed ?? []).map((m) => methodLabel(t, m));
  return t('signInMethodNotAllowed', {
    methods: names.length ? joinOr(language, names) : t('signInMethodAnyAllowed'),
  });
}
