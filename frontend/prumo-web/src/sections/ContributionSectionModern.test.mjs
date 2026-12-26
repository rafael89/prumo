import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createServer } from 'vite'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'

const server = await createServer({ server: { middlewareMode: true, ws: false } })
let ContributionSectionModern
try {
  ;({ ContributionSectionModern } = await server.ssrLoadModule('/src/sections/ContributionSectionModern.tsx'))
} finally {
  await server.close()
}

const thesis = 'Mantenho AAA3 pela evolução operacional.\n\n## Riscos\nA dívida subiu.\n\nSem vantagem de preço demonstrada.'
function render(analysis, privacyHidden = false, text = thesis, overrides = {}) {
  const client = new QueryClient()
  client.setQueryData(['latest-contribution', 'portfolio'], {
    guidanceId: 'saved', jobStatus: 'Completed', intelligenceAvailability: 'IntelligenceAvailable',
    reasons: [text], analysis: { conclusion: 'Allocation', ...analysis },
    requestedAmount: 4400, allocatedAmount: 4386.79, unallocatedAmount: 13.21,
    allocations: [{ ticker: 'AAA3', unitPrice: 25, amount: 1450 }, { ticker: 'BBB3', unitPrice: 40.23, amount: 2936.79 }],
    ...overrides,
  })
  return renderToStaticMarkup(createElement(QueryClientProvider, { client },
    createElement(ContributionSectionModern, { portfolioId: 'portfolio', positions: [], privacyHidden })))
}

test('the saved thesis renders as paragraphs with plain, escaped headings and intact caveats', () => {
  const html = render({ balanceReason: 'WholeUnits' })
  assert.match(html, /Mantenho AAA3 pela evolução operacional\.<\/p>.*<h3[^>]*>Riscos<\/h3>.*A dívida subiu\.<\/p>.*Sem vantagem de preço demonstrada\.<\/p>/s)
  assert.match(html, /4\.386,79.*99,70%.*13,21.*mais uma unidade de qualquer um dos ativos selecionados/s)
  assert.doesNotMatch(html, /distribuição parcial|em reserva/)
  const hidden = render({}, true, '## <b>Riscos</b>\r\nO histórico parcial não garante renda futura.')
  assert.match(hidden, /&lt;b&gt;Riscos&lt;\/b&gt;.*O histórico parcial não garante renda futura\./s)
  assert.doesNotMatch(hidden, /4\.386,79|13,21|<b>/)
})

test('distribution comes first and longer conclusions expand on demand', () => {
  const html = render({ reviewConsiderations: ['Confira os riscos.'] }, false,
    'Primeira frase. Segunda frase. Terceira frase.', {
      allocations: [{ ticker: 'AAA3', unitPrice: 25, amount: 4397, limitations: ['Dado incompleto'] }],
      allocatedAmount: 4397, unallocatedAmount: 3,
    })
  assert.match(html, /Distribuição proposta.*Conclusão da análise.*Primeira frase\. Segunda frase\.<\/p><details class="[^"]*"><summary[^>]*>Ver análise completa<\/summary>.*Terceira frase\./s)
  assert.doesNotMatch(html, /Limites dos dados|Dado incompleto|Saldo disponível|mais uma unidade|<details open/)
})

test('legacy multi-asset simulations and retained AI proposals still explain the balance', () => {
  assert.match(render({}), /99,70%.*mais uma unidade/)
  const html = render({ executionPath: 'review-fallback', balanceReason: 'StrategicReserve' })
  assert.match(html, /proposta inicial foi preservada/)
  assert.match(html, /manter parte do aporte em reserva/)
  assert.doesNotMatch(html, /mais uma unidade/)
})

test('waiting, financial limits and unknown intent render distinct messages', () => {
  const waiting = 'Prefiro aguardar.\n\n## Riscos\nA dívida subiu.\n\nSem vantagem de preço demonstrada.'
  const empty = { allocations: [], requestedAmount: 40, allocatedAmount: 0, unallocatedAmount: 40 }
  const noAction = render({ balanceReason: 'NoAction' }, false, waiting, empty)
  assert.match(noAction, /Sem compra proposta.*Prefiro aguardar.*Riscos.*Sem vantagem de preço demonstrada.*aguardar e manter o valor disponível/s)
  assert.doesNotMatch(noAction, /Registrar aporte/)
  assert.match(render({ balanceReason: 'FinancialConstraint' }, false, 'O valor não cobre a compra.', empty), /compra mínima/)
  const unknown = render({}, false, thesis, { requestedAmount: 5000, unallocatedAmount: 613.21 })
  assert.match(unknown, /O saldo permanece disponível/)
  assert.doesNotMatch(unknown, /distribuição parcial|mais uma unidade|em reserva/)
})
