import { Kind, parse, print, visit } from 'graphql'
import { markdownFences } from '../tools/markdown-fences.mjs'

const graphqlInfo = /^(?:graphql|gql)\b/i
const logicalOperators = ['AND', 'OR']
const uncheckedNodes = { FragmentSpread: 'fragment', InlineFragment: 'fragment', FragmentDefinition: 'fragment', Directive: 'directive' }

export function graphqlFences(markdown) {
  return markdownFences(markdown)
    .filter(({ info }) => graphqlInfo.test(info))
    .map(({ line, source }) => ({ line, source }))
}

const childFields = node => node.selectionSet?.selections.filter(selection => selection.kind === Kind.FIELD) ?? []

function checkFilter(value, allowed, report) {
  visit(value, {
    ObjectField(node) {
      const name = node.name.value
      if (!logicalOperators.includes(name) && !allowed.includes(name)) report('filter field', name)
    },
  })
}

function checkDataset(dataset, record, report) {
  for (const argument of dataset.arguments ?? []) {
    const name = argument.name.value
    if (!record.args.includes(name)) report('argument', name)
    if (name === 'filter') checkFilter(argument.value, record.filterFields, report)
    if (name !== 'orderBy') continue
    for (const value of argument.value.kind === Kind.LIST ? argument.value.values : [argument.value]) {
      const order = value.kind === Kind.ENUM ? value.value : print(value)
      if (value.kind !== Kind.VARIABLE && !record.orderBy.includes(order)) report('orderBy value', order)
    }
  }
  for (const group of childFields(dataset)) {
    const name = group.name.value
    if (!record.groupFields.includes(name)) report('group field', name)
    for (const argument of group.arguments ?? []) report('argument', argument.name.value)
    for (const child of childFields(group)) {
      if (name !== 'dimensions') report('field', child.name.value)
      else if (!record.dimensions.includes(child.name.value)) report('dimension', child.name.value)
      for (const argument of child.arguments ?? []) report('argument', argument.name.value)
      for (const nested of childFields(child)) report('field', nested.name.value)
    }
  }
}

function checkEnvelope(operation, datasets, report, fail) {
  const only = (node, expected) =>
    childFields(node).filter(field => {
      if (field.name.value === expected) return true
      report('field', field.name.value)
      return false
    })
  const noArguments = node => node.arguments?.forEach(argument => report('argument', argument.name.value))
  for (const viewer of only(operation, 'viewer')) {
    noArguments(viewer)
    for (const zones of only(viewer, 'zones')) {
      for (const argument of zones.arguments ?? []) {
        if (argument.name.value !== 'filter') report('argument', argument.name.value)
        else checkFilter(argument.value, ['zoneTag'], report)
      }
      for (const dataset of childFields(zones)) {
        const name = dataset.name.value
        if (Object.hasOwn(datasets, name)) checkDataset(dataset, datasets[name], report)
        else fail(`record the introspection of ${name} in infra/evidence/ first`)
      }
    }
  }
}

export function checkMarkdown(file, markdown, datasets) {
  const failures = []
  for (const { line, source } of graphqlFences(markdown)) {
    const fail = message => failures.push(`${file}:${line}: ${message}`)
    const report = (kind, name) => fail(`${kind} ${name} is not in the record`)
    let document
    try {
      document = parse(source)
    } catch (error) {
      fail(error.message)
      continue
    }
    visit(document, {
      enter(node) {
        if (Object.hasOwn(uncheckedNodes, node.kind)) report(uncheckedNodes[node.kind], node.name?.value ?? 'inline')
      },
    })
    for (const definition of document.definitions) {
      if (definition.kind === Kind.OPERATION_DEFINITION && definition.operation === 'query') {
        checkEnvelope(definition, datasets, report, fail)
      } else if (definition.kind !== Kind.FRAGMENT_DEFINITION) {
        report('definition', definition.operation ?? definition.kind)
      }
    }
  }
  return failures
}
