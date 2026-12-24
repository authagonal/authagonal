import { describe, expect, it } from 'vitest';
import fr from './fr.json';

describe('the button that ends another session', () => {
  it('does not use the French wording for signing yourself out', () => {
    expect(fr['account.sessionsRevoke']).toBe('Déconnecter');
  });
});
