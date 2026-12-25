/** Drawn as one path of squares on white, with the four-module quiet zone a reader needs. */
export default function QrCode({ matrix, label = 'Setup QR code', sizePx = 320 }: {
  matrix: boolean[][]
  label?: string
  sizePx?: number
}) {
  const quiet = 4
  const size = matrix.length + quiet * 2
  const path = matrix
    .flatMap((row, y) => row.map((dark, x) => (dark ? `M${x + quiet} ${y + quiet}h1v1h-1z` : '')))
    .join('')

  return (
    <svg viewBox={`0 0 ${size} ${size}`} width={sizePx} height={sizePx} role="img" className="phone-setup-code"
      aria-label={label} shapeRendering="crispEdges">
      <rect width={size} height={size} fill="#fff" />
      <path d={path} fill="#000" />
    </svg>
  )
}
