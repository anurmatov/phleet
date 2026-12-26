import { useEffect, useMemo, useRef, useState } from 'react'
import { fromMarkdown } from 'mdast-util-from-markdown'
import { gfmFromMarkdown } from 'mdast-util-gfm'
import { gfm } from 'micromark-extension-gfm'

type MarkdownNode = {
  type: string
  url?: string
  children?: readonly MarkdownNode[]
}

function webUrl(raw: string | undefined): URL | null {
  try {
    const url = new URL(raw ?? '')
    return ['http:', 'https:'].includes(url.protocol) && !url.username && !url.password ? url : null
  } catch {
    return null
  }
}

function firstLink(node: MarkdownNode): string | null {
  if (node.type === 'link') return webUrl(node.url)?.href ?? null
  for (const child of node.children ?? []) {
    const url = firstLink(child)
    if (url) return url
  }
  return null
}

export function firstPreviewUrl(text: string): string | null {
  if (!/https?:\/\//i.test(text)) return null
  // Markdown's link nodes include bare GFM URLs but never fenced or inline code.
  return firstLink(fromMarkdown(text, { extensions: [gfm()], mdastExtensions: [gfmFromMarkdown()] }))
}

type Preview = { siteName?: string; title?: string; description?: string; imageUrl?: string }
const previews = new Map<string, Promise<Preview | null>>()

function getPreview(href: string): Promise<Preview | null> {
  const key = href.split('#', 1)[0]
  const cached = previews.get(key)
  if (cached) return cached
  // This optional read must not trigger the global sign-out or error UI.
  const request = fetch(`/v1/link-preview?url=${encodeURIComponent(key)}`, { credentials: 'same-origin' })
    .then(async response => {
      if (response.status !== 200) return null
      const data = await response.json() as Preview | null
      return data && [data.title, data.description, data.siteName, data.imageUrl]
        .some(value => typeof value === 'string' && value.trim()) ? data : null
    })
    .catch(() => null)
  previews.set(key, request)
  return request
}

/** Render as the last child of a message bubble. */
export default function ChatLinkPreview({ text }: { text: string }) {
  const url = useMemo(() => firstPreviewUrl(text), [text])
  const marker = useRef<HTMLSpanElement>(null)
  const [result, setResult] = useState<{ url: string; preview: Preview | null }>()
  useEffect(() => {
    const bubble = marker.current?.parentElement
    if (!url || !bubble) return
    let live = true
    const load = () => {
      void getPreview(url).then(preview => {
        if (live) setResult({ url, preview })
      })
    }
    const observer = typeof IntersectionObserver === 'undefined' ? null : new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting)) {
        observer?.disconnect()
        load()
      }
    })
    if (observer) observer.observe(bubble)
    else load()
    return () => { live = false; observer?.disconnect() }
  }, [url])

  if (!url) return null
  const preview = result?.url === url ? result.preview : undefined
  if (!preview) return preview === null ? null : <span ref={marker} hidden />
  const image = webUrl(preview.imageUrl)
  return (
    <a className="chat-link-preview" href={url} target="_blank" rel="noopener noreferrer">
      <span className="chat-link-preview-copy">
        <small>{preview.siteName || new URL(url).hostname}</small>
        {preview.title && <strong>{preview.title}</strong>}
        {preview.description && <span>{preview.description}</span>}
      </span>
      {image?.protocol === 'https:' &&
        <img src={image.href} alt="" width={48} height={48} loading="lazy" referrerPolicy="no-referrer" />}
    </a>
  )
}
