import { test } from 'node:test'
import assert from 'node:assert/strict'
import { describeContributionAnalysis } from './contributionAnalysis.ts'

const guidance = { intelligenceAvailability: 'IntelligenceAvailable', allocations: [{}], allocatedAmount: 100, requestedAmount: 100 }

const simulation = { ...guidance, allocations: [{ ticker: 'PETR4', unitPrice: 41.83 }],
  requestedAmount: 4500, allocatedAmount: 4475.81, unallocatedAmount: 24.19 }

test('a small residual is explained using the simulated price and respects privacy', () => {
  assert.match(describeContributionAnalysis(simulation).contextMessage, /99,46%.*24,19.*mais uma unidade de PETR4/)
  assert.doesNotMatch(describeContributionAnalysis(simulation, true).contextMessage, /24,19|R\$/)
})

test('waiting is a valid decision without an inferred lack of preference or a technical error', () => {
  const result = describeContributionAnalysis({ ...guidance, allocations: [], allocatedAmount: 0, unallocatedAmount: 100 })
  assert.equal(result.isFallback, false)
  assert.equal(result.contextMessage, 'O valor permanece disponível para um próximo aporte.')
})

test('partial allocations do not assume a rounding residual without sufficient evidence', () => {
  for (const overrides of [{ allocations: [{ ticker: 'PETR4' }] }, { unallocatedAmount: 41.83 },
    { classAllocations: [{}] }, { allocations: [...simulation.allocations, { ticker: 'ITSA4' }] }]) {
    assert.match(describeContributionAnalysis({ ...simulation, ...overrides }).contextMessage, /distribuição parcial/)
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
