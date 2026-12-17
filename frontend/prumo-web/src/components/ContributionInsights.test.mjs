import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createServer } from 'vite'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'

const server = await createServer({ server: { middlewareMode: true, ws: false } })
let Component
try {
  Component = (await server.ssrLoadModule('/src/components/ContributionInsights.tsx')).ContributionInsights
} finally {
  await server.close()
}

const render = (data, hidden = false) => renderToStaticMarkup(createElement(Component, { data, hidden }))
const memory = { recommendations: 2, withPurchases: 1, fullyExecuted: 1, suggested: 9876, executed: 1234,
  comparableExecutions: 1, averageSuggestedGain: 4, averageExecutedGain: 2, averageLargestPositionGain: -1, frequent: [] }

test('older guidance needs no migration and sparse data does not create a forecast', () => {
  assert.equal(render({}), '')
  const view = render({ planning: { pace: { activeMonths: 2, monthlyAmount: null }, memory, outlook: null } })
  assert.match(view, /pelo menos três/)
  assert.doesNotMatch(view, /<table/)
})

test('the read-only outlook hides monetary values and labels undated prices', () => {
  const data = {
    planning: { pace: { activeMonths: 3, monthlyAmount: 4567 }, memory,
      outlook: { initialDeviation: 10, months: [{ month: '2027-01-01', deviation: 5, unallocated: 500,
        classes: [{ assetClass: 1, amount: 4067 }] }] } },
    financialHistory: [{ ticker: 'TEST11', history: { trends: [], multiples: [
      { metric: 'PriceBook', date: null, value: 0.9, historicalMedian: null, peerMedian: null, navDate: '2026-12-01' }
    ] } }]
  }
  const view = render(data)
  assert.match(view, /4\.567,00/)
  assert.match(view, /Preço sem data confirmada/)
  assert.match(view, /FIIs/)
  assert.doesNotMatch(view, /<input|<form|<select/)
  const masked = render(data, true)
  assert.doesNotMatch(masked, /4\.567|4\.067|1\.234|9\.876|500,00/)
  assert.match(masked, /••••••/)
})
