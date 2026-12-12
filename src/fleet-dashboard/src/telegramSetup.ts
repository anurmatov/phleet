export interface RichTelegramStatus {
  configured: boolean
  groupChatEnabled: boolean
  maskedCtoBotToken: string | null
  maskedNotifierBotToken: string | null
  groupChatId: string | null
  userId: string | null
  lastValidatedUtc: string | null
  ctoAgent: string | null
}

interface AgentRole {
  agentName: string
  role: string | null
}

export interface TelegramAgentConfig {
  envRefs: string[]
  telegramUsers: number[]
  telegramGroups: number[]
}

export function findCoCto(agents: AgentRole[], configuredName: string | null) {
  const candidates = agents.filter(agent => agent.role?.toLowerCase() === 'co-cto')
  return configuredName
    ? candidates.find(agent => agent.agentName === configuredName)?.agentName
    : candidates.length === 1 ? candidates[0].agentName : undefined
}

const CTO_TOKEN_REF = 'TELEGRAM_CTO_BOT_TOKEN'

function missingId(ids: number[], id: string | null) {
  const number = Number(id)
  return Number.isSafeInteger(number) && number !== 0 && !ids.includes(number)
}

export function coCtoTelegramOffer(config: TelegramAgentConfig, userId: string | null, groupId: string | null) {
  const hasBot = config.envRefs.some(ref => /^TELEGRAM_.+_BOT_TOKEN$/i.test(ref))
  return {
    show: !hasBot || missingId(config.telegramUsers, userId) || missingId(config.telegramGroups, groupId),
    checked: !hasBot,
  }
}

export function coCtoTelegramPatch(config: TelegramAgentConfig, userId: string, groupId: string) {
  const patch: Partial<TelegramAgentConfig> = {}
  if (!config.envRefs.some(ref => ref.toUpperCase() === CTO_TOKEN_REF))
    patch.envRefs = [...config.envRefs, CTO_TOKEN_REF]
  if (missingId(config.telegramUsers, userId))
    patch.telegramUsers = [...config.telegramUsers, Number(userId)]
  if (missingId(config.telegramGroups, groupId))
    patch.telegramGroups = [...config.telegramGroups, Number(groupId)]
  return patch
}
