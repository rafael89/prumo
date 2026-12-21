import { test } from 'node:test'
import assert from 'node:assert/strict'
import { describeContributionAnalysis } from './contributionAnalysis.ts'

const guidance = { intelligenceAvailability: 'IntelligenceAvailable', allocations: [{}], allocatedAmount: 100, requestedAmount: 100 }

const simulation = { ...guidance, allocations: [{ ticker: 'PETR4', unitPrice: 41.83 }],
  requestedAmount: 4500, allocatedAmount: 4475.81, unallocatedAmount: 24.19 }

test('a small residual is explained using the simulated price and respects privacy', () => {
  assert.match(describeContributionAnalysis(simulation).balanceMessage, /99,46%.*24,19.*mais uma unidade de PETR4/)
  assert.doesNotMatch(describeContributionAnalysis(simulation, true).balanceMessage, /24,19|R\$/)
})

test('waiting is a valid decision without an inferred lack of preference or a technical error', () => {
  const waiting = { ...guidance, allocations: [], allocatedAmount: 0, unallocatedAmount: 100 }
  const result = describeContributionAnalysis({ ...waiting, analysis: { balanceReason: 'NoAction' } })
  assert.equal(result.isFallback, false)
  assert.match(result.balanceMessage, /aguardar/)
  assert.equal(describeContributionAnalysis(waiting).balanceMessage, 'O valor permanece disponível para um próximo aporte.')
  assert.match(describeContributionAnalysis({ ...waiting, analysis: { balanceReason: 'FinancialConstraint' } }).balanceMessage, /compra mínima/)
})

test('explicit intent and checked limits are distinct even for identical balances', () => {
  const message = balanceReason => describeContributionAnalysis({ ...simulation, analysis: { balanceReason } }).balanceMessage
  assert.match(message('StrategicReserve'), /manter parte do aporte em reserva/)
  assert.match(message('FinancialConstraint'), /limites financeiros/)
  assert.equal(describeContributionAnalysis({ ...guidance, unallocatedAmount: 0 }).balanceMessage, null)
})

test('unknown or affordable quantities do not imply a strategic decision', () => {
  for (const overrides of [{ allocations: [{ ticker: 'PETR4' }] }, { unallocatedAmount: 41.83 },
    { classAllocations: [{}] }, { allocations: [...simulation.allocations, { ticker: 'ITSA4' }] },
    { allocations: [...simulation.allocations, { ticker: 'ITSA4', unitPrice: 10 }] },
    { allocatedAmount: 418.30, unallocatedAmount: 4081.70, analysis: { primaryFactors: ['risk'] } }]) {
    assert.equal(describeContributionAnalysis({ ...simulation, ...overrides }).balanceMessage, 'O saldo permanece disponível.')
  }
})

test('a secondary AI model is distinguished from deterministic fallback', () => {
  const status = describeContributionAnalysis({ ...guidance, analysis: { provider: 'Gemini', usedFallback: true } })
  assert.equal(status.isAiAssisted, true)
  assert.match(status.contextMessage, /modelo alternativo de IA/)
})

test('configured rules explain that AI was not used', () => {
  const status = describeContributionAnalysis({ ...guidance, intelligenceAvailability: 'InsufficientIntelligence', analysis: {
    provider: 'deterministic-fallback', executionPath: 'deterministic-configured', usedFallback: true,
    fallbackReason: 'A análise de aportes por IA está desativada na configuração.'
  } })
  assert.equal(status.isAiAssisted, false)
  assert.match(status.contextMessage, /desativada/)
})

test('review failure preserves the valid AI proposal and explains the limitation', () => {
  const status = describeContributionAnalysis({ ...guidance, analysis: { provider: 'Gemini', executionPath: 'review-fallback' } })
  assert.equal(status.isAiAssisted, true)
  assert.equal(status.isFallback, true)
  assert.match(status.contextMessage, /proposta inicial foi preservada/)
})

test('a single rule-based scenario never claims AI influence', () => {
  const status = describeContributionAnalysis({ ...guidance, analysis: { selectionMode: 'single-safe-scenario' } })
  assert.equal(status.isAiAssisted, false)
  assert.match(status.contextMessage, /motor de regras/)
})
