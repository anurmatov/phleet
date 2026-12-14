import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './index.css'
import App from './App'
import { applyTheme, readTheme } from './theme'
import SignInGate from './components/SignInGate'
import ErrorBoundary from './components/ErrorBoundary'
import SecretIntakePage from './components/SecretIntakePage'
import { INTAKE_PATH, takeIntakeToken } from './secretIntake'

// Before anything is requested: a secret intake link's token leaves the address bar and is kept in
// memory only (#751).
const intakeToken = takeIntakeToken(window.location, window.history)

// Before the first paint, so a chosen theme never flashes the other one.
applyTheme(readTheme(window.localStorage), document.documentElement, window.localStorage)

// Only the intake page offers anything signed out: its Telegram code form (#758). Everything else
// stays behind sign-in.
const onIntake = window.location.pathname === INTAKE_PATH

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <SignInGate signedOut={onIntake ? <SecretIntakePage token={intakeToken} byCode /> : undefined}>
      <ErrorBoundary>
        {onIntake ? <SecretIntakePage token={intakeToken} /> : <App />}
      </ErrorBoundary>
    </SignInGate>
  </StrictMode>,
)
