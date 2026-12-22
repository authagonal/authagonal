import { ApiRequestError } from '../api';
import { signInPath } from './signInPath';

/** The `reason` the reset page is sent with, which makes it say why the user is there. */
export const PASSWORD_CHANGE_REASON = 'password_change_required';

/**
 * Where a sign-in step that answered `password_change_required` takes the user: the reset page, with the
 * answer's single-use reset token as the page's `p` (as a forgot-password link carries it) and the reason,
 * and with the sign-in the user was making (`returnUrl`, `continue_client`), as that link carries it too.
 * Returns null for any other error, so an ordinary failure stays on the page it happened on.
 *
 * The server answers this instead of a session, after the password and any MFA step were right, so the
 * user has no session until the reset page has set the new password.
 */
export function passwordChangeResetPath(err: unknown, returnUrl = '', continueClient = ''): string | null {
  if (!(err instanceof ApiRequestError) || err.error !== PASSWORD_CHANGE_REASON || !err.resetToken) return null;
  const params = new URLSearchParams({ p: err.resetToken, reason: PASSWORD_CHANGE_REASON });
  return signInPath(`/reset-password?${params.toString()}`, returnUrl, continueClient);
}
