import { refreshText, remainingPercent, remainingTone, spendText, windowLabel, type ProviderQuota, type RemainingTone } from '../providerQuota'

const SIZE = 28
const RADIUS = 11
const CIRCUMFERENCE = 2 * Math.PI * RADIUS

/** A ring whose arc is the share left: green, amber or red. */
export function QuotaRing({ remaining, tone, label }: { remaining: number | null; tone: RemainingTone; label: string }) {
  const arc = ((remaining ?? 0) / 100) * CIRCUMFERENCE
  return (
    <svg className={`quota-ring quota-ring--${tone}`} width={SIZE} height={SIZE} viewBox={`0 0 ${SIZE} ${SIZE}`}
      role="img" aria-label={label}>
      <circle className="quota-ring-track" cx={SIZE / 2} cy={SIZE / 2} r={RADIUS} fill="none" strokeWidth={3} />
      <circle className="quota-ring-arc" cx={SIZE / 2} cy={SIZE / 2} r={RADIUS} fill="none" strokeWidth={3}
        strokeLinecap="round" strokeDasharray={`${arc.toFixed(2)} ${CIRCUMFERENCE.toFixed(2)}`}
        transform={`rotate(-90 ${SIZE / 2} ${SIZE / 2})`} />
    </svg>
  )
}

/**
 * Each limit window of a provider's snapshot (#728): what is left and when it refreshes, with a
 * ring. Shared by the Agents summary cards and the Credentials AI Providers cards.
 */
export default function QuotaWindowRows({ quota, now }: { quota: ProviderQuota; now: number }) {
  return (
    <ul className="quota-rows">
      {quota.windows.map(w => {
        const remaining = remainingPercent(w.usedPercent)
        const label = `${windowLabel(w.kind, w.unit)} remaining`
        const refresh = refreshText(w.resetsAt, now)
        const spend = spendText(w)
        return (
          <li className="quota-row" key={w.kind}>
            <span className="quota-row-label">
              <span>{label}</span>
              {spend && <span className="quota-row-refresh">{spend}</span>}
              {refresh && <span className="quota-row-refresh">{refresh}</span>}
            </span>
            <span className="quota-row-value">
              <span className="quota-row-percent">{remaining === null ? '–' : `${remaining}%`}</span>
              <QuotaRing remaining={remaining} tone={remainingTone(remaining, quota.status)}
                label={remaining === null ? `${label}: unknown` : `${label}: ${remaining}%`} />
            </span>
          </li>
        )
      })}
    </ul>
  )
}
