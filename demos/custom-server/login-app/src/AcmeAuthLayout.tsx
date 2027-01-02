import { Alert, AuthLayout } from '@authagonal/login';
import type { ReactNode } from 'react';

// Wraps the base AuthLayout to say above every page that the demo sends no email, and to add a branded footer
// with legal links.

interface AcmeAuthLayoutProps {
  children: ReactNode;
}

// The notice and the base layout share one screen height, so that the notice adds no scrolling where the screen has
// room for it. On a shorter screen the page scrolls, and it ends with room for the fixed footer.
// [data-auth="page"] is the base layout's own element.
const pageStyles = `
  .acme-page { display: flex; flex-direction: column; min-height: 100vh; background: var(--auth-bg); }
  .acme-page > [data-auth="page"] { flex: 1; min-height: 0; padding-top: 8px; padding-bottom: 44px; }
`;

export default function AcmeAuthLayout({ children }: AcmeAuthLayoutProps) {
  return (
    <div className="acme-page">
      <style>{pageStyles}</style>
      <Alert
        variant="info"
        style={{ alignSelf: 'center', margin: '8px 12px 0', padding: '6px 12px', fontSize: '12px', textAlign: 'center' }}
      >
        This demo prints its emails to the server's console instead of sending them. An @example.com address can sign
        in without confirming.
      </Alert>
      <AuthLayout>{children}</AuthLayout>
      <footer style={{
        position: 'fixed',
        bottom: 0,
        left: 0,
        right: 0,
        textAlign: 'center',
        padding: '12px',
        fontSize: '12px',
        color: '#6b7280',
      }}>
        &copy; {new Date().getFullYear()} Acme Corp &mdash;{' '}
        <a href="https://acme.example.com/terms" style={{ color: '#6b7280' }}>Terms</a>
        {' | '}
        <a href="https://acme.example.com/privacy" style={{ color: '#6b7280' }}>Privacy</a>
      </footer>
    </div>
  );
}
