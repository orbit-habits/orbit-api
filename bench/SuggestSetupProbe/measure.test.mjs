import assert from 'node:assert/strict'
import { test } from 'node:test'
import { cadence, measure, parseStage } from './measure.mjs'

const flexible = (frequencyUnit, flexibleTarget) =>
  cadence({ frequencyUnit, frequencyQuantity: 1, days: [], isFlexible: true, flexibleTarget })

test('a flexible month or year rate has the same name as the fixed rate', () => {
  assert.equal(flexible('Month', 1), 'monthly')
  assert.equal(flexible('Year', 1), 'yearly')
  assert.equal(flexible('Year', 2), 'half-yearly')
  assert.equal(flexible('Year', 4), 'quarterly')
})

test('a flexible rate with no name keeps its count and period', () => {
  assert.equal(flexible('Month', 2), 'flexible 2 per Month')
})

const titles = [{ title: 'Ler', language: 'en', expect: ['daily'] }]
const answer = { emoji: 'x', frequencyUnit: 'Day', frequencyQuantity: 1, days: [], isFlexible: false,
  flexibleTarget: null, dueTime: null, subHabits: [], checklistItems: [] }

function probe(stage, reply) {
  const bodies = []
  const fetcher = async (url, init) => {
    if (init?.body) bodies.push(JSON.parse(init.body))
    return { ok: true, status: 200, text: async () => JSON.stringify(reply) }
  }
  const run = measure(titles, { token: 't', stage, fetcher, log: () => {}, pause: async () => {} })
  return { run, bodies }
}

test('the schedule stage sends the stage field', async () => {
  const { run, bodies } = probe('schedule', { ...answer, isComplete: false })
  const summary = await run
  assert.equal(bodies[0].stage, 'schedule')
  assert.equal(summary.stage, 'schedule')
})

test('the full stage sends no stage field', async () => {
  const { run, bodies } = probe('full', answer)
  const summary = await run
  assert.equal('stage' in bodies[0], false)
  assert.equal(summary.stage, 'full')
})

test('the schedule stage accepts a complete answer from the cache', async () => {
  await probe('schedule', { ...answer, isComplete: true }).run
})

test('the schedule stage refuses an answer with no boolean isComplete and names the title', async () => {
  await assert.rejects(probe('schedule', answer).run, /"Ler"/)
  await assert.rejects(probe('schedule', { ...answer, isComplete: 'no' }).run, /"Ler"/)
})

test('an unknown stage stops the run before the first request', async () => {
  const { run, bodies } = probe('details', answer)
  await assert.rejects(run, /full, schedule, split/)
  assert.equal(bodies.length, 0)
})

test('the flag reads the stage and refuses an unknown value', () => {
  assert.equal(parseStage([]), 'full')
  assert.equal(parseStage(['--stage', 'schedule']), 'schedule')
  assert.equal(parseStage(['--stage=schedule']), 'schedule')
  assert.equal(parseStage(['--stage', 'split']), 'split')
  assert.throws(() => parseStage(['--stage', 'details']), /full, schedule, split/)
  assert.throws(() => parseStage(['--stage']), /full, schedule, split/)
})

function splitProbe(scheduleReply, detailsReply) {
  const bodies = []
  const fetcher = async (url, init) => {
    if (!init?.body) return { ok: true, status: 200, text: async () => '' }
    const body = JSON.parse(init.body)
    bodies.push(body)
    const reply = body.stage === 'details' ? detailsReply : scheduleReply
    return { ok: true, status: 200, text: async () => JSON.stringify(reply) }
  }
  const run = measure(titles, { token: 't', stage: 'split', fetcher, log: () => {}, pause: async () => {} })
  return { run, bodies }
}

test('the split stage asks for the details after an incomplete schedule answer', async () => {
  const { run, bodies } = splitProbe({ ...answer, isComplete: false }, { ...answer, isComplete: true })
  const summary = await run
  assert.deepEqual(bodies.map(body => body.stage), ['schedule', 'details', 'schedule'])
  assert.equal(summary.stage, 'split')
  assert.equal(summary.correct, 1)
})

test('the split stage asks for no details after a complete schedule answer', async () => {
  const { run, bodies } = splitProbe({ ...answer, isComplete: true }, { ...answer, isComplete: true })
  const summary = await run
  assert.deepEqual(bodies.map(body => body.stage), ['schedule', 'schedule'])
  assert.equal(summary.detailsP50, null)
})

test('the split stage refuses a details answer with isComplete false and names the title', async () => {
  const { run } = splitProbe({ ...answer, isComplete: false }, { ...answer, isComplete: false })
  await assert.rejects(run, /details answer for "Ler"/)
})

test('the split stage reports the median of the details time', async () => {
  const ticks = [0, 100, 100, 700, 700, 800]
  const summary = await measure(titles, { token: 't', stage: 'split', log: () => {}, pause: async () => {},
    now: () => ticks.shift(), fetcher: async (url, init) => {
      const reply = init?.body && JSON.parse(init.body).stage === 'details' ? { ...answer, isComplete: true } : { ...answer, isComplete: false }
      return { ok: true, status: 200, text: async () => JSON.stringify(reply) }
    } })
  assert.equal(summary.p50, 100)
  assert.equal(summary.detailsP50, 600)
})
