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

function renderDocument(retryAt) {
  const client = new QueryClient()
  const item = {
    id: 'doc', ticker: 'TEST11', sourceName: 'CVM/FNET', sourceUrl: 'https://example.test',
    publishedAt: '2026-12-15T19:00:00Z', documentType: 1, lastError: 'HTTP 502',
    processingStatus: retryAt ? 0 : 5, jobStatus: retryAt ? 'Queued' : 'Failed', retryAt,
  }
  client.setQueryData(['documents', 'portfolio', 1, '', '', ''], { items: [item], totalItems: 1, totalPages: 1 })
  client.setQueryData(['document-processing-status', 'portfolio'], {
    activeCount: retryAt ? 1 : 0, failedCount: retryAt ? 0 : 1, nextJobAt: retryAt,
  })
  return renderToStaticMarkup(createElement(QueryClientProvider, { client },
    createElement(DocumentsSection, { portfolioId: 'portfolio', selectedDocumentId: 'doc' })))
}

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
