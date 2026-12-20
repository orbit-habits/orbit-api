import { test } from 'node:test'
import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { markdownFences } from '../markdown-fences.mjs'

const root = fileURLToPath(new URL('../../', import.meta.url))
const samples = [{ info: 'graphql', source: 'query { viewer { zones { count } } }\n' }, { info: 'sh', source: 'cat `src/M.cs`\necho ok\n' }]
const wrap = (openPrefix, nextPrefix, info, source, open = '```', close = open) => `${openPrefix}${open}${info}\n${source.trimEnd().split('\n').map(l => `${nextPrefix}${l}`).join('\n')}${close ? `\n${nextPrefix}${close}` : ''}\n`
const matrix = [
  ['column 0 (CommonMark 0.31.2 examples 119, 142)', '', ''], ['indent 1 (CommonMark 0.31.2 example 131)', ' ', ' '], ['indent 2 (CommonMark 0.31.2 example 132)', '  ', '  '], ['indent 3 (CommonMark 0.31.2 example 133)', '   ', '   '],
  ['quote "> " (CommonMark 0.31.2 example 228)', '> ', '> '], ['quote ">" (CommonMark 0.31.2 example 229)', '>', '>'], ['quote "> > " (CommonMark 0.31.2 example 250)', '> > ', '> > '], ['list "- " (CommonMark 0.31.2 example 318)', '- ', '  '],
  ['list "* " (CommonMark 0.31.2 example 315)', '* ', '  '], ['list "+ " (CommonMark 0.31.2 example 301)', '+ ', '  '], ['list "1. " (CommonMark 0.31.2 example 324)', '1. ', '   '], ['list "1) " (CommonMark 0.31.2 example 302)', '1) ', '   '],
  ['list tab (CommonMark 0.31.2 example 7)', '-\t', '\t'], ['"- > " (CommonMark 0.31.2 example 320)', '- > ', '  > '], ['"> - " (CommonMark 0.31.2 example 259)', '> - ', '>   '], ['"- - " (CommonMark 0.31.2 example 298)', '- - ', '    '],
  ['"1. - " (CommonMark 0.31.2 example 299)', '1. - ', '     '], ['tildes (CommonMark 0.31.2 example 120)', '', '', '~~~', '~~~'], ['4 backticks (CommonMark 0.31.2 example 124)', '', '', '````', '````'], ['unclosed (CommonMark 0.31.2 examples 126, 127)', '', '', '```', ''],
]
for (const [name, openPrefix, nextPrefix, open, close] of matrix) {
  test(`container matrix: ${name}`, () => samples.forEach(({ info, source }) => {
    const doc = wrap(openPrefix, nextPrefix, info, source, open, close)
    assert.deepEqual([markdownFences(doc), markdownFences(`# Title\n\n${doc}`)], [[{ line: 1, info, source }], [{ line: 3, info, source }]])
  }))
}
test('CommonMark 0.31.2 examples 122, 124, 125, 128, 134, 137, 145, 146 and 147', () => {
  for (const { info, source } of samples) {
    assert.deepEqual([markdownFences(wrap('', '', info, source, '````', '```')), markdownFences(wrap('', '', info, source, '~~~~', '~~~')), markdownFences(wrap('    ', '    ', info, source)), markdownFences(`\`\`\`${info} \`x\`\n${source}`), markdownFences(`~~~${info} \`x\`\n${source}~~~\n`)], [[{ line: 1, info, source: `${source}\`\`\`\n` }], [{ line: 1, info, source: `${source}~~~\n` }], [], [], [{ line: 1, info: `${info} \`x\``, source }]])
    assert.deepEqual([markdownFences(wrap('', '', info, source, '```', '~~~')), markdownFences(`\`\`\`${info}\n${source}    \`\`\`\n`), markdownFences(`\`\`\`${info}\n${source}\`\`\` extra\n`)], [[{ line: 1, info, source: `${source}~~~\n` }], [{ line: 1, info, source: `${source}    \`\`\`\n` }], [{ line: 1, info, source: `${source}\`\`\` extra\n` }]])
  }
  assert.deepEqual(markdownFences('> ```sh\n> echo 1\noutside\n'), [{ line: 1, info: 'sh', source: 'echo 1\n' }])
})
const fenceMarker = /(?:\\?\x60){3}|\x7e{3}|\\?[\x60\x7e]\\?\{3/
const pyTokens = /#[^\r\n]*|'''[\s\S]*?'''|"""[\s\S]*?"""|'(?:\\[\s\S]|[^'\\\r\n])*'|"(?:\\[\s\S]|[^"\\\r\n])*"/g
const jsTokens = /\/\/[^\r\n]*|\/\*[\s\S]*?\*\/|'(?:\\[\s\S]|[^'\\\r\n])*'|"(?:\\[\s\S]|[^"\\\r\n])*"|`(?:\\[\s\S]|[^`\\])*`|\//g
const readerCall = /(?:\bRegExp|\bre\.(?:compile|match|search|findall|finditer|sub|split))\s*\(\s*[rfbu]*$|\.(?:startsWith|startswith)\s*\(\s*$/
function fenceReaderFindings(file, source) {
  if (file === 'tools/markdown-fences.mjs') return []
  const hits = [], fail = index => hits.push(`${file}:${source.slice(0, index).split('\n').length}: reads a Markdown fence; import tools/markdown-fences.mjs`)
  if (file.endsWith('.sh')) { source.split('\n').forEach((l, i) => fenceMarker.test(l.replace(/'[^']*'|"(?:\\.|[^"\\])*"|#.*$/g, m => (m[0] === '#' ? '' : m))) && hits.push(`${file}:${i + 1}: reads a Markdown fence; import tools/markdown-fences.mjs`)); return hits }
  const tokens = file.endsWith('.py') ? pyTokens : jsTokens
  for (let match = (tokens.lastIndex = 0) || tokens.exec(source); match; match = tokens.exec(source)) {
    const token = match[0], before = source.slice(0, match.index).trimEnd()
    if (token[0] === '#' || token.startsWith('//') || token.startsWith('/*')) continue
    if (token === '/') {
      if (/[A-Za-z0-9_$)\]]$/.test(before) && !/\b(?:return|throw|case|typeof|void|delete|in|of|yield|await)$/.test(before)) continue
      const regex = /^\/(?:\\.|\[(?:\\.|[^\]\\\r\n])*\]|[^/\\\r\n])+\/[dgimsuvy]*/.exec(source.slice(match.index))
      if (regex) { tokens.lastIndex = match.index + regex[0].length; if (fenceMarker.test(regex[0])) fail(match.index) }
      continue
    }
    const after = source.slice(match.index + token.length).trimStart()
    if (fenceMarker.test(token) && (readerCall.test(before) || /(?:===?|!==?)\s*[rfbu]*$/.test(before) || /^(?:===?|!==?)/.test(after) || (!file.endsWith('.test.mjs') && /\.(?:includes|indexOf|match|search|replace|replaceAll|split)\s*\(\s*$/.test(before)))) fail(match.index)
  }
  return hits
}
test('tools/markdown-fences.mjs is the single Markdown fence reader in the repository', () => {
  const files = execFileSync('git', ['ls-files', '-z'], { cwd: root, encoding: 'utf8' }).split('\0').filter(f => /\.(?:mjs|js|cjs|ts|py|sh)$/.test(f))
  assert.deepEqual(files.flatMap(file => fenceReaderFindings(file, readFileSync(`${root}${file}`, 'utf8'))), [])
  const ticks = '\x60'.repeat(3)
  assert.deepEqual(fenceReaderFindings('tools/x.mjs', `const r = /^(${ticks}|~~~)/m\n`), ['tools/x.mjs:1: reads a Markdown fence; import tools/markdown-fences.mjs'])
  assert.deepEqual(fenceReaderFindings('tools/x.mjs', `new RegExp('${ticks}')\nline.startsWith('~~~')\n`), ['tools/x.mjs:1: reads a Markdown fence; import tools/markdown-fences.mjs', 'tools/x.mjs:2: reads a Markdown fence; import tools/markdown-fences.mjs'])
  assert.deepEqual(fenceReaderFindings('tools/__tests__/x.test.mjs', `const doc = '${ticks}sh\\necho 1\\n${ticks}\\n'\n`), [])
})
