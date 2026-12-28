import { Children, createContext, createElement, isValidElement, useContext, type ComponentProps, type MouseEvent, type ReactNode } from 'react'
import ReactMarkdown, { type Components } from 'react-markdown'
import remarkGfm from 'remark-gfm'
import { messageHash } from '../activeViews'
import CopyButton from './CopyButton'
import MemoryText from './MemoryText'

const PlainText = createContext(false)

function linkify<Tag extends 'p' | 'li' | 'td' | 'th' | 'blockquote' | 'em' | 'strong' | 'code'>(tag: Tag) {
  return function MarkdownElement({ node: _node, children, ...props }: ComponentProps<Tag> & { node?: unknown }) {
    const plain = useContext(PlainText)
    return createElement(tag, props, plain ? children : Children.map(children, child =>
      typeof child === 'string' ? <MemoryText>{child}</MemoryText> : child))
  }
}

/** The browser says nothing when a link is to the address already shown. Say it, so the page goes there again. */
function followAgain(event: MouseEvent<HTMLAnchorElement>) {
  if (event.currentTarget.hash === window.location.hash) window.dispatchEvent(new HashChangeEvent('hashchange'))
}

function MarkdownLink({ href, children, ...props }: ComponentProps<'a'>) {
  if (!href) return <span>{children}</span>
  const message = messageHash(href, globalThis.location?.origin)
  return message
    ? <a {...props} href={message} onClick={followAgain}>{children}</a>
    : <a {...props} href={href} target="_blank" rel="noopener noreferrer">{children}</a>
}

/**
 * Links in agent-written text open in a new tab and give that tab no handle back to this one. Only a
 * link to a chat message of this dashboard (#978) opens here.
 *
 * Images are shown as links, never loaded: an agent's reply or a stored memory can carry any URL,
 * and loading it would tell that server who is reading and when.
 *
 * Raw HTML is escaped as text; the GFM plugin only adds Markdown syntax. The default URL
 * filter strips `javascript:` and other unsafe URLs, leaving only the link text.
 */
const MARKDOWN_COMPONENTS: Components = {
  p: linkify('p'),
  li: linkify('li'),
  table: ({ node: _node, children, ...props }) => (
    <div className="md-table-wrap"><table {...props}>{children}</table></div>
  ),
  td: linkify('td'),
  th: linkify('th'),
  blockquote: linkify('blockquote'),
  em: linkify('em'),
  strong: linkify('strong'),
  code: linkify('code'),
  pre: ({ node: _node, children, ...props }) => (
    <PlainText.Provider value><pre {...props}>{children}</pre></PlainText.Provider>
  ),
  a: ({ node: _node, ...props }) => <PlainText.Provider value><MarkdownLink {...props} /></PlainText.Provider>,
  img: ({ src, alt }) => (src
    ? <a href={src} target="_blank" rel="noopener noreferrer">{alt || 'image'}</a>
    : <>{alt}</>),
}

/** The text inside rendered Markdown: what a person would select and copy. */
function nodeText(node: ReactNode): string {
  if (typeof node === 'string' || typeof node === 'number') return String(node)
  if (Array.isArray(node)) return node.map(nodeText).join('')
  if (isValidElement<{ children?: ReactNode }>(node)) return nodeText(node.props.children)
  return ''
}

/** The same, with a copy button on each block of code. */
const WITH_CODE_COPY: Components = {
  ...MARKDOWN_COMPONENTS,
  pre: ({ node: _node, children, ...props }) => (
    <div className="md-code">
      <CopyButton text={nodeText(children).replace(/\n$/, '')} label="Copy code" className="md-code-copy" />
      <PlainText.Provider value><pre {...props}>{children}</pre></PlainText.Provider>
    </div>
  ),
}

/**
 * Text an agent wrote, as Markdown. The one place this page turns Markdown into elements: chat
 * replies and memory content both go through it, so neither can load what the other refuses to
 * (`agentMarkdown.render.test.ts` fails if another file imports react-markdown).
 */
export default function AgentMarkdown({ text, copyCode = false }: { text: string; copyCode?: boolean }) {
  return (
    <ReactMarkdown remarkPlugins={[remarkGfm]} components={copyCode ? WITH_CODE_COPY : MARKDOWN_COMPONENTS}>
      {text}
    </ReactMarkdown>
  )
}
