import { ContributionContext } from '../components/ContributionContext'
import { translateContributionContext } from '../utils/contributionContext'
import { LoadingState } from '../components/LoadingState'
import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { FontAwesomeIcon } from '@fortawesome/react-fontawesome'
import { faCircleCheck, faCircleInfo, faCopy, faTriangleExclamation, faWandMagicSparkles } from '@fortawesome/free-solid-svg-icons'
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
type Guidance = { guidanceId: string; requestedAmount: number; allocations: Allocation[]; classAllocations?: ClassAllocation[]; avoidedCandidates?: AvoidedCandidate[]; allocatedAmount: number; unallocatedAmount: number; reasons: string[]; evidence?: string[]; analysis?: AnalysisTrace; intelligenceAvailability?: string; jobStatus?: string; decision?: Decision | null }
type Position = { id: string }

const money = (value: number, hidden: boolean) => hidden ? 'R$ ••••••' : new Intl.NumberFormat('pt-BR', { style: 'currency', currency: 'BRL' }).format(value)
const parse = parseDecimalInput
const classLabels: Record<number, string> = { 0: 'Ações', 1: 'FIIs', 2: 'Renda fixa', 3: 'ETF', 4: 'Outros' }
const primaryNeedClassLabels: Record<string, string> = { BrazilianStock: 'Ações', Fii: 'FIIs', FixedIncome: 'Renda fixa', International: 'Internacional', Other: 'Outros' }

const points = new Intl.NumberFormat('pt-BR', { minimumFractionDigits: 1, maximumFractionDigits: 1 })

function Recommendation({ decision, conclusion }: { decision: Decision; conclusion?: string }) {
  const { decisionType, primaryNeed, recommendedScenario, secondaryNeeds, missingData, reasons } = decision
  const noAction = conclusion === 'Inconclusive' || decisionType === 'NoAction'
  const grounded = !noAction && conclusion === 'Grounded'
  const title = {
    ReinforceExisting: 'Reforçar posição existente',
    AddNewAsset: 'Simulação anterior',
    SplitContribution: 'Dividir o aporte',
    NoAction: 'Sem distribuição definida',
  }[decisionType]

  return (
    <section className={`mb-5 rounded-xl border-l-4 bg-slate-50 px-4 py-3 ${grounded ? 'border-emerald-500' : 'border-slate-400'}`}>
      <p className={`text-xs font-bold uppercase tracking-[.14em] ${grounded ? 'text-emerald-700' : 'text-slate-600'}`}>
        {noAction ? 'Análise inconclusiva' : grounded ? 'Recomendação fundamentada' : 'Cenário de alocação'}
      </p>
      <h2 className="mt-1 text-lg font-semibold text-slate-900">{title}</h2>
      {!noAction && !grounded && <p className="mt-1 text-sm text-slate-600">A distribuição ilustra o efeito na carteira. As evidências não confirmam uma oportunidade de compra superior.</p>}
      {!noAction && primaryNeed && <p className="mt-1 text-sm text-slate-600">
        {primaryNeedClassLabels[primaryNeed.assetClass] ?? primaryNeed.assetClass}
        {' · '}<strong className="font-semibold text-slate-800">{points.format(primaryNeed.gapPercentagePoints)} p.p.</strong> abaixo da meta
      </p>}
      <div className="space-y-1 text-xs leading-5 text-slate-600">
        {recommendedScenario && <p>Desvio da carteira de {points.format(recommendedScenario.deviationBefore)} para {points.format(recommendedScenario.deviationAfter)} p.p.</p>}
        {secondaryNeeds?.slice(0, 2).map(need => <p key={`${need.type}-${need.key}`}>{need.reasons[0]}</p>)}
        {missingData[0] && <p>{missingData[0]}</p>}
        {reasons[0] && <p>{reasons[0]}</p>}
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
  const { isFallback, contextMessage } = describeContributionAnalysis(completed, privacyHidden)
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

  return <section className="contribution-modern mx-auto max-w-358 min-w-0 px-6 pb-24 pt-3">
    <div className="rounded-[1.75rem] border border-slate-200 bg-white p-5 shadow-sm sm:p-6">
      <p className="text-xs font-bold uppercase tracking-[0.2em] text-amber-700">Próximo aporte</p>
      <div className="mt-5 grid gap-6 lg:grid-cols-[.8fr_1.5fr_.9fr] lg:gap-7">
        <div className="lg:border-r lg:border-slate-100 lg:pr-8">
          <p className="text-xs font-semibold uppercase tracking-[.14em] text-slate-500">Simulação de aporte</p>
          <h1 className="mt-2 text-2xl font-semibold">Explore um cenário para o próximo aporte.</h1>
          <p className="mt-2 text-xs leading-5 text-slate-500">Os candidatos são definidos automaticamente a partir dos dados da carteira, da estratégia cadastrada e dos eventos relevantes.</p>
          <form className="mt-5" onSubmit={event => { event.preventDefault(); generate.mutate() }}>
            <label className="text-sm font-medium">Qual valor deseja simular?</label>
            <div className="mt-2 flex flex-col gap-2 sm:flex-row">
              <input inputMode="decimal" value={amount} onChange={event => setAmount(event.target.value)} placeholder="R$ 0,00" className="min-w-0 w-full flex-[1.15] rounded-xl border border-slate-300 bg-stone-50 px-4 py-3 sm:w-auto" />
              <button disabled={pending || !amount || !positions.length} className="inline-flex w-full cursor-pointer items-center justify-center rounded-xl bg-slate-900 px-5 py-3 text-sm font-semibold text-white disabled:opacity-50 sm:w-auto">
                <FontAwesomeIcon icon={faWandMagicSparkles} className="mr-2" />{generate.isPending ? 'Enviando...' : 'Gerar cenário'}
              </button>
            </div>
          </form>
          {latest.isLoading && !guidance && !pending && <LoadingState message="Buscando seu último cenário…" className="mt-4" />}
          {pending && <LoadingState message="Preparando seu cenário de aporte…" description="O Prumo está avaliando os ativos e definindo a distribuição." className="mt-4" />}
          {(failed || generate.isError) && <p role="alert" className="mt-4 text-sm text-rose-700">{generate.error?.message ?? 'Não foi possível concluir a análise. Tente novamente.'}</p>}
        </div>

        <div className="min-w-0">{completed ? <>
          {completed.decision && <Recommendation decision={completed.decision} conclusion={completed.analysis?.conclusion} />}
          <div className="flex justify-between"><div><p className="text-xs font-semibold uppercase tracking-[.14em] text-slate-500">Alocação calculada</p><h2 className="mt-1 text-lg font-semibold">Cenário de distribuição</h2><p className="mt-1 max-w-xl text-xs leading-5 text-slate-500">As metas orientam a comparação. O cálculo respeita o orçamento, os bloqueios e as quantidades negociáveis quando há preço. Altere o valor acima para simular outro cenário.</p></div><strong>{money(completed.allocatedAmount, privacyHidden)}</strong></div>
          <div className="mt-4 space-y-4">{completed.classAllocations?.map(item => <div key={`class-${item.assetClass}`} className="rounded-xl border border-dashed border-amber-300 p-3">
            <div className="flex justify-between text-sm"><strong>{classLabels[item.assetClass] ?? 'Classe de ativos'}</strong><span>{money(item.amount, privacyHidden)}</span></div>
            <div className="mt-2 h-2 rounded-full bg-slate-100"><div className="h-full rounded-full bg-amber-400" style={{ width: `${Math.min(item.amount / completed.requestedAmount * 100, 100)}%` }} /></div>
            <p className="mt-1 text-xs text-slate-500">{displayReason(item.reason)} Escolha um ativo dessa classe antes de realizar o aporte.</p>
          </div>)}{completed.allocations.map(item => <div key={item.candidateKey ?? item.assetId ?? item.ticker}>
            <div className="flex justify-between text-sm"><strong>{item.ticker}</strong><span>{money(item.amount, privacyHidden)}</span></div>
            <div className="mt-2 h-2 rounded-full bg-slate-100"><div className="h-full rounded-full bg-emerald-500" style={{ width: `${Math.min(item.amount / completed.requestedAmount * 100, 100)}%` }} /></div>
            {!privacyHidden && item.historicalIncome?.map(d => <p key={d.kind + d.basis} className="mt-1 text-xs text-slate-500">
              {incomeKinds[d.kind] ?? 'Proventos'} ({incomeBases[d.basis] ?? 'base não informada'}) em {d.months} de 12 meses documentados
              {' · '}R$ {d.perShare.toLocaleString('pt-BR', { maximumFractionDigits: 8 })} por unidade, equivalentes a {money(d.total, false)} na quantidade simulada. Histórico, sem previsão de renda.
            </p>)}
            {item.reason && item.reason !== item.ticker && <p className="mt-1 text-xs text-slate-500">{displayReason(item.reason)}</p>}
            {!privacyHidden && <PositionPrice comparison={item.priceComparison} />}
            {item.limitations?.length ? <p className="mt-1 text-xs leading-5 text-amber-700">{item.limitations.join(' ')}</p> : null}
            <button type="button" disabled={item.executed || confirm.isPending} onClick={() => { confirm.reset(); setSelected(item) }} className="mt-2 cursor-pointer rounded-full border border-slate-300 px-3 py-1.5 text-xs font-semibold hover:border-amber-500 disabled:opacity-50">{item.executed ? 'Aporte registrado' : 'Registrar este aporte'}</button>
          </div>)}</div>
          {completed.unallocatedAmount > 0 && <p className="mt-4 flex justify-between border-t border-slate-100 pt-3 text-sm text-slate-600">
            <span>Saldo sem alocação</span><strong>{money(completed.unallocatedAmount, privacyHidden)}</strong>
          </p>}
        </> : <div className="flex min-h-32 items-center rounded-2xl border border-dashed border-slate-200 bg-stone-50 p-5 text-sm text-slate-500">
          {pending ? 'A distribuição será exibida somente após a conclusão da análise.' : 'Informe um valor para iniciar a análise.'}
        </div>}</div>

        <div className="min-w-0 lg:border-l lg:border-slate-100 lg:pl-7">
          <p className="text-sm font-semibold">{pending ? 'Análise em andamento' : 'Contexto do cenário'}</p>
          {completed?.analysis?.reviewQualityCheck?.accepted === false && <p className="mt-3 text-sm text-amber-700">
            O Prumo manteve a proposta inicial. {completed.analysis.reviewQualityCheck.explanation}
          </p>}
          {!completed && !pending ? <p className="mt-4 text-sm leading-6 text-slate-500">Gere um cenário para ver os critérios e o contexto usados pelo Prumo.</p> : pending ? <div className="mt-4 space-y-3"><div className="h-3 motion-safe:animate-pulse rounded bg-slate-200" /><div className="h-3 motion-safe:animate-pulse rounded bg-slate-200" /><div className="h-3 w-3/5 motion-safe:animate-pulse rounded bg-slate-200" /></div>
            : <div className="mt-4 space-y-3 text-sm text-slate-600"><p className={`flex gap-3 font-semibold ${isFallback ? 'text-amber-700' : 'text-emerald-700'}`}><FontAwesomeIcon icon={isFallback ? faTriangleExclamation : faCircleCheck} className="mt-1" /><span>{contextMessage}</span></p>
              {!isFallback && completed?.analysis?.conclusion === 'Grounded' && confidence && <p className="text-xs">A IA indicou confiança <strong>{confidence}</strong> na distribuição inicial do aporte. Essa avaliação não prevê retorno.</p>}
              {!isFallback && !privacyHidden && completed?.analysis?.reviewConsiderations?.length ? <details className="text-xs leading-5">
                <summary className="cursor-pointer font-semibold">{completed.analysis.conclusion === 'Allocation' ? 'Comparação da IA e limitações' : 'O que pesou na revisão'}</summary>
                <ul className="mt-2 list-disc space-y-1 pl-4">{completed.analysis.reviewConsiderations.map((text, index) => <li key={index}>{translateContributionContext(text)}</li>)}</ul>
              </details> : null}
              <ContributionContext reasons={(completed?.reasons ?? []).map(displayReason)} />{completed?.avoidedCandidates?.length ? <details className="border-t border-slate-100 pt-3"><summary className="flex cursor-pointer list-none items-center gap-2 text-xs font-semibold uppercase tracking-[.14em] text-slate-500"><FontAwesomeIcon icon={faCircleInfo} />Alternativas consideradas</summary><div className="mt-3 space-y-2 text-xs">{completed.avoidedCandidates.slice(0, 3).map(candidate => <div key={candidate.assetId}><p><strong>{candidate.ticker}:</strong> {displayReason(translateContributionContext(candidate.reason))}</p>{!privacyHidden && <PositionPrice comparison={candidate.priceComparison} />}</div>)}</div></details> : null}</div>}
        </div>
      </div>
      {completed?.analysis && <details className="mt-6 border-t border-slate-100 pt-4 text-xs text-slate-500"><summary className="cursor-pointer font-semibold text-slate-600">Dados e critérios usados nesta análise</summary><div className="mt-3 grid gap-2 sm:grid-cols-2">{completed.analysis.evaluatedCompositions ? <span>Composições avaliadas pelo motor local: {completed.analysis.evaluatedCompositions}</span> : null}<span>Gerado em: {completed.analysis.generatedAt ? new Date(completed.analysis.generatedAt).toLocaleString('pt-BR') : 'não informado'}</span><span>Decisor: {completed.analysis.decisionEngineVersion ?? completed.analysis.engineVersion ?? 'não informado'}</span><span>Motor-base: {completed.analysis.baselineEngineVersion ?? completed.analysis.engineVersion ?? 'não informado'}</span><span>Provedor/modelo: {[completed.analysis.provider, completed.analysis.model].filter(Boolean).join(' · ') || 'não informado'}</span><span>Política: {completed.analysis.policyVersion ?? 'não informado'}</span><span>Versões dos assessments: {completed.analysis.assessmentVersions?.join(', ') || 'não informado'}</span></div><p className="mt-3 leading-5">O resultado é um cenário calculado com os dados disponíveis no momento. Confira os documentos e informações oficiais antes de decidir.</p>{!privacyHidden && completed.analysis.criteriaJson && <details className="relative mt-4 rounded-xl border border-slate-200 bg-slate-950/95 p-3 text-slate-200"><summary className="cursor-pointer pr-28 font-semibold text-slate-100">Exibir critérios utilizados</summary><CopyCriteriaJsonButton value={completed.analysis.criteriaJson} /><pre className="mt-3 max-h-96 overflow-auto whitespace-pre-wrap wrap-break-word text-[11px] leading-5">{translatedCriteriaJson(completed.analysis.criteriaJson)}</pre></details>}</details>}
      <p role="note" className="mt-6 border-t border-slate-100 pt-4 text-xs leading-5 text-slate-500">As informações apresentadas pelo Prumo têm caráter exclusivamente informativo e educacional. Os cenários calculados não constituem recomendação ou aconselhamento financeiro. Considere seus objetivos e perfil de risco e valide as informações antes de investir. Você é responsável pela decisão final.</p>
    </div>
    {selected && <AppDialog
      title={`Registrar aporte em ${selected.ticker}`}
      description={`Cenário calculado: ${money(selected.amount, privacyHidden)}. Informe o que foi efetivamente realizado.`}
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
