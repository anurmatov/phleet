import { useId } from 'react'

/**
 * The phleet mark on its mint badge: three agents flowing into one lead. Decorative, so hidden
 * from assistive technology; the `phleet` text beside it carries the name. Sized by CSS
 * (`.brand-mark` and its contexts); `size` is the fallback before styles apply.
 */
export default function BrandMark({ size = 22 }: { size?: number }) {
  // One gradient per instance: two badges on a page must not share an id.
  const gradient = `brand-badge-${useId().replace(/:/g, '')}`
  return (
    <svg className="brand-mark" width={size} height={size} viewBox="0 0 64 64" aria-hidden="true" focusable="false">
      <defs>
        <linearGradient id={gradient} x1="0" y1="0" x2="0" y2="1">
          <stop offset="0" stopColor="#3ecf8e" />
          <stop offset="1" stopColor="#28b878" />
        </linearGradient>
      </defs>
      <rect width="64" height="64" rx="15" fill={`url(#${gradient})`} />
      <g transform="translate(32 32) scale(.78) translate(-31.75 -32)" fill="#06281a">
        <path d="M10 14C23 14 23 28 36 28M10 50C23 50 23 36 36 36M10 32H36" fill="none" stroke="#06281a" strokeWidth={4} />
        <path d="M34 32H54" fill="none" stroke="#06281a" strokeWidth={12} strokeLinecap="round" />
        <circle cx="10" cy="14" r="6.5" />
        <circle cx="10" cy="32" r="6.5" />
        <circle cx="10" cy="50" r="6.5" />
      </g>
    </svg>
  )
}
