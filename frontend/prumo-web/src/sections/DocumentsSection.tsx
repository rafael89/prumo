import { LoadingState } from '../components/LoadingState'
import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { DocumentAnalysisContent } from '../components/DocumentAnalysisContent'
import { Pagination } from '../components/Pagination'
import { FontAwesomeIcon } from '@fortawesome/react-fontawesome'
import { faArrowUpRightFromSquare, faMagnifyingGlass, faRotate, faSpinner } from '@fortawesome/free-solid-svg-icons'

import { apiBaseUrl } from '../api/client'
const apiUrl = apiBaseUrl
type DocumentItem = { id: string; ticker: string; assetName: string; documentType: number; sourceType: string | null; sourceName: string; publishedAt: string; processingStatus: number; processedAt: string | null; sourceUrl: string; ignoredReason: string | null; lastError: string | null; jobStatus: string | null; retryAt: string | null }
type DocumentsResponse = { items: DocumentItem[]; page: number; totalItems: number; totalPages: number }
type DocumentYear = { year: number; count: number }
type YearSelection = number | 'all'
const visibleYearLimit = 3
const currentYearFormat = new Intl.DateTimeFormat('pt-BR', { year: 'numeric', timeZone: 'America/Sao_Paulo' })
const countFormat = new Intl.NumberFormat('pt-BR')
const publicationFormat = new Intl.DateTimeFormat('pt-BR', { dateStyle: 'medium', timeStyle: 'short', timeZone: 'UTC' })
type ProcessingStatus = { activeCount: number; failedCount: number; nextJobAt: string | null }
type PortfolioAssessment = { priority: string; currentWeight: number; currentValue: number | null; requiresAttention: boolean; portfolioImpactText: string; actionRequirement: string; capitalDecisionImpact: string }
type DocumentAnalysis = { importance: string; classification: string; summary: string; impact: string; portfolioImpact: string; portfolioAssessment: PortfolioAssessment | null; suggestedAction: string; requiresAction: boolean; confidence: number; model: string; promptVersion: string; affectedAssets: string[]; createdAt: string; publishedAt: string }
type DocumentsSectionProps = { portfolioId: string; selectedDocumentId: string | null; setSelectedDocumentId: (id: string | null) => void }
const processingStatuses = ['Descoberto', 'Baixado', 'Aguardando análise', 'Analisando', 'Processado', 'Erro', 'Ignorado']
const documentTypes = ['Fato relevante', 'Comunicado', 'Relatório gerencial', 'Informe mensal', 'Informe trimestral', 'Outro']
const documentTypeOptions = ['Fato relevante', 'Comunicado', 'Relatório gerencial', 'Informe mensal', 'Informe trimestral', 'Outro']
async function getJson<T>(path: string): Promise<T> {
  const response = await fetch(`${apiUrl}${path}`)
  if (!response.ok) throw new Error('Não foi possível carregar os dados.')
  return response.json()
}

async function getOptionalJson<T>(path: string): Promise<T | null> {
  const response = await fetch(`${apiUrl}${path}`)
  if (response.status === 404) return null
  if (!response.ok) throw new Error('Não foi possível carregar os dados.')
  return response.json()
}

function formatDate(value: string | null) {
  if (!value) return '-'
  return new Intl.DateTimeFormat('pt-BR', { dateStyle: 'medium', timeStyle: 'short' }).format(new Date(value))
}

function DocumentYears({ years, currentYear, selected, onChange }: {
  years: DocumentYear[] | undefined
  currentYear: number
  selected: YearSelection
  onChange: (year: YearSelection) => void
}) {
  const counts = new Map(years?.map(item => [item.year, item.count]))
  if (!counts.has(currentYear)) counts.set(currentYear, 0)
  if (selected !== 'all' && !counts.has(selected)) counts.set(selected, 0)
  const sortedYears = [...counts.keys()].sort((a, b) => b - a)
  const recentYears = sortedYears.slice(0, visibleYearLimit)
  const olderYears = sortedYears.slice(visibleYearLimit)
  const olderSelection = selected !== 'all' && olderYears.includes(selected) ? selected : ''
  const activeColors = 'border-sky-500/60 bg-sky-50 text-sky-900'
  const inactiveColors = 'border-slate-200 text-slate-700 hover:bg-slate-100'

  function yearButton(year: YearSelection) {
    const active = year === selected
    const total = year === 'all' || !years ? null : countFormat.format(counts.get(year) ?? 0)
    return <button key={year} type="button" aria-pressed={active} onClick={() => onChange(year)}
      aria-label={total === null ? undefined : `${year}, ${total} ${total === '1' ? 'documento' : 'documentos'}`}
      className={`inline-flex items-center gap-2 rounded-full border px-3 py-1.5 text-sm font-semibold transition ${active ? activeColors : inactiveColors}`}>
      {year === 'all' ? 'Todos os anos' : year}
      {total !== null && <span className={`rounded-full px-1.5 py-0.5 text-xs font-medium tabular-nums ${active ? 'bg-sky-500/15' : 'bg-slate-100 text-slate-600'}`}>{total}</span>}
    </button>
  }

  return <div role="group" aria-label="Ano de publicação" className="mt-4 flex flex-wrap gap-2">
    {recentYears.map(yearButton)}
    {olderYears.length > 0 && <select aria-label="Anos anteriores" value={olderSelection}
      onChange={event => onChange(Number(event.target.value))}
      className={`cursor-pointer rounded-full border px-3 py-1.5 text-sm transition ${olderSelection ? activeColors : `bg-white ${inactiveColors}`}`}>
      <option value="" disabled>Anos anteriores</option>
      {olderYears.map(year => <option key={year} value={year}>{year} ({countFormat.format(counts.get(year) ?? 0)})</option>)}
    </select>}
    {yearButton('all')}
  </div>
}

function officialDocumentUrl(url: string) {
  return url.replace('/fnet/publico/downloadDocumento', '/fnet/publico/exibirDocumento');
}

function documentTypeLabel(document: DocumentItem) {
  if (document?.documentType === 5 && document.sourceType) return document.sourceType
  return documentTypeOptions[document?.documentType] ?? document?.sourceType ?? 'Documento'
}

function statusLabel(document: DocumentItem) {
  return document.retryAt && document.lastError ? 'Nova tentativa agendada' : processingStatuses[document.processingStatus] ?? 'Desconhecido'
}

function DocumentJobDetails({ document }: { document: DocumentItem | null }) {
  if (!document?.lastError) return null
  const colors = document.retryAt ? 'border-amber-200 bg-amber-50 text-amber-900' : 'border-rose-200 bg-rose-50 text-rose-900'
  return <div className={`document-job-details mt-8 mb-6 rounded-2xl border p-4 text-sm ${colors}`}>
    <p className="font-semibold">{document.retryAt ? `Próxima tentativa em ${formatDate(document.retryAt)}` : 'Último erro'}</p>
    <p className="mt-2 wrap-break-word">{document.lastError}</p>
  </div>
}

export function DocumentsSection({ portfolioId, selectedDocumentId, setSelectedDocumentId }: DocumentsSectionProps) {
  const queryClient = useQueryClient()
  const [documentPage, setDocumentPage] = useState(1)
  const [documentFilter, setDocumentFilter] = useState('')
  const [documentStatus, setDocumentStatus] = useState('')
  const [documentTypeFilter, setDocumentTypeFilter] = useState('')
  const [errorFilter, setErrorFilter] = useState('')
  const [yearSelection, setYearSelection] = useState<YearSelection | null>(null)
  const [currentYear] = useState(() => Number(currentYearFormat.format(new Date())))
  const selectedDocumentQuery = useQuery({
    queryKey: ['document', selectedDocumentId],
    queryFn: () => getJson<DocumentItem>(`/api/documents/${selectedDocumentId}`),
    enabled: Boolean(selectedDocumentId),
    staleTime: 30000,
  })
  const linkedDocument = selectedDocumentQuery.data
  const selectedYear = yearSelection ?? (linkedDocument ? new Date(linkedDocument.publishedAt).getUTCFullYear() : currentYear)
  const year = selectedYear === 'all' ? null : selectedYear
  const years = useQuery({
    queryKey: ['document-years', portfolioId],
    queryFn: () => getJson<DocumentYear[]>(`/api/portfolios/${portfolioId}/documents/years`),
    enabled: Boolean(portfolioId),
  })
  const reprocessFailed = useMutation({
    mutationFn: () => sendJson<{ requeuedCount: number }>(`/api/portfolios/${portfolioId}/documents/reprocess-failed`, { errorContains: errorFilter.trim() || null, year }),
    onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: ['documents'] }); await queryClient.invalidateQueries({ queryKey: ['document-processing-status'] }) },
  })
  const processingStatus = useQuery({
    queryKey: ['document-processing-status', portfolioId, year],
    queryFn: () => getJson<ProcessingStatus>(`/api/portfolios/${portfolioId}/document-processing-status${year ? `?year=${year}` : ''}`),
    enabled: Boolean(portfolioId) && !selectedDocumentQuery.isLoading,
    refetchInterval: query => {
      const status = query.state.data
      if (!status?.activeCount) return 30000
      const wait = status.nextJobAt ? Date.parse(status.nextJobAt) - Date.now() : 0
      return Math.max(2000, Math.min(wait, 30000))
    },
  })

  const documents = useQuery({
    queryKey: ['documents', portfolioId, year, documentPage, documentFilter, documentStatus, documentTypeFilter],
    queryFn: () => getJson<DocumentsResponse>(`/api/portfolios/${portfolioId}/documents?page=${documentPage}&pageSize=10&asset=${encodeURIComponent(documentFilter)}${year ? `&year=${year}` : ''}${documentStatus ? `&status=${documentStatus}` : ''}${documentTypeFilter ? `&type=${documentTypeFilter}` : ''}`),
    enabled: Boolean(portfolioId) && !selectedDocumentQuery.isLoading,
  })

  const selectedDocumentFromPage = documents.data?.items.find((item) => item.id === selectedDocumentId) ?? null
  const selectedDocument = selectedDocumentFromPage ?? linkedDocument ?? null

  function selectYear(next: YearSelection) {
    if (next === selectedYear) return
    setYearSelection(next)
    setDocumentPage(1)
    setSelectedDocumentId(null)
    setErrorFilter('')
    reprocessFailed.reset()
  }

  function selectDocument(document: DocumentItem) {
    queryClient.setQueryData(['document', document.id], document)
    setSelectedDocumentId(document.id)
  }

  useEffect(() => {
    if (!selectedDocument?.id) return

    const frame = window.requestAnimationFrame(() => {
      document.getElementById('document-details')?.scrollIntoView({ behavior: 'smooth', block: 'start' })
    })

    return () => window.cancelAnimationFrame(frame)
  }, [selectedDocument?.id])

  const analysis = useQuery({
    queryKey: ['document-analysis', selectedDocument?.id ?? null, portfolioId],
    queryFn: () => selectedDocument ? getOptionalJson<DocumentAnalysis>(`/api/documents/${selectedDocument.id}/analysis?portfolioId=${portfolioId}`) : Promise.resolve(null),
    enabled: Boolean(selectedDocument?.id),

  })
  const wasProcessing = useRef(false)
  useEffect(() => {
    const active = (processingStatus.data?.activeCount ?? 0) > 0
    if (active !== wasProcessing.current) void queryClient.invalidateQueries({ queryKey: ['document-years', portfolioId] })
    if (active || wasProcessing.current) {
      void queryClient.invalidateQueries({ queryKey: ['documents', portfolioId] })
      void queryClient.invalidateQueries({ queryKey: ['document', selectedDocumentId] })
      void queryClient.invalidateQueries({ queryKey: ['document-analysis', selectedDocumentId, portfolioId] })
    }
    wasProcessing.current = active
  }, [processingStatus.dataUpdatedAt, processingStatus.data?.activeCount, portfolioId, selectedDocumentId, queryClient])
  useEffect(() => {
    const confidenceIcon = document.querySelector('[aria-label="Sobre a confiança da análise"]')
    if (!confidenceIcon || confidenceIcon.querySelector('[data-confidence-tooltip]')) return
    confidenceIcon.removeAttribute('title')
    confidenceIcon.classList.add('group', 'relative', 'inline-flex', 'cursor-help', 'rounded-full', 'focus:outline-none', 'focus:ring-2', 'focus:ring-amber-500')
    confidenceIcon.setAttribute('tabindex', '0')
    const tooltip = document.createElement('span')
    tooltip.dataset.confidenceTooltip = 'true'
    tooltip.setAttribute('role', 'tooltip')
    tooltip.className = 'pointer-events-none invisible absolute bottom-full left-1/2 z-10 mb-2 w-64 -translate-x-1/2 rounded-xl bg-slate-900 px-3 py-2 text-left text-xs font-normal leading-5 text-white opacity-0 shadow-xl transition group-hover:visible group-hover:opacity-100 group-focus:visible group-focus:opacity-100'
    tooltip.textContent = 'A confiança é uma estimativa da IA sobre a interpretação do documento. Não representa uma verificação factual independente.'
    confidenceIcon.appendChild(tooltip)
    return () => { tooltip.remove(); confidenceIcon.removeAttribute('tabindex'); confidenceIcon.removeAttribute('title') }
  }, [analysis.data, selectedDocument?.id])

  if (!portfolioId) return null

  return (
    <div className="grid w-full min-w-0 items-start gap-3 lg:grid-cols-2 *:min-w-0">
      <div id="documentos" className="rounded-[1.75rem] border border-slate-200 bg-white p-5 shadow-sm">
        <div className="flex items-center justify-between gap-4">
          <h2 className="text-xs font-bold uppercase tracking-[0.2em] text-amber-700">Documentos</h2>
          <span aria-live="polite" className="text-xs text-slate-500">{documents.data && `${countFormat.format(documents.data.totalItems)} ${documents.data.totalItems === 1 ? 'encontrado' : 'encontrados'}`}</span>
        </div>
        <DocumentYears years={years.data} currentYear={currentYear} selected={selectedYear} onChange={selectYear} />
        {years.isError && <p role="alert" className="mt-2 text-sm text-rose-700">Não foi possível carregar os anos de publicação.</p>}
        <div className="mt-4 grid min-w-0 gap-2 sm:grid-cols-[minmax(0,1fr)_minmax(8.5rem,.8fr)_minmax(8.5rem,.8fr)]">
          <div className="relative min-w-0">
            <label htmlFor="document-filter" className="sr-only">Filtrar documentos por ativo</label>
            <FontAwesomeIcon icon={faMagnifyingGlass} className="pointer-events-none absolute left-3 top-1/2 -translate-y-1/2 text-xs text-slate-500" />
            <input id="document-filter" value={documentFilter} onChange={(event) => { setDocumentFilter(event.target.value); setDocumentPage(1) }} placeholder="Buscar ativo..." className="w-full min-w-0 rounded-xl border border-slate-300 py-2 pl-9 pr-3 text-sm outline-none focus:border-amber-500" />
          </div>
          <select aria-label="Filtrar documentos por status" value={documentStatus} onChange={(event) => { setDocumentStatus(event.target.value); setDocumentPage(1) }} className="w-full min-w-0 rounded-xl border border-slate-300 bg-white px-3 py-2 text-sm"><option value="">Todos os status</option>{processingStatuses.map((label, index) => <option key={label} value={index}>{label}</option>)}</select>
          <select aria-label="Filtrar documentos por tipo" value={documentTypeFilter} onChange={(event) => { setDocumentTypeFilter(event.target.value); setDocumentPage(1) }} className="w-full min-w-0 rounded-xl border border-slate-300 bg-white px-3 py-2 text-sm"><option value="">Todos os tipos</option>{documentTypes.map((label, index) => <option key={label} value={index}>{label}</option>)}</select>
        </div>
        {(processingStatus.data?.failedCount ?? 0) > 0 && <div className="mt-3 flex flex-wrap items-center gap-2 rounded-xl bg-rose-50 p-3 text-xs text-rose-900"><span className="font-semibold">{processingStatus.data?.failedCount ?? 0} documento(s) com falha</span><input value={errorFilter} onChange={(event) => setErrorFilter(event.target.value)} placeholder="Filtrar erro (opcional)..." className="min-w-48 flex-1 rounded-lg border border-rose-200 bg-white px-3 py-2 outline-none focus:border-rose-400" /><button type="button" onClick={() => reprocessFailed.mutate()} disabled={reprocessFailed.isPending} className="rounded-lg bg-rose-700 px-3 py-2 font-semibold text-white disabled:opacity-50"><FontAwesomeIcon icon={faRotate} className="mr-2" />{reprocessFailed.isPending ? 'Reprocessando...' : 'Reprocessar falhos'}</button>{reprocessFailed.data && <span>{reprocessFailed.data.requeuedCount} job(s) reaberto(s).</span>}</div>}
        {reprocessFailed.isError && <p role="alert" className="mt-2 text-sm text-rose-700">Não foi possível reprocessar os documentos. Tente novamente.</p>}
        {(documents.isLoading || selectedDocumentQuery.isLoading) && <LoadingState message="Carregando documentos…" className="my-4" />}
        {documents.isError && <p role="alert" className="mt-3 text-sm text-rose-700">Não foi possível carregar os documentos.</p>}
        {!documents.isLoading && documents.data?.items.length === 0 && <p className="py-5 text-sm text-slate-500">{year ? `Nenhum documento encontrado em ${year}.` : 'Nenhum documento encontrado.'}</p>}
        <div className="mt-3 divide-y divide-slate-200">
          {documents.data?.items.map((document) => {
            const isSelected = document.id === selectedDocument?.id
            return <button id={`document-${document.id}`} key={document.id} type="button" onClick={() => selectDocument(document)} className={`scroll-mt-28 flex w-full items-center justify-between gap-4 py-3 text-left text-sm transition ${isSelected ? 'text-slate-950' : 'text-slate-700 hover:text-slate-950'}`}>
              <div className="min-w-0"><strong>{document.ticker}</strong><span className="ml-3 text-slate-500">{document.sourceName}</span><p className="mt-1 truncate text-xs text-slate-500">{publicationFormat.format(new Date(document.publishedAt))} - {documentTypeLabel(document)}</p></div>
              <span className={`inline-flex shrink-0 items-center gap-2 rounded-full px-3 py-1 text-xs ${isSelected ? 'bg-slate-900 text-white' : 'bg-slate-100 text-slate-600'}`}>{!document.retryAt && [2, 3].includes(document.processingStatus) && <FontAwesomeIcon icon={faSpinner} spin />}{statusLabel(document)}</span>
            </button>
          })}
        </div>
        {documents.data && <Pagination page={documents.data.page} totalPages={documents.data.totalPages} onPageChange={setDocumentPage} />}
      </div>
      <section id="document-details" className="scroll-mt-6 rounded-[1.75rem] border border-slate-200 bg-white p-6 shadow-sm">
        {!selectedDocument && <p className="text-sm text-slate-500">Selecione um documento para ver os detalhes.</p>}
        {selectedDocument && <div className="space-y-6"><div className="border-b border-slate-200 pb-4"><p className="text-sm font-semibold uppercase tracking-[0.16em] text-slate-500">Detalhe do documento</p><h2 className="mt-3 text-3xl font-semibold">{selectedDocument.ticker}</h2><p className="mt-2 text-sm text-slate-500">{selectedDocument.assetName} - {selectedDocument.sourceName}</p><div className="mt-4 grid gap-2 text-sm text-slate-600 md:grid-cols-2"><span>Publicado em {publicationFormat.format(new Date(selectedDocument.publishedAt))}</span><span>Status {statusLabel(selectedDocument)}</span><span>Processado em {formatDate(selectedDocument.processedAt)}</span><a href={officialDocumentUrl(selectedDocument.sourceUrl)} target="_blank" rel="noreferrer" className="text-amber-700 hover:text-amber-800"><FontAwesomeIcon icon={faArrowUpRightFromSquare} className="mr-2" />Exibir documento oficial</a></div></div>
          <DocumentJobDetails document={selectedDocument} />
          {selectedDocument.ignoredReason && <div className="rounded-2xl border border-amber-200 bg-amber-50 p-4 text-sm text-amber-900">
            <p className="font-semibold">Documento ignorado</p>
            <p className="mt-2 wrap-break-word">{selectedDocument.ignoredReason}</p>
          </div>}
          {analysis.isLoading && <LoadingState message="Carregando análise…" className="my-4" />}
          {analysis.isError && <p className="text-sm text-rose-700">Não foi possível carregar a análise deste documento.</p>}
          {!selectedDocument.ignoredReason && !analysis.isLoading && !analysis.isError && !analysis.data && <div className="rounded-2xl border border-dashed border-slate-300 bg-stone-50 p-5 text-sm text-slate-600">Nenhuma análise validada foi encontrada para este documento ainda.</div>}
          {analysis.data && <DocumentAnalysisContent analysis={analysis.data} />}
        </div>}
      </section>
    </div>
  )
}

async function sendJson<T>(path: string, body: unknown): Promise<T> {
  const response = await fetch(`${apiUrl}${path}`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) })
  if (!response.ok) throw new Error('Não foi possível reprocessar os documentos.')
  return response.json()
}
