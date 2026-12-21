import { ContributionContext } from '../components/ContributionContext'
import { contributionContext, translateContributionContext } from '../utils/contributionContext'
import { LoadingState } from '../components/LoadingState'
import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { FontAwesomeIcon } from '@fortawesome/react-fontawesome'
import { faCircleInfo, faCopy, faWandMagicSparkles } from '@fortawesome/free-solid-svg-icons'
import { AppDialog } from '../components/AppDialog'
import { parseDecimalInput } from '../utils/decimalInput'
import { getJson, getOptionalJson, sendJson } from '../api/client'
import { contributionExecution } from '../utils/contributionExecution'
import { describeContributionAnalysis } from '../utils/contributionAnalysis'

type PriceComparison = { unitPrice: number; averagePrice: number; differencePercent: number; projectedAveragePrice?: number | null; matchingCloseDate?: string | null }
type IncomeImpact = { kind: string; basis: string; months: number; perShare: number; total: number }
const incomeKinds: Record<string, string> = { Income: 'Rendimentos', Dividend: 'Dividendos', Jcp: 'JCP' }
const incomeBases: Record<string, string> = { Gross: 'bruto', Net: 'líquido', EstimatedNet: 'líquido estimado' }
type Allocation = { historicalIncome?: IncomeImpact[] | null; unitPrice?: number | null; limitations?: string[]; priceComparison?: PriceComparison | null; assetId?: string | null; origin?: string; candidateKey?: string | null; ticker: string; assetClass: number; amount: number; reason: string; executed?: boolean }
type AvoidedCandidate = { priceComparison?: PriceComparison | null; assetId: string; ticker: string; assetClass: number; reason: string }
type AnalysisTrace = { conclusion?: string; reviewConsiderations?: string[]; evaluatedCompositions?: number; reviewQualityCheck?: { accepted: boolean; explanation: string } | null; usedFallback?: boolean; generatedAt?: string; engineVersion?: string; decisionEngineVersion?: string; baselineEngineVersion?: string; provider?: string; model?: string; policyVersion?: string; assessmentVersions?: string[]; evidenceCount?: number; candidateIntelligenceCandidateCount?: number; candidateIntelligenceEvidenceReferenceCount?: number; candidateIntelligenceAssessmentCount?: number; candidateIntelligenceDocumentEvidenceCount?: number; candidateIntelligencePayloadLimited?: boolean; candidatePayloadOriginalChars?: number; candidatePayloadProjectedChars?: number; candidatePayloadPersistedChars?: number; candidatePayloadReductionPercent?: number; storagePayloadChars?: number; proposalContextChars?: number; reviewContextChars?: number; proposalEventCount?: number; reviewEventCount?: number; storagePayloadLimited?: boolean; proposalContextLimited?: boolean; reviewContextLimited?: boolean; workerVersion?: string; workerBuild?: string; executionPath?: string; proposalPromptChars?: number; reviewPromptChars?: number; criteriaJson?: string; fallbackReason?: string | null; selectionMode?: string | null; allocationMode?: string | null; selectedScenarioKey?: string | null; primaryFactors?: string[]; confidence?: string | null; retryCount?: number }
type ClassAllocation = { assetClass: number; amount: number; reason: string }
type DecisionNeed = { type: string; dimension: string; key?: string | null; severity: number; confidence: string; coverage: string; reasons: string[] }
type Decision = { decisionType: 'ReinforceExisting' | 'AddNewAsset' | 'SplitContribution' | 'NoAction'; primaryNeed?: { assetClass: string; gapPercentagePoints: number } | null; recommendedScenario?: { deviationBefore: number; deviationAfter: number; allocations?: { assetId: string }[] } | null; decisionEvidence?: { primaryNeed: string; decisiveFactor: string; concentrationEffect: string; qualityContext: string; valuationContext: string } | null; secondaryNeeds?: DecisionNeed[]; missingData: string[]; reasons: string[] }
type Guidance = { portfolioImpact?: string[]; reasoning?: string; guidanceId: string; requestedAmount: number; allocations: Allocation[]; classAllocations?: ClassAllocation[]; avoidedCandidates?: AvoidedCandidate[]; allocatedAmount: number; unallocatedAmount: number; reasons: string[]; evidence?: string[]; analysis?: AnalysisTrace; intelligenceAvailability?: string; jobStatus?: string; decision?: Decision | null }
type Position = { id: string }

const money = (value: number, hidden: boolean) => hidden ? 'R$ ••••••' : new Intl.NumberFormat('pt-BR', { style: 'currency', currency: 'BRL' }).format(value)
const parse = parseDecimalInput
const classLabels: Record<number, string> = { 0: 'Ações', 1: 'FIIs', 2: 'Renda fixa', 3: 'ETF', 4: 'Outros' }
const primaryNeedClassLabels: Record<string, string> = { BrazilianStock: 'Ações', Fii: 'FIIs', FixedIncome: 'Renda fixa', International: 'Internacional', Other: 'Outros' }

const points = new Intl.NumberFormat('pt-BR', { minimumFractionDigits: 1, maximumFractionDigits: 1 })

function PortfolioImpact({ decision, impact }: { decision?: Decision | null; impact?: string[] }) {
  const { primaryNeed, recommendedScenario, secondaryNeeds, missingData, reasons } = decision ?? {}
  if (!impact?.length && !primaryNeed && !recommendedScenario && !secondaryNeeds?.length && !missingData?.length && !reasons?.length) return null
  return (
    <section className="mt-5 text-sm leading-6 text-slate-600">
      <h3 className="font-semibold text-slate-900">Impacto na carteira</h3>
      {primaryNeed && <p>
        {primaryNeedClassLabels[primaryNeed.assetClass] ?? primaryNeed.assetClass}
        {' · '}<strong className="font-semibold text-slate-800">{points.format(primaryNeed.gapPercentagePoints)} p.p.</strong> abaixo da meta
      </p>}
      <div className="space-y-1 text-xs leading-5 text-slate-600">
        {impact?.map(text => <p key={text}>{text}</p>)}
        {recommendedScenario && <p>Desvio da carteira de {points.format(recommendedScenario.deviationBefore)} para {points.format(recommendedScenario.deviationAfter)} p.p.</p>}
        {secondaryNeeds?.slice(0, 2).map(need => <p key={`${need.type}-${need.key}`}>{need.reasons[0]}</p>)}
        {missingData?.[0] && <p>{missingData[0]}</p>}
        {reasons?.[0] && <p>{reasons[0]}</p>}
      </div>
    </section>
  )
}

function CopyCriteriaJsonButton({ value }: { value: string }) {
  const [copied, setCopied] = useState(false)
  const copy = async () => {
    await navigator.clipboard.writeText(value)
    setCopied(true)
    window.setTimeout(() => setCopied(false), 2000)
  }
  return <button type="button" onClick={() => void copy()} className="absolute right-3 top-2 inline-flex items-center gap-1 rounded-lg border border-slate-500 px-2 py-1 text-[11px] font-semibold text-slate-100 hover:bg-slate-800"><FontAwesomeIcon icon={faCopy} />{copied ? 'Copiado' : 'Copiar JSON'}</button>
}

const criteriaLabels: Record<string, string> = {
  Allocations: 'Alocações', ProposedAllocation: 'Alocação proposta', PortfolioBefore: 'Carteira antes', PortfolioAfter: 'Carteira depois', Impact: 'Impacto', ClassDeviationBefore: 'Desvio da classe antes', ClassDeviationAfter: 'Desvio da classe depois', ClassDeviationGain: 'Melhora do desvio da classe', LargestPositionWeightBefore: 'Peso da maior posição antes', LargestPositionWeightAfter: 'Peso da maior posição depois', LargestPositionWeightGain: 'Redução do peso da maior posição', CandidateKey: 'Identificador do ativo', Ticker: 'Ticker', Amount: 'Valor', Reason: 'Motivo', Evidence: 'Evidência', AssetId: 'Identificador do ativo', AssetClass: 'Classe do ativo', Identity: 'Identidade', Origin: 'Origem', External: 'Dados externos', Key: 'Chave', Value: 'Valor', ProjectionConfidence: 'Confiança da projeção', ProjectionWarnings: 'Alertas da projeção', CurrentValue: 'Valor atual', TargetPercentage: 'Meta percentual', CurrentPercentage: 'Percentual atual', DecisionScore: 'Pontuação da decisão', KnownCatalog: 'Catálogo conhecido', ExternalDiscovery: 'Descoberta externa', confidence: 'confiança', reason: 'motivo', amount: 'valor', ticker: 'ticker', assetClass: 'classe do ativo', candidateKey: 'identificador do ativo', classDeviationGain: 'melhora do desvio da classe'
}

function translatedCriteriaJson(value: string) {
  try {
    const translate = (item: unknown): unknown => {
      if (Array.isArray(item)) return item.map(translate)
      if (item && typeof item === 'object') return Object.fromEntries(Object.entries(item).map(([key, child]) => [criteriaLabels[key] ?? key, translate(child)]))
      if (typeof item === 'string') return criteriaLabels[item] ?? item
      return item
    }
    return JSON.stringify(translate(JSON.parse(value)), null, 2)
  } catch {
    return value.replace(/"classDeviationGain"/g, '"Melhora do desvio da classe"')
  }
}

function PositionPrice({ comparison }: { comparison?: PriceComparison | null }) {
  if (!comparison) return null
  const { unitPrice, averagePrice, differencePercent, projectedAveragePrice, matchingCloseDate } = comparison
  const difference = Math.abs(differencePercent).toLocaleString('pt-BR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
  const relative = differencePercent === 0 ? 'em linha com o' : difference + '% ' + (differencePercent < 0 ? 'abaixo do' : 'acima do')
  return <div className="mt-2 space-y-0.5 text-xs leading-5">
    <p>Preço local de <strong>{money(unitPrice, false)}</strong>, {relative} seu preço médio de <strong>{money(averagePrice, false)}</strong>.</p>
    {projectedAveragePrice != null && <p>Com o aporte, o preço médio estimado seria de <strong>{money(projectedAveragePrice, false)}</strong>.</p>}
    <p className="text-slate-500">{matchingCloseDate ? 'O preço coincide com o fechamento local de ' + matchingCloseDate.split('-').reverse().join('/') + '.' : 'Data da cotação local não confirmada.'}</p>
  </div>
}

export function ContributionSectionModern({ portfolioId, positions, privacyHidden }: { portfolioId: string; positions: Position[]; privacyHidden: boolean }) {
  const displayReason = (reason: string) => privacyHidden ? reason.replace(/R\$\s*[\d.,]*\d/g, 'R$ ••••••').replace(/\d+ unidade\(s\)/g, '•• unidades').replace(/considerando [\d.,]+ alocados/g, 'considerando o valor alocado') : reason
  const queryClient = useQueryClient()
  const [amount, setAmount] = useState('')
  const [guidance, setGuidance] = useState<Guidance | null>(null)
  const [selected, setSelected] = useState<Allocation | null>(null)
  const generate = useMutation({
    mutationFn: () => sendJson<Guidance, { amount: number }>(`/api/portfolios/${portfolioId}/contribution-guidance`, 'POST', { amount: parse(amount) }),
    onMutate: () => setGuidance(null),
    onSuccess: setGuidance
  })
  const latest = useQuery({
    queryKey: ['latest-contribution', portfolioId],
    queryFn: () => getOptionalJson<Guidance>(`/api/portfolios/${portfolioId}/contribution-guidance/latest`),
  })
  const activeGuidance = guidance ?? latest.data
  const polling = useQuery({
    queryKey: ['standalone-contribution', portfolioId, activeGuidance?.guidanceId],
    queryFn: () => getJson<Guidance>(`/api/portfolios/${portfolioId}/contribution-guidance/${activeGuidance?.guidanceId}`),
    enabled: Boolean(activeGuidance?.guidanceId && activeGuidance.jobStatus && !['Completed', 'Failed'].includes(activeGuidance.jobStatus)),
    refetchInterval: query => ['Completed', 'Failed'].includes(query.state.data?.jobStatus ?? '') ? false : 1500
  })
  const current = activeGuidance?.jobStatus === 'Completed' ? activeGuidance : polling.data ?? activeGuidance
  const pending = generate.isPending || Boolean(current?.jobStatus && !['Completed', 'Failed'].includes(current.jobStatus))
  const completed = current?.jobStatus === 'Completed' ? current : null
  const { isFallback, isAiAssisted, contextMessage } = describeContributionAnalysis(completed, privacyHidden)
  const confidence = ({ high: 'alta', medium: 'moderada', low: 'baixa' } as Record<string, string>)[completed?.analysis?.confidence?.toLowerCase() ?? '']
  const failed = current?.jobStatus === 'Failed'

  const confirm = useMutation({
    mutationFn: (value: { quantity: number; unitPrice: number }) => {
      if (!completed || !selected) throw new Error('Selecione o aporte realizado.')
      return sendJson(`/api/portfolios/${portfolioId}/contributions`, 'POST', contributionExecution(completed.guidanceId, selected, value.quantity, value.unitPrice))
    },
    onSuccess: async () => {
      setSelected(null)
      if (completed) setGuidance(await getJson<Guidance>(`/api/portfolios/${portfolioId}/contribution-guidance/${completed.guidanceId}`))
      await queryClient.invalidateQueries({ queryKey: ['history-timeline', portfolioId] })
      await queryClient.invalidateQueries({ queryKey: ['dashboard', portfolioId] })
      await queryClient.invalidateQueries({ queryKey: ['latest-contribution', portfolioId] })
    }
  })

  const hasAllocation = Boolean(completed && (completed.allocations.length || completed.classAllocations?.length))
  const conclusion = completed?.analysis?.conclusion
  const reasons = completed?.reasons?.length ? completed.reasons : [completed?.reasoning || completed?.decision?.reasons?.[0] || '']
  const { paragraphs, review } = contributionContext(
    reasons.map(text => displayReason(conclusion ? text : translateContributionContext(text))),
    privacyHidden ? [] : completed?.analysis?.reviewConsiderations,
  )
  const limitations = completed?.allocations.flatMap(item => (item.limitations ?? [])
    .filter(text => !paragraphs.some(paragraph => paragraph.includes(text)))
    .map(text => ({ ticker: item.ticker, text }))) ?? []
  const alternatives = completed?.avoidedCandidates ?? []
  const hasNotes = Boolean(review.length || alternatives.length || limitations.length)

  return <section className="contribution-modern mx-auto w-full max-w-358 min-w-0 px-6 pb-24 pt-3">
    <div className="rounded-[1.75rem] border border-slate-200 bg-white p-5 shadow-sm sm:p-8">
      <header className="flex flex-col justify-between gap-4 border-b border-slate-200 pb-5 md:flex-row md:items-center">
        <div>
          <p className="text-xs font-bold uppercase tracking-[.2em] text-amber-700">Próximo aporte</p>
          <h1 className="mt-1 text-2xl font-semibold tracking-tight text-slate-900 sm:text-3xl">Análise de investimentos</h1>
        </div>
        <form className="min-w-0 md:w-88" onSubmit={event => { event.preventDefault(); generate.mutate() }}>
          <label htmlFor="contribution-amount" className="text-sm font-medium text-slate-700">Valor para simular</label>
          <div className="mt-1.5 flex flex-wrap gap-2">
            <input id="contribution-amount" inputMode="decimal" value={amount} onChange={event => setAmount(event.target.value)} placeholder="R$ 0,00" className="w-0 min-w-28 flex-1 rounded-xl border border-slate-300 bg-stone-50 px-3 py-2.5" />
            <button disabled={pending || !amount || !positions.length} className="inline-flex flex-auto items-center justify-center gap-2 rounded-xl bg-slate-900 px-4 py-2.5 text-sm font-semibold text-white disabled:opacity-50">
              <FontAwesomeIcon icon={faWandMagicSparkles} />{generate.isPending ? 'Enviando…' : 'Simular'}
            </button>
          </div>
        </form>
      </header>
      {latest.isLoading && !guidance && !pending && <LoadingState message="Buscando sua última análise…" className="mt-4" />}
      {pending && <LoadingState message="Analisando sua carteira…" description="O Prumo está avaliando os ativos e a distribuição do aporte." className="mt-4" />}
      {(failed || generate.isError) && <p role="alert" className="mt-4 text-sm text-rose-700">{generate.error?.message ?? 'Não foi possível concluir a análise. Tente novamente.'}</p>}
      {!completed && !pending && !latest.isLoading && !failed && !generate.isError && <p className="mt-5 max-w-prose text-sm leading-6 text-slate-600">
        Informe um valor para comparar os ativos da sua carteira considerando sua estratégia e os eventos recentes.
      </p>}
      {completed && <>
        <div className={hasNotes ? 'mt-6 grid gap-6 lg:grid-cols-[minmax(0,1.85fr)_minmax(0,1fr)] lg:gap-8' : 'mt-6'}>
          <article className="min-w-0">
            <h2 className="mb-4 flex items-center gap-3 text-xl font-semibold text-slate-900">
              <span className="h-5 w-1 rounded-full bg-amber-500" aria-hidden="true" />
              {hasAllocation ? 'Conclusão da análise' : 'Sem compra proposta'}
            </h2>
            {completed.analysis?.reviewQualityCheck?.accepted === false && <p className="mb-3 text-sm text-amber-700">
              O Prumo manteve a proposta inicial. {displayReason(completed.analysis.reviewQualityCheck.explanation)}
            </p>}
            {(isFallback || completed.analysis?.selectionMode === 'single-safe-scenario') && <p className="mb-3 text-sm leading-6 text-slate-600">{displayReason(contextMessage)}</p>}
            <ContributionContext paragraphs={paragraphs} />
            {!hasAllocation && isAiAssisted && !isFallback && <p className="mt-3 text-sm text-slate-600">{contextMessage}</p>}
          </article>
          {hasNotes && <aside className="min-w-0 space-y-5 border-t border-slate-200 pt-5 text-sm leading-6 text-slate-700 wrap-anywhere lg:border-l lg:border-t-0 lg:pl-7 lg:pt-0">
            {limitations.length > 0 && <section>
              <h3 className="mb-2 flex items-center gap-2 font-semibold text-slate-900"><FontAwesomeIcon icon={faCircleInfo} className="text-slate-500" />Limites dos dados</h3>
              {limitations.map(item => <p key={item.ticker + item.text} className="mt-2"><strong>{item.ticker}</strong> · {displayReason(item.text)}</p>)}
            </section>}
            {alternatives.length > 0 && <section>
              <h3 className="mb-2 font-semibold text-slate-900">Alternativas consideradas</h3>
              {alternatives.map(candidate => <details key={candidate.assetId} className="border-b border-slate-100 py-2">
                <summary className="cursor-pointer font-semibold">{candidate.ticker} <span className="ml-1 text-xs font-normal text-slate-500">{classLabels[candidate.assetClass]}</span></summary>
                <p className="mt-2">{displayReason(translateContributionContext(candidate.reason))}</p>
                {!privacyHidden && <PositionPrice comparison={candidate.priceComparison} />}
              </details>)}
            </section>}
            {review.length > 0 && <details open={window.matchMedia('(min-width: 1024px)').matches}>
              <summary className="cursor-pointer font-semibold text-slate-900">Ressalvas da revisão ({review.length})</summary>
              <ul className="mt-3 list-disc space-y-3 pl-4 text-[13px] leading-5 marker:text-amber-600">{review.map(text => <li key={text} className="whitespace-pre-line">{text}</li>)}</ul>
            </details>}
          </aside>}
        </div>
        <section className="mt-7 border-t border-slate-200 pt-6">
          <div className="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1">
            <h2 className="text-xl font-semibold text-slate-900">{hasAllocation ? 'Distribuição proposta' : 'Saldo disponível'}</h2>
            <strong className="text-lg tabular-nums sm:text-xl">{money(hasAllocation ? completed.allocatedAmount : completed.unallocatedAmount, privacyHidden)}</strong>
          </div>
          {hasAllocation && <>
            {conclusion === 'Grounded' && <p className="mt-1 text-sm text-slate-600">A análise identificou uma oportunidade de preço com base nos indicadores disponíveis.</p>}
            {conclusion === 'Allocation' && <p className="mt-1 text-sm text-slate-600">Sem vantagem de preço demonstrada.</p>}
            {!isFallback && conclusion === 'Grounded' && confidence && <p className="mt-1 text-xs text-slate-600">A IA indicou confiança <strong>{confidence}</strong> na distribuição inicial do aporte. Essa avaliação não prevê retorno.</p>}
            <div className="mt-5 grid gap-5 md:grid-cols-[repeat(auto-fit,minmax(min(100%,22rem),1fr))]">{completed.classAllocations?.map(item => <div key={`class-${item.assetClass}`} className="rounded-xl border border-dashed border-amber-300 p-3">
              <div className="flex justify-between text-sm"><strong>{classLabels[item.assetClass] ?? 'Classe de ativos'}</strong><span>{money(item.amount, privacyHidden)}</span></div>
              <div className="mt-2 h-2 rounded-full bg-slate-100"><div className="h-full rounded-full bg-amber-400" style={{ width: `${Math.min(item.amount / completed.requestedAmount * 100, 100)}%` }} /></div>
              <p className="mt-2 text-xs leading-5 text-slate-600">{displayReason(item.reason)} Escolha um ativo dessa classe antes de realizar o aporte.</p>
            </div>)}{completed.allocations.map(item => <div key={item.candidateKey ?? item.assetId ?? item.ticker} className="min-w-0 text-slate-700">
              <div className="flex justify-between text-sm"><strong>{item.ticker}</strong><span>{money(item.amount, privacyHidden)}</span></div>
              <div className="mt-2 h-2 rounded-full bg-slate-100"><div className="h-full rounded-full bg-emerald-500" style={{ width: `${Math.min(item.amount / completed.requestedAmount * 100, 100)}%` }} /></div>
              {item.reason && item.reason !== item.ticker && <p className="mt-2 text-sm leading-6">{displayReason(item.reason)}</p>}
              {!privacyHidden && item.historicalIncome?.map(d => <p key={d.kind + d.basis} className="mt-2 text-xs leading-5 text-slate-600">
                {incomeKinds[d.kind] ?? 'Proventos'} ({incomeBases[d.basis] ?? 'base não informada'}) em {d.months} de 12 meses documentados
                {' · '}R$ {d.perShare.toLocaleString('pt-BR', { maximumFractionDigits: 8 })} por unidade, equivalentes a {money(d.total, false)} na quantidade simulada. Histórico, sem previsão de renda.
              </p>)}
              {!privacyHidden && (item.priceComparison
                ? <PositionPrice comparison={item.priceComparison} />
                : item.assetId && !!item.unitPrice && <p className="mt-2 text-xs text-slate-500">Preço médio de aquisição indisponível.</p>)}
            </div>)}</div>
            {completed.unallocatedAmount > 0 && <p className="mt-4 flex justify-between border-t border-slate-100 pt-3 text-sm text-slate-600">
              <span>Saldo disponível</span><strong>{money(completed.unallocatedAmount, privacyHidden)}</strong>
            </p>}
            {completed.unallocatedAmount > 0 && isAiAssisted && !isFallback && <p className="mt-1 text-xs leading-5 text-slate-500">{contextMessage}</p>}
            <PortfolioImpact decision={completed.decision} impact={completed.portfolioImpact?.map(displayReason)} />
            {completed.allocations.length > 0 && <div className="mt-5 border-t border-slate-100 pt-4">
              <h3 className="text-sm font-semibold text-slate-900">Registro do aporte</h3>
              <p className="mt-1 text-xs leading-5 text-slate-500">Registre apenas as compras que você realizou.</p>
              <div className="mt-3 flex flex-wrap gap-2">
                {completed.allocations.map(item => <button key={item.candidateKey ?? item.assetId ?? item.ticker} type="button" disabled={item.executed || confirm.isPending} onClick={() => { confirm.reset(); setSelected(item) }} className="cursor-pointer rounded-xl border border-slate-300 px-4 py-2.5 text-sm font-semibold hover:border-amber-500 disabled:opacity-50">{item.executed ? 'Aporte registrado' : 'Registrar aporte'} · {item.ticker}</button>)}
              </div>
            </div>}
          </>}
        </section>
      </>}
      {completed?.analysis && <details className="mt-6 border-t border-slate-100 pt-4 text-xs text-slate-500"><summary className="cursor-pointer font-semibold text-slate-600">Dados e critérios usados nesta análise</summary><div className="mt-3 grid gap-2 sm:grid-cols-2">{completed.analysis.evaluatedCompositions ? <span>Composições avaliadas pelo motor local: {completed.analysis.evaluatedCompositions}</span> : null}<span>Gerado em: {completed.analysis.generatedAt ? new Date(completed.analysis.generatedAt).toLocaleString('pt-BR') : 'não informado'}</span><span>Decisor: {completed.analysis.decisionEngineVersion ?? completed.analysis.engineVersion ?? 'não informado'}</span><span>Motor-base: {completed.analysis.baselineEngineVersion ?? completed.analysis.engineVersion ?? 'não informado'}</span><span>Provedor/modelo: {[completed.analysis.provider, completed.analysis.model].filter(Boolean).join(' · ') || 'não informado'}</span><span>Política: {completed.analysis.policyVersion ?? 'não informado'}</span><span>Versões dos assessments: {completed.analysis.assessmentVersions?.join(', ') || 'não informado'}</span></div><p className="mt-3 leading-5">O resultado é um cenário calculado com os dados disponíveis no momento. Confira os documentos e informações oficiais antes de decidir.</p>{!privacyHidden && completed.analysis.criteriaJson && <details className="relative mt-4 rounded-xl border border-slate-200 bg-slate-950/95 p-3 text-slate-200"><summary className="cursor-pointer pr-28 font-semibold text-slate-100">Exibir critérios utilizados</summary><CopyCriteriaJsonButton value={completed.analysis.criteriaJson} /><pre className="mt-3 max-h-96 overflow-auto whitespace-pre-wrap wrap-break-word text-[11px] leading-5">{translatedCriteriaJson(completed.analysis.criteriaJson)}</pre></details>}</details>}
      <p role="note" className="mt-6 border-t border-slate-100 pt-4 text-xs leading-5 text-slate-500">As informações apresentadas pelo Prumo têm caráter exclusivamente informativo e educacional. Os cenários calculados não constituem recomendação ou aconselhamento financeiro. Considere seus objetivos e perfil de risco e valide as informações antes de investir. Você é responsável pela decisão final.</p>
    </div>
    {selected && <AppDialog
      title={`Registrar aporte em ${selected.ticker}`}
      description={`Valor simulado: ${money(selected.amount, privacyHidden)}. Informe o que foi efetivamente realizado.`}
      fields={[
        { name: 'quantity', label: 'Quantidade comprada', defaultValue: '1', inputMode: 'decimal' },
        { name: 'unitPrice', label: 'Preço unitário realizado', defaultValue: '0', inputMode: 'decimal', decimalPlaces: 2 },
        { name: 'totalPrice', label: 'Preço total', readOnly: true, getValue: values => money(parse(values.quantity) * parse(values.unitPrice), privacyHidden) }
      ]}
      confirmLabel="Confirmar aporte"
      confirmError={confirm.error?.message}
      confirmPending={confirm.isPending}
      onClose={() => setSelected(null)}
      onConfirm={values => {
        const quantity = parse(values.quantity)
        const unitPrice = parse(values.unitPrice)
        if (!Number.isFinite(quantity) || quantity <= 0 || !Number.isFinite(unitPrice) || unitPrice <= 0)
          return 'Quantidade e preço devem ser positivos.'
        confirm.mutate({ quantity, unitPrice })
      }}
    />}
  </section>
}
