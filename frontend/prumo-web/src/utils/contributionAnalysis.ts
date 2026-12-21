type Analysis = {
  balanceReason?: string | null
  usedFallback?: boolean
  executionPath?: string
  provider?: string
  fallbackReason?: string | null
  selectionMode?: string | null
  selectedScenarioKey?: string | null
}

type Guidance = {
  intelligenceAvailability?: string
  analysis?: Analysis
  allocations: { ticker: string; unitPrice?: number | null }[]
  unallocatedAmount?: number
  classAllocations?: unknown[]
  allocatedAmount: number
  requestedAmount: number
}

function describeBalance(guidance: Guidance, privacyHidden: boolean) {
  const reason = guidance.analysis?.balanceReason
  const balance = guidance.unallocatedAmount
  if (!balance || balance <= 0) return null
  if (reason === 'FinancialConstraint') return guidance.allocatedAmount > 0
    ? 'Os limites financeiros impedem aumentar as compras propostas com esse saldo.'
    : 'O saldo não cobre a compra mínima de nenhum ativo elegível dentro dos limites da simulação.'
  if (!guidance.allocations.length && !guidance.classAllocations?.length)
    return reason === 'NoAction' ? 'A recomendação é aguardar e manter o valor disponível.' : 'O valor permanece disponível para um próximo aporte.'
  if (reason === 'StrategicReserve') return 'A análise recomenda manter parte do aporte em reserva.'

  // Older simulations have no balance reason. Explain only what their saved prices prove.
  const wholeUnits = reason === 'WholeUnits' || (!reason &&
    guidance.allocations.every(asset => asset.unitPrice != null && asset.unitPrice > balance))
  if (!wholeUnits || guidance.classAllocations?.length || !guidance.allocations.length)
    return 'O saldo permanece disponível.'
  const [asset] = guidance.allocations
  const selection = guidance.allocations.length === 1 && asset.ticker ? asset.ticker : 'qualquer um dos ativos selecionados'
  const percent = (guidance.allocatedAmount / guidance.requestedAmount).toLocaleString('pt-BR', {
    style: 'percent', minimumFractionDigits: 2, maximumFractionDigits: 2,
  })
  const remaining = privacyHidden ? 'O saldo' : 'O saldo de ' + balance.toLocaleString('pt-BR', { style: 'currency', currency: 'BRL' })
  return `A proposta utiliza ${percent} do aporte. ${remaining} é insuficiente para comprar mais uma unidade de ${selection} na simulação.`
}

export function describeContributionAnalysis(guidance: Guidance | null, privacyHidden = false) {
  const trace = guidance?.analysis
  const deterministic = trace?.provider?.startsWith('deterministic') === true
    || guidance?.intelligenceAvailability === 'InsufficientIntelligence'
  const isAiAssisted = guidance?.intelligenceAvailability === 'IntelligenceAvailable' && !deterministic
    && trace?.selectionMode !== 'single-safe-scenario'
  const isFallback = deterministic || trace?.usedFallback === true || trace?.executionPath === 'review-fallback'
  let contextMessage = 'A recomendação foi calculada pelo motor determinístico do Prumo.'
  if (deterministic) {
    contextMessage = trace?.fallbackReason ?? 'A análise por IA não foi concluída; o motor de regras calculou a orientação.'
  } else if (trace?.executionPath === 'review-fallback') {
    contextMessage = 'A proposta da IA passou pelas regras do Prumo. A revisão adicional ficou indisponível e a proposta inicial foi preservada.'
  } else if (trace?.usedFallback && isAiAssisted) {
    contextMessage = 'Foi usado um modelo alternativo de IA para calcular ou revisar a distribuição, dentro dos limites validados pelo Prumo.'
  } else if (trace?.selectionMode === 'single-safe-scenario') {
    contextMessage = 'Havia apenas um cenário seguro pré-validado; ele foi aplicado diretamente pelo motor de regras.'
  } else if (isAiAssisted) {
    contextMessage = 'A IA construiu esta distribuição dentro do universo elegível e dos limites validados pelo Prumo.'
  }
  const balanceMessage = isAiAssisted && guidance ? describeBalance(guidance, privacyHidden) : null
  return { isFallback, isAiAssisted, contextMessage, balanceMessage }
}
