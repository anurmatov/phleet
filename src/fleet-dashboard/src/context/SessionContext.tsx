import { createContext, useContext } from 'react'
import type { ActiveSession } from '../session'

export interface SessionContextValue {
  session: ActiveSession
  signOut: () => Promise<boolean>
}

const defaultValue: SessionContextValue = {
  session: { status: 'open' },
  signOut: async () => true,
}

export const SessionContext = createContext<SessionContextValue>(defaultValue)

export function useSession(): SessionContextValue {
  return useContext(SessionContext)
}
