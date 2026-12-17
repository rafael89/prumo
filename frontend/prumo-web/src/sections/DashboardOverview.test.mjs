import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createServer } from 'vite'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'

const server = await createServer({ server: { middlewareMode: true, ws: false } })
let DashboardOverview
try {
  ;({ DashboardOverview } = await server.ssrLoadModule('/src/sections/DashboardOverview.tsx'))
} finally {
  await server.close()
}

test('only child documents show publication dates in a group, while standalone news keep relative dates', t => {
  t.mock.method(Date, 'now', () => Date.parse('2026-12-17T04:00:00Z'))
  const latest = { assessmentId: 'a', documentId: 'first', asset: 'HGLG11', eventSummary: 'Incorporação concluída', occurredAt: '2026-12-17T01:30:00Z' }
  const earlier = { assessmentId: 'b', documentId: 'second', asset: 'LVBI11', eventSummary: 'Conversão de cotas', occurredAt: '2026-12-14T15:00:00Z' }
  const client = new QueryClient()
  t.after(() => client.clear())
  for (const documentType of [0, 3]) {
    const recentUpdates = [
      { ...latest, documentType, groupedDocuments: [latest, earlier] },
      { ...latest, assessmentId: 'c', documentId: 'third', eventSummary: 'Notícia avulsa' },
    ]
    const data = { positionCount: 1, totalValue: 100, recentUpdates }
    const html = renderToStaticMarkup(createElement(QueryClientProvider, { client },
      createElement(MemoryRouter, null,
        createElement(DashboardOverview, { activePortfolio: { id: 'portfolio' }, dashboard: { data } }))))
    const group = html.match(/<details .*?<\/details>/s)[0]
    const header = group.match(/<summary .*?<\/summary>/s)[0]
    assert.doesNotMatch(header, /Ontem|Hoje|<time|16\/12\/2026|14\/12\/2026|Sem data informada/)
    assert.match(html, /Notícia avulsa<\/span>.*?Ontem<\/span>/s)
    const rows = group.match(/<li>.*?<\/li>/gs)
    assert.equal(rows.length, 2)
    assert.match(rows[0], /Incorporação concluída.*?16\/12\/2026<\/time>/s)
    assert.match(rows[1], /Conversão de cotas.*?14\/12\/2026<\/time>/s)
  }
})
