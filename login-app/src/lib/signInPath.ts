/**
 * A login-app path with the sign-in it belongs to kept on its address: `returnUrl` and `continue_client`,
 * each encoded and only when there is one.
 *
 * The server picks a page's branding from what its address names, so a link that drops these leads to a
 * page that, reopened from that address, no longer looks like the app the person was signing in to. Nothing
 * here follows the returnUrl: the page that uses it checks it (lib/returnUrl).
 */
export function signInPath(path: string, returnUrl: string, continueClient: string): string {
  const carried: string[] = [];
  if (returnUrl) carried.push(`returnUrl=${encodeURIComponent(returnUrl)}`);
  if (continueClient) carried.push(`continue_client=${encodeURIComponent(continueClient)}`);
  if (carried.length === 0) return path;
  return `${path}${path.includes('?') ? '&' : '?'}${carried.join('&')}`;
}
