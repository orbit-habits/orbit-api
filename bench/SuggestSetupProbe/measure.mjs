import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const origin = 'https://api-staging.useorbit.org'
const listFields = ['days', 'subHabits', 'checklistItems']
const fields = ['emoji', 'frequencyUnit', 'frequencyQuantity', 'isFlexible', 'flexibleTarget', 'dueTime', ...listFields]

export const stages = ['full', 'schedule', 'split']

export function parseStage(args) {
  const at = args.findIndex(arg => arg === '--stage' || arg.startsWith('--stage='))
  if (at === -1) return 'full'
  const stage = args[at].includes('=') ? args[at].slice('--stage='.length) : args[at + 1]
  if (!stages.includes(stage)) throw new Error(`Unknown --stage "${stage ?? ''}". Allowed values: ${stages.join(', ')}`)
  return stage
}

export function cadence({ frequencyUnit: unit, frequencyQuantity: quantity, days, isFlexible, flexibleTarget }) {
  if (unit === null) return 'once'
  if (isFlexible) {
    if (unit === 'Week') return flexibleTarget === 1 ? 'weekly' : flexibleTarget === 7 ? 'daily' : 'several-weekly'
    const perPeriod = { 'Month 1': 'monthly', 'Year 1': 'yearly', 'Year 2': 'half-yearly', 'Year 4': 'quarterly' }
    return perPeriod[`${unit} ${flexibleTarget}`] ?? `flexible ${flexibleTarget} per ${unit}`
  }
  if (unit === 'Day' && quantity === 1) {
    if (days.length === 0 || days.length === 7) return 'daily'
    return days.length === 1 ? 'weekly' : 'several-weekly'
  }
  const names = { 'Day 7': 'weekly', 'Week 1': 'weekly', 'Week 2': 'biweekly', 'Day 14': 'biweekly',
    'Month 1': 'monthly', 'Month 3': 'quarterly', 'Month 6': 'half-yearly', 'Month 12': 'yearly', 'Year 1': 'yearly' }
  return names[`${unit} ${quantity}`] ?? `every ${quantity} ${unit}`
}

export function percentile(values, share) {
  const sorted = [...values].sort((a, b) => a - b)
  return sorted[Math.ceil(sorted.length * share) - 1]
}

export async function measure(titles, { token, stage = 'full', fetcher = fetch, log = console.log, now = () => performance.now(),
  pause = ms => new Promise(done => setTimeout(done, ms)) }) {
  if (!token) throw new Error('Set ORBIT_TOKEN to the session token of a staging Pro test account')
  if (!stages.includes(stage)) throw new Error(`Unknown --stage "${stage}". Allowed values: ${stages.join(', ')}`)
  const ask = async ({ title, language }, sent = stage === 'split' ? 'schedule' : stage) => {
    const started = now()
    const response = await fetcher(new URL('/api/habits/suggest-setup', origin), {
      method: 'POST', redirect: 'error', signal: AbortSignal.timeout(90_000),
      headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify(sent === 'full' ? { title, language } : { title, language, stage: sent }),
    })
    const text = await response.text()
    const ms = Math.round(now() - started)
    if (!response.ok) throw new Error(`suggest-setup returned HTTP ${response.status} for "${title}"`)
    const answer = JSON.parse(text)
    const missing = fields.filter(field => answer[field] === undefined)
      .concat(listFields.filter(field => !Array.isArray(answer[field])))
    if (missing.length > 0) throw new Error(`The answer for "${title}" breaks the old shape: ${missing.join(', ')}`)
    if (sent === 'schedule' && typeof answer.isComplete !== 'boolean')
      throw new Error(`The schedule answer for "${title}" has no boolean isComplete`)
    if (sent === 'details' && answer.isComplete !== true)
      throw new Error(`The details answer for "${title}" has isComplete ${answer.isComplete}, not true`)
    return { ms, answer }
  }
  const gap = stage === 'split' ? 5000 : 4500
  await fetcher(new URL('/health', origin), { signal: AbortSignal.timeout(90_000) })
  const times = []
  const detailsTimes = []
  let correct = 0
  for (const entry of titles) {
    const { ms, answer } = await ask(entry)
    const got = cadence(answer)
    const right = entry.expect.includes(got)
    times.push(ms)
    if (right) correct += 1
    log(`${entry.language}\t${ms} ms\t${right ? 'ok' : 'WRONG'}\t${got}\t${entry.title}`)
    if (stage === 'split' && answer.isComplete === false) {
      const details = await ask(entry, 'details')
      detailsTimes.push(details.ms)
      log(`${entry.language}\t${details.ms} ms\tdetails\t${entry.title}`)
    }
    await pause(gap)
  }
  const repeat = await ask(titles[0])
  const summary = { stage, titles: titles.length, p50: percentile(times, 0.5), p95: percentile(times, 0.95),
    fastest: Math.min(...times), repeated: repeat.ms, correct }
  if (stage === 'split') summary.detailsP50 = detailsTimes.length > 0 ? percentile(detailsTimes, 0.5) : null
  log(JSON.stringify(summary))
  return summary
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const titles = JSON.parse(readFileSync(new URL('titles.json', import.meta.url), 'utf8'))
  await measure(titles, { token: process.env.ORBIT_TOKEN, stage: parseStage(process.argv.slice(2)) })
}
