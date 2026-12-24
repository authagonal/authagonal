import type { ApiError, SessionResponse, AppLinkResponse, SsoCheckResponse, SignInMethodsResponse, SignInMethodOption, ProvidersResponse, PasswordPolicyResponse, MfaLoginResponse, MfaVerifyResponse, MfaStatusResponse, MfaTotpSetupResponse, MfaRecoveryGenerateResponse, MfaWebAuthnSetupResponse, MfaWebAuthnConfirmResponse, RegisterResponse, ProfileResponse, ProfileUpdateRequest, ActiveSessionsResponse, RevokeSessionsResponse } from './types';

import type { AssertionOptionsJson } from './webauthn';
import { getBoot } from './branding';

const API_URL = import.meta.env.VITE_API_URL || '';

class ApiRequestError extends Error {
  public error: string;
  public retryAfter?: number;
  public redirectUrl?: string;
  public resetToken?: string;
  /** Set on a sign-in rule's refusal: the methods the organization allows. */
  public allowedMethods?: SignInMethodOption[];
  /** The HTTP status of the refused request, when the error came from a response. */
  public status?: number;

  constructor(apiError: ApiError, status?: number) {
    super(apiError.message || apiError.error);
    this.name = 'ApiRequestError';
    this.error = apiError.error;
    this.retryAfter = apiError.retryAfter;
    this.redirectUrl = apiError.redirectUrl;
    this.resetToken = apiError.resetToken;
    this.allowedMethods = apiError.allowedMethods;
    this.status = status;
  }
}

/**
 * Throws `not_authenticated` for a session that has gone: a 401 that names no error of its own, or the cookie
 * scheme's redirect to the login page, which fetch has followed. A 401 that does name one keeps it.
 */
async function refuseSignedOut(response: Response): Promise<void> {
  const redirected = response.redirected && new URL(response.url).searchParams.has('ReturnUrl');
  if (!redirected) {
    if (response.status !== 401) return;
    const body = await response.clone().json().catch(() => null) as ApiError | null;
    if (body?.error) return;
  }
  // The message is what a page shows for an error it has no text of its own for.
  throw new ApiRequestError({ error: 'not_authenticated', message: 'Request failed with status 401' }, 401);
}

async function api<T>(path: string, options?: RequestInit): Promise<T> {
  const url = `${API_URL}${path}`;

  const response = await fetch(url, {
    ...options,
    credentials: 'include',
    headers: {
      'Content-Type': 'application/json',
      ...options?.headers,
    },
  });

  await refuseSignedOut(response);

  if (!response.ok) {
    let apiError: ApiError;
    try {
      apiError = await response.json() as ApiError;
    } catch {
      apiError = { error: 'unknown_error', message: `Request failed with status ${response.status}` };
    }
    throw new ApiRequestError(apiError, response.status);
  }

  return response.json() as Promise<T>;
}

function setupTokenHeaders(token?: string): Record<string, string> {
  return token ? { 'X-MFA-Setup-Token': token } : {};
}

export function login(email: string, password: string, returnUrl?: string, turnstileToken?: string): Promise<MfaLoginResponse> {
  const url = returnUrl ? `/api/auth/login?returnUrl=${encodeURIComponent(returnUrl)}` : '/api/auth/login';
  return api<MfaLoginResponse>(url, {
    method: 'POST',
    body: JSON.stringify({ email, password, turnstileToken }),
  });
}

// Passwordless passkey login (conditional mediation). Begin issues a discoverable-credential challenge;
// complete verifies the assertion and signs in (server resolves the user from the passkey).
export function passkeyLoginBegin(): Promise<{ challengeId: string; options: AssertionOptionsJson }> {
  return api('/api/auth/mfa/passwordless/begin', { method: 'POST' });
}

export function passkeyLoginComplete(challengeId: string, assertion: string): Promise<{ userId: string; email: string; name: string }> {
  return api('/api/auth/mfa/passwordless/complete', {
    method: 'POST',
    body: JSON.stringify({ challengeId, assertion }),
  });
}

export function register(email: string, password: string, firstName?: string, lastName?: string, turnstileToken?: string, returnUrl?: string): Promise<RegisterResponse> {
  // returnUrl carries the authorize context so the verification email can lead back to the app.
  const url = returnUrl ? `/api/auth/register?returnUrl=${encodeURIComponent(returnUrl)}` : '/api/auth/register';
  return api<RegisterResponse>(url, {
    method: 'POST',
    body: JSON.stringify({ email, password, firstName, lastName, turnstileToken }),
  });
}

/**
 * Resolves when the caller ends up signed out, and rejects when the session may still be there (a 503 while it
 * cannot be read, a network failure).
 */
export async function logout(): Promise<{ success: true }> {
  const response = await fetch(`${API_URL}/api/auth/logout`, {
    method: 'POST',
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
  });

  // With no session to end, the cookie handler answers before the endpoint does: a 302 to the login page with
  // this request as its ReturnUrl, which fetch has already followed. A 401 says the same.
  const challenged = response.redirected
    && new URL(response.url).searchParams.get('ReturnUrl')?.endsWith('/api/auth/logout');
  if (challenged || response.status === 401) return { success: true };

  if (!response.ok) {
    let apiError: ApiError;
    try {
      apiError = await response.json() as ApiError;
    } catch {
      apiError = { error: 'unknown_error', message: `Request failed with status ${response.status}` };
    }
    throw new ApiRequestError(apiError);
  }

  return response.json() as Promise<{ success: true }>;
}

/** The signed-in user's own profile (requires an authenticated session cookie). */
export function getProfile(): Promise<ProfileResponse> {
  return api<ProfileResponse>('/api/auth/profile');
}

/** Update the signed-in user's own profile. Omitted fields are left unchanged. */
export function updateProfile(patch: ProfileUpdateRequest): Promise<ProfileResponse> {
  return api<ProfileResponse>('/api/auth/profile', {
    method: 'PATCH',
    body: JSON.stringify(patch),
  });
}

/** The signed-in user's own active server-side sessions (empty when the tenant doesn't track them). */
export function listSessions(): Promise<ActiveSessionsResponse> {
  return api<ActiveSessionsResponse>('/api/auth/sessions');
}

/** Revoke one of the signed-in user's sessions (not the current one is enforced by the UI). */
export function revokeSession(sessionId: string): Promise<RevokeSessionsResponse> {
  return api<RevokeSessionsResponse>(`/api/auth/sessions/${encodeURIComponent(sessionId)}`, { method: 'DELETE' });
}

/** Sign out all of the user's other devices, keeping the current session. */
export function revokeOtherSessions(): Promise<RevokeSessionsResponse> {
  return api<RevokeSessionsResponse>('/api/auth/sessions/revoke-others', { method: 'POST' });
}

/**
 * Download all personal data held on the signed-in user (GDPR Art. 15/20) as a JSON blob.
 *
 * Served by the Cloud auth host; **not** part of the library's own `/api/auth` surface. On a host that has not
 * implemented it, `Authagonal.Server`'s `MapFallbackToFile("index.html")` answers the request with **HTTP 200
 * and this very SPA's HTML** — so checking `response.ok` alone accepted the login page as the user's subject
 * access response, and the browser saved it as `authagonal-data-export.json` with no error anywhere. Someone
 * exercising Art. 15 received a page of markup and no indication that anything had gone wrong.
 *
 * So the content type is verified, not just the status. A 200 that is not JSON is a missing endpoint, and
 * saying so is the whole point: an export that fails must fail loudly.
 */
export async function exportMyData(): Promise<Blob> {
  const response = await fetch(`${API_URL}/api/v1/account/export`, {
    credentials: 'include',
    headers: { accept: 'application/json' },
  });
  const contentType = response.headers.get('content-type') ?? '';
  await refuseSignedOut(response);
  // No route: the SPA fallback answers 200 with HTML, and a host without one answers 404 or 405 without JSON.
  const unrouted = !contentType.includes('json')
    && (response.ok || response.status === 404 || response.status === 405);
  if (unrouted) {
    throw new ApiRequestError({
      error: 'export_unavailable',
      message:
        'The data export endpoint is not available on this deployment. It is provided by the Authagonal ' +
        'Cloud auth host; a self-hosted server must implement GET /api/v1/account/export itself.',
    }, response.status);
  }

  if (!response.ok) {
    let apiError: ApiError;
    try { apiError = await response.json() as ApiError; }
    catch { apiError = { error: 'export_failed', message: `Request failed with status ${response.status}` }; }
    throw new ApiRequestError(apiError, response.status);
  }

  return response.blob();
}

/** Queue the signed-in user's account for GDPR erasure (Art. 17, 30-day window). The server revokes the
 *  session, emails a durable single-use cancel link, and returns the schedule. */
export function requestErasure(): Promise<{ status: string; scheduledAt: string; cancelToken?: string; alreadyQueued?: boolean }> {
  return api('/api/v1/account/erasure', { method: 'POST' });
}

export function forgotPassword(email: string, turnstileToken?: string, returnUrl?: string): Promise<{ success: true }> {
  // returnUrl carries the authorize context so the reset-complete page can lead back to the app.
  const url = returnUrl ? `/api/auth/forgot-password?returnUrl=${encodeURIComponent(returnUrl)}` : '/api/auth/forgot-password';
  return api<{ success: true }>(url, {
    method: 'POST',
    body: JSON.stringify({ email, turnstileToken }),
  });
}

export function resetPassword(token: string, newPassword: string, turnstileToken?: string): Promise<{ success: boolean; appLink?: AppLinkResponse | null }> {
  return api<{ success: boolean; appLink?: AppLinkResponse | null }>('/api/auth/reset-password', {
    method: 'POST',
    body: JSON.stringify({ token, newPassword, turnstileToken }),
  });
}

export function getSession(): Promise<SessionResponse> {
  return api<SessionResponse>('/api/auth/session');
}

export function getApps(): Promise<AppLinkResponse[]> {
  return api<AppLinkResponse[]>('/api/auth/apps');
}

export function ssoCheck(email: string): Promise<SsoCheckResponse> {
  return api<SsoCheckResponse>(`/api/auth/sso-check?email=${encodeURIComponent(email)}`);
}

/**
 * Which sign-in methods an email may use. Anonymous, answered from the address's domain alone (like
 * sso-check). `restricted: false` means no organization's rule holds the address and the page shows what
 * it always showed; the server enforces the rule at every way in whether or not this is asked.
 */
export function getSignInMethods(email: string): Promise<SignInMethodsResponse> {
  return api<SignInMethodsResponse>(`/api/auth/sign-in-methods?email=${encodeURIComponent(email)}`);
}

export function getProviders(): Promise<ProvidersResponse> {
  // Server-inlined boot payload (see branding.ts getBoot) saves the round trip.
  const bootProviders = getBoot()?.providers;
  if (bootProviders) return Promise.resolve(bootProviders as ProvidersResponse);
  return api<ProvidersResponse>('/api/auth/providers');
}

export function getPasswordPolicy(): Promise<PasswordPolicyResponse> {
  return api<PasswordPolicyResponse>('/api/auth/password-policy');
}

export function mfaVerify(challengeId: string, method: string, code?: string, assertion?: string): Promise<MfaVerifyResponse> {
  return api<MfaVerifyResponse>('/api/auth/mfa/verify', {
    method: 'POST',
    body: JSON.stringify({ challengeId, method, code, assertion }),
  });
}

export function mfaStatus(mfaSetupToken?: string): Promise<MfaStatusResponse> {
  return api<MfaStatusResponse>('/api/auth/mfa/status', {
    headers: setupTokenHeaders(mfaSetupToken),
  });
}

export function mfaTotpSetup(mfaSetupToken?: string): Promise<MfaTotpSetupResponse> {
  return api<MfaTotpSetupResponse>('/api/auth/mfa/totp/setup', {
    method: 'POST',
    headers: setupTokenHeaders(mfaSetupToken),
  });
}

export function mfaTotpConfirm(setupToken: string, code: string, mfaSetupToken?: string): Promise<{ success: true }> {
  return api<{ success: true }>('/api/auth/mfa/totp/confirm', {
    method: 'POST',
    body: JSON.stringify({ setupToken, code }),
    headers: setupTokenHeaders(mfaSetupToken),
  });
}

export function mfaRecoveryGenerate(mfaSetupToken?: string): Promise<MfaRecoveryGenerateResponse> {
  return api<MfaRecoveryGenerateResponse>('/api/auth/mfa/recovery/generate', {
    method: 'POST',
    headers: setupTokenHeaders(mfaSetupToken),
  });
}

export function mfaWebAuthnSetup(mfaSetupToken?: string): Promise<MfaWebAuthnSetupResponse> {
  return api<MfaWebAuthnSetupResponse>('/api/auth/mfa/webauthn/setup', {
    method: 'POST',
    headers: setupTokenHeaders(mfaSetupToken),
  });
}

export function mfaWebAuthnConfirm(setupToken: string, attestationResponse: string, mfaSetupToken?: string): Promise<MfaWebAuthnConfirmResponse> {
  return api<MfaWebAuthnConfirmResponse>('/api/auth/mfa/webauthn/confirm', {
    method: 'POST',
    body: JSON.stringify({ setupToken, attestationResponse }),
    headers: setupTokenHeaders(mfaSetupToken),
  });
}

export function mfaDeleteCredential(credentialId: string, mfaSetupToken?: string): Promise<{ success: true }> {
  return api<{ success: true }>(`/api/auth/mfa/credentials/${credentialId}`, {
    method: 'DELETE',
    headers: setupTokenHeaders(mfaSetupToken),
  });
}

export { ApiRequestError };
