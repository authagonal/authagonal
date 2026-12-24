import { useState, useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { useSearchParams, useNavigate, useHref } from 'react-router';
import { getSession } from '../api';
import { signInRefusalMessage } from '../lib/signInRefusal';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { Alert } from '@/components/ui/alert';
import { CardTitle } from '@/components/ui/card';

const API_URL = import.meta.env.VITE_API_URL || '';

type DeviceInfo = {
  clientId: string;
  clientName: string;
  clientUri?: string | null;
  logoUri?: string | null;
  scopes: string[];
};
// The 31-character user_code alphabet (no 0/O, no 1/I/L). Anything else is punctuation, whitespace
// or a lookalike the user did not mean to type.
const NOT_IN_ALPHABET = /[^ABCDEFGHJKMNPQRSTUVWXYZ23456789]/g;

/**
 * Reduces whatever the user typed or pasted to the canonical code, then re-inserts the display dash.
 *
 * The server prints the code as XXXX-XXXX, but people retype it without the dash, with a space, or
 * with an em dash substituted by a mobile keyboard's smart punctuation. All of those are the same
 * code; formatting the field as it's typed means the value submitted is always the canonical one and
 * the user never spends a brute-force attempt discovering which punctuation we wanted. The server
 * normalises identically (DeviceAuthorizationEndpoint.NormalizeUserCode) — this is convenience, not
 * the enforcement point.
 */
function formatUserCode(raw: string): string {
  const chars = raw.toUpperCase().replace(NOT_IN_ALPHABET, '').slice(0, 8);
  return chars.length > 4 ? `${chars.slice(0, 4)}-${chars.slice(4)}` : chars;
}

export default function DevicePage() {
  const navigate = useNavigate();
  const devicePath = useHref('/device');
  const [searchParams] = useSearchParams();
  const { t, i18n } = useTranslation();
  const [userCode, setUserCode] = useState(formatUserCode(searchParams.get('user_code') || ''));
  const [loading, setLoading] = useState(false);
  const [checking, setChecking] = useState(true);
  const [authenticated, setAuthenticated] = useState(false);
  const [approved, setApproved] = useState(false);
  const [denied, setDenied] = useState(false);
  const [error, setError] = useState('');
  // What the user is actually approving. Until this is loaded and displayed, Approve stays disabled:
  // RFC 8628 §5.4's remote-phishing warning is about approving an OPAQUE prompt, and
  // verification_uri_complete pre-fills the code so approval was otherwise one click on nothing.
  const [info, setInfo] = useState<DeviceInfo | null>(null);
  const [loadingInfo, setLoadingInfo] = useState(false);
  // Which of the offered scopes the user is actually granting. The device asks for a set; the user
  // gets to hand back a subset, the same choice /connect/authorize's consent screen offers.
  const [selectedScopes, setSelectedScopes] = useState<string[]>([]);

  // Check if user is already authenticated
  useEffect(() => {
    getSession()
      .then((session) => {
        setAuthenticated(!!session?.userId);
      })
      .catch(() => setAuthenticated(false))
      .finally(() => setChecking(false));
  }, []);

  // Step 1: resolve what the code represents. Deliberately a separate step from approving — the user
  // must see the requesting application and the scopes before they can grant anything.
  async function handleLookup(e: React.FormEvent) {
    e.preventDefault();
    setError('');
    const code = userCode.trim().toUpperCase();
    if (!code) {
      setError('Please enter the code shown on your device.');
      return;
    }

    setLoadingInfo(true);
    try {
      const res = await fetch(
        `${API_URL}/api/auth/device/info?user_code=${encodeURIComponent(code)}`,
        { credentials: 'include' },
      );
      if (res.ok) {
        const loaded: DeviceInfo = await res.json();
        setInfo(loaded);
        setSelectedScopes(loaded.scopes);
      } else {
        const body = await res.json().catch(() => ({}));
        setError(
          body.error === 'invalid_user_code'
            ? 'Invalid or expired code. Check the code on your device and try again.'
            : body.message || 'Could not look up that code. Please try again.',
        );
      }
    } catch {
      setError('Something went wrong. Please try again.');
    } finally {
      setLoadingInfo(false);
    }
  }

  // Step 2: the actual grant, only reachable once the details above are on screen.
  async function handleApprove() {
    setLoading(true);
    setError('');

    const code = formatUserCode(userCode);
    if (!code) {
      setError('Please enter the code shown on your device.');
      setLoading(false);
      return;
    }

    try {
      const res = await fetch(`${API_URL}/api/auth/device/approve`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
        credentials: 'include',
        body: `user_code=${encodeURIComponent(code)}&scopes=${encodeURIComponent(selectedScopes.join(' '))}`,
      });

      if (res.ok) {
        setApproved(true);
      } else if (res.status === 401) {
        // The session is over (a sign-in rule ended it, or it expired): every further press would be
        // refused too, so offer sign in, whose return address carries the code.
        setAuthenticated(false);
      } else {
        const body = await res.json().catch(() => ({}));
        if (body.error === 'invalid_user_code') {
          setError('Invalid or expired code. Check the code on your device and try again.');
        } else {
          setError(body.message || 'Failed to approve. Please try again.');
        }
      }
    } catch {
      setError('Something went wrong. Please try again.');
    } finally {
      setLoading(false);
    }
  }

  /**
   * The user's "no", sent to the server.
   *
   * Cancel used to clear local state only, which told the device nothing: it kept polling
   * authorization_pending until the code expired, so a user who realised the prompt was not theirs
   * (RFC 8628 §5.4's illicit-consent shape) left the requesting device waiting rather than refused.
   * The server records the refusal and the token endpoint answers access_denied per §3.5.
   */
  async function handleDeny() {
    setLoading(true);
    setError('');

    const code = formatUserCode(userCode);
    try {
      const res = await fetch(`${API_URL}/api/auth/device/deny`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
        credentials: 'include',
        body: `user_code=${encodeURIComponent(code)}`,
      });

      if (res.ok) {
        setDenied(true);
      } else {
        const body = await res.json().catch(() => ({}));
        setError(body.message || 'Failed to deny the request. Please try again.');
      }
    } catch {
      setError('Something went wrong. Please try again.');
    } finally {
      setLoading(false);
    }
  }

  if (checking) {
    return <p className="text-sm text-gray-500 dark:text-gray-400 text-center">Loading...</p>;
  }

  // Not authenticated — redirect to login with returnUrl back to this page
  if (!authenticated) {
    // returnUrl is consumed as an absolute browser LOCATION (window.location.href), not as a router
    // navigation, so it has to carry the router's basename. A bare "/device" resolves outside
    // basename="/login", where no route matches and the user_code is dropped. useHref applies the
    // basename, so this stays correct if the app is ever mounted somewhere else.
    // The client the device's link named stays with it, so the sign-in page wears that client's branding.
    const query: string[] = [];
    if (userCode) query.push(`user_code=${encodeURIComponent(userCode)}`);
    const clientId = searchParams.get('client_id');
    if (clientId) query.push(`client_id=${encodeURIComponent(clientId)}`);
    const returnUrl = query.length ? `${devicePath}?${query.join('&')}` : devicePath;

    // A sign-in begun here that the organization's rule refused comes back here with `?error=`. The sentence is
    // chosen by the code, never taken from `error_description`, which anyone can write into a link.
    const refusal = signInRefusalMessage(t, i18n.language, searchParams.get('error'));

    return (
      <div className="text-center">
        <CardTitle className="mb-4">Sign in to continue</CardTitle>
        {refusal && <Alert variant="error" className="mb-4">{refusal}</Alert>}
        <p className="text-sm text-gray-500 dark:text-gray-400 mb-6">
          Sign in to approve access for your device.
        </p>
        <Button
          className="w-full"
          onClick={() => navigate(`/?returnUrl=${encodeURIComponent(returnUrl)}`)}
        >
          Sign In
        </Button>
      </div>
    );
  }

  // Approved
  if (approved) {
    return (
      <div className="text-center">
        <CardTitle className="mb-4">Device approved</CardTitle>
        <div className="flex justify-center mb-4">
          <div className="w-16 h-16 rounded-full bg-green-100 dark:bg-green-900/40 flex items-center justify-center">
            <svg className="w-8 h-8 text-green-600 dark:text-green-400" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M5 13l4 4L19 7" />
            </svg>
          </div>
        </div>
        <p className="text-sm text-gray-500 dark:text-gray-400">
          You can close this window. Your device should be signed in momentarily.
        </p>
      </div>
    );
  }

  // Denied — the device has been told, so say so plainly rather than returning to the code form as
  // though nothing had happened.
  if (denied) {
    return (
      <div className="text-center">
        <CardTitle className="mb-4">Request denied</CardTitle>
        <p className="text-sm text-gray-500 dark:text-gray-400">
          The device has been told you declined. You can close this window.
        </p>
      </div>
    );
  }

  // Enter code form
  return (
    <div>
      <CardTitle className="mb-2 text-center">Authorize device</CardTitle>
      <p className="text-sm text-gray-500 dark:text-gray-400 text-center mb-6">
        Enter the code displayed on your device.
      </p>

      {error && <Alert variant="error" className="mb-4">{error}</Alert>}

      {!info ? (
        <form onSubmit={handleLookup}>
          <div className="mb-4">
            <Label htmlFor="user_code">Device code</Label>
            <Input
              id="user_code"
              type="text"
              value={userCode}
              onChange={(e) => setUserCode(formatUserCode(e.target.value))}
              placeholder="ABCD-1234"
              className="text-center text-2xl font-mono tracking-widest"
              maxLength={9}
              autoFocus
              autoComplete="off"
            />
          </div>
          <Button type="submit" className="w-full" loading={loadingInfo}>
            Continue
          </Button>
        </form>
      ) : (
        <div>
          <div className="mb-4 rounded-md border border-gray-200 dark:border-gray-700 p-4">
            <div className="flex items-center gap-3 mb-3">
              {info.logoUri && (
                <img src={info.logoUri} alt="" className="h-8 w-8 rounded" />
              )}
              <div>
                <p className="font-medium">{info.clientName}</p>
                {info.clientUri && (
                  <p className="text-xs text-gray-500 dark:text-gray-400 break-all">{info.clientUri}</p>
                )}
              </div>
            </div>
            <p className="text-sm text-gray-500 dark:text-gray-400 mb-1">
              This application is requesting access to:
            </p>
            {info.scopes.length > 0 ? (
              <ul className="text-sm space-y-1">
                {info.scopes.map((s) => (
                  <li key={s}>
                    <label className="flex items-center gap-2 cursor-pointer">
                      <input
                        type="checkbox"
                        checked={selectedScopes.includes(s)}
                        onChange={(e) =>
                          setSelectedScopes((prev) =>
                            e.target.checked ? [...prev, s] : prev.filter((x) => x !== s),
                          )
                        }
                      />
                      <span className="font-mono">{s}</span>
                    </label>
                  </li>
                ))}
              </ul>
            ) : (
              <p className="text-sm italic text-gray-500 dark:text-gray-400">No permissions</p>
            )}
          </div>

          <p className="text-sm text-gray-500 dark:text-gray-400 mb-4">
            Only approve this if you started signing in on that device yourself.
          </p>

          <Button
            onClick={handleApprove}
            className="w-full mb-2"
            loading={loading}
            disabled={info.scopes.length > 0 && selectedScopes.length === 0}
          >
            Approve {info.clientName}
          </Button>
          <Button variant="secondary" className="w-full" onClick={handleDeny} disabled={loading}>
            Deny
          </Button>
        </div>
      )}
    </div>
  );
}
