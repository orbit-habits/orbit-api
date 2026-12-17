import assert from 'node:assert/strict'
import { test } from 'node:test'
import { cadence } from '../../bench/SuggestSetupProbe/measure.mjs'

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
