import { test } from 'node:test'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'
import React, { type ReactElement } from 'react'
import { createServer } from 'vite'
import {
  PHLEET_CONSOLE_APP_STORE_URL,
  copyPhoneSetupCode,
  emptyPhoneSetupForm, normalizeOrigin, phoneSetupCode, phoneSetupFormProblem, phoneSetupProblemMessage,
  type PhoneSetupForm, type PhoneSetupProblem,
} from './phoneSetup.ts'
import qrcode from 'qrcode-generator'
import { QR_MAX_BYTES, qrMatrix } from './qrMatrix.ts'

const form = (over: Partial<PhoneSetupForm> = {}): PhoneSetupForm => ({
  origin: 'https://fleet.example.test', deviceName: '',
  accessClientId: '', accessClientSecret: '', ...over,
})

const codeOf = (f: PhoneSetupForm, token = 'synthetic-enrollment-code') => {
  const result = phoneSetupCode(f, token)
  assert.ok('code' in result, `expected a code, got ${JSON.stringify(result)}`)
  return result.code
}

const problemOf = (f: PhoneSetupForm, token = 'synthetic-enrollment-code') => {
  const result = phoneSetupCode(f, token)
  assert.ok('problem' in result, 'expected a problem')
  return result.problem
}

test('the form starts from the address this page was opened at', () => {
  assert.deepEqual(emptyPhoneSetupForm('https://fleet.example.test'), form())
  assert.deepEqual(emptyPhoneSetupForm('HTTPS://fleet.example.test'), form({ origin: 'HTTPS://fleet.example.test' }))
})

test('the form starts blank when the page is opened over plain HTTP', () => {
  assert.deepEqual(emptyPhoneSetupForm('http://localhost:3700'), form({ origin: '' }))
  assert.equal(emptyPhoneSetupForm('').origin, '')
})

test('a full code carries the kind, the version and every part, in a fixed order', () => {
  const code = codeOf(form({ accessClientId: ' client-id ', accessClientSecret: ' client-secret ' }), ' synthetic-enrollment-code ')
  assert.equal(code,
    '{"phleet":"setup","v":2,"origin":"https://fleet.example.test",' +
    '"accessClientId":"client-id","accessClientSecret":"client-secret","enrollmentCode":"synthetic-enrollment-code"}')
})

test('a part that is not given is left out, never sent empty', () => {
  const code = JSON.parse(codeOf(form()))
  assert.deepEqual(Object.keys(code), ['phleet', 'v', 'origin', 'enrollmentCode'])
})

test('the device name is for the orchestrator, and is not drawn into the code', () => {
  const code = codeOf(form({ deviceName: 'Pocket phone' }))
  assert.ok(!code.includes('Pocket phone'))
})

test('half a service token is refused', () => {
  assert.equal(problemOf(form({ accessClientId: 'client-id' })), 'service_token_incomplete')
  assert.equal(problemOf(form({ accessClientSecret: 'client-secret' })), 'service_token_incomplete')
})

test('a code is never drawn without an enrollment code in it', () => {
  assert.equal(problemOf(form(), '   '), 'enrollment_code_missing')
  assert.equal(problemOf(form(), ''), 'enrollment_code_missing')
})

test('a form that cannot make a code is found out before an enrollment code is asked for', () => {
  assert.equal(phoneSetupFormProblem(form()), null)
  assert.equal(phoneSetupFormProblem(form({ origin: 'http://fleet.example.test' })), 'origin_insecure')
  assert.equal(phoneSetupFormProblem(form({ accessClientId: 'client-id' })), 'service_token_incomplete')
})

test('an address is normalised to what the app stores', () => {
  assert.deepEqual(normalizeOrigin('  fleet.example.test  '), { origin: 'https://fleet.example.test' })
  assert.deepEqual(normalizeOrigin('https://fleet.example.test/'), { origin: 'https://fleet.example.test' })
  assert.deepEqual(normalizeOrigin('https://fleet.example.test:8443/console/'), { origin: 'https://fleet.example.test:8443/console' })
})

test('an insecure address is refused, not upgraded', () => {
  assert.deepEqual(normalizeOrigin('http://fleet.example.test'), { problem: 'origin_insecure' })
  assert.deepEqual(normalizeOrigin('http://localhost:3700'), { problem: 'origin_insecure' })
})

test('other address problems are named', () => {
  assert.deepEqual(normalizeOrigin('   '), { problem: 'origin_empty' })
  assert.deepEqual(normalizeOrigin('https://user:secret@fleet.example.test'), { problem: 'origin_userinfo' })
  assert.deepEqual(normalizeOrigin('https://'), { problem: 'origin_invalid' })
})

test('every problem has its own words', () => {
  const problems: PhoneSetupProblem[] = [
    'origin_empty', 'origin_invalid', 'origin_insecure', 'origin_userinfo',
    'service_token_incomplete', 'enrollment_code_missing', 'code_too_long',
  ]
  const messages = problems.map(phoneSetupProblemMessage)
  assert.equal(new Set(messages).size, problems.length)
  assert.ok(messages.every(m => m.length > 0))
})

test('a QR matrix is square, has the three finder patterns, and is the same for the same text', () => {
  const text = codeOf(form({ accessClientId: 'client-id', accessClientSecret: 'client-secret' }))
  const matrix = qrMatrix(text)
  const size = matrix.length

  assert.ok(size >= 21, 'a QR code is at least 21 modules wide')
  assert.equal((size - 17) % 4, 0, 'a QR code is 17 + 4n modules wide')
  assert.ok(matrix.every(row => row.length === size))

  // The outer ring of each finder pattern is dark: top-left, top-right, bottom-left.
  for (const [row, column] of [[0, 0], [0, size - 7], [size - 7, 0]]) {
    for (let i = 0; i < 7; i++) {
      assert.ok(matrix[row][column + i], 'finder top edge')
      assert.ok(matrix[row + 6][column + i], 'finder bottom edge')
      assert.ok(matrix[row + i][column], 'finder left edge')
      assert.ok(matrix[row + i][column + 6], 'finder right edge')
    }
  }
  // And the bottom-right corner has none, which is what tells a reader which way up it is.
  assert.ok(!matrix.slice(size - 7).every(row => row.slice(size - 7).every(Boolean)))

  assert.deepEqual(qrMatrix(text), matrix)
})

test('a longer code makes a larger matrix rather than failing', () => {
  const short = qrMatrix(codeOf(form()))
  const long = qrMatrix(codeOf(form({ accessClientId: 'c'.repeat(64), accessClientSecret: 's'.repeat(96) }), 't'.repeat(96)))
  assert.ok(long.length > short.length)
})

test('a credential outside ASCII reaches the phone exactly, in a code that is plain ASCII', () => {
  const secret = 'секрет-ünïcödé-\u{1F511}'
  const code = codeOf(form({ accessClientId: 'клиент', accessClientSecret: secret }), 'тест')

  // Plain ASCII is the same bytes whichever character set a scanner assumes.
  assert.ok([...code].every(c => c.charCodeAt(0) < 0x80), 'every character of the code is ASCII')
  const parsed = JSON.parse(code)
  assert.equal(parsed.enrollmentCode, 'тест')
  assert.equal(parsed.accessClientId, 'клиент')
  assert.equal(parsed.accessClientSecret, secret)
})

test('different credentials never draw the same QR code', () => {
  // Every character of 'тест' has the same low byte as the matching one of 'B5AB'. Written as
  // low bytes, the two tokens drew identical codes.
  assert.notDeepEqual(qrMatrix(codeOf(form(), 'тест')), qrMatrix(codeOf(form(), 'B5AB')))
  assert.notDeepEqual(qrMatrix('тест'), qrMatrix('B5AB'))
})

test('the QR code carries the UTF-8 bytes of its text', () => {
  // 'é' is C3 A9 in UTF-8. Handed straight to the library, the two characters whose low bytes
  // those are draw the code with exactly those bytes. This checks the bytes written, not a scan.
  const direct = qrcode(0, 'M')
  direct.addData('\u00c3\u00a9', 'Byte')
  direct.make()
  const size = direct.getModuleCount()
  const bytes = Array.from({ length: size }, (_, row) =>
    Array.from({ length: size }, (_, column) => direct.isDark(row, column)))
  assert.deepEqual(qrMatrix('é'), bytes)
})

test('a code too long for one QR code is a problem with the form, not a failure to draw', () => {
  for (const length of [4_000, 10_000]) {
    assert.equal(problemOf(form({ accessClientId: 'client-id', accessClientSecret: 's'.repeat(length) })), 'code_too_long')
  }
  // Escaped characters count at their escaped length, which is what the code carries.
  assert.equal(problemOf(form(), 'т'.repeat(QR_MAX_BYTES / 6 + 1)), 'code_too_long')
})

test('the longest code accepted can be drawn, and one byte more is refused', () => {
  const base = codeOf(form({ accessClientId: 'client-id', accessClientSecret: 's' }))
  const longest = 's'.repeat(1 + QR_MAX_BYTES - base.length)
  const code = codeOf(form({ accessClientId: 'client-id', accessClientSecret: longest }))

  assert.equal(code.length, QR_MAX_BYTES)
  assert.equal(qrMatrix(code).length, 177, 'version 40, the largest QR code')
  assert.equal(problemOf(form({ accessClientId: 'client-id', accessClientSecret: `${longest}s` })), 'code_too_long')
})

test('copying puts exactly the code that was drawn on the clipboard', async () => {
  const written: string[] = []
  const code = codeOf(form())

  const copied = await copyPhoneSetupCode(code, { writeText: async text => { written.push(text) } })

  assert.equal(copied, true)
  assert.deepEqual(written, [code])
})

test('a browser with no clipboard, or one that refuses, is answered with false and not thrown', async () => {
  const code = codeOf(form())

  assert.equal(await copyPhoneSetupCode(code, undefined), false)
  assert.equal(await copyPhoneSetupCode(code, null), false)
  assert.equal(
    await copyPhoneSetupCode(code, { writeText: async () => { throw new Error('denied') } }),
    false,
  )
})

test('nothing is copied when there is no code on screen', async () => {
  const written: string[] = []

  assert.equal(await copyPhoneSetupCode('', { writeText: async text => { written.push(text) } }), false)
  assert.deepEqual(written, [])
})

test('DevicesSection and UsersView iOS setup sheets show the App Store link and private remote-access hint', async () => {
  assert.equal(PHLEET_CONSOLE_APP_STORE_URL, 'https://apps.apple.com/app/phleet-console/id6812988884')

  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    configFile: false,
    server: { middlewareMode: true, hmr: false, watch: null },
    appType: 'custom',
  })

  const origWindow = globalThis.window
  const origDocument = globalThis.document
  const origFetch = globalThis.fetch

  Object.defineProperty(globalThis, 'window', {
    value: { location: { origin: 'https://fleet.example', protocol: 'https:' }, setTimeout, clearTimeout, addEventListener: () => {}, removeEventListener: () => {} },
    configurable: true,
  })
  Object.defineProperty(globalThis, 'document', {
    value: { visibilityState: 'visible', addEventListener: () => {}, removeEventListener: () => {} },
    configurable: true,
  })
  globalThis.fetch = (async (input: string | URL | Request) => {
    const url = String(input)
    if (url === '/api/auth/devices') return new Response(JSON.stringify({ devices: [] }), { status: 200 })
    if (url === '/api/auth/users') {
      return new Response(JSON.stringify({
        users: [{ userId: 'u_m1', displayName: 'Member One', role: 'member', createdAt: '2026-01-01T00:00:00Z', revokedAt: null, allowedAgents: ['agent1'], activeDeviceCount: 0 }],
      }), { status: 200 })
    }
    if (url === '/api/chat/agents') return new Response(JSON.stringify({ available: true, agents: [] }), { status: 200 })
    return new Response(null, { status: 404 })
  }) as typeof fetch

  function mount<P>(component: (props: P) => ReactElement) {
    const slots: unknown[] = []
    const effects: (() => void | (() => void))[] = []
    const cleanups: (() => void)[] = []
    const render = (props: P): ReactElement => {
      const internals = (React as unknown as { __SECRET_INTERNALS_DO_NOT_USE_OR_YOU_WILL_BE_FIRED: { ReactCurrentDispatcher: { current: unknown } } })
        .__SECRET_INTERNALS_DO_NOT_USE_OR_YOU_WILL_BE_FIRED.ReactCurrentDispatcher
      const previous = internals.current
      let cursor = 0
      internals.current = {
        useState: (initial: unknown) => {
          const i = cursor++
          if (!(i in slots)) slots[i] = typeof initial === 'function' ? initial() : initial
          return [slots[i], (next: unknown) => { slots[i] = typeof next === 'function' ? next(slots[i]) : next }]
        },
        useRef: (initial: unknown) => {
          const i = cursor++
          if (!(i in slots)) slots[i] = { current: initial }
          return slots[i]
        },
        useCallback: (fn: unknown) => { cursor++; return fn },
        useMemo: (fn: () => unknown) => { cursor++; return fn() },
        useEffect: (effect: () => void | (() => void), deps: unknown[]) => {
          const i = cursor++
          const prev = slots[i] as unknown[] | undefined
          const changed = !prev || !deps || deps.length !== prev.length || deps.some((d, idx) => !Object.is(d, prev[idx]))
          if (changed) { slots[i] = deps; effects.push(effect) }
        },
      }
      try { return component(props) } finally { internals.current = previous }
    }
    return {
      render,
      flush: () => {
        for (const effect of effects.splice(0)) {
          const cleanup = effect()
          if (typeof cleanup === 'function') cleanups.push(cleanup)
        }
      },
      unmount: () => { for (const cleanup of cleanups.splice(0)) cleanup() },
    }
  }

  type El = ReactElement<{ children?: unknown; onClick?: () => void; href?: string; target?: string; rel?: string; placeholder?: string; value?: string; id?: string }>
  const walked = (n: unknown): n is El => React.isValidElement(n) && (typeof n.type === 'string' || n.type === React.Fragment)
  const elements = (n: unknown): El[] => Array.isArray(n) ? n.flatMap(elements) : walked(n) ? [n, ...elements(n.props.children)] : []
  const textOf = (n: unknown): string => Array.isArray(n) ? n.map(textOf).join('') : typeof n === 'string' || typeof n === 'number' ? String(n) : walked(n) ? textOf(n.props.children) : ''
  const deepElements = (n: unknown): ReactElement[] => Array.isArray(n) ? n.flatMap(deepElements) : React.isValidElement(n) ? [n, ...deepElements((n as ReactElement<{ children?: unknown }>).props.children)] : []
  const tick = () => new Promise<void>(resolve => setTimeout(resolve, 10))

  function assertHintAndLink(tree: ReactElement, label: string) {
    const link = elements(tree).find(e => e.type === 'a' && e.props.href === PHLEET_CONSOLE_APP_STORE_URL)
    assert.ok(link, `${label} missing App Store link`)
    assert.equal(link.props.target, '_blank', `${label} App Store link should open in a new tab`)
    assert.equal(link.props.rel, 'noopener noreferrer', `${label} App Store link should set rel="noopener noreferrer"`)
    const text = textOf(tree)
    assert.match(text, /Tailscale/i, `${label} missing Tailscale hint`)
    assert.match(text, /Cloudflare Tunnel/i, `${label} missing Cloudflare Tunnel hint`)
    assert.match(text, /no open router ports/i, `${label} missing router ports hint`)
  }

  function assertAddressPlaceholder(tree: ReactElement, label: string) {
    const input = elements(tree).find(e => e.type === 'input' && e.props.id === 'phone-setup-origin')
    assert.ok(input, `${label} missing address input`)
    assert.equal(input.props.placeholder, 'https://your-host.ts.net', `${label} address placeholder`)
    return input
  }

  try {
    const { default: DevicesSection } = await server.ssrLoadModule('/src/components/DevicesSection.tsx')
    const devicesView = mount(DevicesSection)
    let tree = devicesView.render({})
    devicesView.flush()
    const connectBtn = elements(tree).find(e => e.type === 'button' && /Connect a phone/.test(textOf(e)))
    assert.ok(connectBtn, 'expected Connect a phone button')
    connectBtn.props.onClick?.()
    tree = devicesView.render({})
    assertHintAndLink(tree, 'DevicesSection')
    assertAddressPlaceholder(tree, 'DevicesSection')
    assert.ok(!textOf(tree).includes('tailscale serve --bg 3700'), 'HTTPS page should not show the Tailscale command')
    devicesView.unmount()

    // Opened over plain HTTP: the address starts blank, with a one-line Tailscale HTTPS hint.
    Object.defineProperty(globalThis, 'window', {
      value: { location: { origin: 'http://localhost:3700', protocol: 'http:' }, setTimeout, clearTimeout, addEventListener: () => {}, removeEventListener: () => {} },
      configurable: true,
    })
    const httpView = mount(DevicesSection)
    tree = httpView.render({})
    httpView.flush()
    const httpConnectBtn = elements(tree).find(e => e.type === 'button' && /Connect a phone/.test(textOf(e)))
    assert.ok(httpConnectBtn, 'expected Connect a phone button')
    httpConnectBtn.props.onClick?.()
    tree = httpView.render({})
    assertHintAndLink(tree, 'DevicesSection (HTTP)')
    const httpInput = assertAddressPlaceholder(tree, 'DevicesSection (HTTP)')
    assert.equal(httpInput.props.value, '', 'plain HTTP page should leave the address blank')
    assert.match(textOf(tree), /tailscale serve --bg 3700/, 'missing Tailscale HTTPS command')
    const copyButton = deepElements(tree).find(e => typeof e.type === 'function' && (e.props as { text?: string }).text === 'tailscale serve --bg 3700')
    assert.ok(copyButton, 'missing copy button for the Tailscale command')
    httpView.unmount()

    Object.defineProperty(globalThis, 'window', {
      value: { location: { origin: 'https://fleet.example', protocol: 'https:' }, setTimeout, clearTimeout, addEventListener: () => {}, removeEventListener: () => {} },
      configurable: true,
    })

    const { default: UsersView } = await server.ssrLoadModule('/src/components/UsersView.tsx')
    const usersView = mount(UsersView)
    usersView.render({})
    usersView.flush()
    await tick()
    tree = usersView.render({})
    const iosBtn = elements(tree).find(e => e.type === 'button' && textOf(e) === 'iOS setup')
    assert.ok(iosBtn, 'expected iOS setup button')
    iosBtn.props.onClick?.()
    tree = usersView.render({})
    assertHintAndLink(tree, 'UsersView')
    usersView.unmount()
  } finally {
    globalThis.fetch = origFetch
    Object.defineProperty(globalThis, 'window', { value: origWindow, configurable: true })
    Object.defineProperty(globalThis, 'document', { value: origDocument, configurable: true })
    await server.close()
  }
})
