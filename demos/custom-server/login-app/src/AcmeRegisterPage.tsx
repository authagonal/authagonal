import { useState, type FormEvent } from 'react';
import { Alert, RegisterPage } from '@authagonal/login';

// The base package's register page, plus what Acme asks on top of it: nobody registers without accepting its terms.
export default function AcmeRegisterPage() {
  const [agreed, setAgreed] = useState(false);
  const [refused, setRefused] = useState(false);

  // Capture phase, so this runs before the package form's own submit handler and can keep it from running.
  function requireConsent(e: FormEvent) {
    if (agreed) return;
    e.preventDefault();
    e.stopPropagation();
    setRefused(true);
  }

  return (
    <div onSubmitCapture={requireConsent}>
      <label htmlFor="terms" className="flex items-start gap-2 text-[13px] text-gray-600 cursor-pointer mb-4">
        <input
          id="terms"
          type="checkbox"
          checked={agreed}
          onChange={(e) => setAgreed(e.target.checked)}
          className="shrink-0 mt-0.5 accent-primary"
        />
        <span>
          I agree to the Acme Corp{' '}
          <a href="https://acme.example.com/terms" target="_blank" rel="noopener noreferrer" className="text-primary hover:underline">
            Terms of Service
          </a>{' '}
          and{' '}
          <a href="https://acme.example.com/privacy" target="_blank" rel="noopener noreferrer" className="text-primary hover:underline">
            Privacy Policy
          </a>
        </span>
      </label>
      {refused && !agreed && (
        <div className="mb-4">
          <Alert variant="error">You must agree to the Terms of Service to continue.</Alert>
        </div>
      )}

      <RegisterPage />
    </div>
  );
}
