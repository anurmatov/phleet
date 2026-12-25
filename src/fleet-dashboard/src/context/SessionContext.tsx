import { createContext, useContext } from 'react'
import type { ActiveSession } from '../session'

export interface SessionContextValue {
  session: ActiveSession
  signOut: () => Promise<void>
}

const defaultValue: SessionContextValue = {
  session: { status: 'open' },
  signOut: async () => {},
}

export const SessionContext = createContext<SessionContextValue>(defaultValue)

export function useSession(): SessionContextValue {
  return useContext(SessionContext)
}
