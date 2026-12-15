import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createServer } from 'vite'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'

const server = await createServer({ server: { middlewareMode: true, ws: false } })
let DocumentsSection
try {
  ;({ DocumentsSection } = await server.ssrLoadModule('/src/sections/DocumentsSection.tsx'))
} finally {
  await server.close()
}

function renderDocument(retryAt, publishedAt = '2026-12-15T19:00:00Z', years = [{ year: 2027, count: 1 }, { year: 2026, count: 1937 }]) {
  const client = new QueryClient()
  const item = {
    id: 'doc', ticker: 'TEST11', sourceName: 'CVM/FNET', sourceUrl: 'https://example.test',
    publishedAt, documentType: 1, lastError: 'HTTP 502',
    processingStatus: retryAt ? 0 : 5, jobStatus: retryAt ? 'Queued' : 'Failed', retryAt,
  }
  const year = new Date(publishedAt).getUTCFullYear()
  client.setQueryData(['document', item.id], item)
  client.setQueryData(['document-years', 'portfolio'], years)
  client.setQueryData(['documents', 'portfolio', year, 1, '', '', ''], { items: [item], totalItems: year === 2026 ? 1937 : 1, totalPages: 1 })
  client.setQueryData(['document-processing-status', 'portfolio', year], {
    activeCount: retryAt ? 1 : 0, failedCount: retryAt ? 0 : 1, nextJobAt: retryAt,
  })
  return renderToStaticMarkup(createElement(QueryClientProvider, { client },
    createElement(DocumentsSection, { portfolioId: 'portfolio', selectedDocumentId: 'doc' })))
}

test('the new year starts empty and keeps the previous year available', () => {
  const current = Number(new Intl.DateTimeFormat('pt-BR', { year: 'numeric', timeZone: 'America/Sao_Paulo' }).format(new Date()))
  const client = new QueryClient()
  client.setQueryData(['document-years', 'portfolio'], [{ year: current - 1, count: 1937 }])
  client.setQueryData(['documents', 'portfolio', current, 1, '', '', ''], { items: [], totalItems: 0, totalPages: 0 })
  const html = renderToStaticMarkup(createElement(QueryClientProvider, { client },
    createElement(DocumentsSection, { portfolioId: 'portfolio', selectedDocumentId: null })))
  assert.ok(html.includes(`aria-pressed="true" aria-label="${current}, 0 documentos"`))
  assert.ok(html.includes(`aria-label="${current - 1}, 1.937 documentos"`))
  assert.ok(html.includes(`Nenhum documento encontrado em ${current}.`))
  assert.doesNotMatch(html, /Anos anteriores/)
})

test('ten years show only three year buttons and keep a linked older year selected', () => {
  const current = Number(new Intl.DateTimeFormat('pt-BR', { year: 'numeric', timeZone: 'America/Sao_Paulo' }).format(new Date()))
  const years = Array.from({ length: 10 }, (_, i) => ({ year: current - i, count: i + 1 }))
  const html = renderDocument(null, `${current - 9}-06-01T12:00:00Z`, years)
  const group = html.match(/<div role="group" aria-label="Ano de publicação".*?<\/div>/s)[0]
  assert.equal(group.match(/<button /g).length, 4)
  assert.match(group, /Todos os anos/)
  assert.match(group, /Anos anteriores/)
  for (const { year, count } of years.slice(0, 3)) assert.ok(group.includes(`aria-label="${year}, ${count} documento`))
  for (const { year, count } of years.slice(3)) assert.ok(group.includes(`>${year} (${count})</option>`))
  assert.ok(group.includes(`value="${current - 9}" selected=""`))
})

test('a direct link opens the publication year and shows separate annual totals', () => {
  const html = renderDocument(null, '2026-12-31T23:59:59Z')
  assert.match(html, /aria-pressed="true"[^>]*>2026<span[^>]*>1\.937</)
  assert.match(html, /1\.937 encontrados/)
  assert.match(html, /Todos os anos/)
  assert.ok(html.indexOf('>2027<') < html.indexOf('>2026<'))
  const january = renderDocument(null, '2027-01-01T00:00:00Z')
  assert.match(january, /aria-pressed="true"[^>]*>2027<span[^>]*>1</)
  assert.match(january, /1 encontrado</)
  assert.match(january, /1 de jan\. de 2027/)
})

test('a scheduled retry shows its time and keeps manual reprocessing hidden', () => {
  const html = renderDocument('2026-12-15T21:00:00Z')
  assert.match(html, /Nova tentativa agendada/)
  assert.match(html, /Próxima tentativa em .*2026/)
  assert.match(html, /HTTP 502/)
  assert.doesNotMatch(html, /Reprocessar falhos|Status Erro/)
})

test('an exhausted download shows the failure and offers manual reprocessing', () => {
  const html = renderDocument(null)
  assert.match(html, /Status Erro/)
  assert.match(html, /HTTP 502/)
  assert.match(html, /Reprocessar falhos/)
  assert.doesNotMatch(html, /Próxima tentativa/)
})
