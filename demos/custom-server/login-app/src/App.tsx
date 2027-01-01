import { BrowserRouter, Routes, Route, Navigate, useLocation } from 'react-router';
import {
  AcceptInvite,
  AgentConsentPage,
  ConsentPage,
  DevicePage,
  ForgotPasswordPage,
  GrantsPage,
  MfaChallengePage,
  MfaSetupPage,
  ResetPasswordPage,
} from '@authagonal/login';
import AcmeAuthLayout from './AcmeAuthLayout';
import AcmeLoginPage from './AcmeLoginPage';
import AcmeRegisterPage from './AcmeRegisterPage';

// Authagonal sends people to the login app under /login (emailed links, OIDC redirects) and the package's pages
// link to each other from there, so the router's basename is /login, as in the package's own App. The invite
// email is the exception: it links to /accept-invite at the host root.
const { pathname, search, hash } = window.location;
const isAcceptInvite = pathname.replace(/\/+$/, '') === '/accept-invite';

// Any other address outside /login (/, /register, a bookmarked /forgot-password) moves under it, query and all,
// before the router mounts: a router with a basename renders nothing for an address outside it.
if (!isAcceptInvite && !/^\/login(\/|$)/i.test(pathname)) {
  window.history.replaceState(null, '', `/login${pathname === '/' ? '' : pathname}${search}${hash}`);
}

// An address with no page goes to sign-in, keeping its query string.
function NotFoundRedirect() {
  const location = useLocation();
  return <Navigate to={{ pathname: '/', search: location.search }} replace />;
}

export default function App() {
  if (isAcceptInvite) {
    return (
      <BrowserRouter>
        <AcmeAuthLayout>
          <AcceptInvite />
        </AcmeAuthLayout>
      </BrowserRouter>
    );
  }

  return (
    <BrowserRouter basename="/login">
      <AcmeAuthLayout>
        <Routes>
          <Route path="/" element={<AcmeLoginPage />} />
          <Route path="/register" element={<AcmeRegisterPage />} />
          <Route path="/forgot-password" element={<ForgotPasswordPage />} />
          <Route path="/reset-password" element={<ResetPasswordPage />} />
          <Route path="/mfa-challenge" element={<MfaChallengePage />} />
          <Route path="/mfa-setup" element={<MfaSetupPage />} />
          <Route path="/consent" element={<ConsentPage />} />
          <Route path="/consent/agents/:clientId" element={<AgentConsentPage />} />
          <Route path="/device" element={<DevicePage />} />
          <Route path="/grants" element={<GrantsPage />} />
          <Route path="*" element={<NotFoundRedirect />} />
        </Routes>
      </AcmeAuthLayout>
    </BrowserRouter>
  );
}
