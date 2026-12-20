import { readFileSync } from 'node:fs'
import { Linter } from 'eslint'

export const unreadParameter = {
  create: context => ({
    ':function'(node) {
      const parameters = context.sourceCode.getDeclaredVariables(node).filter(variable => variable.defs[0]?.type === 'Parameter')
      const read = parameters.map(variable => variable.references.some(reference => reference.isRead()))
      const declared = node.type === 'FunctionDeclaration' || node.parent.type === 'VariableDeclarator'
      parameters.forEach((variable, index) => {
        const identifier = variable.identifiers[0]
        const omitted = identifier.parent.type === 'Property' && identifier.parent.parent.properties?.at(-1).type === 'RestElement'
        const placeholder = !declared && variable.name === '_' && read.lastIndexOf(true) > index
        if (!read[index] && !omitted && !placeholder) context.report({ node: identifier, message: `parameter ${variable.name} is never read` })
      })
    },
  }),
}

const linter = new Linter()
const config = {
  linterOptions: { noInlineConfig: true },
  plugins: { local: { rules: { 'unread-parameter': unreadParameter } } },
  rules: { 'local/unread-parameter': 'error' },
}

/**
 * Returns one line for each unread function parameter or parse error (rule CODE-2 of CODING_STANDARDS.md).
 * The `files` are paths relative to the `root` directory URL.
 */
export function findUnreadParameters(root, files) {
  return files.flatMap(file => {
    const source = readFileSync(new URL(file, root), 'utf8')
    return linter.verify(source, config, file).map(message => `${file}:${message.line}: ${message.message}`)
  })
}
