import type { JWTPayload } from 'jose';

// What a session keeps of an id_token. Shared by the login handshake and the refresh path: a session's claims are
// re-read from every refreshed id_token, so a role granted after login reaches the session at the next refresh.
// Mirrors `BffClaims` in the .NET package.

const PROTOCOL_CLAIMS = new Set([
  'iss', 'aud', 'exp', 'iat', 'nbf', 'nonce', 'at_hash', 'c_hash', 's_hash',
  'azp', 'jti', 'sid', 'auth_time', 'acr', 'amr', 'typ',
]);

const text = (value: unknown): string => {
  if (value === null) return '';
  return typeof value === 'object' ? JSON.stringify(value) : String(value);
};

export function extractClaims(payload: JWTPayload): Record<string, string> {
  const claims: Record<string, string> = {};
  for (const [k, v] of Object.entries(payload)) {
    if (PROTOCOL_CLAIMS.has(k)) continue;
    // Array claims (roles, groups) are space-joined, so the SPA sees the full set.
    if (!Array.isArray(v)) claims[k] = text(v);
    else if (v.length > 0) claims[k] = v.map(text).join(' ');
  }
  return claims;
}
