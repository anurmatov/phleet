/** A direct thread has no roster. A people-only room has nobody to mention. */
export function chatStarters(agents?: readonly string[]): string[] {
  if (!agents) return [
    'Help me plan my next task.',
    'Summarize where things stand.',
    'Draft a launch checklist.',
  ]
  if (!agents.length) return []
  const [first, second = first] = agents
  return [
    `@${first} suggest a plan for the team.`,
    `@${second} flag any blockers.`,
    `@${agents.length > 1 ? 'all' : first} share a quick status update.`,
  ]
}
