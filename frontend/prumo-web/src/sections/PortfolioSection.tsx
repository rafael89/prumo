import { LoadingState } from '../components/LoadingState'
import { useState, type Dispatch, type FormEvent, type SetStateAction } from 'react'
import type { UseMutationResult, UseQueryResult } from '@tanstack/react-query'
import { Pagination } from '../components/Pagination'
import { FontAwesomeIcon } from '@fortawesome/react-fontawesome'
import { faCheck, faClockRotateLeft, faPen, faTrash, faPlus, faWallet, faXmark } from '@fortawesome/free-solid-svg-icons'
import { AppDialog } from '../components/AppDialog'
import { Link } from 'react-router'
import { maskDecimalInput } from '../utils/decimalInput'
import { B3ImportSection, TargetAllocationSection } from './FeatureSections'
import './portfolio.css'
type AssetType = 0 | 1 | 2 | 3
type PortfolioItem = { id: string; name: string; totalValue: number; positionCount: number }
type Position = { id: string; assetId: string; assetClass: number; ticker: string; name: string; assetType: AssetType; sector: string | null; quantity: number; averagePrice: number; currentPrice: number | null; currentValue: number | null; portfolioWeight: number }
type Feedback = { tone: 'success' | 'error'; message: string } | null
export type PositionFormField = 'ticker' | 'quantity' | 'current-price'
export type PositionFormFeedback = { tone: 'success'; message: string }
  | { tone: 'error'; message: string; field?: PositionFormField }
type PositionForm = { ticker: string; name: string; assetType: AssetType; sector: string; quantity: string; averagePrice: string; currentPrice: string }
type EditForm = { quantity: string; averagePrice: string; currentPrice: string }
type Mutation<TVariables> = Pick<UseMutationResult<unknown, Error, TVariables>, 'isPending' | 'mutate'>
type DashboardData = { positions: Position[]; page: number; totalPages: number }
type PortfolioSectionProps = {
  portfolios: UseQueryResult<PortfolioItem[], Error>; activePortfolio: PortfolioItem | null; portfolioName: string; setPortfolioName: (value: string) => void; handleCreatePortfolio: (event: FormEvent<HTMLFormElement>) => void
  createPortfolio: Mutation<{ name: string }>; deletePortfolio: Mutation<string>; renamePortfolio: Mutation<{ portfolioId: string; name: string }>; editingPortfolioId: string | null; setEditingPortfolioId: (id: string | null) => void; editingPortfolioName: string; setEditingPortfolioName: (value: string) => void
  setSelectedPortfolioId: (id: string | null) => void; setSelectedDocumentId: (id: string | null) => void; setPositionPage: (page: number) => void; setFeedback: (value: Feedback) => void; privacyHidden: boolean; positionForm: PositionForm; setPositionForm: Dispatch<SetStateAction<PositionForm>>; assetTypeOptions: Array<{ value: AssetType; label: string }>; handleCreatePosition: (event: FormEvent<HTMLFormElement>) => void
  createPosition: { isPending: boolean }; positionFeedback: PositionFormFeedback | null; clearPositionFeedback: () => void
  dashboard: UseQueryResult<DashboardData, Error>; editingPositionId: string | null; startEditing: (position: Position) => void; handleUpdatePosition: (event: FormEvent<HTMLFormElement>, positionId: string) => void; editForm: EditForm; setEditForm: Dispatch<SetStateAction<EditForm>>
  updatePosition: Mutation<{ positionId: string; request: { quantity: number; averagePrice: number; currentPrice: number | null } }>; cancelEditingPosition: () => void; deletePosition: Mutation<string>; selectedAsset: Position | null; setSelectedAssetId: (id: string | null) => void; onImportStateChange: (processing: boolean) => void
}
function formatCurrency(value: number | null | undefined, hidden = false) { if (hidden) return 'R$ ••••••'; if (value == null) return 'Sem valor'; return new Intl.NumberFormat('pt-BR', { style: 'currency', currency: 'BRL' }).format(value) }
function formatNumber(value: number | null | undefined) { if (value == null) return '-'; return new Intl.NumberFormat('pt-BR', { maximumFractionDigits: 2 }).format(value) }
const assetTypeLabels: Record<number, string> = { 0: 'A\u00e7\u00e3o', 1: 'FII', 2: 'ETF', 3: 'Outro' }
const positionInputClass = 'mt-1.5 h-11 w-full min-w-0 rounded-lg border bg-white px-3 text-sm transition'
const positionRowClass = 'portfolio-position-grid grid min-w-0 gap-x-2 gap-y-1.5 md:items-center md:gap-3'
const positionEditInputClass = 'block h-11 w-full min-w-0 rounded-lg border border-slate-300 px-0.5 text-base tabular-nums min-[360px]:px-1 md:h-9 md:px-2 md:text-right md:text-sm'
const iconButtonClass = 'portfolio-icon-button inline-flex size-9 shrink-0 items-center justify-center rounded-lg text-sm text-slate-500 transition disabled:opacity-60'
const deleteButtonClass = `${iconButtonClass} portfolio-delete-button`
const positionActionsClass = 'portfolio-position-actions flex items-center justify-end gap-1 md:justify-center'
const positionLabelClass = 'mb-0.5 block text-xs font-medium text-slate-500 md:hidden'
const positionTypeClass = 'inline-flex rounded-md bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-600'
function formatAssetName(name: string, ticker: string) {
  const description = name.trim()
  const prefix = ticker.trim()
  if (!prefix || !description.toUpperCase().startsWith(prefix.toUpperCase())) return description
  const suffix = description.slice(prefix.length)
  return /^\s*[-–—]\s*/.test(suffix) ? suffix.replace(/^\s*[-–—]\s*/, '') : description
}
export function PortfolioSection({ portfolios, activePortfolio, portfolioName, setPortfolioName, handleCreatePortfolio, createPortfolio, deletePortfolio, renamePortfolio, editingPortfolioId, setEditingPortfolioId, editingPortfolioName, setEditingPortfolioName, setSelectedPortfolioId, setSelectedDocumentId, setPositionPage, setFeedback, privacyHidden, positionForm, setPositionForm, assetTypeOptions, handleCreatePosition, createPosition, positionFeedback, clearPositionFeedback, dashboard, editingPositionId, startEditing, handleUpdatePosition, editForm, setEditForm, updatePosition, cancelEditingPosition, deletePosition, selectedAsset, setSelectedAssetId, onImportStateChange }: PortfolioSectionProps) {
  const [showCreateForm, setShowCreateForm] = useState(false)
  const [portfolioToDelete, setPortfolioToDelete] = useState<PortfolioItem | null>(null)
  const [positionToDelete, setPositionToDelete] = useState<Position | null>(null)
  const invalidField = positionFeedback?.tone === 'error' ? positionFeedback.field : undefined
  const positionInputProps = (field: PositionFormField) => ({
    id: field,
    'aria-invalid': invalidField === field || undefined,
    'aria-describedby': invalidField === field ? 'position-form-feedback' : undefined,
    className: `${positionInputClass} ${invalidField === field ? 'border-rose-500' : 'border-slate-300'}`,
  })
  return <>
        <header className="portfolio-summary grid min-w-0 grid-cols-[minmax(0,1fr)_auto] items-center gap-x-3 gap-y-4 rounded-2xl p-4 sm:p-5 md:grid-cols-[minmax(0,1fr)_auto_auto] md:gap-x-6">
          <div className="flex min-w-0 items-center gap-3">
            <span className="portfolio-summary-icon grid size-10 shrink-0 place-items-center rounded-xl sm:size-12" aria-hidden="true">
              <FontAwesomeIcon icon={faWallet} />
            </span>
            <h1 className="min-w-0 wrap-anywhere text-xl leading-tight font-semibold tracking-tight sm:text-2xl">{activePortfolio?.name ?? 'Carteira'}</h1>
          </div>
          <Link to="/history" className="inline-flex min-h-9 items-center gap-2 rounded-lg border border-slate-300 bg-white px-3 text-sm font-semibold text-slate-700 transition hover:bg-slate-100 md:col-start-3 md:row-start-1">
            <FontAwesomeIcon icon={faClockRotateLeft} aria-hidden="true" />
            Histórico
          </Link>
          {activePortfolio && (
            <div className="portfolio-summary-divider col-span-2 flex min-w-0 flex-wrap items-center gap-x-4 gap-y-3 border-t pt-3 sm:gap-x-6 md:col-span-1 md:col-start-2 md:row-start-1 md:border-t-0 md:border-l md:pt-0 md:pl-6">
              <dl className="min-w-0">
                <dt className="text-xs font-medium text-slate-600">Valor da carteira</dt>
                <dd className="mt-0.5 text-lg leading-tight font-semibold tracking-tight tabular-nums sm:text-xl">{formatCurrency(activePortfolio.totalValue, privacyHidden)}</dd>
              </dl>
              <dl className="portfolio-summary-divider border-l pl-4 sm:pl-6">
                <dt className="text-xs font-medium text-slate-600">Posições</dt>
                <dd className="mt-0.5 text-lg leading-tight font-semibold tracking-tight tabular-nums sm:text-xl">{formatNumber(activePortfolio.positionCount)}</dd>
              </dl>
            </div>
          )}
        </header>

        <section id="carteira" className="portfolio-list min-w-0 rounded-2xl border border-slate-200 bg-white p-4">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <h2 className="text-base font-semibold tracking-tight">Carteiras</h2>
            {!showCreateForm && <button type="button" onClick={() => setShowCreateForm(true)} className="inline-flex min-h-9 items-center gap-2 rounded-lg px-2.5 text-xs font-semibold text-amber-700 transition hover:bg-slate-100"><FontAwesomeIcon icon={faPlus} />Nova carteira</button>}
          </div>

          <div className="portfolio-choices mt-2 grid min-w-0 gap-2">
            {portfolios.data?.map((portfolio: PortfolioItem) => {
              const isActive = portfolio.id === activePortfolio?.id
              const editName = () => { setEditingPortfolioId(portfolio.id); setEditingPortfolioName(portfolio.name) }
              return (
                <div key={portfolio.id} className="flex min-w-0 items-center gap-1">
                  {editingPortfolioId === portfolio.id ? <form className="min-w-0 flex-1 rounded-xl border border-slate-200 p-3" onSubmit={(event) => { event.preventDefault(); const name = editingPortfolioName.trim(); if (name) renamePortfolio.mutate({ portfolioId: portfolio.id, name }) }}>
                    <input autoFocus value={editingPortfolioName} onChange={(event) => setEditingPortfolioName(event.target.value)} aria-label="Nome da carteira" className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm" />
                    <div className="mt-2 flex gap-2">
                      <button type="submit" disabled={renamePortfolio.isPending} className="rounded-lg bg-slate-900 px-3 py-2 text-xs font-semibold text-white disabled:opacity-60">Salvar</button>
                      <button type="button" onClick={() => setEditingPortfolioId(null)} className="rounded-lg border border-slate-300 px-3 py-2 text-xs">Cancelar</button>
                    </div>
                  </form> : <>
                    <button type="button" aria-pressed={isActive} title={portfolio.name} onClick={() => { setSelectedPortfolioId(portfolio.id); setSelectedDocumentId(null); setPositionPage(1); setFeedback(null); clearPositionFeedback() }} onDoubleClick={editName} className="portfolio-choice min-w-0 flex-1 rounded-xl border border-slate-200 px-3 py-2.5 text-left transition">
                      <span className="flex items-center gap-2"><strong className="truncate text-sm font-semibold">{portfolio.name}</strong>{isActive && <FontAwesomeIcon icon={faCheck} className="shrink-0 text-xs text-amber-700" aria-hidden="true" />}</span>
                      <span className="mt-0.5 flex flex-wrap items-center gap-x-2 text-xs text-slate-600 tabular-nums">
                        <span>{formatCurrency(portfolio.totalValue, privacyHidden)}</span>
                        <span aria-hidden="true">·</span>
                        <span>{formatNumber(portfolio.positionCount)} {portfolio.positionCount === 1 ? 'posição' : 'posições'}</span>
                      </span>
                    </button>
                    <button type="button" aria-label={`Renomear carteira ${portfolio.name}`} title="Renomear carteira" onClick={editName} className={iconButtonClass}><FontAwesomeIcon icon={faPen} /></button>
                    <button type="button" aria-label={`Excluir carteira ${portfolio.name}`} title="Excluir carteira" onClick={() => setPortfolioToDelete(portfolio)} disabled={deletePortfolio.isPending} className={deleteButtonClass}><FontAwesomeIcon icon={faTrash} /></button>
                  </>}
                </div>
              )
            })}
            {showCreateForm && <form onSubmit={(event) => { handleCreatePortfolio(event); setShowCreateForm(false) }} className="rounded-xl border border-slate-200 p-3">
              <label htmlFor="portfolio-name" className="text-xs font-medium text-slate-700">Nome da carteira</label>
              <input id="portfolio-name" autoFocus value={portfolioName} onChange={(event) => setPortfolioName(event.target.value)} className="mt-1 block w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm" placeholder="Minha carteira" />
              <div className="mt-2 flex gap-2">
                <button type="submit" disabled={createPortfolio.isPending} className="rounded-lg bg-slate-900 px-3 py-2 text-xs font-semibold text-white disabled:opacity-60">{createPortfolio.isPending ? 'Criando...' : 'Criar'}</button>
                <button type="button" onClick={() => setShowCreateForm(false)} className="rounded-lg border border-slate-300 px-3 py-2 text-xs">Cancelar</button>
              </div>
            </form>}
          </div>
        </section>

        <section className="portfolio-positions min-w-0 rounded-2xl border border-slate-200 bg-white p-4 sm:p-5">
          <h2 className="text-xl font-semibold tracking-tight">Posições</h2>

          {!activePortfolio && (
            <div className="mt-5 rounded-2xl border border-dashed border-slate-300 bg-stone-50 p-5 text-sm text-slate-600">
              Crie uma carteira para come&ccedil;ar a cadastrar ativos.
            </div>
          )}

          {activePortfolio && (
            <>
              <form aria-label="Adicionar posição" onSubmit={handleCreatePosition} onChange={clearPositionFeedback} className="mt-4 grid grid-cols-2 items-end gap-2.5 rounded-xl border border-slate-200 bg-slate-50 p-3 md:grid-cols-[1fr_1fr_1fr_1.2fr_auto]">
                <div>
                  <label htmlFor="ticker" className="block text-xs font-medium text-slate-700">Ticker</label>
                  <input {...positionInputProps('ticker')} aria-required="true" value={positionForm.ticker} onChange={(event) => setPositionForm((current: PositionForm) => ({ ...current, ticker: event.target.value.toUpperCase() }))} placeholder="BBSE3" />
                </div>
                <div>
                  <label htmlFor="asset-type" className="block text-xs font-medium text-slate-700">Tipo do ativo</label>
                  <select id="asset-type" value={positionForm.assetType} onChange={(event) => setPositionForm((current: PositionForm) => ({ ...current, assetType: Number(event.target.value) as AssetType }))} className={`${positionInputClass} border-slate-300`}>
                    {assetTypeOptions.map((option: { value: AssetType; label: string }) => <option key={option.value} value={option.value}>{option.label}</option>)}
                  </select>
                </div>
                <div>
                  <label htmlFor="quantity" className="block text-xs font-medium text-slate-700">Quantidade</label>
                  <input {...positionInputProps('quantity')} inputMode="decimal" value={positionForm.quantity} onChange={(event) => setPositionForm((current: PositionForm) => ({ ...current, quantity: event.target.value }))} placeholder="100" />
                </div>
                <div>
                  <label htmlFor="current-price" className="block text-xs font-medium text-slate-700">Preço de referência</label>
                  <input {...positionInputProps('current-price')} inputMode="decimal" value={positionForm.currentPrice} onChange={(event) => setPositionForm((current: PositionForm) => ({ ...current, currentPrice: maskDecimalInput(event.target.value) }))} onBlur={() => setPositionForm((current: PositionForm) => ({ ...current, currentPrice: maskDecimalInput(current.currentPrice, true) }))} placeholder="31,40" />
                </div>
                <div className="col-span-2 md:col-span-1">
                  <button type="submit" disabled={createPosition.isPending} className="portfolio-primary-button h-11 w-full rounded-lg px-4 text-sm font-semibold transition disabled:opacity-60">
                    <FontAwesomeIcon icon={faPlus} className="mr-2" />{createPosition.isPending ? 'Salvando...' : 'Adicionar'}
                  </button>
                </div>
                {positionFeedback && <div className={`col-span-full flex items-center gap-2 text-sm ${positionFeedback.tone === 'error' ? 'text-rose-700' : 'text-emerald-700'}`}>
                  <p id="position-form-feedback" role={positionFeedback.tone === 'error' ? 'alert' : 'status'}>{positionFeedback.message}</p>
                  {positionFeedback.tone === 'error' && <button type="button" aria-label="Fechar aviso da posição" onClick={clearPositionFeedback} className="inline-flex h-8 w-8 shrink-0 items-center justify-center rounded-lg hover:bg-rose-100"><FontAwesomeIcon icon={faXmark} aria-hidden="true" /></button>}
                </div>}
              </form>

              {dashboard.isLoading && <LoadingState message="Carregando posições…" className="mt-4" />}
              {dashboard.isError && <p className="mt-6 text-sm text-rose-700">Não foi possível carregar as posições desta carteira.</p>}
              {!dashboard.isLoading && dashboard.data?.positions.length === 0 && (
                <div className="mt-6 rounded-2xl border border-dashed border-slate-300 bg-stone-50 p-5 text-sm text-slate-600">
                  Nenhuma posi&ccedil;&atilde;o cadastrada ainda para esta carteira.
                </div>
              )}

              {dashboard.data && dashboard.data.positions.length > 0 && (
                <div className="mt-4 border-slate-200 max-md:-mx-2 md:overflow-hidden md:rounded-xl md:border">
                  <div className="portfolio-position-grid hidden border-b border-slate-200 bg-slate-50 px-3 py-2.5 text-xs font-semibold text-slate-600 md:grid">
                    <span>Ativo</span>
                    <span>Tipo</span>
                    <span className="text-right">Qtde.</span>
                    <span className="text-right" title="Preço informado na última atualização da carteira.">Preço ref.</span>
                    <span className="text-right">Valor atual</span>
                    <span className="text-right">Peso</span>
                    <span className="text-center">Ações</span>
                  </div>
                  <div className="grid gap-2 divide-slate-200 md:block md:divide-y">
                    {dashboard.data.positions.map((position: Position) => {
                      const isEditing = editingPositionId === position.id
                      const assetName = formatAssetName(position.name, position.ticker)
                      const typeBadge = <span className={positionTypeClass}>{assetTypeLabels[position.assetType]}</span>
                      const asset = <div className="portfolio-position-asset min-w-0">
                        <div className="flex flex-wrap items-center gap-x-2 gap-y-1 md:block">
                          <p className="min-w-0 truncate text-sm font-semibold">{position.ticker}</p>
                          <span className="md:hidden">{typeBadge}</span>
                        </div>
                        <p className="mt-0.5 hidden truncate text-xs text-slate-500 md:block" title={assetName}>{assetName}</p>
                      </div>
                      const type = <div className="hidden min-w-0 md:block">{typeBadge}</div>
                      const value = <div className="portfolio-position-value min-w-0 wrap-anywhere text-sm font-semibold text-slate-900 tabular-nums max-md:text-base md:text-right">
                        <span className="sr-only md:hidden">Valor atual</span>
                        {formatCurrency(position.currentValue, privacyHidden)}
                      </div>
                      const weight = <div className="portfolio-position-weight min-w-0 text-sm text-slate-600 tabular-nums max-md:wrap-anywhere md:text-right">
                        <span className={positionLabelClass}>Peso</span>
                        {position.portfolioWeight.toFixed(2)}%
                      </div>

                      return <div key={position.id} className={`border-slate-200 px-2 py-2 transition max-md:rounded-xl max-md:border md:px-3 ${isEditing ? 'bg-slate-50' : 'portfolio-row'}`}>
                        {isEditing ? (
                          <form onSubmit={(event) => handleUpdatePosition(event, position.id)} className={positionRowClass}>
                            {asset}
                            {type}
                            <label className="portfolio-position-quantity min-w-0"><span className={positionLabelClass}>Qtde.</span><input aria-label="Quantidade" inputMode="decimal" value={editForm.quantity} onChange={(event) => setEditForm((current: EditForm) => ({ ...current, quantity: event.target.value }))} className={positionEditInputClass} /></label>
                            <label className="portfolio-position-price min-w-0">
                              <span className={positionLabelClass}>Preço ref.</span>
                              <input aria-label="Preço de referência" inputMode="decimal" value={editForm.currentPrice} onChange={(event) => setEditForm(current => ({ ...current, currentPrice: maskDecimalInput(event.target.value) }))} onBlur={() => setEditForm(current => {
                                const formattedPrice = maskDecimalInput(current.currentPrice, true)
                                return Number(formattedPrice.replace(',', '.')) === Number(current.currentPrice.replace(',', '.'))
                                  ? { ...current, currentPrice: formattedPrice }
                                  : current
                              })} className={positionEditInputClass} />
                            </label>
                            {value}
                            {weight}
                            <div className={positionActionsClass}>
                              <button type="submit" aria-label="Salvar posição" title="Salvar posição" disabled={updatePosition.isPending} className="inline-flex size-9 items-center justify-center rounded-lg bg-emerald-50 text-sm text-emerald-700 disabled:opacity-60"><FontAwesomeIcon icon={faCheck} /></button>
                              <button type="button" aria-label="Cancelar edição" title="Cancelar edição" onClick={cancelEditingPosition} className={`${iconButtonClass} border-slate-200`}><FontAwesomeIcon icon={faXmark} /></button>
                            </div>
                          </form>
                        ) : (
                          <div className={positionRowClass}>
                            {asset}
                            {type}
                            <div className="portfolio-position-quantity min-w-0 wrap-anywhere text-sm text-slate-600 tabular-nums md:text-right">
                              <span className={positionLabelClass}>Qtde.</span>
                              {formatNumber(position.quantity)}
                            </div>
                            <div className="portfolio-position-price min-w-0 wrap-anywhere text-sm text-slate-600 tabular-nums md:text-right">
                              <span className={positionLabelClass}>Preço ref.</span>
                              {formatCurrency(position.currentPrice, privacyHidden)}
                            </div>
                            {value}
                            {weight}
                            <div className={positionActionsClass}>
                              <button type="button" aria-label="Editar posição" title="Editar posição" onClick={() => startEditing(position)} className={`${iconButtonClass} border-slate-200`}><FontAwesomeIcon icon={faPen} /></button>
                              <button type="button" aria-label="Excluir posição" title="Excluir posição" onClick={() => setPositionToDelete(position)} disabled={deletePosition.isPending} className={`${deleteButtonClass} border-slate-200`}><FontAwesomeIcon icon={faTrash} /></button>
                            </div>
                          </div>
                        )}
                      </div>
                    })}
                  </div>
                </div>
              )}
              {dashboard.data && <Pagination page={dashboard.data.page} totalPages={dashboard.data.totalPages} onPageChange={setPositionPage} />}
            </>
          )}
        </section>
        {activePortfolio && <div className="portfolio-tools grid min-w-0 gap-4">
          <TargetAllocationSection portfolioId={activePortfolio.id} />
          <B3ImportSection portfolioId={activePortfolio.id} onImportStateChange={onImportStateChange} />
        </div>}
      {portfolioToDelete && <AppDialog title={`Excluir a carteira "${portfolioToDelete.name}"?`} description="Todas as posições e dados associados serão removidos. Esta ação não poderá ser desfeita." confirmLabel="Excluir carteira" tone="danger" onClose={() => setPortfolioToDelete(null)} onConfirm={() => { deletePortfolio.mutate(portfolioToDelete.id); setPortfolioToDelete(null) }} />}
      {positionToDelete && <AppDialog title={`Excluir ${positionToDelete.ticker}?`} description="A posição será removida da carteira. Documentos, eventos e histórico do ativo serão preservados e poderão ser reutilizados se ele voltar a ser importado." confirmLabel="Excluir posição" tone="danger" onClose={() => setPositionToDelete(null)} onConfirm={() => { deletePosition.mutate(positionToDelete.id); setPositionToDelete(null) }} />}
    {selectedAsset && <section className="portfolio-asset-detail rounded-2xl border border-slate-200 bg-white p-6" aria-labelledby="asset-detail-title"><div className="flex flex-wrap items-start justify-between gap-3"><div><p className="text-xs font-semibold uppercase tracking-[0.16em] text-amber-700">Detalhe do ativo</p><h2 id="asset-detail-title" className="mt-2 text-3xl font-semibold">{selectedAsset.ticker}</h2><p className="mt-1 text-sm text-slate-500">{selectedAsset.name} · {assetTypeLabels[selectedAsset.assetType]}</p></div><button type="button" onClick={() => setSelectedAssetId(null)} className="rounded-lg border border-slate-300 px-3 py-2 text-xs font-semibold">Fechar</button></div><div className="mt-6 grid gap-4 sm:grid-cols-2 lg:grid-cols-4"><div><p className="text-xs text-slate-500">Quantidade</p><p className="mt-1 font-semibold">{formatNumber(selectedAsset.quantity)}</p></div><div><p className="text-xs text-slate-500">Preço de referência</p><p className="mt-1 font-semibold">{formatCurrency(selectedAsset.currentPrice, privacyHidden)}</p></div><div><p className="text-xs text-slate-500">Valor da posição</p><p className="mt-1 font-semibold">{formatCurrency(selectedAsset.currentValue, privacyHidden)}</p></div><div><p className="text-xs text-slate-500">Peso na carteira</p><p className="mt-1 font-semibold">{selectedAsset.portfolioWeight.toFixed(2)}%</p></div></div><div className="mt-6 border-t border-slate-200 pt-5"><p className="text-sm font-semibold">Eventos e documentos</p><p className="mt-2 text-sm text-slate-600">Consulte a lista paginada de documentos para abrir os eventos deste ativo.</p></div></section>}
  </>
}
