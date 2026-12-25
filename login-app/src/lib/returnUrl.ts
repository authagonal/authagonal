import { getApps } from '../api';

/** A same-origin relative path — always a safe redirect target. */
export function isSameOriginPath(url: string): boolean {
  if (!url || !url.startsWith('/')) return false;
  try {
    const parsed = new URL(url, window.location.origin);
    return parsed.origin === window.location.origin;
  } catch {
    return false;
  }
}

/**
 * Resolve a post-auth redirect target from an untrusted returnUrl. Same-origin relative paths pass
 * as before. ABSOLUTE returnUrls are allowed only when their origin belongs to a REGISTERED
 * client's home URI (operator-entered, server-side data via /apps) — this is how product apps
 * (invite/register landings) return the user to their OWN pages after an auth-host round trip.
 * Anything else falls through to the caller's fallback. Never returns an attacker-controllable
 * cross-origin target: the allow-list is the tenant's registered apps.
 */
export async function resolveRedirect(
  returnUrl: string,
  fallback: () => Promise<string> | string,
): Promise<string> {
  if (returnUrl) {
    if (isSameOriginPath(returnUrl)) return returnUrl;
    try {
      const target = new URL(returnUrl);
      if (target.protocol === 'https:' || target.protocol === 'http:') {
        const apps = await getApps();
        const allowed = apps.some((a) => {
          try {
            return new URL(a.homeUri).origin === target.origin;
          } catch {
            return false;
          }
        });
        if (allowed) return returnUrl;
      }
    } catch {
      // not an absolute URL either — fall through
    }
  }
  return fallback();
}

/** Schemes a browser can run script from. */
const SCRIPT_SCHEMES = new Set(['javascript:', 'data:', 'vbscript:', 'blob:']);

/**
 * Where to go with the server's answer to a DENIED consent, and only with that: "/", or the client's redirect_uri,
 * which the server sends only when the client registered it. Such a client need not have a home URL, and may be on
 * loopback or a custom scheme, so the registered apps are not asked. Script schemes and a value that does not parse
 * go to "/". The URL parser reads a scheme as a browser does, whatever its case and whatever spaces or control
 * characters lead it or split it.
 */
export function denialRedirect(redirect: string): string {
  if (isSameOriginPath(redirect)) return redirect;
  try {
    return SCRIPT_SCHEMES.has(new URL(redirect).protocol) ? '/' : redirect;
  } catch {
    return '/';
  }
}
