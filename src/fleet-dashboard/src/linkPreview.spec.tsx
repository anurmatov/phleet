// @vitest-environment jsdom
import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import ChatLinkPreview, { firstPreviewUrl } from './components/ChatLinkPreview'

const container = document.createElement('div')
let root: ReturnType<typeof createRoot>

beforeEach(() => {
  vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true)
  document.body.append(container)
  root = createRoot(container)
})

afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  vi.unstubAllGlobals()
})

it('takes the first HTTP link outside fenced and inline code', () => {
  expect(firstPreviewUrl([
    '````sh', 'https://example.test/four', '```', 'https://example.test/still-code', '````',
    '~~~text', 'https://example.test/tilde', '~~~',
    'Try ``https://example.test/inline`` then (https://example.test/first). https://example.test/second',
  ].join('\n'))).toBe('https://example.test/first')
  expect(firstPreviewUrl('`https://example.test/inline`')).toBeNull()
  expect(firstPreviewUrl('[link](https://example.test/markdown)')).toBe('https://example.test/markdown')
})

it('waits for visibility, deduplicates in-flight requests and renders safe cards', async () => {
  const callbacks: (() => void)[] = []
  vi.stubGlobal('IntersectionObserver', class {
    constructor(callback: (entries: { isIntersecting: boolean }[]) => void) {
      callbacks.push(() => callback([{ isIntersecting: true }]))
    }
    observe() {}
    disconnect() {}
  })
  const fetchPreview = vi.fn(async () => Response.json({
    title: 'Example title', description: 'Example description', siteName: 'Example site',
    imageUrl: 'https://example.test/thumb.png',
  }))
  vi.stubGlobal('fetch', fetchPreview)
  const url = 'https://example.test/card'
  await act(async () => root.render(<>
    <div>{url}<ChatLinkPreview text={url} /></div>
    <div>{url}<ChatLinkPreview text={url + '#part'} /></div>
  </>))
  expect(fetchPreview).not.toHaveBeenCalled()
  expect(container.textContent).toBe(url + url)
  await act(async () => callbacks.forEach(show => show()))
  expect(fetchPreview).toHaveBeenCalledExactlyOnceWith(
    '/v1/link-preview?url=https%3A%2F%2Fexample.test%2Fcard', { credentials: 'same-origin' },
  )
  const cards = container.querySelectorAll('a')
  expect(cards).toHaveLength(2)
  expect(cards[0].textContent).toBe('Example siteExample titleExample description')
  expect(cards[0].href).toBe(url)
  expect(cards[0].target).toBe('_blank')
  expect(cards[0].rel).toBe('noopener noreferrer')
  expect(cards[0].querySelector('img')?.getAttribute('referrerpolicy')).toBe('no-referrer')
})

it.each(['empty', 'failed'])('leaves no card or placeholder when %s', async kind => {
  const fetchPreview = vi.fn(async () => {
    if (kind === 'failed') throw new Error('unavailable')
    return new Response(null, { status: 204 })
  })
  vi.stubGlobal('fetch', fetchPreview)
  const text = `https://example.test/${kind}`
  await act(async () => root.render(<div>{text}<ChatLinkPreview text={text} /></div>))
  expect(fetchPreview).toHaveBeenCalledTimes(1)
  expect(container.innerHTML).toBe(`<div>${text}</div>`)
})
