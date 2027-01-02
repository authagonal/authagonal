import { useState, useEffect, useRef, useCallback } from 'react';
import { useSearchParams, Link, useNavigate } from 'react-router';
import { useTranslation } from 'react-i18next';
import { login, logout, ssoCheck, getSignInMethods, getProviders, getSession, getApps, passkeyLoginBegin, passkeyLoginComplete, ApiRequestError } from '../api';
import { toRequestOptions, serializeAssertion } from '../webauthn';
import { Turnstile } from '../components/Turnstile';
import { useBranding } from '../branding';
import { rememberMfaSetupToken } from '@/lib/mfaSetupToken';
import type { ExternalProvider, SignInMethodOption, SignInMethodsResponse } from '../types';
import { signInRefusalMessage, isSignInRefusal } from '@/lib/signInRefusal';
import { ADDRESS_CHANGED, ADDRESS_CHANGED_CONTACT_ADMIN, addressChangedMessage } from '@/lib/addressChanged';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { Alert } from '@/components/ui/alert';
import { Separator } from '@/components/ui/separator';
import { KeyRound, LogIn } from 'lucide-react';
import { CardTitle, CardFooter } from '@/components/ui/card';
import { resolveRedirect, isSameOriginPath } from '@/lib/returnUrl';
import { passwordChangeResetPath } from '@/lib/passwordChange';
import { signInPath } from '@/lib/signInPath';

const API_URL = import.meta.env.VITE_API_URL || '';

export default function LoginPage() {
  const { t, i18n } = useTranslation();
  const branding = useBranding();
  const navigate = useNavigate();
  const [searchParams] = useSearchParams();
  const returnUrl = searchParams.get('returnUrl') || '';
  // Stamped by the confirm-email redirect: the client whose flow triggered the verification email.
  // With no authorize returnUrl, a successful sign-in continues to that app instead of the account
  // page (resolved via the now-authenticated /apps call; falls back to the tenant default, then /).
  const continueClient = searchParams.get('continue_client') || '';
  async function continueDestination(): Promise<string> {
    // No continue_client (e.g. the verify-email landing carries none) still deserves a real
    // destination: the tenant's default application. '/' strands the user on the auth host.
    try {
      const apps = await getApps();
      const match = (continueClient ? apps.find((a) => a.clientId === continueClient) : undefined)
        ?? apps.find((a) => a.isDefault);
      return match?.homeUri || '/';
    } catch {
      return '/';
    }
  }
  const loginHint = searchParams.get('login_hint') || '';
  // The `error` CODE is reflected, never the free-text `error_description`.
  //
  // error_description arrives in the query string and is fully attacker-chosen: a link to
  // /login?error_description=<anything> rendered that text inside the page's own error alert, in the
  // IdP's origin and styling. React escapes it, so this is not XSS — it is a credible-phishing
  // surface, which on a login page is the more useful primitive: "Your session expired, confirm your
  // password at ...". Error codes are a closed set, so they are safe to show and are what the user
  // can actually act on.
  const oidcErrorCode = searchParams.get('error') || '';
  // The two sign-in-rule refusals and a changed address have a sentence of their own (translated from the
  // code, as the API's refusals are); any other code keeps the generic one.
  const oidcError = !oidcErrorCode ? ''
    : addressChangedMessage(t, oidcErrorCode, true)
    ?? (isSignInRefusal(oidcErrorCode) ? (signInRefusalMessage(t, i18n.language, oidcErrorCode) ?? '')
      : t(`oidcError.${oidcErrorCode}`, { defaultValue: t('oidcErrorGeneric') }));
  const messageParam = searchParams.get('message') || '';

  const [email, setEmail] = useState(loginHint);
  const [password, setPassword] = useState('');
  // The alert's text, and whether it carries its own link to the forgotten-password page: the page's other one
  // is only there beside the password field. Held together, so whatever replaces the text drops the link.
  const [{ error, offerReset }, setAlert] = useState({ error: oidcError, offerReset: oidcErrorCode === ADDRESS_CHANGED });
  const setError = (message: string, withReset = false) => setAlert({ error: message, offerReset: withReset });
  const emailConfirmedParam = searchParams.get('email_confirmed') === '1';
  const [successMessage] = useState(() =>
    emailConfirmedParam ? t('emailVerified')
    : messageParam === 'account_created' ? t('accountCreated')
    : messageParam === 'registration_success' ? t('registrationSuccess') : ''
  );
  const [loading, setLoading] = useState(false);
  const [ssoInfo, setSsoInfo] = useState<{ redirectUrl: string } | null>(null);
  const [ssoChecked, setSsoChecked] = useState(false);
  const [ssoChecking, setSsoChecking] = useState(false);
  // The sign-in-methods lookup's answer for the checked email; null until checked, and when the lookup
  // failed (the server enforces any rule at every way in, so a failed lookup shows today's page).
  const [signInMethods, setSignInMethods] = useState<SignInMethodsResponse | null>(null);
  const [providers, setProviders] = useState<ExternalProvider[]>([]);
  const [turnstileSiteKey, setTurnstileSiteKey] = useState<string | undefined>(undefined);
  const [turnstileToken, setTurnstileToken] = useState<string | null>(null);
  const [turnstileKey, setTurnstileKey] = useState(0); // bump to re-mount the widget for a fresh challenge
  const [session, setSession] = useState<{ name: string; email: string } | null>(null);
  const [signOutFailed, setSignOutFailed] = useState(false);
  const [sessionApp, setSessionApp] = useState<{ clientName: string; homeUri: string } | null>(null);
  const [mfaPrompt, setMfaPrompt] = useState<{ returnUrl: string; userId: string; clientId: string } | null>(null);

  const debounceTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const lastCheckedEmailRef = useRef('');
  // Which lookup the page is waiting on: a lookup whose answer arrives after the email moved on is dropped.
  const lookupSeqRef = useRef(0);
  // The conditional-mediation passkey prompt that starts on mount, so a rule that leaves passkeys out can stop it.
  // True while the "Sign in with a passkey" button's own request is out, which takes the place of the autofill's.
  const [passkeyButtonBusy, setPasskeyButtonBusy] = useState(false);
  const conditionalPasskeyRef = useRef<AbortController | null>(null);

  const performSsoCheck = useCallback(async (emailToCheck: string) => {
    if (!emailToCheck.includes('@') || emailToCheck === lastCheckedEmailRef.current) {
      return;
    }

    lastCheckedEmailRef.current = emailToCheck;
    const seq = ++lookupSeqRef.current;
    setSsoChecking(true);
    // A refusal that arrived on the URL (?error=) is not cleared here: only the person's own edit or submit does.

    // The two lookups answer from the address's domain alone and are independent, so they run together.
    // If either fails, that part of the page shows what it shows without it: the server enforces SSO and
    // any sign-in rule at every way in regardless.
    const [sso, methods] = await Promise.allSettled([ssoCheck(emailToCheck), getSignInMethods(emailToCheck)]);
    // The address was edited, or another lookup started, while this one was out: its answer is for an email
    // the page no longer shows, and must not narrow the one it does.
    if (seq !== lookupSeqRef.current) return;
    const ssoRedirect = sso.status === 'fulfilled' && sso.value.ssoRequired && sso.value.redirectUrl
      ? sso.value.redirectUrl
      : null;
    setSsoInfo(ssoRedirect ? { redirectUrl: ssoRedirect } : null);
    // A domain that requires SSO sends the person to its connection, which beats a rule's method list (D-7).
    setSignInMethods(!ssoRedirect && methods.status === 'fulfilled' && methods.value.restricted ? methods.value : null);
    setSsoChecked(true);
    setSsoChecking(false);
  }, []);

  // Check for existing session (e.g. after OIDC callback with no returnUrl)
  useEffect(() => {
    if (returnUrl && isSameOriginPath(returnUrl)) return; // OAuth flow — don't check session
    getSession()
      .then((s) => {
        if (s.authenticated) {
          setSession({ name: s.name, email: s.email });
          // The signed-in card must never be a dead end: resolve where "into the app" leads
          // (the flow's default application) and offer it as the primary action.
          getApps()
            .then((apps) => {
              const app = apps.find((a) => a.isDefault) ?? apps[0];
              if (app?.homeUri) setSessionApp({ clientName: app.clientName, homeUri: app.homeUri });
            })
            .catch(() => {});
        }
      })
      .catch(() => {});
  }, [returnUrl]);

  // Fetch available external providers
  useEffect(() => {
    getProviders()
      .then((res) => {
        setProviders(res.providers ?? []);
        setTurnstileSiteKey(res.turnstileSiteKey);
      })
      .catch(() => {});
  }, []);

  // Auto-trigger SSO check if login_hint is provided
  useEffect(() => {
    if (loginHint && loginHint.includes('@')) {
      performSsoCheck(loginHint);
    }
  }, [loginHint, performSsoCheck]);

  // A lookup that leaving the field scheduled and that has not been sent yet holds the address as it then was.
  const cancelScheduledLookup = useCallback(() => {
    if (debounceTimerRef.current) clearTimeout(debounceTimerRef.current);
  }, []);
  useEffect(() => cancelScheduledLookup, [cancelScheduledLookup]);

  function handleEmailBlur() {
    cancelScheduledLookup();
    debounceTimerRef.current = setTimeout(() => {
      performSsoCheck(email);
    }, 300);
  }

  function handleEmailChange(value: string) {
    setEmail(value);
    cancelScheduledLookup();
    // Reset SSO state when email changes
    if (value !== lastCheckedEmailRef.current) {
      // Drops any lookup still out and forgets which address was checked, so coming back to it checks again.
      lookupSeqRef.current++;
      lastCheckedEmailRef.current = '';
      setError('');
      setSsoChecking(false);
      setSsoChecked(false);
      setSsoInfo(null);
      setSignInMethods(null);
    }
  }

  function handleProviderLogin(provider: ExternalProvider) {
    const url = new URL(`${API_URL}${provider.loginUrl}`, window.location.origin);
    if (returnUrl && isSameOriginPath(returnUrl)) {
      url.searchParams.set('returnUrl', returnUrl);
    }
    window.location.href = url.toString();
  }

  // The sign-in route of a connection the rule allows: the one the lookup names, or the provider list's own
  // route for it (the same connection) when that is there. The address goes along as the loginHint, as
  // the SSO redirect does.
  function handleMethodLogin(method: SignInMethodOption) {
    const route = providers.find((p) => p.connectionId === method.id)?.loginUrl
      ?? `/${method.type === 'saml' ? 'saml' : 'oidc'}/${encodeURIComponent(method.id)}/login`;
    const url = new URL(`${API_URL}${route}`, window.location.origin);
    if (returnUrl && isSameOriginPath(returnUrl)) {
      url.searchParams.set('returnUrl', returnUrl);
    }
    if (email) {
      url.searchParams.set('loginHint', email);
    }
    window.location.href = url.toString();
  }

  function handleSsoRedirect() {
    if (ssoInfo) {
      const ssoUrl = new URL(`${API_URL}${ssoInfo.redirectUrl}`, window.location.origin);
      if (returnUrl && isSameOriginPath(returnUrl)) {
        ssoUrl.searchParams.set('returnUrl', returnUrl);
      }
      if (email) {
        ssoUrl.searchParams.set('loginHint', email);
      }
      window.location.href = ssoUrl.toString();
    }
  }

  // Shows an API answer's refusal in the page's language: a changed address (403 `address_changed`, with a reset
  // link, or `address_changed_contact_admin`, without one), or a sign-in rule's (403 `sign_in_method_not_allowed`),
  // and, with `narrow`, narrows the page to the methods the refusal lists, so the person is not left at a form
  // that cannot succeed. Only the password submit narrows: a passkey's refusal is judged on the passkey's own
  // user, who need not be the typed address. Returns whether `err` was one.
  function showRefusal(err: ApiRequestError, narrow = false): boolean {
    const changed = addressChangedMessage(t, err.error);
    if (changed !== null) {
      setError(changed, err.error === ADDRESS_CHANGED);
      return true;
    }
    const message = signInRefusalMessage(t, i18n.language, err.error, err.allowedMethods);
    if (message === null) return false;
    setError(message);
    if (narrow && err.allowedMethods?.length) setSignInMethods({ restricted: true, methods: err.allowedMethods });
    return true;
  }

  // The "Sign in with a passkey" button of a rule that allows passkeys: the same begin and complete the
  // autofill uses, asked for outright instead of through the email field's dropdown.
  async function handlePasskeyButton() {
    setError('');
    setLoading(true);
    setPasskeyButtonBusy(true);
    conditionalPasskeyRef.current?.abort();
    try {
      const { challengeId, options } = await passkeyLoginBegin();
      const credential = await navigator.credentials.get({ publicKey: toRequestOptions(options) }) as PublicKeyCredential | null;
      if (!credential) return;
      await passkeyLoginComplete(challengeId, serializeAssertion(credential));
      window.location.href = await resolveRedirect(returnUrl, continueDestination);
    } catch (err) {
      if (!(err instanceof ApiRequestError && showRefusal(err))) setError(t('errorPasskeyFailed'));
    } finally {
      setLoading(false);
      setPasskeyButtonBusy(false);
    }
  }

  async function handleSubmit(e: React.FormEvent) {
    e.preventDefault();
    // With no password field on the page there is nothing to sign in with here: Enter in the email field still
    // submits the form, and a login with an empty password would only answer "password is required".
    if (!showPasswordField) return;
    setError('');
    setLoading(true);

    try {
      const result = await login(email, password, returnUrl || undefined, turnstileToken || undefined);

      if (result.mfaRequired && result.challengeId) {
        // Redirect to MFA challenge page
        const params = new URLSearchParams({
          challengeId: result.challengeId,
          ...(returnUrl ? { returnUrl } : {}),
          ...(continueClient ? { continue_client: continueClient } : {}),
          ...(result.methods ? { methods: result.methods.join(',') } : {}),
          ...(result.webAuthn ? { webAuthn: JSON.stringify(result.webAuthn) } : {}),
        });
        navigate(`/mfa-challenge?${params.toString()}`);
        return;
      }

      if (result.mfaSetupRequired) {
        // The setup token stays OUT of the URL. It is a credential, not a handle: it is the sole identity
        // the enrolment endpoints require, and completing an enrolment it accepted signs a full session
        // cookie for this user. In a query string it lands in browser history, in the Referer of any
        // cross-origin subresource the page loads, and in any log that records the request line.
        //
        // Router state carries it across the navigation; sessionStorage is the reload fallback, since
        // history state does not survive F5 and losing it would strand the user mid-enrolment. Same-origin
        // and tab-scoped, and MfaSetupPage clears it when enrolment completes.
        rememberMfaSetupToken(result.setupToken);
        navigate(signInPath('/mfa-setup', returnUrl, continueClient), {
          state: { setupToken: result.setupToken },
        });
        return;
      }

      // If MFA is available but not enrolled, offer to set it up (once per client)
      if (result.mfaAvailable && result.userId) {
        const dismissKey = `mfa-prompt-dismissed:${result.userId}:${result.clientId || 'default'}`;
        if (!localStorage.getItem(dismissKey)) {
          setMfaPrompt({ returnUrl, userId: result.userId, clientId: result.clientId || 'default' });
          return;
        }
      }

      // On success, redirect to returnUrl — same-origin paths as before; ABSOLUTE URLs only when
      // their origin matches a registered client's home URI (product apps returning the user to
      // their own pages, e.g. invite landings). Else the continue destination.
      window.location.href = await resolveRedirect(returnUrl, continueDestination);
    } catch (err) {
      // A user flagged to change their password gets no session: the answer carries a reset token, and
      // the reset page says why they are there.
      const resetPath = passwordChangeResetPath(err, returnUrl, continueClient);
      if (resetPath) {
        navigate(resetPath);
        return;
      }
      if (err instanceof ApiRequestError) {
        switch (err.error) {
          case 'invalid_credentials':
            setError(t('errorInvalidCredentials'));
            break;
          case 'locked_out':
            setError(t('errorLockedOut', { seconds: err.retryAfter ?? '?' }));
            break;
          case 'email_not_confirmed':
            setError(t('errorEmailNotConfirmed'));
            break;
          case 'sso_required':
            if (err.redirectUrl) {
              const ssoUrl = new URL(`${API_URL}${err.redirectUrl}`, window.location.origin);
              // Forward returnUrl only if it resolves to a safe target — same-origin OR a registered
              // app's origin — so an absolute registered-app returnUrl survives the SSO round trip.
              const safeReturn = await resolveRedirect(returnUrl, () => '');
              if (safeReturn) {
                ssoUrl.searchParams.set('returnUrl', safeReturn);
              }
              window.location.href = ssoUrl.toString();
              return;
            }
            setError(t('errorSsoRequired'));
            break;
          case 'email_required':
            setError(t('errorEmailRequired'));
            break;
          case 'password_required':
            setError(t('errorPasswordRequired'));
            break;
          case 'captcha_failed':
            setError(t('captchaFailed'));
            break;
          case 'sign_in_method_not_allowed':
          case 'sign_in_account_not_managed':
          case ADDRESS_CHANGED:
          case ADDRESS_CHANGED_CONTACT_ADMIN:
            showRefusal(err, true);
            break;
          default:
            setError(err.message || t('errorUnexpected'));
        }
      } else {
        setError(t('errorUnexpected'));
      }
      // Turnstile tokens are single-use — reset so a retry gets a fresh challenge.
      if (turnstileSiteKey) {
        setTurnstileToken(null);
        setTurnstileKey((k) => k + 1);
      }
    } finally {
      setLoading(false);
    }
  }

  const forgotPasswordLink = signInPath(
    '/forgot-password', returnUrl && isSameOriginPath(returnUrl) ? returnUrl : '', continueClient);

  // A rule holds the checked address: only the methods it allows are offered (the lookup lists them, connections
  // first, then the passkey, then password). With no rule, or no answer, everything is offered as before.
  const restricted = ssoChecked && !ssoInfo && !!signInMethods?.restricted;
  const allowedMethods = restricted ? signInMethods!.methods : [];
  const passwordAllowed = !restricted || allowedMethods.some((m) => m.type === 'password');
  const passkeyAllowed = restricted && allowedMethods.some((m) => m.type === 'passkey');
  const allowedConnections = allowedMethods.filter((m) => m.type === 'oidc' || m.type === 'saml');
  const showPasswordField = ssoChecked && !ssoInfo && passwordAllowed;

  // A rule that leaves passkeys out also ends the autofill prompt, which would only be refused at completion.
  const autofillAllowed = !(restricted && !passkeyAllowed);

  // Passkey autofill (conditional mediation): if the browser supports it and a passkey exists for this
  // site, it's offered in the email field's autofill dropdown. Selecting it logs in passwordless. Fully
  // best-effort — no passkey / user ignores it / aborted / SSO-routed all fall back silently to password.
  // It runs whenever passkeys are allowed (no rule, or a rule that lists them) and no other passkey request is
  // out, so it starts again after a lookup that allows them and after the button's request ends.
  useEffect(() => {
    if (!autofillAllowed || passkeyButtonBusy) return;
    const ac = new AbortController();
    conditionalPasskeyRef.current = ac;
    (async () => {
      try {
        const pkc = (window as unknown as { PublicKeyCredential?: { isConditionalMediationAvailable?: () => Promise<boolean> } }).PublicKeyCredential;
        if (!pkc?.isConditionalMediationAvailable || !(await pkc.isConditionalMediationAvailable())) return;

        const { challengeId, options } = await passkeyLoginBegin();
        const getOptions: CredentialRequestOptions = { publicKey: toRequestOptions(options), signal: ac.signal };
        (getOptions as { mediation?: string }).mediation = 'conditional';
        const credential = await navigator.credentials.get(getOptions) as PublicKeyCredential | null;
        if (!credential || ac.signal.aborted) return;

        await passkeyLoginComplete(challengeId, serializeAssertion(credential));
        window.location.href = await resolveRedirect(returnUrl, continueDestination);
      } catch (err) {
        // A refusal of the passkey (403: a sign-in rule, or a changed address) is shown, as the explicit button
        // shows it. Anything else —
        // no passkey, user ignored the autofill, aborted, or SSO-routed — leaves normal password login.
        if (err instanceof ApiRequestError && !ac.signal.aborted) showRefusal(err);
      }
    })();
    return () => ac.abort();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [returnUrl, autofillAllowed, passkeyButtonBusy]);

  if (mfaPrompt) {
    const skipMfa = async () => {
      localStorage.setItem(`mfa-prompt-dismissed:${mfaPrompt.userId}:${mfaPrompt.clientId}`, '1');
      // Registered-app absolute returnUrls are honoured here too, not just same-origin paths.
      window.location.href = await resolveRedirect(mfaPrompt.returnUrl ?? '', () => '/');
    };

    return (
      <div>
        <CardTitle>{t('mfaPromptTitle')}</CardTitle>
        <p className="text-center text-gray-500 dark:text-gray-400 mb-6">
          {t('mfaPromptMessage')}
        </p>
        <Button
          className="mb-3"
          onClick={() => navigate(signInPath('/mfa-setup', mfaPrompt.returnUrl || '/', continueClient))}
        >
          {t('mfaPromptSetup')}
        </Button>
        <Button variant="secondary" onClick={skipMfa}>
          {t('mfaPromptSkip')}
        </Button>
      </div>
    );
  }

  if (session) {
    return (
      <div>
        <CardTitle>{t('signedInAs', { name: session.name || session.email })}</CardTitle>
        <p className="text-center text-gray-500 dark:text-gray-400">{t('signedInMessage')}</p>
        {signOutFailed && <Alert variant="error">{t('errorUnexpected')}</Alert>}
        <CardFooter className="flex flex-col gap-2">
          {sessionApp && (
            <a href={sessionApp.homeUri} className="block no-underline" data-testid="continue-to-app">
              <Button className="w-full">{t('continueToApp', { app: sessionApp.clientName })}</Button>
            </a>
          )}
          <Link to="/account" className="block">
            <Button className="w-full">{t('manageAccount', 'Manage account')}</Button>
          </Link>
          <Button
            variant="secondary"
            onClick={() => {
              setSignOutFailed(false);
              logout().then(() => {
                setSession(null);
              }).catch(() => {
                setSignOutFailed(true);
              });
            }}
          >
            {t('signOut')}
          </Button>
        </CardFooter>
      </div>
    );
  }

  return (
    <div>
      <CardTitle>{t('signIn')}</CardTitle>

      {providers.length > 0 && !showPasswordField && !restricted && (
        <div className="mb-2">
          {providers.map((p) => (
            <Button
              key={p.connectionId}
              type="button"
              variant="secondary"
              className="mb-2"
              onClick={() => handleProviderLogin(p)}
            >
              {p.iconUrl
                ? <img src={p.iconUrl} alt="" width={20} height={20} className="shrink-0 rounded-sm" />
                : <LogIn className="h-5 w-5 shrink-0" />}
              {t('continueWith', { provider: p.name })}
            </Button>
          ))}
          <Separator label={t('or')} />
        </div>
      )}

      {providers.length > 0 && showPasswordField && !restricted && (
        <div className="flex items-center gap-3 mb-4 text-gray-600 dark:text-gray-300 text-[13px]">
          <div className="flex-1 h-px bg-gray-200 dark:bg-gray-800" />
          <button
            type="button"
            onClick={() => { setSsoChecked(false); setSsoInfo(null); lastCheckedEmailRef.current = ''; }}
            className="bg-transparent border-none cursor-pointer text-[13px] text-primary hover:underline"
          >
            {t('orSignInWith', { provider: providers.map(p => p.name).join(', ') })}
          </button>
          <div className="flex-1 h-px bg-gray-200 dark:bg-gray-800" />
        </div>
      )}

      {restricted && (
        <Alert variant="info" data-auth="sign-in-methods-notice">{t('signInMethodsLimited')}</Alert>
      )}

      {successMessage && <Alert variant="success">{successMessage}</Alert>}
      {error && (
        <Alert variant="error">
          {error}
          {offerReset && (
            <>
              {' '}
              <Link to={forgotPasswordLink} className="font-medium underline">
                {t('resetPassword')}
              </Link>
            </>
          )}
        </Alert>
      )}

      <form onSubmit={handleSubmit} data-auth="login-form">
        <div className="mb-4" data-auth="email-field">
          <Label htmlFor="email">{t('email')}</Label>
          <Input
            id="email"
            type="email"
            value={email}
            onChange={(e) => handleEmailChange(e.target.value)}
            onBlur={handleEmailBlur}
            onKeyDown={(e) => {
              if (e.key === 'Enter' && !ssoChecked && !ssoChecking && email.includes('@')) {
                e.preventDefault();
                performSsoCheck(email);
              }
            }}
            placeholder={t('emailPlaceholder')}
            autoComplete="username webauthn"
            autoFocus={!loginHint}
            maxLength={256}
            required
          />
        </div>

        {!ssoChecked && !ssoChecking && (
          <Button
            type="button"
            onClick={() => performSsoCheck(email)}
            disabled={!email.includes('@')}
          >
            {t('continue')}
          </Button>
        )}

        {ssoChecking && (
          <p className="text-sm text-gray-500 dark:text-gray-400 mb-4">{t('ssoChecking')}</p>
        )}

        {ssoInfo && (
          <div className="mb-4">
            <p className="text-sm text-gray-500 dark:text-gray-400 mb-3">{t('ssoNotice')}</p>
            <Button variant="secondary" type="button" onClick={handleSsoRedirect}>
              {t('continueWithSso')}
            </Button>
          </div>
        )}

        {restricted && (allowedConnections.length > 0 || passkeyAllowed) && (
          <div className="mb-4" data-auth="allowed-methods">
            {allowedConnections.map((m) => {
              const icon = providers.find((p) => p.connectionId === m.id)?.iconUrl;
              return (
                <Button
                  key={m.id}
                  type="button"
                  variant="secondary"
                  className="mb-2"
                  onClick={() => handleMethodLogin(m)}
                >
                  {icon
                    ? <img src={icon} alt="" width={20} height={20} className="shrink-0 rounded-sm" />
                    : <LogIn className="h-5 w-5 shrink-0" />}
                  {t('continueWith', { provider: m.name })}
                </Button>
              );
            })}
            {passkeyAllowed && (
              <Button type="button" variant="secondary" className="mb-2" onClick={handlePasskeyButton} disabled={loading}>
                <KeyRound className="h-5 w-5 shrink-0" />
                {t('signInWithPasskey')}
              </Button>
            )}
            {passwordAllowed && <Separator label={t('or')} />}
          </div>
        )}

        {showPasswordField && (
          <>
            <div className="mb-4" data-auth="password-field">
              <Label htmlFor="password">{t('password')}</Label>
              <Input
                id="password"
                type="password"
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                placeholder={t('passwordPlaceholder')}
                autoComplete="current-password"
                autoFocus
                maxLength={256}
                required
              />
            </div>

            {turnstileSiteKey && (
              <div className="mb-4">
                <Turnstile key={turnstileKey} siteKey={turnstileSiteKey} onToken={setTurnstileToken} />
              </div>
            )}

            <Button type="submit" loading={loading} disabled={!!turnstileSiteKey && !turnstileToken} data-auth="submit-button">
              {loading ? t('signingIn') : t('signIn')}
            </Button>

            {branding.showForgotPassword && (
              <CardFooter>
                <Link to={forgotPasswordLink} className="text-sm font-medium text-primary hover:underline no-underline">
                  {t('forgotPassword')}
                </Link>
              </CardFooter>
            )}
          </>
        )}
      </form>

      {branding.showRegistration && (
        <CardFooter className="mt-4">
          <span className="text-sm text-gray-500 dark:text-gray-400">
            {t('noAccount')}{' '}
            <Link to={signInPath('/register', returnUrl, continueClient)} className="text-sm font-medium text-primary hover:underline no-underline">
              {t('createAccount')}
            </Link>
          </span>
        </CardFooter>
      )}
    </div>
  );
}
