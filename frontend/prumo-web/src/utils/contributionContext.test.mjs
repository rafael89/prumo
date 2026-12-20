import { test } from 'node:test'
import assert from 'node:assert/strict'
import { contributionContext, translateContributionContext } from './contributionContext.ts'

test('saved explanations translate sector and internal terms without changing tickers or numbers', () => {
  const text = translateContributionContext('TAEE11 (Utilities), ITSA4 (Financials), Real Estate 71% e Energy. classDeviationGain de 2,26 no perfil build, abaixo do target.')
  assert.equal(text, 'TAEE11 (serviços públicos), ITSA4 (serviços financeiros), imóveis 71% e energia. redução do desvio em relação às metas de 2,26 no perfil formação de posição, abaixo da meta.')
})

test('the entire consolidated thesis is visible without a preview or sentence splitting', () => {
  const thesis = 'Ação com resultado estável. '.repeat(40) + '\nDesvio de 15.36 para 13.09 p.p. Há dados conflitantes.'
  const impact = 'A participação do setor aumentaria.'
  assert.deepEqual(contributionContext([thesis, impact, thesis]).paragraphs, [thesis, impact])
})

test('the review complements the thesis without repeating identical passages', () => {
  const risk = 'O histórico de renda é parcial.'
  const limitation = 'Não há preço de entrada confirmado.'
  const result = contributionContext(['Preferência qualitativa. ' + risk], [risk, limitation, limitation, ''])
  assert.deepEqual(result.review, [limitation])
})

test('legacy, empty and no-purchase explanations retain their meaning', () => {
  assert.deepEqual(contributionContext([' ', 'Aguardar.']).paragraphs, ['Aguardar.'])
  assert.deepEqual(contributionContext([]), { paragraphs: [], review: [] })
})
