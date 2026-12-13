import { readFileSync } from 'node:fs'
import { parse } from 'acorn'

const assertionRoots = new Set(['assert', 'expect'])
const notConstants = new Set(['ArrowFunctionExpression', 'FunctionExpression', 'ClassExpression'])

function readModule(url) {
  const source = readFileSync(url, 'utf8')
  return { source, program: parse(source, { sourceType: 'module', ecmaVersion: 'latest', locations: true }) }
}

function exportedConstants(url) {
  return new Set(readModule(url).program.body
    .filter(node => node.type === 'ExportNamedDeclaration' && node.declaration?.kind === 'const')
    .flatMap(node => node.declaration.declarations)
    .filter(({ id, init }) => id.type === 'Identifier' && !notConstants.has(init.type))
    .map(({ id }) => id.name))
}

/** The local names that a module imports by name, from a relative path, for an exported constant. */
function importedConstants(program, url) {
  const constants = new Set()
  for (const node of program.body) {
    if (node.type !== 'ImportDeclaration' || !node.source.value.startsWith('.')) continue
    const named = node.specifiers.filter(specifier => specifier.type === 'ImportSpecifier')
    if (named.length === 0) continue
    const exported = exportedConstants(new URL(node.source.value, url))
    for (const { imported, local } of named) if (exported.has(imported.name)) constants.add(local.name)
  }
  return constants
}

function* walk(node) {
  yield node
  for (const value of Object.values(node)) {
    for (const child of [value].flat()) if (child?.type) yield* walk(child)
  }
}

function calleeRoot(node) {
  if (node.type === 'MemberExpression') return calleeRoot(node.object)
  if (node.type === 'CallExpression') return calleeRoot(node.callee)
  return node.name
}

/** The parts of an expression that can read a name, or null for syntax that the rule does not follow. */
function parts(node) {
  switch (node.type) {
    case 'Literal': return []
    case 'MemberExpression': return node.computed ? [node.object, node.property] : [node.object]
    case 'CallExpression': return [node.callee, ...node.arguments]
    case 'ArrayExpression': return node.elements.filter(Boolean)
    case 'ObjectExpression': return node.properties
    case 'Property': return node.computed ? [node.key, node.value] : [node.value]
    case 'SpreadElement': return [node.argument]
    case 'TemplateLiteral': return node.expressions
    case 'BinaryExpression': return [node.left, node.right]
    case 'ChainExpression': return [node.expression]
    default: return null
  }
}

/** The names that an expression reads from outside itself, or null when `parts` cannot follow it. */
function freeNames(node, bound = new Set()) {
  if (node.type === 'Identifier') return bound.has(node.name) ? [] : [node.name]
  if (node.type === 'ArrowFunctionExpression') {
    const params = node.params.flatMap(param => [...walk(param)]).map(child => child.name)
    return freeNames(node.body, new Set([...bound, ...params]))
  }
  const children = parts(node)
  if (!children) return null
  const names = children.map(child => freeNames(child, bound))
  return names.includes(null) ? null : names.flat()
}

/**
 * Returns one line for each assertion argument that is built only from exported constants and literals
 * (rule LIE-1 of CODING_STANDARDS.md). The `files` are paths relative to the `root` directory URL.
 */
export function findConstantEchoes(root, files) {
  return files.flatMap(file => {
    const url = new URL(file, root)
    const { source, program } = readModule(url)
    const constants = importedConstants(program, url)
    return [...walk(program)]
      .filter(node => node.type === 'CallExpression' && assertionRoots.has(calleeRoot(node.callee)))
      .flatMap(call => call.arguments.flatMap(argument => {
        const names = freeNames(argument)
        if (!names?.length || !names.every(name => constants.has(name))) return []
        const assertion = source.slice(call.start, call.end).replace(/\s+/g, ' ')
        return [`${file}:${call.loc.start.line}: ${assertion} echoes the exported constant ${[...new Set(names)].join(', ')}; take the expected value from the ticket, a recorded response or a file that the test loads`]
      }))
  })
}
