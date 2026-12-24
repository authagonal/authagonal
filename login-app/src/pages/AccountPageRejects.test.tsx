import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import '../i18n';

// exportMyData rejects as it does for an unrouted export; requestErasure rejects as api() does for an empty 404.
vi.mock('../api', async (importOriginal) => {
  const real = await importOriginal<typeof import('../api')>();
  return {
    ...real,
    getProfile: vi.fn().mockResolvedValue({ email: 'a@b.c', firstName: 'A', lastName: 'B', locale: 'en' }),
    mfaStatus: vi.fn().mockResolvedValue({ offered: false }),
    getApps: vi.fn().mockResolvedValue([]),
    listSessions: vi.fn().mockResolvedValue({ sessions: [] }),
    exportMyData: vi.fn().mockRejectedValue(new real.ApiRequestError({
      error: 'export_unavailable',
      message: 'The data export endpoint is not available on this deployment.',
    })),
    requestErasure: vi.fn().mockRejectedValue(new real.ApiRequestError({
      error: 'unknown_error', message: 'Request failed with status 404',
    }, 404)),
  };
});
import AccountPage from './AccountPage';

const UNAVAILABLE = /not available|unavailable|not supported|isn't available|does not support|not offered/i;

describe('AccountPage, api functions rejecting', () => {
  it('export_unavailable: visible text says the feature is unavailable', async () => {
    render(<MemoryRouter><AccountPage /></MemoryRouter>);
    fireEvent.click(await screen.findByText('Download my data'));
    await screen.findByText(/Could not export/);
    expect(document.body.textContent).toMatch(UNAVAILABLE);
  });

  it('erasure 404: visible text says the feature is unavailable', async () => {
    render(<MemoryRouter><AccountPage /></MemoryRouter>);
    fireEvent.click(await screen.findByText('Delete my account'));
    fireEvent.click(screen.getAllByText('Delete my account').pop()!);
    await screen.findByText(/Could not schedule/);
    expect(document.body.textContent).toMatch(UNAVAILABLE);
  });
});
