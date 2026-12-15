import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { loadConfigFromFile } from 'vite'

test('Vite defines the dashboard version from the release tag or package version', async () => {
  const { version }: { version: string } = JSON.parse(readFileSync(new URL('../package.json', import.meta.url), 'utf8'))
  const configFile = fileURLToPath(new URL('../vite.config.ts', import.meta.url))
  const previous = process.env.APP_VERSION
  try {
    for (const [input, expected] of [
      ['v0.2.0-rc.3', '0.2.0-rc.3'],
      ['  V0.2.0-rc.3  ', '0.2.0-rc.3'],
      ['0.2.0-rc.3', '0.2.0-rc.3'],
      ['', version],
      ['  ', version],
      [' v ', version],
      [undefined, version],
    ] as const) {
      if (input === undefined) delete process.env.APP_VERSION
      else process.env.APP_VERSION = input
      const config = await loadConfigFromFile({ command: 'build', mode: 'production' }, configFile)
      assert.equal(config?.config.define?.__APP_VERSION__, JSON.stringify(expected), `APP_VERSION=${JSON.stringify(input)}`)
    }
  } finally {
    if (previous === undefined) delete process.env.APP_VERSION
    else process.env.APP_VERSION = previous
  }
})
