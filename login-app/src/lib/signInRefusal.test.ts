import { describe, expect, it } from 'vitest';
import i18n from '../i18n';
import { isSignInRefusal, signInRefusalMessage } from './signInRefusal';
import type { SignInMethodOption } from '../types';

// The two refusals an organization's sign-in rule gives (D-4): `sign_in_method_not_allowed` and
// `sign_in_account_not_managed`. The API answers a code and an English sentence; the page shows its own
// translation of the CODE, so these assert the code -> sentence mapping in the page's languages, and that the
// server's free text is never the thing shown.

const entra: SignInMethodOption = { id: 'conn-1', type: 'oidc', name: 'Contoso Entra' };
const okta: SignInMethodOption = { id: 'conn-2', type: 'saml', name: 'Contoso Okta' };
const passkey: SignInMethodOption = { id: 'passkey', type: 'passkey', name: 'Passkey' };
const password: SignInMethodOption = { id: 'password', type: 'password', name: 'Email and password' };

const t = i18n.getFixedT('en');
const de = i18n.getFixedT('de');

describe('signInRefusalMessage', () => {
  it('names one allowed connection by its display name for sign_in_method_not_allowed', () => {
    expect(signInRefusalMessage(t, 'en', 'sign_in_method_not_allowed', [entra]))
      .toBe('Your organization requires you to sign in with Contoso Entra.');
  });

  it('joins the allowed methods "A, B or C" with the password last, as the server words it', () => {
    expect(signInRefusalMessage(t, 'en', 'sign_in_method_not_allowed', [entra, okta, passkey, password]))
      .toBe('Your organization requires you to sign in with Contoso Entra, Contoso Okta, a passkey or your email and password.');
  });

  it('says "a method your organization allows" when the answer lists none (a callback return has no list)', () => {
    expect(signInRefusalMessage(t, 'en', 'sign_in_method_not_allowed'))
      .toBe('Your organization requires you to sign in with a method your organization allows.');
    expect(signInRefusalMessage(t, 'en', 'sign_in_method_not_allowed', []))
      .toBe('Your organization requires you to sign in with a method your organization allows.');
  });

  it('words sign_in_account_not_managed as the organization\'s own account', () => {
    expect(signInRefusalMessage(t, 'en', 'sign_in_account_not_managed'))
      .toBe('Your organization requires you to sign in with your organization\'s own account.');
  });

  it('is in the page\'s language, translated rather than English, for both codes', () => {
    expect(signInRefusalMessage(de, 'de', 'sign_in_method_not_allowed', [entra, password]))
      .toBe('Ihre Organisation verlangt die Anmeldung mit Contoso Entra oder Ihrer E-Mail-Adresse und Ihrem Passwort.');
    expect(signInRefusalMessage(de, 'de', 'sign_in_account_not_managed'))
      .toBe('Ihre Organisation verlangt, dass Sie sich mit dem eigenen Konto Ihrer Organisation anmelden.');
  });

  it('joins the list in the language whose strings are shown, for a browser language the app has none for', async () => {
    await i18n.changeLanguage('zh-CN');
    expect(signInRefusalMessage(i18n.getFixedT(i18n.language), i18n.language, 'sign_in_method_not_allowed', [entra, password]))
      .toContain('Contoso Entra or your email and password');
    await i18n.changeLanguage('en');
  });

  it('returns null for any other code, so the caller keeps its own handling', () => {
    expect(signInRefusalMessage(t, 'en', 'invalid_credentials')).toBeNull();
    expect(signInRefusalMessage(t, 'en', 'oidc_error')).toBeNull();
    expect(signInRefusalMessage(t, 'en', undefined)).toBeNull();
  });
});

describe('isSignInRefusal', () => {
  it('is true for the two sign-in-rule codes and nothing else', () => {
    expect(isSignInRefusal('sign_in_method_not_allowed')).toBe(true);
    expect(isSignInRefusal('sign_in_account_not_managed')).toBe(true);
    expect(isSignInRefusal('access_denied')).toBe(false);
    expect(isSignInRefusal('')).toBe(false);
    expect(isSignInRefusal(null)).toBe(false);
  });
});
