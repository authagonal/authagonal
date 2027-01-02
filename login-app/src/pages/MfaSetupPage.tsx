import { useState, useEffect } from 'react';
import { useSearchParams, useLocation, useNavigate, Link, useHref } from 'react-router';
import { useTranslation } from 'react-i18next';
import { mfaStatus, mfaTotpSetup, mfaTotpConfirm, mfaWebAuthnSetup, mfaWebAuthnConfirm, mfaRecoveryGenerate, mfaDeleteCredential, ApiRequestError } from '../api';
import type { MfaMethod } from '../types';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { Alert } from '@/components/ui/alert';
import { CardTitle, CardDescription, CardFooter } from '@/components/ui/card';
import { resolveRedirect, isSameOriginPath } from '@/lib/returnUrl';
import { readMfaSetupToken, forgetMfaSetupToken } from '@/lib/mfaSetupToken';
import { passwordChangeResetPath } from '@/lib/passwordChange';
import { signInPath } from '@/lib/signInPath';

// Helper: Base64URL decode to Uint8Array
function base64UrlToBuffer(base64url: string): ArrayBuffer {
  const base64 = base64url.replace(/-/g, '+').replace(/_/g, '/');
  const pad = base64.length % 4 === 0 ? '' : '='.repeat(4 - (base64.length % 4));
  const binary = atob(base64 + pad);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
  return bytes.buffer as ArrayBuffer;
}

// Helper: ArrayBuffer to Base64URL
function bufferToBase64Url(buffer: ArrayBuffer): string {
  const bytes = new Uint8Array(buffer);
  let binary = '';
  for (const byte of bytes) binary += String.fromCharCode(byte);
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

export default function MfaSetupPage() {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const [searchParams] = useSearchParams();
  // NOT from the query string. The token is a credential — see lib/mfaSetupToken — so it arrives in
  // router state, with sessionStorage covering a reload. On the federated path it arrives in neither:
  // the server holds it in an HttpOnly cookie and `status.forced` is what marks the enrolment.
  const location = useLocation();
  const mfaSetupToken =
    (location.state as { setupToken?: string } | null)?.setupToken ?? readMfaSetupToken();
  const returnUrl = searchParams.get('returnUrl') || '';
  const continueClient = searchParams.get('continue_client') || '';
  const backUrl = searchParams.get('backUrl') || '';
  // A returnUrl is a browser location, so it carries the router's basename.
  const setupPath = useHref('/mfa-setup');
  const [enabled, setEnabled] = useState(false);
  const [methods, setMethods] = useState<MfaMethod[]>([]);
  const [offered, setOffered] = useState(true);
  // Whether the server says this caller has no session until it enrols. On the federated path the token
  // is in an HttpOnly cookie the SPA cannot see, so its presence can no longer be the signal.
  const [forced, setForced] = useState(false);
  const [error, setError] = useState('');
  const [loading, setLoading] = useState(true);
  // Why the page can do nothing but send the user to sign in: the account has a factor, or neither a session nor a
  // set-up token is good any more.
  const [signInRequired, setSignInRequired] = useState<'has-factor' | 'dead-token' | null>(null);

  // TOTP setup state
  const [totpSetup, setTotpSetup] = useState<{ setupToken: string; qrCodeDataUri: string; manualKey: string } | null>(null);
  const [totpCode, setTotpCode] = useState('');
  const [totpLoading, setTotpLoading] = useState(false);

  // WebAuthn state
  const [webAuthnLoading, setWebAuthnLoading] = useState(false);

  // Recovery codes state
  const [recoveryCodes, setRecoveryCodes] = useState<string[] | null>(null);
  const [recoveryLoading, setRecoveryLoading] = useState(false);

  useEffect(() => {
    loadStatus();
  }, []);

  async function loadStatus() {
    try {
      const status = await mfaStatus(mfaSetupToken);
      setEnabled(status.enabled);
      setMethods(status.methods);
      setOffered(status.offered !== false);
      // `forced` is absent against an older server; fall back to holding a token ourselves, which is what
      // the page used to infer it from.
      setForced(status.forced ?? mfaSetupToken !== undefined);
    } catch (err) {
      // The page is told to sign in by what the API answers, not by whether it holds a set-up token, which may be in
      // an HttpOnly cookie: another enrolment has overtaken it, or neither a session nor a token works any more.
      if (err instanceof ApiRequestError && (err.error === 'mfa_required' || err.error === 'not_authenticated')) {
        setSignInRequired(err.error === 'mfa_required' ? 'has-factor' : 'dead-token');
      } else setError(t('errorUnexpected'));
    } finally {
      setLoading(false);
    }
  }

  // Once the account has a second factor, changing factors takes a session that has proved it. A signed-in
  // session is sent to sign in again, which asks for the factor, and back here. A page held on a set-up token
  // has no session and nothing left to set up, so it says so and links to sign-in with its own destination.
  // Its token can also stop working altogether (after a password change), which links there too, and says that.
  function signInAgainIfRequired(err: unknown): boolean {
    if (!(err instanceof ApiRequestError)) return false;
    if (err.error !== 'mfa_required' && !(forced && err.error === 'not_authenticated')) return false;
    if (forced) setSignInRequired(err.error === 'mfa_required' ? 'has-factor' : 'dead-token');
    else navigate(signInPath('/', setupPath + location.search, continueClient));
    return true;
  }

  // A locked account cannot finish enrolling on a set-up token; it is said in words, as on the challenge page.
  function showError(err: unknown, message: string) {
    if (signInAgainIfRequired(err)) return;
    setError(err instanceof ApiRequestError && err.error === 'locked_out' ? t('errorLockedOutLater') : message);
  }

  // When this was a forced enrolment, redirect after MFA is successfully set up
  async function handleSetupComplete() {
    // Whatever happens next, the token has been spent: the server consumed the challenge and signed a
    // session cookie. Leaving a copy in sessionStorage would leave a usable enrolment credential behind.
    forgetMfaSetupToken();
    if (forced) {
      // Server signed the cookie — redirect to the original destination (same-origin OR a registered
      // app's absolute URL).
      window.location.href = await resolveRedirect(returnUrl, () => '/');
    }
  }

  // The enrolment stood and its setup token is spent, but a user flagged to change their password gets
  // no session: the answer carries a reset token, so go to the reset page instead.
  function goToPasswordReset(err: unknown): boolean {
    const resetPath = passwordChangeResetPath(err, returnUrl, continueClient);
    if (!resetPath) return false;
    forgetMfaSetupToken();
    navigate(resetPath);
    return true;
  }

  async function handleTotpSetup() {
    setError('');
    setTotpLoading(true);
    try {
      const result = await mfaTotpSetup(mfaSetupToken);
      setTotpSetup(result);
    } catch (err) {
      showError(err, t(err instanceof ApiRequestError && err.error === 'totp_already_enrolled' ? 'mfaTotpAlreadyEnrolled' : 'errorUnexpected'));
    } finally {
      setTotpLoading(false);
    }
  }

  async function handleTotpConfirm() {
    if (!totpSetup || !totpCode) return;
    setError('');
    setTotpLoading(true);
    try {
      await mfaTotpConfirm(totpSetup.setupToken, totpCode, mfaSetupToken);
      setTotpSetup(null);
      setTotpCode('');
      handleSetupComplete();
      await loadStatus();
    } catch (err) {
      if (goToPasswordReset(err)) return;
      const code = err instanceof ApiRequestError ? err.error : '';
      // The server undid the enrolment, so the code on screen is dead: offer a new set-up.
      if (code === 'concurrent_update') {
        setTotpSetup(null);
        setTotpCode('');
      }
      showError(err, t(code === 'invalid_code' ? 'mfaInvalidCode'
        : code === 'totp_already_enrolled' ? 'mfaTotpAlreadyEnrolled' : 'errorUnexpected'));
    } finally {
      setTotpLoading(false);
    }
  }

  async function handleWebAuthnSetup() {
    setError('');
    setWebAuthnLoading(true);
    try {
      const { setupToken, options } = await mfaWebAuthnSetup(mfaSetupToken);

      // Convert options for the browser API
      const publicKeyOptions: PublicKeyCredentialCreationOptions = {
        challenge: base64UrlToBuffer(options.challenge),
        rp: options.rp,
        user: {
          ...options.user,
          id: base64UrlToBuffer(options.user.id),
        },
        pubKeyCredParams: options.pubKeyCredParams,
        timeout: options.timeout || 60000,
        attestation: options.attestation || 'none',
        authenticatorSelection: options.authenticatorSelection,
        excludeCredentials: (options.excludeCredentials || []).map((c: { id: string; type: string; transports?: string[] }) => ({
          id: base64UrlToBuffer(c.id),
          type: c.type,
          transports: c.transports,
        })),
      };

      const credential = await navigator.credentials.create({ publicKey: publicKeyOptions }) as PublicKeyCredential;
      if (!credential) {
        setError(t('errorUnexpected'));
        return;
      }

      const response = credential.response as AuthenticatorAttestationResponse;
      const attestationJson = JSON.stringify({
        id: credential.id,
        rawId: bufferToBase64Url(credential.rawId),
        type: credential.type,
        response: {
          attestationObject: bufferToBase64Url(response.attestationObject),
          clientDataJSON: bufferToBase64Url(response.clientDataJSON),
        },
      });

      await mfaWebAuthnConfirm(setupToken, attestationJson, mfaSetupToken);
      handleSetupComplete();
      await loadStatus();
    } catch (err) {
      if (goToPasswordReset(err)) return;
      if (err instanceof DOMException && err.name === 'NotAllowedError') {
        setError(t('mfaWebAuthnCancelled'));
      } else if (err instanceof ApiRequestError) {
        // `concurrent_update` comes with no message: the server undid the enrolment, and trying again is the answer.
        showError(err, err.error === 'concurrent_update' ? t('errorUnexpected') : err.message || t('errorUnexpected'));
      } else {
        setError(t('errorUnexpected'));
      }
    } finally {
      setWebAuthnLoading(false);
    }
  }

  async function handleRecoveryGenerate() {
    setError('');
    setRecoveryLoading(true);
    try {
      const result = await mfaRecoveryGenerate(mfaSetupToken);
      setRecoveryCodes(result.codes);
      await loadStatus();
    } catch (err) {
      showError(err, t(err instanceof ApiRequestError && err.error === 'primary_method_required' ? 'mfaRecoveryRequiresPrimary' : 'errorUnexpected'));
    } finally {
      setRecoveryLoading(false);
    }
  }

  async function handleDeleteCredential(credentialId: string) {
    setError('');
    try {
      await mfaDeleteCredential(credentialId, mfaSetupToken);
      await loadStatus();
    } catch (err) {
      showError(err, t('errorUnexpected'));
    }
  }

  if (loading) {
    return <div className="text-center py-10 text-gray-500 dark:text-gray-400">{t('mfaLoading')}</div>;
  }

  if (signInRequired) {
    return (
      <div>
        <CardTitle>{t('mfaSetupTitle')}</CardTitle>
        <CardDescription className="mb-6">
          {signInRequired === 'has-factor' ? t('mfaSetupSignInRequired') : t('mfaSetupNoLongerValid')}
        </CardDescription>
        <Link to={signInPath('/', returnUrl, continueClient)}>
          <Button className="w-full">{t('signIn')}</Button>
        </Link>
      </div>
    );
  }

  // MFA is turned off for this tenant (every client's policy is Disabled) and this isn't a forced setup,
  // so don't offer enrolment. Forced setup carries a setupToken and always proceeds.
  if (!offered && !forced) {
    return (
      <div>
        <CardTitle>{t('mfaSetupTitle')}</CardTitle>
        <CardDescription className="mb-6">{t('mfaNotAvailable', 'Two-factor authentication is turned off for this account.')}</CardDescription>
        <Link to="/account"><Button variant="secondary" className="w-full">{t('back', 'Back')}</Button></Link>
      </div>
    );
  }

  const hasTotp = methods.some(m => m.type === 'totp');
  const hasWebAuthn = methods.some(m => m.type === 'webauthn');
  const hasRecovery = methods.some(m => m.type === 'recoverycode');
  const hasPrimaryMethod = hasTotp || hasWebAuthn;
  const supportsWebAuthn = typeof window !== 'undefined' && !!window.PublicKeyCredential;

  return (
    <div>
      <CardTitle>{t('mfaSetupTitle')}</CardTitle>

      {error && <Alert variant="error">{error}</Alert>}

      <CardDescription className="mb-6">
        {enabled ? t('mfaStatusEnabled') : t('mfaStatusDisabled')}
      </CardDescription>

      {/* Enrolled methods */}
      {methods.filter(m => m.type !== 'recoverycode').length > 0 && (
        <div className="mb-6">
          <h3 className="text-base font-medium mb-2 text-gray-900 dark:text-gray-100">{t('mfaEnrolledMethods')}</h3>
          {methods.filter(m => m.type !== 'recoverycode').map(m => (
            <div key={m.id} className="flex justify-between items-center p-3 border border-gray-200 dark:border-gray-800 rounded-lg mb-2">
              <div>
                <strong className="text-sm text-gray-900 dark:text-gray-100">{m.name}</strong>
                <br />
                <small className="text-gray-400 dark:text-gray-500 text-xs">{t('mfaAddedOn', { date: new Date(m.createdAt).toLocaleDateString() })}</small>
              </div>
              <Button
                type="button"
                variant="secondary"
                size="sm"
                className="w-auto"
                onClick={() => handleDeleteCredential(m.id)}
              >
                {t('mfaRemove')}
              </Button>
            </div>
          ))}
        </div>
      )}

      {/* TOTP setup */}
      {!hasTotp && !totpSetup && (
        <Button className="mb-4" onClick={handleTotpSetup} disabled={totpLoading}>
          {t('mfaSetupTotp')}
        </Button>
      )}

      {totpSetup && (
        <div className="mb-6">
          <p className="text-center mb-4 text-sm text-gray-700 dark:text-gray-300">{t('mfaScanQrCode')}</p>
          <div className="text-center mb-4">
            <img src={totpSetup.qrCodeDataUri} alt="QR Code" className="w-[200px] h-[200px] mx-auto" style={{ imageRendering: 'pixelated' }} />
          </div>
          {totpSetup.manualKey && (
            <div className="text-center mb-4">
              <p className="text-[13px] text-gray-500 dark:text-gray-400 mb-1">{t('mfaManualKeyLabel')}</p>
              <code
                className="inline-block px-3 py-2 bg-gray-100 dark:bg-gray-800 text-gray-900 dark:text-gray-100 rounded-md text-sm tracking-widest select-all break-all cursor-pointer"
                title={t('mfaCopyKey')}
                onClick={() => navigator.clipboard?.writeText(totpSetup.manualKey)}
              >
                {totpSetup.manualKey}
              </code>
            </div>
          )}
          <div className="mb-4">
            <Label htmlFor="totp-confirm">{t('mfaEnterCode')}</Label>
            <Input
              id="totp-confirm"
              type="text"
              value={totpCode}
              onChange={(e) => setTotpCode(e.target.value)}
              placeholder="000000"
              autoComplete="one-time-code"
              maxLength={6}
              inputMode="numeric"
              pattern="[0-9]{6}"
            />
          </div>
          <Button onClick={handleTotpConfirm} disabled={totpLoading || totpCode.length !== 6}>
            {t('mfaConfirm')}
          </Button>
        </div>
      )}

      {/* WebAuthn / Passkey setup — only after a TOTP (portable base) factor exists. A passkey is a
          per-device convenience layered on top of TOTP, not a standalone factor. */}
      {supportsWebAuthn && hasTotp && (
        <Button className="mb-4" onClick={handleWebAuthnSetup} disabled={webAuthnLoading}>
          {webAuthnLoading ? t('mfaLoading') : (hasWebAuthn ? t('mfaAddPasskey', 'Add another passkey') : t('mfaSetupPasskey'))}
        </Button>
      )}
      {supportsWebAuthn && !hasTotp && !hasWebAuthn && (
        <p className="mb-4 text-[13px] text-gray-500 dark:text-gray-400">
          {t('mfaPasskeyNeedsTotp', 'Set up an authenticator app first — passkeys are added on top of it.')}
        </p>
      )}

      {/* Recovery codes */}
      {hasPrimaryMethod && !hasRecovery && !recoveryCodes && (
        <Button variant="secondary" className="mb-4" onClick={handleRecoveryGenerate} disabled={recoveryLoading}>
          {t('mfaGenerateRecoveryCodes')}
        </Button>
      )}

      {recoveryCodes && (
        <div className="mb-6">
          <h3 className="text-base font-medium mb-2 text-gray-900 dark:text-gray-100">{t('mfaRecoveryCodesTitle')}</h3>
          <p className="text-gray-500 dark:text-gray-400 mb-3 text-sm">{t('mfaRecoveryCodesWarning')}</p>
          <div className="bg-gray-50 dark:bg-gray-800/60 text-gray-900 dark:text-gray-100 p-4 rounded-lg font-mono text-sm columns-2 gap-6">
            {recoveryCodes.map((code, i) => (
              <div key={i} className="mb-1">{code}</div>
            ))}
          </div>
          <Button variant="secondary" className="mt-3" onClick={() => setRecoveryCodes(null)}>
            {t('mfaDone')}
          </Button>
        </div>
      )}

      {hasRecovery && !recoveryCodes && (
        <Button variant="secondary" className="mb-4" onClick={handleRecoveryGenerate} disabled={recoveryLoading}>
          {t('mfaRegenerateRecoveryCodes')}
        </Button>
      )}

      {/* Skip button — only when not in forced setup mode (user has cookie session). Keyed on the
          server's `forced`, not on holding a token: the federated path holds the token in an HttpOnly
          cookie, so offering a way out on token-absence would have let exactly those users skip a
          required enrolment. */}
      {!forced && (
        <CardFooter className="mt-4">
          <button
            type="button"
            className="bg-transparent border-none cursor-pointer text-[13px] text-gray-500 dark:text-gray-400 hover:text-gray-700 dark:hover:text-gray-200"
            onClick={async () => {
              window.location.href = await resolveRedirect(returnUrl, () => '/');
            }}
          >
            {t('mfaSkipSetup')}
          </button>
        </CardFooter>
      )}

      {/* Back to app link — shown when navigating from an external app */}
      {backUrl && isSameOriginPath(backUrl) && (
        <div className="mt-6 text-center pt-4 border-t border-gray-200 dark:border-gray-800">
          <a href={backUrl} className="text-sm text-primary no-underline hover:underline">
            &larr; {t('mfaBackToApp')}
          </a>
        </div>
      )}
    </div>
  );
}
