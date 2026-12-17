import { LoadingState } from './components/LoadingState'
import { lazy, Suspense, useCallback, useEffect, useRef, useState, type FormEvent } from 'react'
import { Link, Navigate, useLocation, type Location } from 'react-router'
import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import './App.css'
import type { Dashboard, DashboardAssessment } from './sections/DashboardOverview'
import type { PositionFormFeedback, PositionFormField } from './sections/PortfolioSection'
import { FontAwesomeIcon } from '@fortawesome/react-fontawesome'
import { faArrowTrendUp, faArrowUp, faBell, faCheckDouble, faEye, faEyeSlash, faFileLines, faGaugeHigh, faMoon, faSatelliteDish, faSun, faWallet } from '@fortawesome/free-solid-svg-icons'
import { getJson, sendJson, sendVoid } from './api/client'
import { Pagination } from './components/Pagination'
import { AppDialog } from './components/AppDialog'
import { consumeRadarNotifications } from './utils/radarNotifications'
import { AppFooter } from './components/AppFooter'

const RadarSection = lazy(() => import('./sections/FeatureSections').then(module => ({ default: module.RadarSection })))
const ContributionSection = lazy(() => import('./sections/ContributionSectionModern').then(module => ({ default: module.ContributionSectionModern })))
const PortfolioSection = lazy(() => import('./sections/PortfolioSection').then(module => ({ default: module.PortfolioSection })))
const DocumentsSection = lazy(() => import('./sections/DocumentsSection').then(module => ({ default: module.DocumentsSection })))
const HistorySection = lazy(() => import('./sections/HistorySection').then(module => ({ default: module.HistorySection })))
const DashboardOverview = lazy(() => import('./sections/DashboardOverview').then(module => ({ default: module.DashboardOverview })))
const RecentAnalysisModal = lazy(() => import('./sections/DashboardOverview').then(module => ({ default: module.RecentAnalysisModal })))

type AssetType = 0 | 1 | 2 | 3
type Feedback = { tone: 'success' | 'error'; message: string } | null
type ThemePreference = 'system' | 'light' | 'dark'
type RadarNotificationItem = {
  assessmentId: string
  documentAnalysisId: string
  documentId?: string | null
  evidence?: Array<{ documentId: string }>
  attentionPriority: number | string
  actionRequirement: number
  capitalDecisionImpact: number
  status: number | string
  summary: string
  whyItMatters: string
  suggestedBehavior: string
  occurredAt: string | null
  eventSummary: string
  affectedAssets: string[]
  documentImportance?: string
}
type RadarNotificationResponse = {
  attentionNow: RadarNotificationItem[]
}

type PortfolioSummary = { id: string; name: string; totalValue: number; positionCount: number }
type Position = {
  id: string; assetId: string; assetClass: number
  ticker: string
  name: string
  assetType: AssetType
  sector: string | null
  quantity: number
  averagePrice: number
  currentPrice: number | null
  currentValue: number | null
  portfolioWeight: number
}
type CreatePortfolioRequest = { name: string }
type CreatePositionRequest = {
  ticker: string
  name: string
  assetType: AssetType
  sector: string | null
  quantity: number
  averagePrice: number
  currentPrice: number | null
  registerPurchase?: boolean
}
type PortfolioRouteContext = { portfolioId: string; location: Location }
type UpdatePositionRequest = {
  quantity: number
  averagePrice: number
  currentPrice: number | null
  registerPurchase?: boolean
  purchaseUnitPrice?: number
}
type PurchaseConfirmation = PortfolioRouteContext & (
  | { kind: 'create'; request: CreatePositionRequest; ticker: string }
  | { kind: 'update'; positionId: string; request: UpdatePositionRequest; ticker: string; addedQuantity: number }
)

const assetTypeOptions: Array<{ value: AssetType; label: string }> = [
  { value: 0, label: 'Ação' },
  { value: 1, label: 'FII' },
  { value: 2, label: 'ETF' },
  { value: 3, label: 'Outro' },
]

function parseOptionalNumber(value: string) {
  const normalized = value.trim().replace(',', '.')
  return normalized.length === 0 ? null : Number(normalized)
}

function navigationLinkClass(active: boolean, secondary = false) {
  return `inline-flex shrink-0 items-center gap-2 border-b-2 pb-2 transition ${active ? 'border-amber-500 font-semibold text-slate-950' : `border-transparent hover:border-amber-200 hover:text-amber-700 ${secondary ? 'font-medium text-slate-500' : 'font-semibold text-slate-700'}`}`
}

function App() {
  const location = useLocation()
  const route = location.pathname
  const queryClient = useQueryClient()
  const documentIdFromUrl = new URLSearchParams(location.search).get('documentId') ?? (route.startsWith('/documents/') ? route.slice('/documents/'.length) : null)
  const [selectedPortfolioId, setSelectedPortfolioId] = useState<string | null>(null)
  const [documentSelection, setDocumentSelection] = useState<(PortfolioRouteContext & { id: string | null }) | null>(null)
  const [editingPosition, setEditingPosition] = useState<Position | null>(null)
  const [pendingPurchaseConfirmation, setPurchaseConfirmation] = useState<PurchaseConfirmation | null>(null)
  const [feedback, setFeedback] = useState<Feedback>(null)
  const [positionFeedback, setPositionFeedback] = useState<(PortfolioRouteContext & { value: PositionFormFeedback }) | null>(null)
  const [privacyHidden, setPrivacyHidden] = useState(() => {
    try {
      return localStorage.getItem('prumo.privacy.hidden') === 'true'
    } catch {
      return false
    }
  })
  const [selectedAssetId, setSelectedAssetId] = useState<string | null>(null)
  const [showBackToTop, setShowBackToTop] = useState(false)
  const [historyTotalPages, setHistoryTotalPages] = useState(1)
  const [historyCursors, setHistoryCursors] = useState<Record<number, string | null>>({ 1: null })
  const [historyPage, setHistoryPage] = useState(1)
  const [importProcessing, setImportProcessing] = useState(false)
  const [themePreference, setThemePreference] = useState<ThemePreference>(() => {
    const saved = localStorage.getItem('prumo.theme.preference')
    return saved === 'light' || saved === 'dark' ? saved : 'system'
  })
  const [systemDarkMode, setSystemDarkMode] = useState(() => window.matchMedia('(prefers-color-scheme: dark)').matches)
  const darkMode = themePreference === 'dark' || (themePreference === 'system' && systemDarkMode)
  const [positionPage, setPositionPage] = useState(1)
  const handleHistoryPageInfo = useCallback((hasMore: boolean, nextBefore: string | null) => {
    setHistoryTotalPages(hasMore ? historyPage + 1 : historyPage)
    if (nextBefore) setHistoryCursors(current => ({ ...current, [historyPage + 1]: nextBefore }))
  }, [historyPage])
  useEffect(() => {
    try {
      localStorage.setItem('prumo.privacy.hidden', String(privacyHidden))
    } catch {
      // Keep the toggle usable when browser storage is unavailable.
    }
  }, [privacyHidden])
  useEffect(() => {
    const mediaQuery = window.matchMedia('(prefers-color-scheme: dark)')
    const onSystemThemeChange = (event: MediaQueryListEvent) => setSystemDarkMode(event.matches)
    mediaQuery.addEventListener('change', onSystemThemeChange)
    return () => mediaQuery.removeEventListener('change', onSystemThemeChange)
  }, [])
  useEffect(() => {
    document.documentElement.dataset.theme = darkMode ? 'dark' : 'light'
    document.documentElement.style.colorScheme = darkMode ? 'dark' : 'light'
    if (themePreference === 'system') localStorage.removeItem('prumo.theme.preference')
    else localStorage.setItem('prumo.theme.preference', themePreference)
  }, [darkMode, themePreference])
  useEffect(() => {
    if (feedback?.tone !== 'success') return
    const timeout = window.setTimeout(() => setFeedback(null), 4000)
    return () => window.clearTimeout(timeout)
  }, [feedback])
  useEffect(() => {
    if (positionFeedback?.value.tone !== 'success') return
    const timeout = window.setTimeout(() => setPositionFeedback(current => current === positionFeedback ? null : current), 4000)
    return () => window.clearTimeout(timeout)
  }, [positionFeedback])
  useEffect(() => {
    const onScroll = () => setShowBackToTop(window.scrollY > 500)
    window.addEventListener('scroll', onScroll, { passive: true })
    return () => window.removeEventListener('scroll', onScroll)
  }, [])
  useEffect(() => {
    window.scrollTo({ top: 0, left: 0, behavior: 'auto' })
  }, [location.pathname, location.search])
  const [portfolioName, setPortfolioName] = useState('Minha carteira')
  const [editingPortfolioId, setEditingPortfolioId] = useState<string | null>(null)
  const [editingPortfolioName, setEditingPortfolioName] = useState('')
  const [positionForm, setPositionForm] = useState({
    ticker: '',
    name: '',
    assetType: 0 as AssetType,
    sector: '',
    quantity: '',
    averagePrice: '',
    currentPrice: '',
  })
  const [editForm, setEditForm] = useState({
    quantity: '',
    averagePrice: '',
    currentPrice: '',
  })

  const portfolios = useQuery({
    queryKey: ['portfolios'],
    queryFn: () => getJson<PortfolioSummary[]>('/api/portfolios'),
  })

  const activePortfolio =
    portfolios.data?.find((item) => item.id === selectedPortfolioId)
    ?? portfolios.data?.[0]
    ?? null
  const visiblePositionFeedback = positionFeedback?.location === location && positionFeedback.portfolioId === activePortfolio?.id
    ? positionFeedback.value : null
  const purchaseConfirmation = pendingPurchaseConfirmation?.location === location && pendingPurchaseConfirmation.portfolioId === activePortfolio?.id
    ? pendingPurchaseConfirmation : null
  const selectedDocumentId = documentSelection?.location === location && documentSelection.portfolioId === activePortfolio?.id
    ? documentSelection.id : documentIdFromUrl
  const setSelectedDocumentId = (id: string | null) => setDocumentSelection(activePortfolio ? { id, location, portfolioId: activePortfolio.id } : null)
  const dashboard = useQuery({
    queryKey: ['dashboard', activePortfolio?.id, positionPage],
    queryFn: () => getJson<Dashboard>(`/api/portfolios/${activePortfolio!.id}/dashboard?page=${positionPage}&pageSize=10`),
    enabled: Boolean(activePortfolio),
  })

  const [notificationPanelOpen, setNotificationPanelOpen] = useState(false)
  const [notificationPanelMounted, setNotificationPanelMounted] = useState(false)
  const [notificationToast, setNotificationToast] = useState<RadarNotificationItem | null>(null)
  const [notificationToastVisible, setNotificationToastVisible] = useState(false)
  const notifiedDocumentsRef = useRef(new Map<string, Set<string>>())
  const [selectedNotification, setSelectedNotification] = useState<RadarNotificationItem | null>(null)
  const notificationPanelRef = useRef<HTMLDivElement>(null)
  const notificationCloseTimerRef = useRef<number | null>(null)
  const closeNotificationPanel = () => {
    setNotificationPanelOpen(false)
    if (notificationCloseTimerRef.current !== null) window.clearTimeout(notificationCloseTimerRef.current)
    notificationCloseTimerRef.current = window.setTimeout(() => setNotificationPanelMounted(false), 160)
  }
  const toggleNotificationPanel = () => {
    if (notificationPanelOpen) {
      closeNotificationPanel()
      return
    }
    if (notificationCloseTimerRef.current !== null) window.clearTimeout(notificationCloseTimerRef.current)
    setNotificationPanelMounted(true)
    setNotificationPanelOpen(true)
  }
  useEffect(() => {
    if (!notificationPanelOpen) return
    const handleOutsideClick = (event: MouseEvent) => {
      if (!notificationPanelRef.current?.contains(event.target as Node)) closeNotificationPanel()
    }
    document.addEventListener('mousedown', handleOutsideClick)
    return () => document.removeEventListener('mousedown', handleOutsideClick)
  })
  const notificationVersion = useQuery({
    queryKey: ['radar-notification-version', activePortfolio?.id],
    queryFn: () => getJson<{ version: string; marketDate: string }>(`/api/radar/notifications/version?portfolioId=${activePortfolio!.id}`),
    enabled: Boolean(activePortfolio),
    refetchInterval: 20000,
  })
  const marketDate = notificationVersion.data?.marketDate
  const lastMarketDate = useRef<string | undefined>(undefined)
  useEffect(() => {
    if (!marketDate) return
    if (lastMarketDate.current && lastMarketDate.current !== marketDate) {
      void queryClient.invalidateQueries({ queryKey: ['radar'] })
      void queryClient.invalidateQueries({ queryKey: ['dashboard'] })
      void queryClient.invalidateQueries({ queryKey: ['dashboard-document-analysis'] })
    }
    lastMarketDate.current = marketDate
  }, [marketDate, queryClient])
  const radarNotifications = useQuery({
    queryKey: ['radar-notifications', activePortfolio?.id, notificationVersion.data?.version],
    queryFn: () => getJson<RadarNotificationResponse>(`/api/radar?portfolioId=${activePortfolio!.id}&page=1&pageSize=100&requiresAttention=true&notificationPending=true`),
    enabled: Boolean(activePortfolio && notificationVersion.data),
    staleTime: 20000,
  })
  const notificationItems = radarNotifications.data?.attentionNow ?? []
  const readAllRadarNotifications = useMutation({
    mutationFn: () => sendJson<{ updatedCount: number }, object>(`/api/radar/notifications/read-all?portfolioId=${activePortfolio!.id}`, 'PATCH', {}),
    onSuccess: async () => { dismissNotificationToast(); await queryClient.invalidateQueries({ queryKey: ['radar-notifications', activePortfolio?.id] }) },
    onError: (error: Error) => setFeedback({ tone: 'error', message: error.message }),
  })
  const resolveNotification = useMutation({
    mutationFn: (assessmentId: string) => sendJson<unknown, { status: string }>(`/api/radar/${assessmentId}/status?portfolioId=${activePortfolio!.id}`, 'PATCH', { status: 'Closed' }),
    onSuccess: async () => {
      setSelectedNotification(null)
      await queryClient.invalidateQueries({ queryKey: ['radar-notifications', activePortfolio?.id] })
      await queryClient.invalidateQueries({ queryKey: ['radar', activePortfolio?.id] })
      await queryClient.invalidateQueries({ queryKey: ['dashboard', activePortfolio?.id] })
    },
    onError: (error: Error) => setFeedback({ tone: 'error', message: error.message }),
  })
  const openNotification = (item: RadarNotificationItem) => {
    closeNotificationPanel()
    setSelectedNotification({ ...item, documentId: item.documentId ?? item.evidence?.[0]?.documentId ?? null })
    if (notificationToast?.documentAnalysisId === item.documentAnalysisId) dismissNotificationToast()
  }
  const dismissNotificationToast = useCallback(() => setNotificationToastVisible(false), [])
  // Query refreshes must not cancel the toast's dismissal timer.
  useEffect(() => {
    if (!notificationToast) return
    const timeout = window.setTimeout(
      notificationToastVisible ? dismissNotificationToast : () => setNotificationToast(null),
      notificationToastVisible ? 6000 : 160,
    )
    return () => window.clearTimeout(timeout)
  }, [notificationToast, notificationToastVisible, dismissNotificationToast])
  useEffect(() => {
    if (notificationToast && radarNotifications.data && !radarNotifications.data.attentionNow.some(item => item.documentAnalysisId === notificationToast.documentAnalysisId)) {
      dismissNotificationToast()
    }
  }, [notificationToast, radarNotifications.data, dismissNotificationToast])
  const notificationPortfolioId = activePortfolio?.id
  useEffect(() => {
    const items = radarNotifications.data?.attentionNow ?? []
    if (!notificationPortfolioId || !radarNotifications.data) return
    const storageKey = `prumo.radar-notifications.${notificationPortfolioId}`
    const notified = notifiedDocumentsRef.current.get(notificationPortfolioId) ?? new Set<string>()
    notifiedDocumentsRef.current.set(notificationPortfolioId, notified)
    try {
      const saved = JSON.parse(localStorage.getItem(storageKey) ?? '[]')
      if (Array.isArray(saved)) for (const value of saved) if (typeof value === 'string') notified.add(value)
    } catch {
      // Keep the in-memory history when browser storage is unavailable.
    }
    // The assessment is versioned again when the portfolio or its target
    // allocation changes. The document is the user-facing notification unit,
    // so those technical replacements must not produce a new toast.
    const showTimeout = window.setTimeout(() => {
      const next = consumeRadarNotifications(items, notified)
      try {
        localStorage.setItem(storageKey, JSON.stringify(Array.from(notified).slice(-200)))
      } catch {
        // The in-memory history still prevents repeated toasts during this session.
      }
      if (!next) return
      setNotificationToast(next)
      setNotificationToastVisible(true)
    }, 0)
    return () => window.clearTimeout(showTimeout)
  }, [notificationPortfolioId, radarNotifications.data])

  const selectedAsset = dashboard.data?.positions.find((position) => position.assetId === selectedAssetId) ?? null
  const selectedNotificationAssessment: DashboardAssessment | null = selectedNotification ? {
    assessmentId: selectedNotification.assessmentId,
    documentId: selectedNotification.documentId ?? null,
    asset: selectedNotification.affectedAssets[0] ?? 'Carteira',
    eventSummary: selectedNotification.eventSummary || selectedNotification.summary,
    whyItMatters: selectedNotification.whyItMatters,
    suggestedBehavior: selectedNotification.suggestedBehavior,
    occurredAt: selectedNotification.occurredAt,
    attentionPriority: typeof selectedNotification.attentionPriority === 'number' ? selectedNotification.attentionPriority : 0,
    actionRequirement: selectedNotification.actionRequirement,
    capitalDecisionImpact: selectedNotification.capitalDecisionImpact,
    status: selectedNotification.status,
    documentImportance: selectedNotification.documentImportance,
  } : null
  const createPortfolio = useMutation({
    mutationFn: (request: CreatePortfolioRequest) => sendJson<PortfolioSummary, CreatePortfolioRequest>('/api/portfolios', 'POST', request),
    onSuccess: async (created) => {
      setSelectedPortfolioId(created.id)
      setFeedback({ tone: 'success', message: `Carteira "${created.name}" criada com sucesso.` })
      setPortfolioName(created.name)
      await queryClient.invalidateQueries({ queryKey: ['portfolios'] })
      await queryClient.invalidateQueries({ queryKey: ['dashboard'] })
      await queryClient.invalidateQueries({ queryKey: ['documents'] })
    },
    onError: (error: Error) => {
      setFeedback({ tone: 'error', message: error.message })
    },
  })

  const deletePortfolio = useMutation({
    mutationFn: (portfolioId: string) => sendVoid(`/api/portfolios/${portfolioId}`),
    onSuccess: async (_result, portfolioId) => {
      if (activePortfolio?.id === portfolioId) setSelectedPortfolioId(null)
      setFeedback({ tone: 'success', message: 'Carteira excluída com sucesso.' })
      await queryClient.invalidateQueries({ queryKey: ['portfolios'] })
      await queryClient.invalidateQueries({ queryKey: ['dashboard'] })
      await queryClient.invalidateQueries({ queryKey: ['documents'] })
    },
    onError: (error: Error) => setFeedback({ tone: 'error', message: error.message }),
  })

  const renamePortfolio = useMutation({
    mutationFn: ({ portfolioId, name }: { portfolioId: string; name: string }) => sendJson<void, { name: string }>(`/api/portfolios/${portfolioId}`, 'PUT', { name }),
    onSuccess: async () => {
      setEditingPortfolioId(null)
      setEditingPortfolioName('')
      setFeedback({ tone: 'success', message: 'Carteira renomeada com sucesso.' })
      await queryClient.invalidateQueries({ queryKey: ['portfolios'] })
    },
    onError: (error: Error) => setFeedback({ tone: 'error', message: error.message }),
  })

  const createPosition = useMutation({
    mutationFn: ({ portfolioId, request }: PortfolioRouteContext & { request: CreatePositionRequest }) =>
      sendJson<Position, CreatePositionRequest>(`/api/portfolios/${portfolioId}/positions`, 'POST', request),
    onSuccess: async (created, { portfolioId, location }) => {
      setPositionFeedback({ portfolioId, location, value: { tone: 'success', message: `Posição ${created.ticker} adicionada com sucesso.` } })
      setPositionForm({ ticker: '', name: '', assetType: 0, sector: '', quantity: '', averagePrice: '', currentPrice: '' })
      await refreshPortfolioData(queryClient, portfolioId)
    },
    onError: (error: Error, { portfolioId, location }) => {
      setPositionFeedback({ portfolioId, location, value: { tone: 'error', message: error.message } })
    },
  })

  const updatePosition = useMutation({
    mutationFn: ({ positionId, request }: { positionId: string; request: UpdatePositionRequest }) =>
      sendJson<Position, UpdatePositionRequest>(`/api/portfolios/${activePortfolio!.id}/positions/${positionId}`, 'PUT', request),
    onSuccess: async (updated) => {
      setEditingPosition(null)
      setFeedback({ tone: 'success', message: `Posição ${updated.ticker} atualizada com sucesso.` })
      await refreshPortfolioData(queryClient, activePortfolio?.id)
    },
    onError: (error: Error) => {
      setFeedback({ tone: 'error', message: error.message })
    },
  })

  const deletePosition = useMutation({
    mutationFn: (positionId: string) => sendVoid(`/api/portfolios/${activePortfolio!.id}/positions/${positionId}`),
    onSuccess: async () => {
      setEditingPosition(null)
      setFeedback({ tone: 'success', message: 'Posição removida com sucesso.' })
      await refreshPortfolioData(queryClient, activePortfolio?.id)
    },
    onError: (error: Error) => {
      setFeedback({ tone: 'error', message: error.message })
    },
  })

  function handleCreatePortfolio(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const name = portfolioName.trim()
    if (!name) {
      setFeedback({ tone: 'error', message: 'Informe um nome para a carteira.' })
      return
    }

    createPortfolio.mutate({ name })
  }

  function handleCreatePosition(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!activePortfolio) return
    setPositionFeedback(null)

    const showError = (field: PositionFormField, message: string) => {
      setPositionFeedback({ portfolioId: activePortfolio.id, location, value: { tone: 'error', field, message } })
      const input = event.currentTarget.elements.namedItem(field)
      if (input instanceof HTMLInputElement) input.focus()
    }

    const ticker = positionForm.ticker.trim()
    const quantity = Number(positionForm.quantity.replace(',', '.'))
    const averagePrice = 0
    const currentPrice = parseOptionalNumber(positionForm.currentPrice)

    if (!ticker) {
      showError('ticker', 'O ticker do ativo é obrigatório.')
      return
    }

    if (!Number.isFinite(quantity) || (currentPrice !== null && !Number.isFinite(currentPrice))) {
      showError(!Number.isFinite(quantity) ? 'quantity' : 'current-price', 'Preencha quantidade e cotação com números válidos.')
      return
    }

    const request: CreatePositionRequest = {
      ticker,
      name: ticker,
      assetType: positionForm.assetType,
      sector: null,
      quantity,
      averagePrice,
      currentPrice,
    }
    setPurchaseConfirmation({ kind: 'create', portfolioId: activePortfolio.id, location, request, ticker: request.ticker })
  }

  function startEditing(position: Position) {
    setEditingPosition(position)
    setEditForm({
      quantity: position.quantity.toString(),
      averagePrice: position.averagePrice.toString(),
      currentPrice: position.currentPrice?.toString() ?? '',
    })
    setFeedback(null)
  }

  function handleUpdatePosition(event: FormEvent<HTMLFormElement>, positionId: string) {
    event.preventDefault()
    if (!activePortfolio || editingPosition?.id !== positionId) return
    const quantity = Number(editForm.quantity.replace(',', '.'))
    const averagePrice = Number(editForm.averagePrice.replace(',', '.'))
    const currentPrice = parseOptionalNumber(editForm.currentPrice)

    if (Number.isNaN(quantity) || Number.isNaN(averagePrice) || (currentPrice !== null && Number.isNaN(currentPrice))) {
      setFeedback({ tone: 'error', message: 'Preencha os campos da edição com números válidos.' })
      return
    }

    if (quantity === editingPosition.quantity && averagePrice === editingPosition.averagePrice && currentPrice === editingPosition.currentPrice) {
      setEditingPosition(null)
      setFeedback(null)
      return
    }

    const request: UpdatePositionRequest = { quantity, averagePrice, currentPrice }
    const previousPosition = dashboard.data?.positions.find(position => position.id === positionId)
    const previousQuantity = previousPosition?.quantity ?? quantity
    if (quantity > previousQuantity) {
      setPurchaseConfirmation({ kind: 'update', portfolioId: activePortfolio.id, location, positionId, request, ticker: previousPosition?.ticker ?? 'ativo', addedQuantity: quantity - previousQuantity })
      return
    }
    updatePosition.mutate({ positionId, request })
  }

  function finishPurchaseConfirmation(registerPurchase: boolean, values?: Record<string, string>) {
    if (!purchaseConfirmation) return
    const unitPrice = values ? parseOptionalNumber(values.unitPrice) : null
    if (registerPurchase && (unitPrice === null || !Number.isFinite(unitPrice) || unitPrice <= 0)) {
      return 'Informe um preço unitário de compra positivo.'
    }
    if (purchaseConfirmation.kind === 'create') {
      createPosition.mutate({
        portfolioId: purchaseConfirmation.portfolioId,
        location: purchaseConfirmation.location,
        request: { ...purchaseConfirmation.request, averagePrice: registerPurchase ? unitPrice! : 0, registerPurchase },
      })
    } else {
      updatePosition.mutate({ positionId: purchaseConfirmation.positionId, request: { ...purchaseConfirmation.request, purchaseUnitPrice: registerPurchase ? unitPrice! : undefined, registerPurchase } })
    }
    setPurchaseConfirmation(null)
  }

  return (
      <main className={`flex min-h-screen flex-col bg-stone-50 text-slate-900 ${activePortfolio ? '' : 'no-portfolio'}`}>
        <header className="app-header sticky top-0 z-20 bg-stone-50/95 backdrop-blur">
          <div className="border-b border-slate-200 px-4 sm:px-6">
            <div className="app-header-top mx-auto flex min-h-14 max-w-358 flex-wrap items-center gap-3 sm:gap-4">
              <Link to="/" className="mr-auto inline-flex items-center gap-0 text-xl font-semibold tracking-tight">prumo<span className="text-amber-600">.</span></Link>
              {importProcessing && <div className="import-status flex items-center gap-2"><span role="status" className="rounded-full bg-amber-50 px-3 py-2 text-xs font-semibold text-amber-800">Importando carteira...</span></div>}
              <div className="app-header-actions ml-auto flex shrink-0 items-center gap-3 sm:gap-4">
                <button type="button" aria-label={privacyHidden ? 'Exibir valores' : 'Ocultar valores'} title={privacyHidden ? 'Exibir valores' : 'Ocultar valores'} aria-pressed={privacyHidden} onClick={() => setPrivacyHidden(current => !current)} className="inline-flex h-8 w-8 shrink-0 items-center justify-center rounded-xl border border-slate-300 bg-white text-slate-700 transition hover:border-amber-400 hover:text-amber-700"><FontAwesomeIcon icon={privacyHidden ? faEyeSlash : faEye} /></button>
              <button type="button" aria-label={themePreference === 'system' ? 'Personalizar tema' : 'Seguir tema do sistema'} title={themePreference === 'system' ? `Tema do sistema: ${darkMode ? 'dark' : 'claro'}` : 'Seguir tema do sistema'} onClick={() => setThemePreference(current => current === 'system' ? (darkMode ? 'light' : 'dark') : 'system')} className="theme-toggle inline-flex h-8 w-8 shrink-0 items-center justify-center rounded-xl border border-slate-300 bg-white text-slate-700 transition hover:border-amber-400 hover:text-amber-700"><FontAwesomeIcon icon={darkMode ? faSun : faMoon} /></button>
              {activePortfolio && <div ref={notificationPanelRef} className="radar-notification-control relative">
                <button type="button" aria-label={notificationItems.length ? `${notificationItems.length} notificações não lidas` : 'Notificações do Radar'} aria-expanded={notificationPanelOpen} title="Notificações do Radar" onClick={toggleNotificationPanel} className={`relative inline-flex h-8 w-8 shrink-0 items-center justify-center rounded-xl border bg-white text-slate-700 transition hover:border-amber-400 hover:text-amber-700 ${notificationItems.length ? 'border-amber-400' : 'border-slate-300'}`}><FontAwesomeIcon icon={faBell} />{notificationItems.length > 0 && <span aria-hidden="true" className="absolute -right-1 -top-1 flex min-h-4 min-w-4 items-center justify-center rounded-full bg-rose-600 px-1 text-[10px] font-bold leading-4 text-white">{notificationItems.length > 99 ? '99+' : notificationItems.length}</span>}</button>
                {notificationPanelMounted && <div className={`absolute right-0 top-11 z-50 w-[min(24rem,calc(100vw-2rem))] max-w-[calc(100vw-1rem)] overflow-hidden rounded-2xl border border-slate-200 bg-white text-left shadow-xl max-sm:fixed max-sm:inset-x-2 max-sm:top-16 max-sm:w-auto ${notificationPanelOpen ? 'notification-panel-enter' : 'notification-panel-exit'}`}>
                  <div className="flex items-center justify-between gap-3 border-b border-slate-100 px-4 py-3"><p className="text-sm font-semibold text-slate-900">Notificações</p><div className="flex items-center gap-2"><button type="button" disabled={readAllRadarNotifications.isPending || notificationItems.length === 0} onClick={() => readAllRadarNotifications.mutate()} className="inline-flex items-center gap-1 rounded-full border border-slate-200 bg-stone-50 px-2.5 py-1 text-[11px] font-semibold text-slate-600 transition hover:border-amber-300 hover:text-amber-800 disabled:opacity-50"><FontAwesomeIcon icon={faCheckDouble} className="text-[9px]" />Ler todos</button><Link to="/radar" onClick={closeNotificationPanel} className="rounded-full px-2 py-1.5 text-xs font-semibold text-amber-700 transition hover:bg-amber-50 hover:text-amber-800">Ver Radar</Link></div></div>
                  {notificationItems.length === 0 && <p className="px-4 py-6 text-sm text-slate-500">Nenhuma notificação no sino.</p>}
                  <div className="max-h-80 overflow-y-auto">{notificationItems.map(item => <div key={item.documentAnalysisId} className="flex items-start gap-2 border-b border-slate-100 px-4 py-3 last:border-b-0"><button type="button" onClick={() => openNotification(item)} className="min-w-0 flex-1 text-left transition hover:text-amber-800"><p className="text-xs font-bold uppercase tracking-wide text-amber-700">{item.affectedAssets[0] ?? 'Carteira'}</p><p className="mt-1 text-sm font-semibold text-slate-900">{item.eventSummary || item.summary}</p></button></div>)}</div>
                </div>}
              </div>}
              </div>
            </div>
          </div>
          <nav aria-label="Navegação principal" className="border-b border-slate-200 px-4 sm:px-6">
            <div className="nav-scroll mx-auto flex min-h-14 max-w-358 items-center gap-7 overflow-x-auto px-2 text-sm sm:px-6">
              <Link to="/" aria-current={route === '/' ? 'page' : undefined} className={navigationLinkClass(route === '/')}><FontAwesomeIcon icon={faGaugeHigh} className="w-4" aria-hidden="true" />Dashboard</Link>
              <Link to="/portfolio" aria-current={route === '/portfolio' ? 'page' : undefined} className={navigationLinkClass(route === '/portfolio')}><FontAwesomeIcon icon={faWallet} className="w-4" aria-hidden="true" />Carteira</Link>
              <Link to="/radar" aria-current={route === '/radar' ? 'page' : undefined} className={navigationLinkClass(route === '/radar')}><FontAwesomeIcon icon={faSatelliteDish} className="w-4" aria-hidden="true" />Radar</Link>
              <Link to="/contributions" aria-current={route === '/contributions' ? 'page' : undefined} className={navigationLinkClass(route === '/contributions')}><FontAwesomeIcon icon={faArrowTrendUp} className="w-4" aria-hidden="true" />Aporte</Link>
              <Link to="/documents" aria-current={route === '/documents' ? 'page' : undefined} className={navigationLinkClass(route === '/documents')}><FontAwesomeIcon icon={faFileLines} className="w-4" aria-hidden="true" />Documentos</Link>
            </div>
          </nav>
        </header>
        {notificationToast && <div role="status" className={`fixed right-4 top-4 z-50 w-[min(24rem,calc(100vw-2rem))] rounded-2xl border border-amber-300 bg-amber-50 p-4 text-amber-950 shadow-lg sm:right-6 sm:top-6 ${notificationToastVisible ? 'notification-toast-enter' : 'notification-toast-exit'}`}><div className="flex items-start gap-3"><button type="button" onClick={() => openNotification(notificationToast)} className="flex min-w-0 flex-1 items-start gap-3 text-left"><FontAwesomeIcon icon={faBell} className="mt-1 text-amber-700" /><span className="min-w-0 flex-1"><span className="block text-sm font-bold">Novo item no Radar</span><span className="mt-1 block text-xs font-bold uppercase tracking-wide text-amber-700">{notificationToast.affectedAssets.join(', ') || 'Carteira'}</span><span className="mt-1 block text-sm">{notificationToast.eventSummary || notificationToast.summary}</span><span className="mt-2 inline-block text-xs font-bold underline">Abrir análise do documento</span></span></button><button type="button" aria-label="Fechar notificação" onClick={dismissNotificationToast} className="text-lg leading-none text-amber-800">×</button></div></div>}
        <Suspense fallback={<LoadingState message="Carregando tela…" className="mx-auto max-w-6xl p-6" />}>
        {selectedNotificationAssessment && <RecentAnalysisModal item={selectedNotificationAssessment} portfolioId={activePortfolio?.id ?? ''} isResolved={selectedNotificationAssessment.status === 3 || selectedNotificationAssessment.status === 'Closed'} onClose={() => setSelectedNotification(null)} onResolve={() => resolveNotification.mutate(selectedNotificationAssessment.assessmentId)} actionPending={resolveNotification.isPending} />}
        {(route === '/dashboard' || route === '/about') && <Navigate to="/" replace />}
        {route === '/' && <DashboardOverview key={activePortfolio?.id ?? 'empty'} dashboard={dashboard} activePortfolio={activePortfolio} portfoliosLoading={portfolios.isLoading} portfoliosError={portfolios.isError} retryPortfolios={() => void portfolios.refetch()} privacyHidden={privacyHidden} />}
        {route === '/history' && activePortfolio && <><HistorySection portfolioId={activePortfolio.id} positions={dashboard.data?.positions ?? []} assetId={new URLSearchParams(location.search).get('assetId')} page={historyPage} before={historyCursors[historyPage]} onPageInfo={handleHistoryPageInfo} />{!new URLSearchParams(location.search).get('assetId') && <div className="mx-auto max-w-6xl px-4 pb-24 sm:px-6"><Pagination page={historyPage} totalPages={historyTotalPages} onPageChange={nextPage => { if (nextPage === 1 || historyCursors[nextPage] !== undefined) setHistoryPage(nextPage) }} /></div>}</>}
        {route === '/contributions' && activePortfolio && <ContributionSection key={activePortfolio.id} portfolioId={activePortfolio.id} positions={dashboard.data?.positions ?? []} privacyHidden={privacyHidden} />}
        {(route === '/contributions' || route === '/documents' || route.startsWith('/documents/') || route === '/radar' || route === '/history') && !portfolios.isLoading && !portfolios.isError && !activePortfolio && <EmptyPortfolioRoute />}
        <section className={`mx-auto min-w-0 w-full max-w-358 px-6 ${route === '/documents' || route.startsWith('/documents/') || route === '/radar' ? 'pt-0 pb-0' : 'pt-3 pb-12'}`}>
          {feedback && (
            <div className={`mb-6 rounded-2xl border px-4 py-3 text-sm ${feedback.tone === 'success' ? 'border-emerald-200 bg-emerald-50 text-emerald-900' : 'border-rose-200 bg-rose-50 text-rose-900'}`}>
              {feedback.message}
            </div>
          )}
          {portfolios.isLoading && route !== '/' && <LoadingState message="Preparando suas carteiras…" className="my-4" />}
          {portfolios.isError && <p className="text-rose-700">Não foi possível conectar ao serviço do Prumo. Tente novamente em alguns instantes.</p>}

          {route === '/portfolio' && !portfolios.isLoading && !portfolios.isError && <div className="portfolio-layout">
            <PortfolioSection portfolios={portfolios} activePortfolio={activePortfolio} portfolioName={portfolioName} setPortfolioName={setPortfolioName} handleCreatePortfolio={handleCreatePortfolio} createPortfolio={createPortfolio} deletePortfolio={deletePortfolio} renamePortfolio={renamePortfolio} editingPortfolioId={editingPortfolioId} setEditingPortfolioId={setEditingPortfolioId} editingPortfolioName={editingPortfolioName} setEditingPortfolioName={setEditingPortfolioName} setSelectedPortfolioId={setSelectedPortfolioId} setSelectedDocumentId={setSelectedDocumentId} setPositionPage={setPositionPage} setFeedback={setFeedback} privacyHidden={privacyHidden} positionForm={positionForm} setPositionForm={setPositionForm} positionFeedback={visiblePositionFeedback} clearPositionFeedback={() => setPositionFeedback(null)} assetTypeOptions={assetTypeOptions} handleCreatePosition={handleCreatePosition} createPosition={createPosition} dashboard={dashboard} editingPositionId={editingPosition?.id ?? null} startEditing={startEditing} handleUpdatePosition={handleUpdatePosition} editForm={editForm} setEditForm={setEditForm} updatePosition={updatePosition} cancelEditingPosition={() => setEditingPosition(null)} deletePosition={deletePosition} selectedAsset={selectedAsset} setSelectedAssetId={setSelectedAssetId} onImportStateChange={setImportProcessing} />
          </div>}
        </section>
        {route === '/portfolio' && purchaseConfirmation && <AppDialog
          title={`Registrar ${purchaseConfirmation.kind === 'create' ? 'a inclusão' : 'o aumento'} de ${purchaseConfirmation.ticker} como compra?`}
          description={purchaseConfirmation.kind === 'create' ? 'Se confirmar, essa posição também será registrada no histórico como um aporte de compra.' : `A quantidade aumentou em ${purchaseConfirmation.addedQuantity}. Se confirmar, esse acréscimo será registrado no histórico como um aporte de compra.`}
          fields={[{ name: 'unitPrice', label: 'Preço unitário de compra', defaultValue: purchaseConfirmation.kind === 'create' ? positionForm.currentPrice : purchaseConfirmation.request.averagePrice.toString(), inputMode: 'decimal', decimalPlaces: 2 }]}
          confirmLabel="Sim, registrar compra"
          cancelLabel="Não, apenas salvar"
          onClose={() => setPurchaseConfirmation(null)}
          onCancel={() => finishPurchaseConfirmation(false)}
          onConfirm={values => finishPurchaseConfirmation(true, values)}
        />}
        {route === '/radar' && activePortfolio && <div className="mx-auto grid w-full max-w-358 grid-cols-1 gap-8 px-6 pb-24 pt-3"><RadarSection portfolioId={activePortfolio.id} /></div>}
        {(route === '/documents' || route.startsWith('/documents/')) && activePortfolio && <div className="mx-auto w-full max-w-358 px-6 pb-24 pt-3"><DocumentsSection key={`${activePortfolio.id}-${location.key}`} portfolioId={activePortfolio.id} selectedDocumentId={selectedDocumentId} setSelectedDocumentId={setSelectedDocumentId} /></div>}
        <AppFooter />
        {showBackToTop && <button type="button" aria-label="Voltar ao topo" title="Voltar ao topo" onClick={() => window.scrollTo({ top: 0, behavior: 'smooth' })} className="fixed bottom-16 right-5 z-30 h-11 w-11 rounded-full bg-slate-900 text-sm font-semibold text-white shadow-lg transition hover:bg-amber-700 focus:outline-none focus:ring-2 focus:ring-amber-500 sm:bottom-5"><FontAwesomeIcon icon={faArrowUp} /></button>}
        </Suspense>
      </main>
  )
}


async function refreshPortfolioData(queryClient: QueryClient, portfolioId: string | undefined) {
  await queryClient.invalidateQueries({ queryKey: portfolioId ? ['dividend-forecast', portfolioId] : ['dividend-forecast'] })
  await queryClient.invalidateQueries({ queryKey: ['portfolios'] })
  if (portfolioId) {
    await queryClient.invalidateQueries({ queryKey: ['dashboard', portfolioId] })
    await queryClient.invalidateQueries({ queryKey: ['documents', portfolioId] })
    await queryClient.invalidateQueries({ queryKey: ['health', portfolioId] })
    await queryClient.invalidateQueries({ queryKey: ['targets', portfolioId] })
    await queryClient.invalidateQueries({ queryKey: ['radar', portfolioId] })
  } else {
    await queryClient.invalidateQueries({ queryKey: ['dashboard'] })
    await queryClient.invalidateQueries({ queryKey: ['documents'] })
    await queryClient.invalidateQueries({ queryKey: ['health'] })
    await queryClient.invalidateQueries({ queryKey: ['targets'] })
    await queryClient.invalidateQueries({ queryKey: ['radar'] })
  }
}

function EmptyPortfolioRoute() {
  return <div className="mx-auto max-w-3xl px-6 pb-24 pt-12"><div className="rounded-[1.75rem] border border-slate-200 bg-white p-8 text-center shadow-sm"><p className="text-xs font-bold uppercase tracking-[0.2em] text-amber-700">Primeiro passo</p><h1 className="mt-3 text-3xl font-semibold tracking-tight">Crie uma carteira para continuar.</h1><p className="mx-auto mt-3 max-w-xl text-sm leading-6 text-slate-600">Aportes e documentos ficam disponíveis depois que uma carteira for criada.</p><Link to="/portfolio" className="mt-6 inline-flex rounded-xl bg-slate-900 px-5 py-3 text-sm font-semibold text-white">Criar carteira</Link></div></div>
}

export default App
