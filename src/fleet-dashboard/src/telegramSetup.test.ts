import assert from 'node:assert/strict'
import test from 'node:test'
import { coCtoTelegramOffer, coCtoTelegramPatch, findCoCto } from './telegramSetup.ts'

const wired = { envRefs: ['UNRELATED', 'TELEGRAM_OTHER_BOT_TOKEN'], telegramUsers: [123], telegramGroups: [-456] }

test('only a co-cto is eligible for optional Telegram wiring', () => {
  const other = { agentName: 'agent1', role: 'dev' }
  const coordinator = { agentName: 'agent2', role: 'co-cto' }
  assert.equal(findCoCto([other], null), undefined)
  assert.equal(findCoCto([other, coordinator], 'agent1'), undefined)
  assert.equal(findCoCto([other, coordinator], null), 'agent2')
  assert.equal(findCoCto([other, coordinator, { ...coordinator, agentName: 'agent3' }], 'agent2'), 'agent2')
})

test('opt-in defaults on only when the co-cto has no bot ref', () => {
  assert.deepEqual(coCtoTelegramOffer({ ...wired, envRefs: ['UNRELATED'] }, '123', '-456'), { show: true, checked: true })
  assert.deepEqual(coCtoTelegramOffer(wired, '123', '-456'), { show: false, checked: false })
  assert.deepEqual(coCtoTelegramOffer(wired, '123', '-789'), { show: true, checked: false })
})

test('wiring adds the CTO ref and missing IDs without removing existing configuration', () => {
  assert.deepEqual(coCtoTelegramPatch(wired, '321', '-456'), {
    envRefs: ['UNRELATED', 'TELEGRAM_OTHER_BOT_TOKEN', 'TELEGRAM_CTO_BOT_TOKEN'],
    telegramUsers: [123, 321],
  })
  assert.deepEqual(coCtoTelegramPatch({ ...wired, envRefs: ['TELEGRAM_CTO_BOT_TOKEN'] }, '', '-789'), {
    telegramGroups: [-456, -789],
  })
})
