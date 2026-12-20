import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createServer } from 'vite'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'

test('Radar highlights open cards before more recent closed cards', async () => {
  const server = await createServer({ server: { middlewareMode: true, ws: false } })
  try {
    const { RadarSection } = await server.ssrLoadModule('/src/sections/FeatureSections.tsx')
    const client = new QueryClient()
    const item = { evidence: [], actionRequirement: 2, attentionPriority: 2 }
    client.setQueryData(['radar', 'portfolio', 'all', '', 1, 'all'], {
      attentionNow: [{ ...item, assessmentId: 'open', affectedAssets: ['TEST3'], status: 1, requiresAttention: true, documentPublishedAt: '2026-12-01T12:00:00Z' }],
      recentUpdates: [{ ...item, assessmentId: 'closed', affectedAssets: ['TEST4'], status: 3, requiresAttention: false, documentPublishedAt: '2026-12-15T12:00:00Z' }],
      requiresAttention: 1, page: 1, totalPages: 1, totalItems: 2,
    })
    const html = renderToStaticMarkup(createElement(QueryClientProvider, { client },
      createElement(RadarSection, { portfolioId: 'portfolio' })))
    assert.match(html, /TEST3.*Em aberto.*TEST4.*Fechado/s)
  } finally {
    await server.close()
  }
})
