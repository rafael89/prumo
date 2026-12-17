import { LoadingState } from '../components/LoadingState'
import { TransactionReconciliationSection } from './TransactionReconciliationSection'
import { useState } from 'react'
import { useEffect, useRef } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Pagination } from '../components/Pagination'
import { FontAwesomeIcon } from '@fortawesome/react-fontawesome'
import { faCheck, faCircleCheck, faCircleInfo, faFileArrowUp, faMagnifyingGlass, faRotate } from '@fortawesome/free-solid-svg-icons'
import { apiBaseUrl } from '../api/client'
import { RecentAnalysisModal, type DashboardAssessment } from './DashboardOverview'
const apiUrl = apiBaseUrl
type RadarItem = { assessmentId: string; tradingAlertThrough?: string | null; investmentEventId: string; documentAnalysisId: string; affectedAssets: string[]; eventType: number; occurredAt: string | null; documentPublishedAt: string | null; attentionPriority: number | string; actionRequirement: number; capitalDecisionImpact: number; status: number | string; requiresAttention: boolean; eventSummary: string; events?: Array<{ investmentEventId: string; eventType: number; occurredAt: string | null; summary: string }>; impact?: string; summary: string; whyItMatters: string; suggestedBehavior: string; confidence: number; generatedAt: string; evidence: Array<{ documentId: string; documentAnalysisId: string }>; documentImportance?: string; novelty?: string; impactDirection?: string; materiality?: string }
type RadarResponse = { attentionNow: RadarItem[]; recentUpdates: RadarItem[]; requiresAttention: number; page: number; totalPages: number; totalItems: number }
type Position = { id: string; assetClass: number; ticker: string }
type Health = { status: string; allocationDeviations: Array<{ assetClass: number; currentPercentage: number; targetPercentage: number; deviationPercentagePoints: number; direction: string }>; mainDeviation: { assetClass: number; currentPercentage: number; targetPercentage: number; deviationPercentagePoints: number; direction: string } | null; capitalNeeds: Array<{ assetClass: number; deficitPercentagePoints: number; priorityOrder: number }>; policyVersion: string; generatedAt: string }
type Guidance = { guidanceId: string; status: string; contributionAmount: number; allocations: Array<{ assetId: string; ticker: string; assetClass: number; amount: number; reason: string; evidence: string[] }>; avoidedCandidates: Array<{ assetId: string; ticker: string; reasonType: string; reason: string; evidence: string[] }>; unallocatedAmount: number; allocationStyle: string; reasons: string[]; evidence: string[]; requestedAmount: number; allocatedAmount: number; intelligenceAvailability?: string; reasoning?: string; jobStatus?: string; reused?: boolean }
type ImportPreview = { importSessionId: string; newAssets: string[]; updatedPositions: string[]; warnings: string[]; errors: string[]; canConfirm: boolean }
type ImportConfirmation = { importedTransactions?: number; ignoredDuplicateTransactions?: number; autoReconciledTransactions?: number; cnpjsRecorded?: number }
const radarNoveltyLabels: Record<string, string> = { New: 'novo', Update: 'atualização', Repeat: 'continuidade', Unknown: 'novidade desconhecida' }
const radarImportanceLabels: Record<string, string> = { Critical: 'crítica', Relevant: 'relevante', Informative: 'informativa', NoAction: 'sem ação' }
const radarDirectionLabels: Record<string, string> = { Positive: 'positivo', Negative: 'negativo', Mixed: 'misto', Neutral: 'neutro', Indeterminate: 'indeterminado' }
const radarPriorityValues = ['Low', 'Medium', 'High', 'Critical']
function normalizeRadarPriority(value: number | string) { return typeof value === 'number' ? radarPriorityValues[value] ?? 'Low' : ['Low', 'Medium', 'High', 'Critical'].includes(value) ? value : 'Low' }
const radarPriorityLabels: Record<string, string> = { Critical: 'crítico', High: 'alto', Medium: 'médio', Low: 'baixo' }
const radarPriorityTone: Record<string, string> = { Critical: 'level-critical', High: 'level-high', Medium: 'level-medium', Low: 'level-low' }
async function getJson<T>(path: string): Promise<T> { const response = await fetch(apiUrl + path); if (!response.ok) throw new Error('Não foi possível carregar os dados.'); return response.json() }
async function getOptionalJson<T>(path: string): Promise<T | null> { const response = await fetch(apiUrl + path); if (response.status === 404) return null; if (!response.ok) throw new Error('Não foi possível carregar os dados.'); return response.json() }
async function sendJson<TResponse, TRequest>(path: string, method: 'POST' | 'PUT' | 'PATCH', body: TRequest): Promise<TResponse> { const response = await fetch(apiUrl + path, { method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }); if (!response.ok) { const message = await response.text(); throw new Error(message || 'Não foi possível concluir a operação.'); } return response.status === 204 ? undefined as TResponse : response.json() }
async function readError(response: Response, fallback: string) { const text = await response.text(); if (!text || response.status >= 500 || text.length > 500) return fallback; return text }
function formatCurrency(value: number | null | undefined, hidden = false) { if (hidden) return 'R$ ••••••'; if (value == null) return 'Sem valor'; return new Intl.NumberFormat('pt-BR', { style: 'currency', currency: 'BRL' }).format(value) }
function formatDate(value: string | null) { return value ? new Intl.DateTimeFormat('pt-BR', { dateStyle: 'medium', timeStyle: 'short' }).format(new Date(value)) : '-' }
export function PortfolioHealthSection({ portfolioId }: { portfolioId: string }) {
  const health = useQuery({ queryKey: ['health', portfolioId], queryFn: () => getJson<Health>(`/api/portfolios/${portfolioId}/health`) })
  const labels: Record<string, string> = { NotConfigured: 'Configure as alocações-alvo da carteira.', EmptyPortfolio: 'Alocações-alvo configuradas, mas ainda não há posições.', Aligned: 'Carteira alinhada com as alocações-alvo.', SlightlyUnbalanced: 'Carteira levemente fora das alocações-alvo.', Unbalanced: 'Carteira fora das alocações-alvo.', StronglyUnbalanced: 'Carteira significativamente fora das alocações-alvo.' }
  const classes: Record<number, string> = { 0: 'Ações', 1: 'FIIs', 2: 'Renda fixa', 3: 'ETF', 4: 'Outros' }
  if (health.isLoading) return <section className="mx-auto max-w-358 px-6 pb-3 pt-3"><LoadingState message="Calculando a saúde da sua carteira…" /></section>
  if (health.isError || !health.data) return <section className="mx-auto max-w-358 px-6 pb-3 pt-3"><div className="rounded-[1.75rem] border border-rose-200 bg-rose-50 p-5 text-sm text-rose-700">Não foi possível calcular a saúde da carteira.</div></section>
  const result = health.data
  return <section className="mx-auto max-w-358 px-6 pb-3 pt-3"><div className="rounded-[1.75rem] border border-slate-200 bg-white p-5 shadow-sm"><p className="text-xs font-semibold uppercase tracking-[0.2em] text-amber-700">Saúde da carteira</p><h2 className="mt-2 text-2xl font-semibold">{labels[result.status]}</h2>{result.mainDeviation && <p className="mt-3 text-sm text-slate-600"><strong>Principal desvio:</strong> {classes[result.mainDeviation.assetClass]} · atual {result.mainDeviation.currentPercentage.toFixed(2)}% · meta {result.mainDeviation.targetPercentage.toFixed(2)}% · {result.mainDeviation.deviationPercentagePoints.toFixed(2)} p.p.</p>}{result.allocationDeviations.length > 0 && <div className="mt-4 grid gap-2 sm:grid-cols-2 lg:grid-cols-3">{result.allocationDeviations.map(item => <div key={item.assetClass} className="rounded-xl bg-stone-50 px-3 py-2 text-sm"><strong>{classes[item.assetClass]}</strong><span className="ml-2 text-slate-600">{item.currentPercentage.toFixed(2)}% / {item.targetPercentage.toFixed(2)}%</span></div>)}</div>}<p className="mt-4 text-xs text-slate-400">Policy v{result.policyVersion}</p></div></section>
}
export function TargetAllocationSection({ portfolioId }: { portfolioId: string }) {
  const queryClient = useQueryClient()
  const classes = [0, 1, 2, 3, 4]
  const labels: Record<number, string> = { 0: 'Ações', 1: 'FIIs', 2: 'Renda fixa', 3: 'ETF', 4: 'Outros' }
  const targets = useQuery({ queryKey: ['targets', portfolioId], queryFn: () => getOptionalJson<Array<{ assetClass: number; targetPercentage: number }>>(`/api/portfolios/${portfolioId}/target-allocations`) })
  const [values, setValues] = useState<Record<number, string>>({})
  const [saveToast, setSaveToast] = useState<string | null>(null)
  useEffect(() => { if (!saveToast) return; const timeout = window.setTimeout(() => setSaveToast(null), 4000); return () => window.clearTimeout(timeout) }, [saveToast])
  const save = useMutation({ mutationFn: () => sendJson<unknown, object>(`/api/portfolios/${portfolioId}/target-allocations`, 'PUT', { allocations: classes.filter(assetClass => { const value = values[assetClass]; return value !== undefined ? value.trim() !== '' : targets.data?.some(item => item.assetClass === assetClass) }).map(assetClass => ({ assetClass, targetPercentage: Number(values[assetClass] ?? targets.data?.find(x => x.assetClass === assetClass)?.targetPercentage ?? 0) })) }), onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: ['targets', portfolioId] }); await queryClient.invalidateQueries({ queryKey: ['health', portfolioId] }); await queryClient.invalidateQueries({ queryKey: ['dashboard', portfolioId] }); setSaveToast('Alocação-alvo salva com sucesso.') } })
  const total = classes.reduce((sum, assetClass) => sum + Number(values[assetClass] ?? targets.data?.find(x => x.assetClass === assetClass)?.targetPercentage ?? 0), 0)
  return <section className="min-w-0 rounded-2xl border border-slate-200 bg-white p-4">
    <h2 className="text-base font-semibold tracking-tight">Alocação-alvo</h2>
    <p className="mt-1 text-sm text-slate-600">Defina o percentual desejado por classe de ativo.</p>
    <div className="mt-4 grid grid-cols-3 gap-2 min-[400px]:grid-cols-5">
      {classes.map(assetClass => <label key={assetClass} className="min-w-0 text-xs font-medium text-slate-700">
        {labels[assetClass]}
        <input inputMode="decimal" value={values[assetClass] ?? targets.data?.find(x => x.assetClass === assetClass)?.targetPercentage ?? ''} onChange={e => setValues(current => ({ ...current, [assetClass]: e.target.value }))} className="mt-1 block h-10 w-full min-w-0 rounded-lg border border-slate-300 bg-slate-50 px-2 text-sm tabular-nums" placeholder="0" />
      </label>)}
    </div>
    <div className="mt-4 flex flex-wrap items-center justify-between gap-2 border-t border-slate-200 pt-3">
      <span className={`text-xs font-semibold tabular-nums ${Math.abs(total - 100) <= .01 ? 'text-emerald-700' : 'text-rose-700'}`}>Total {total.toFixed(2)}%</span>
      <button type="button" aria-label="Salvar alocação-alvo" title="Salvar alocação-alvo" disabled={save.isPending || Math.abs(total - 100) > .01} onClick={() => save.mutate()} className="min-h-9 rounded-lg border border-slate-300 px-3 text-sm font-semibold text-slate-700 transition hover:bg-slate-100 disabled:opacity-50">Salvar</button>
    </div>
    {saveToast && <div role="status" aria-live="polite" className="mt-3 rounded-xl border border-emerald-200 bg-emerald-50 px-4 py-3 text-sm font-semibold text-emerald-900">{saveToast}</div>}
  </section>
}

export function RadarSection({ portfolioId }: { portfolioId: string | null }) {
  const aiConfiguration = useQuery({ queryKey: ['ai-configuration'], queryFn: () => getJson<{ enabled: boolean }>('/api/configuration/ai') })
  const queryClient = useQueryClient()
  const [filter, setFilter] = useState<'all' | 'attention' | 'resolved'>('all')
  const [priorityFilter, setPriorityFilter] = useState('all')
  const [assetFilter, setAssetFilter] = useState('')
  const [radarPage, setRadarPage] = useState(1)
  const [showRadarInfo, setShowRadarInfo] = useState(false)
  const radarInfoTimerRef = useRef<number | null>(null)
  const showRadarInfoAfterDelay = () => {
    if (radarInfoTimerRef.current !== null) window.clearTimeout(radarInfoTimerRef.current)
    radarInfoTimerRef.current = window.setTimeout(() => {
      setShowRadarInfo(true)
      radarInfoTimerRef.current = null
    }, 600)
  }
  const hideRadarInfo = () => {
    if (radarInfoTimerRef.current !== null) {
      window.clearTimeout(radarInfoTimerRef.current)
      radarInfoTimerRef.current = null
    }
    setShowRadarInfo(false)
  }
  useEffect(() => () => {
    if (radarInfoTimerRef.current !== null) window.clearTimeout(radarInfoTimerRef.current)
  }, [])
  const radar = useQuery({ queryKey: ['radar', portfolioId, priorityFilter, assetFilter, radarPage, filter], queryFn: () => getJson<RadarResponse>(`/api/radar?portfolioId=${portfolioId}&page=${radarPage}&pageSize=10&priority=${priorityFilter === 'all' ? '' : priorityFilter}&requiresAttention=${filter === 'attention' ? 'true' : ''}&status=${filter === 'resolved' ? 'Closed' : ''}&asset=${encodeURIComponent(assetFilter)}`), enabled: Boolean(portfolioId) })
  const statusMutation = useMutation({
    mutationFn: ({ id, status }: { id: string; status: 'Resolved' | 'Reopened' }) => sendJson<RadarItem, { status: string }>(`/api/radar/${id}/status?portfolioId=${portfolioId}`, 'PATCH', { status: status === 'Resolved' ? 'Closed' : 'Active' }),
    onSuccess: () => { void queryClient.invalidateQueries({ queryKey: ['radar', portfolioId] }); void queryClient.invalidateQueries({ queryKey: ['dashboard', portfolioId] }); setSelectedItem(null) },
  })
  const bulkMutation = useMutation({
    mutationFn: () => sendJson<{ updatedCount: number }, object>(`/api/radar/status-all?portfolioId=${portfolioId}`, 'PATCH', { status: 'Closed' }),
    onSuccess: () => { void queryClient.invalidateQueries({ queryKey: ['radar', portfolioId] }); void queryClient.invalidateQueries({ queryKey: ['dashboard', portfolioId] }); setSelectedItem(null) },
  })
  const rawItems = radar.data ? [...radar.data.attentionNow, ...radar.data.recentUpdates] : []
  const items = rawItems.filter(item => filter === 'attention' ? item.requiresAttention : filter === 'resolved' ? item.status === 3 || item.status === 'Closed' : item.requiresAttention || item.status === 3 || item.status === 'Closed').map(item => ({ ...item, documentId: item.evidence[0]?.documentId ?? '', documentAnalysisId: item.assessmentId, assetTicker: item.affectedAssets[0] ?? 'Carteira', publishedAt: item.documentPublishedAt ?? item.occurredAt, priority: normalizeRadarPriority(item.attentionPriority), score: 0, reasons: [], status: item.status === 3 || item.status === 'Closed' ? 'Resolved' : 'Active', requiresAction: item.actionRequirement >= 2, summary: item.eventSummary, portfolioImpact: item.whyItMatters, actionLabel: ['Nenhuma ação', 'Acompanhar', 'Revisar', 'Agir'][item.actionRequirement] ?? 'Nenhuma ação', capitalLabel: ['Favorável a aumentar exposição', 'Sem impacto relevante', 'Cautela ao aumentar exposição', 'Evitar aumentar exposição agora'][item.capitalDecisionImpact] ?? 'Sem impacto relevante' }))
  items.sort((left, right) => {
    const rightDate = right.publishedAt ? Date.parse(right.publishedAt) : Number.NEGATIVE_INFINITY
    const leftDate = left.publishedAt ? Date.parse(left.publishedAt) : Number.NEGATIVE_INFINITY
    if (rightDate !== leftDate) return rightDate - leftDate
    return right.assessmentId.localeCompare(left.assessmentId)
  })
  const [selectedItem, setSelectedItem] = useState<(typeof items)[number] | null>(null)
  const selectedModalItem: DashboardAssessment | null = selectedItem && selectedItem.evidence[0]?.documentId ? { assessmentId: selectedItem.assessmentId, documentId: selectedItem.evidence[0].documentId, asset: selectedItem.affectedAssets[0] ?? 'Carteira', eventSummary: selectedItem.eventSummary, whyItMatters: selectedItem.whyItMatters, suggestedBehavior: selectedItem.suggestedBehavior, occurredAt: selectedItem.occurredAt, attentionPriority: typeof selectedItem.attentionPriority === 'number' ? selectedItem.attentionPriority : radarPriorityValues.indexOf(selectedItem.attentionPriority), actionRequirement: selectedItem.actionRequirement, capitalDecisionImpact: selectedItem.capitalDecisionImpact, status: selectedItem.status === 'Resolved' ? 'Closed' : 'Active', documentImportance: selectedItem.documentImportance, events: selectedItem.events } : null
  const selectedItemId = selectedItem?.assessmentId
  return <section id="radar" className="relative w-full max-w-none px-0 pb-0 pt-0">
    {aiConfiguration.data?.enabled === false && <p className="mb-4 rounded-xl border border-slate-200 bg-slate-50 p-4 text-sm text-slate-600">Análise por IA indisponível. Configure um provedor para habilitar novas análises; os resultados anteriores continuam disponíveis.</p>}
    <div className="absolute right-0 top-0 z-10" onMouseEnter={showRadarInfoAfterDelay} onMouseLeave={hideRadarInfo}>
      <button type="button" aria-label="Como funciona o Radar" aria-expanded={showRadarInfo} aria-describedby={showRadarInfo ? 'radar-info-tooltip' : undefined} onFocus={showRadarInfoAfterDelay} onBlur={hideRadarInfo} className="inline-flex h-8 w-8 items-center justify-center rounded-full border border-slate-300 bg-white text-slate-500 transition hover:border-amber-500 hover:text-amber-700 focus:outline-none focus:ring-2 focus:ring-amber-400"><FontAwesomeIcon icon={faCircleInfo} /></button>
      {showRadarInfo && <div id="radar-info-tooltip" role="tooltip" className="absolute right-0 top-10 w-[min(23rem,calc(100vw-2rem))] rounded-2xl border border-slate-200 bg-white p-3 text-left text-xs leading-4 text-slate-600 shadow-xl sm:p-4 sm:leading-5">
        <p className="font-semibold text-slate-900">Como o Radar funciona</p>
        <p className="mt-2">Em <strong>Atenção agora</strong>, mudanças relevantes, prazos e decisões precisam de evidência no documento.</p>
        <p className="mt-2">Avisos de oscilação por rebalanceamento de índice saem do Radar ao fim do dia indicado, no horário de Brasília. O comunicado continua em Documentos.</p>
        <p className="mt-2">O peso do ativo ajuda a definir a prioridade. Em eventos relevantes, 5% da carteira pode indicar prioridade alta e 10%, crítica.</p>
        <p className="mt-2">Use <strong>Resolvidos</strong> para situações encerradas e <strong>Documentos</strong> para acompanhamento e comunicados de rotina.</p>
        <p className="mt-2 border-t border-slate-200 pt-2 font-semibold text-slate-900 sm:mt-3 sm:pt-3">Influência no Aporte</p>
        <p className="mt-2">Uma avaliação favorável pode priorizar o ativo. Cautela pode reduzir sua prioridade. Um bloqueio vigente exclui o ativo da recomendação.</p>
        <p className="mt-2">O contexto usa eventos dos últimos 120 dias. Alertas que ainda exigem atenção podem influenciar por mais tempo. Fechar a situação retira a avaliação das próximas simulações.</p>
      </div>}
    </div>
    <div className="mb-6 flex flex-wrap items-end justify-between gap-4"><div><p className="text-sm font-semibold uppercase tracking-[0.2em] text-amber-700">Radar</p><h2 className="mt-2 text-4xl font-semibold tracking-tight">Eventos da sua carteira.</h2></div><span className="rounded-full bg-rose-50 px-3 py-2 text-xs font-semibold text-rose-800">{radar.data?.requiresAttention ?? 0} precisam de atenção</span></div>
    <div className="mb-6 flex flex-wrap items-center gap-2">{([['all', 'Todos'], ['attention', 'Atenção agora'], ['resolved', 'Resolvidos']] as const).map(([key, label]) => <button key={key} type="button" onClick={() => { setFilter(key); setRadarPage(1) }} className={`cursor-pointer rounded-full px-4 py-2 text-sm font-semibold ${filter === key ? 'bg-slate-900 text-white' : 'border border-slate-300 text-slate-600'}`}>{label}</button>)}<div data-radar-actions="bulk" className="ml-auto flex flex-wrap gap-2 text-xs font-semibold max-md:ml-0"><button type="button" disabled={bulkMutation.isPending || (radar.data?.requiresAttention ?? 0) === 0} onClick={() => bulkMutation.mutate()} className="inline-flex items-center gap-1.5 rounded-full bg-slate-900 px-3 py-2 text-white transition hover:bg-amber-700 disabled:opacity-50"><FontAwesomeIcon icon={faCheck} />Resolver todos</button></div></div>
    <div className="mb-6 grid gap-3 sm:grid-cols-[minmax(12rem,auto)_minmax(16rem,1fr)]"><select aria-label="Filtrar por prioridade" value={priorityFilter} onChange={(event) => { setPriorityFilter(event.target.value); setRadarPage(1) }} className="w-full rounded-full border border-slate-300 bg-white px-4 py-2 text-sm"><option value="all">Todas as prioridades</option><option value="Critical">Crítica</option><option value="High">Alta</option><option value="Medium">Média</option><option value="Low">Baixa</option></select><input aria-label="Filtrar por ativo ou nome" value={assetFilter} onChange={(event) => { setAssetFilter(event.target.value); setRadarPage(1) }} placeholder="Filtrar por ativo ou nome" className="w-full rounded-full border border-slate-300 bg-white px-4 py-2 text-sm outline-none focus:border-amber-500" /></div>
    {radar.isLoading && <LoadingState message="Carregando Radar…" className="my-4" />}
    {radar.isError && <p className="rounded-2xl border border-rose-200 bg-rose-50 p-6 text-sm text-rose-800">Não foi possível carregar o Radar.</p>}
    {!radar.isLoading && !radar.isError && items.length === 0 && <p className="min-h-96 rounded-2xl border border-dashed border-slate-300 bg-white p-8 text-sm text-slate-600">{filter === 'all' && priorityFilter === 'all' && !assetFilter ? <>Seu Radar está tranquilo.<br /><span className="text-slate-500">Eventos da sua carteira que requerem atenção aparecerão aqui.</span></> : <>Nenhum item corresponde aos filtros selecionados.<br /><span className="text-slate-500">Remova ou altere um filtro para ver outros eventos.</span></>}</p>}
    <div className="grid items-stretch gap-4 lg:grid-cols-2">{items.map((item) => <article key={item.documentAnalysisId} role={item.documentId ? 'button' : undefined} tabIndex={item.documentId ? 0 : undefined} onClick={() => item.documentId && setSelectedItem(item)} onKeyDown={(event) => { if (event.target === event.currentTarget && item.documentId && (event.key === 'Enter' || event.key === ' ')) { event.preventDefault(); setSelectedItem(item) } }} className={`level-card flex h-[400px] min-w-0 flex-col overflow-hidden rounded-3xl border border-slate-300 bg-white p-6 text-slate-800 shadow-sm ${radarPriorityTone[item.priority]} ${item.documentId ? 'cursor-pointer transition hover:-translate-y-0.5 hover:shadow-md' : ''}`}>
      <div className="flex min-w-0 shrink-0 items-start justify-between gap-3"><div className="min-w-0 flex-1"><p className="truncate text-2xl font-semibold">{item.assetTicker || item.affectedAssets.join(', ') || 'Carteira'}</p></div><div className="min-w-0 max-w-[58%] shrink text-right text-xs leading-5 sm:max-w-none sm:shrink-0 sm:text-sm sm:leading-normal"><p>Data do documento: {formatDate(item.publishedAt)}</p>{item.tradingAlertThrough && <p className="mt-1 font-semibold">Alerta até {item.tradingAlertThrough.split('-').reverse().join('/')}</p>}{item.status === 'Resolved' && <p className="mt-1 font-semibold">Fechado</p>}</div></div>
      <p className="mt-2 shrink-0 text-xs font-semibold leading-5">Prioridade pessoal: <strong>{radarPriorityLabels[item.priority]}</strong><span aria-hidden="true" className="mx-2 text-slate-400">|</span><span className="inline-block">Ação para a carteira: <strong>{item.actionLabel}</strong></span></p>
      <p className="mt-1 shrink-0 text-xs leading-5">Relevância global: {radarImportanceLabels[item.documentImportance ?? ''] ?? 'desconhecida'} · {radarNoveltyLabels[item.novelty ?? ''] ?? 'novidade desconhecida'} · Impacto: {radarDirectionLabels[item.impactDirection ?? ''] ?? 'indeterminado'}</p>
      <div className="mt-5 min-h-0 flex-1 overflow-y-auto space-y-4">
        <article><p className="text-xs font-semibold uppercase tracking-wide">Resumo</p>{(item.events?.length ?? 0) > 1 ? <ul className="mt-1 list-disc space-y-1 pl-5 text-sm leading-6">{item.events!.map(event => <li key={event.investmentEventId} className="wrap-break-word">{event.summary}</li>)}</ul> : <p className="mt-1 line-clamp-2 wrap-break-word sm:line-clamp-3 text-sm leading-6">{item.summary}</p>}</article>
        {item.impact && <article><p className="text-xs font-semibold uppercase tracking-wide">Impacto</p><p className="mt-1 line-clamp-2 wrap-break-word sm:line-clamp-3 text-sm leading-6">{item.impact}</p></article>}
      </div>
      <div className="mt-5 flex shrink-0 flex-wrap gap-2">{item.status !== 'Resolved' && <button type="button" onClick={(event) => { event.stopPropagation(); statusMutation.mutate({ id: item.documentAnalysisId, status: 'Resolved' }) }} className="inline-flex items-center gap-2 rounded-full border border-current/25 px-4 py-2 text-xs font-semibold transition hover:bg-current/10"><FontAwesomeIcon icon={faCircleCheck} />Fechar situação</button>}{item.status === 'Resolved' && <button type="button" onClick={(event) => { event.stopPropagation(); statusMutation.mutate({ id: item.documentAnalysisId, status: 'Reopened' }) }} className="inline-flex items-center gap-2 rounded-full border border-current/25 px-4 py-2 text-xs font-semibold transition hover:bg-current/10"><FontAwesomeIcon icon={faRotate} />Reabrir</button>}</div>
    </article>)}</div>{radar.data && <Pagination page={radar.data.page} totalPages={radar.data.totalPages} onPageChange={setRadarPage} />}{selectedModalItem && <RecentAnalysisModal item={selectedModalItem} portfolioId={portfolioId ?? ''} isResolved={selectedModalItem.status === 'Closed'} onClose={() => setSelectedItem(null)} onResolve={selectedModalItem.status !== 'Closed' && selectedItemId ? () => statusMutation.mutate({ id: selectedItemId, status: 'Resolved' }) : undefined} onReopen={selectedModalItem.status === 'Closed' && selectedItemId ? () => statusMutation.mutate({ id: selectedItemId, status: 'Reopened' }) : undefined} actionPending={statusMutation.isPending} />}
  </section>
}

export function ContributionSection({ portfolioId, positions, privacyHidden }: { portfolioId: string; positions: Position[]; privacyHidden: boolean }) {
  const [amount, setAmount] = useState('')
  const [submittedGuidance, setGuidance] = useState<Guidance | null>(null)
  const generate = useMutation({ mutationFn: () => sendJson<Guidance, { amount: number }>(`/api/portfolios/${portfolioId}/contribution-guidance`, 'POST', { amount: Number(amount.replace(',', '.')) }), onSuccess: setGuidance, onError: () => setGuidance(null) })
  const persistedGuidance = useQuery({ queryKey: ['contribution-guidance', portfolioId, submittedGuidance?.guidanceId], queryFn: () => getJson<Guidance>(`/api/portfolios/${portfolioId}/contribution-guidance/${submittedGuidance?.guidanceId}`), enabled: Boolean(submittedGuidance?.guidanceId && submittedGuidance.jobStatus && submittedGuidance.jobStatus !== 'Completed' && submittedGuidance.jobStatus !== 'Failed'), refetchInterval: query => query.state.data?.jobStatus === 'Completed' || query.state.data?.jobStatus === 'Failed' ? false : 1500 })
  const guidance = persistedGuidance.data ?? submittedGuidance
  const confirm = useMutation({ mutationFn: (item: Guidance['allocations'][number]) => sendJson<unknown, object>(`/api/portfolios/${portfolioId}/contributions`, 'POST', { guidanceId: guidance?.guidanceId, items: [{ assetId: item.assetId, quantity: Number(window.prompt(`Quantidade comprada de ${item.ticker}:`, '1')?.replace(',', '.') ?? 0), unitPrice: Number(window.prompt(`Preço unitário de ${item.ticker}:`, '0')?.replace(',', '.') ?? 0) }] }), onSuccess: () => setGuidance(null) })
  return <section id="aporte" className="mx-auto max-w-358 px-6 pb-3 pt-3"><div className="rounded-[1.75rem] border border-slate-200 bg-white p-5 shadow-sm"><p className="text-xs font-semibold uppercase tracking-[0.2em] text-amber-700">Aporte</p><h2 className="mt-2 text-3xl font-semibold tracking-tight">Oriente seu próximo aporte.</h2><p className="mt-2 text-sm text-slate-600">Gere uma sugestão explícita usando alocações-alvo, posições existentes e a inteligência atual do Prumo.</p><div className="mt-5 flex gap-2"><input aria-label="Valor disponível para aporte" inputMode="decimal" value={amount} onChange={event => setAmount(event.target.value)} placeholder="2.000,00" className="min-w-0 flex-1 rounded-xl border border-slate-300 px-4 py-2.5" /><button type="button" disabled={generate.isPending || !amount || positions.length === 0} onClick={() => generate.mutate()} className="rounded-xl bg-amber-600 px-6 py-2.5 text-sm font-semibold text-white disabled:opacity-50">Gerar sugestão</button></div>{generate.isError && <p className="mt-3 text-sm text-rose-700">{(generate.error as Error).message}</p>}{guidance && <div className="mt-5 space-y-3"><p className="text-sm font-semibold">Distribuição sugerida para {formatCurrency(guidance.requestedAmount, privacyHidden)}</p>{guidance.intelligenceAvailability === 'InsufficientIntelligence' && <p className="rounded-xl bg-slate-50 p-3 text-xs text-slate-600">Sugestão baseada principalmente na distribuição da carteira; não houve inteligência suficiente para diferenciar os candidatos.</p>}{guidance.allocations.map(item => <div key={item.assetId} className="rounded-2xl bg-stone-50 p-4 text-sm"><div className="flex justify-between"><strong>{item.ticker}</strong><strong>{formatCurrency(item.amount, privacyHidden)}</strong></div><p className="mt-1 text-xs text-slate-600">Classe {item.assetClass} · {item.reason}</p><button type="button" disabled={confirm.isPending} onClick={() => { if (window.confirm(`Você confirma que realizou este aporte em ${item.ticker}?`)) confirm.mutate(item) }} className="mt-3 rounded-full bg-slate-900 px-3 py-2 text-xs font-semibold text-white disabled:opacity-50">Realizei este aporte</button></div>)}<div className="border-t border-slate-200 pt-3 text-sm font-semibold">Alocado: {formatCurrency(guidance.allocatedAmount, privacyHidden)} · Sem alocação: {formatCurrency(guidance.unallocatedAmount, privacyHidden)}</div><ContributionExplanation guidance={guidance} /></div>}</div></section>
}

function ContributionExplanation({ guidance }: { guidance: Guidance }) {
  return <div className="mt-5 rounded-2xl border border-slate-200 bg-stone-50 p-4 text-sm"><h3 className="font-semibold">Por que esta orientação?</h3>{guidance.reasons.slice(0, 4).map((reason) => <p key={reason} className="mt-2 text-slate-600">{reason}</p>)}{guidance.avoidedCandidates.slice(0, 3).map((candidate) => <p key={candidate.assetId} className="mt-2 text-slate-600"><strong>{candidate.ticker} não foi selecionado:</strong> {candidate.reason}</p>)}{guidance.evidence.length > 0 && <p className="mt-3 text-xs text-slate-500"><strong>Evidências:</strong> {guidance.evidence.slice(0, 3).join(' · ')}</p>}</div>
}

export function B3ImportSection({ portfolioId, onImportStateChange }: { portfolioId: string; onImportStateChange?: (processing: boolean) => void }) {
  const queryClient = useQueryClient()
  const [file, setFile] = useState<File | null>(null)
  const [preview, setPreview] = useState<ImportPreview | null>(null)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState<string | null>(null)
  useEffect(() => {
    if (!message?.startsWith('Carteira atualizada.')) return
    const timeout = window.setTimeout(() => setMessage(null), 4000)
    void Promise.all([
      queryClient.invalidateQueries({ queryKey: ['health', portfolioId] }),
      queryClient.invalidateQueries({ queryKey: ['targets', portfolioId] }),
      queryClient.invalidateQueries({ queryKey: ['radar', portfolioId] }),
      queryClient.invalidateQueries({ queryKey: ['documents', portfolioId] }),
    ])
    return () => window.clearTimeout(timeout)
  }, [message, portfolioId, queryClient])
  async function analyze() {
    if (!file) return
    setBusy(true); setMessage(null)
     try { const body = new FormData(); body.append('file', file); const response = await fetch(`${apiUrl}/api/portfolios/${portfolioId}/imports/b3/preview`, { method: 'POST', body }); if (!response.ok) throw new Error(await readError(response, 'Não foi possível analisar o arquivo.')); const nextPreview = await response.json() as ImportPreview; setPreview(nextPreview); await queryClient.invalidateQueries({ queryKey: ['transaction-reconciliation-candidates', portfolioId] }) } catch (error) { setMessage(error instanceof Error ? error.message : 'Não foi possível analisar o arquivo.') } finally { setBusy(false) }
  }
  async function confirmImport(importToConfirm = preview) {
    if (!importToConfirm) return
    setBusy(true); setMessage(null)
    onImportStateChange?.(true)
    setMessage('Importando sua carteira...')
     try { const response = await fetch(`${apiUrl}/api/portfolios/${portfolioId}/imports/${importToConfirm.importSessionId}/confirm`, { method: 'POST' }); if (!response.ok) throw new Error(await readError(response, 'Não foi possível confirmar a importação.')); const result = await response.json() as ImportConfirmation; const imported = result.importedTransactions ?? 0; const duplicates = result.ignoredDuplicateTransactions ?? 0; const cnpjs = result.cnpjsRecorded ?? 0; setMessage(`Carteira atualizada. ${cnpjs} CNPJ(s) gravado(s); ${imported} movimentação(ões) importada(s)${duplicates > 0 ? `; ${duplicates} já existente(s) ignorada(s)` : ''}.`); setPreview(null); await Promise.all([queryClient.invalidateQueries({ queryKey: ['transaction-reconciliation-candidates', portfolioId] }), queryClient.invalidateQueries({ queryKey: ['transaction-reconciliations', portfolioId] }), queryClient.invalidateQueries({ queryKey: ['dividend-forecast', portfolioId] })]); await queryClient.invalidateQueries({ queryKey: ['portfolios'] }); await queryClient.invalidateQueries({ queryKey: ['dashboard', portfolioId] }) } catch (error) { setMessage(error instanceof Error ? error.message : 'Não foi possível importar sua carteira.') } finally { onImportStateChange?.(false); setBusy(false) }
  }
  async function confirm() { await confirmImport(preview) }
  return <section className="min-w-0 rounded-2xl border border-slate-200 bg-white p-4">
    <h2 className="text-base font-semibold tracking-tight">Importar da B3</h2>
    <p className="mt-1 text-sm text-slate-600">Envie o Relatório Consolidado Mensal em XLSX para revisar antes de importar.</p>
    {busy && <LoadingState message={message === 'Importando sua carteira...' ? 'Importando sua carteira…' : 'Analisando seu arquivo…'} className="mt-4" />}
    <div className="mt-4 flex flex-wrap items-center gap-2">
      <input id="b3-file" type="file" accept="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet,.xlsx" className="peer sr-only" onChange={(event) => { setFile(event.target.files?.[0] ?? null); setPreview(null) }} />
      <label htmlFor="b3-file" className="inline-flex min-h-9 cursor-pointer items-center gap-2 rounded-lg border border-slate-300 px-3 text-xs font-semibold text-slate-700 transition hover:bg-slate-100 peer-focus-visible:outline-2 peer-focus-visible:outline-offset-2 peer-focus-visible:outline-amber-600"><FontAwesomeIcon icon={faFileArrowUp} />{file ? 'Trocar arquivo' : 'Selecionar arquivo'}</label>
      <button type="button" disabled={!file || busy} onClick={analyze} className={`inline-flex min-h-9 items-center gap-2 rounded-lg px-3 text-xs font-semibold ${!file || busy ? 'bg-slate-100 text-slate-600 opacity-60' : 'bg-slate-900 text-white'}`}><FontAwesomeIcon icon={faMagnifyingGlass} />{busy ? 'Processando...' : 'Analisar arquivo'}</button>
      {file && <span title={file.name} className="w-full truncate text-xs text-slate-600">{file.name}</span>}
    </div>
    {message && message !== 'Importando sua carteira...' && <p role="status" className="mt-4 text-sm text-slate-700">{message}</p>}
    {preview && <div className="mt-4 rounded-xl border border-slate-200 bg-slate-50 p-3 text-sm">
      <p><strong>{preview.newAssets.length}</strong> novos ativos · <strong>{preview.updatedPositions.length}</strong> posições atualizadas</p>
      {preview.warnings.map((warning) => <p key={warning} className="mt-2 text-amber-800">Aviso: {warning}</p>)}
      {preview.errors.map((error) => <p key={error} className="mt-2 text-rose-700">Erro: {error}</p>)}
      <button type="button" disabled={!preview.canConfirm || busy} onClick={confirm} className="portfolio-primary-button mt-3 min-h-9 rounded-lg px-3 text-sm font-semibold transition disabled:opacity-50">Confirmar importação</button>
    </div>}
    <TransactionReconciliationSection portfolioId={portfolioId} />
  </section>
}
