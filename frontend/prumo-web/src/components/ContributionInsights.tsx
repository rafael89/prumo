type Trend = {
  metric: string
  previousDate: string
  date: string
  previous: number
  current: number
  changePercent: number | null
  source: string
  period: string
}
type DistributionHistory = { months: number; annualPerShare: number | null; yieldPercent: number | null; priceDate: string | null }
type Multiple = {
  metric: string
  date: string | null
  navDate: string | null
  value: number
  historicalMedian: number | null
  historicalMonths: number
  peerMedian: number | null
  peers: number
}
type Month = {
  month: string
  classes: { assetClass: number; amount: number }[]
  unallocated: number
  deviation: number
}
type Memory = {
  recommendations: number
  withPurchases: number
  fullyExecuted: number
  suggested: number
  executed: number
  comparableExecutions: number
  averageSuggestedGain: number | null
  averageExecutedGain: number | null
  averageLargestPositionGain: number | null
  frequent: { ticker: string; recommendations: number; purchases: number }[]
}

export type ContributionInsightsData = {
  financialHistory?: { ticker: string; history: { trends: Trend[]; multiples: Multiple[]; distributions?: DistributionHistory | null } }[]
  planning?: {
    pace: { activeMonths: number; monthlyAmount: number | null }
    memory: Memory
    outlook: { initialDeviation: number; months: Month[] } | null
  } | null
}

const names: Record<string, string> = {
  Revenue: 'Receita', NetIncome: 'Lucro líquido', Equity: 'Patrimônio líquido', TotalDebt: 'Dívida total',
  Ebitda: 'EBITDA', Roe: 'ROE', Roic: 'ROIC', NetMargin: 'Margem líquida', Cash: 'Caixa',
  NAVPerShare: 'VP por cota', DistributionPerShare: 'Rendimento por cota', NetAssetValue: 'Patrimônio líquido',
  PriceBook: 'P/VP', PriceEarnings: 'P/L', EvEbitda: 'EV/EBITDA',
  Annual: 'anual', Quarterly: 'trimestral', Ttm: '12 meses', PointInTime: 'pontual',
  Statement: 'balanço', Document: 'documento', CVM: 'CVM', FNet: 'FNet',
}
const classes = ['Ações', 'FIIs', 'Renda fixa', 'Internacional', 'Outros']
const fmt = new Intl.NumberFormat('pt-BR', { maximumFractionDigits: 2 })
const brl = new Intl.NumberFormat('pt-BR', { style: 'currency', currency: 'BRL' })
const monthLabel = new Intl.DateTimeFormat('pt-BR', { month: 'short', year: '2-digit', timeZone: 'UTC' })
const month = (date: string) => monthLabel.format(new Date(date + 'T00:00:00Z'))
const points = (value: number | null) => value == null ? '—' : fmt.format(value) + ' p.p.'
const summaryStyle = 'cursor-pointer py-3 font-semibold text-slate-700'

export function ContributionInsights({ data, hidden }: { data: ContributionInsightsData; hidden: boolean }) {
  const { planning, financialHistory } = data
  const memory = planning?.memory
  const outlook = planning?.outlook
  const money = (value: number) => hidden ? 'R$ ••••••' : brl.format(value)
  if (!planning && !financialHistory?.length) return null
  return <div className="mt-5 divide-y divide-slate-100 border-t border-slate-100 text-sm leading-6 text-slate-600">
    {!!financialHistory?.length && <details>
      <summary className={summaryStyle}>Fundamentos e preços dos ativos escolhidos</summary>
      <div className="grid gap-4 pb-4 md:grid-cols-2">
        {financialHistory.map(({ ticker, history }) => <section key={ticker} className="rounded-xl border border-slate-200 px-4 py-3">
          <h3 className="font-semibold text-slate-900">{ticker}</h3>
          {!history.trends.length && <p>Sem períodos comparáveis recentes.</p>}
          {history.trends.map(t => <div key={t.metric} className="mt-2">
            <div className="flex justify-between gap-3"><span>{names[t.metric] ?? t.metric}</span>
              <strong className="tabular-nums">{t.changePercent == null ? 'Base zero' : (t.changePercent > 0 ? '+' : '') + fmt.format(t.changePercent) + '%'}</strong>
            </div>
            <p className="text-xs text-slate-500">{month(t.previousDate)} → {month(t.date)} · {names[t.source] ?? t.source} · {names[t.period] ?? t.period}</p>
          </div>)}
          {history.distributions && <div className="mt-3 border-t border-slate-100 pt-2">
            <p>Rendimentos por cota · {history.distributions.months}/12 meses com avisos</p>
            {history.distributions.annualPerShare != null && <p>Total em 12 meses · {money(history.distributions.annualPerShare)}</p>}
            {history.distributions.yieldPercent != null && history.distributions.priceDate &&
              <p>Dividend yield de 12 meses · {fmt.format(history.distributions.yieldPercent)}% pelo preço de {month(history.distributions.priceDate)}</p>}
          </div>}
          {!history.multiples.length && <p className="mt-2 text-xs text-slate-500">Sem múltiplo recente comparável.</p>}
          {history.multiples.map(m => <div key={m.metric} className="mt-3 border-t border-slate-100 pt-2">
            <strong>{names[m.metric] ?? m.metric} {fmt.format(m.value)}×</strong>
            <p className="text-xs text-slate-500">{m.date ? 'Referência de ' + month(m.date) : 'Preço sem data confirmada. Valor apenas indicativo.'}
              {m.navDate && ' · VP de ' + month(m.navDate)}</p>
            {m.historicalMedian != null && <p>Mediana de {m.historicalMonths} meses com dados · {fmt.format(m.historicalMedian)}×</p>}
            {m.peerMedian != null && <p>Mediana de {m.peers} pares · {fmt.format(m.peerMedian)}×</p>}
            {m.peerMedian == null && m.historicalMedian == null && <p className="text-xs">Sem amostra suficiente para comparar.</p>}
          </div>)}
        </section>)}
      </div>
    </details>}
    {memory && <details>
      <summary className={summaryStyle}>Recomendações anteriores e compras registradas</summary>
      {memory.recommendations === 0 ? <p className="pb-3">Ainda não há recomendações anteriores com alocação.</p> :
        <div className="space-y-2 pb-4">
          <p>Das últimas {memory.recommendations} recomendações com alocação, {memory.withPurchases} tiveram compras vinculadas e {memory.fullyExecuted} tiveram compras em todos os ativos sugeridos.</p>
          <p>Valor sugerido <strong>{money(memory.suggested)}</strong> · Compras vinculadas <strong>{money(memory.executed)}</strong></p>
          {memory.frequent.map(x => <p key={x.ticker}><strong>{x.ticker}</strong> · {x.recommendations} indicações · {x.purchases} com compra vinculada</p>)}
          {memory.comparableExecutions > 0 ? <>
            <p>Redução média do desvio em {memory.comparableExecutions} recomendações comparáveis</p>
            <p>Com a sugestão <strong>{points(memory.averageSuggestedGain)}</strong> · Com as compras <strong>{points(memory.averageExecutedGain)}</strong></p>
            <p>Redução média no peso da maior posição após as compras <strong>{points(memory.averageLargestPositionGain)}</strong></p>
            <p className="text-xs text-slate-500">A simulação aplica os valores comprados à carteira e às metas da época. Valores negativos indicam aumento. A comparação mede alocação e não estima rentabilidade.</p>
          </> : <p>Sem compras com histórico suficiente para comparar o efeito na carteira.</p>}
        </div>}
    </details>}
    {planning && <details>
      <summary className={summaryStyle}>Simulação dos próximos seis aportes mensais</summary>
      {!planning.pace.monthlyAmount ? <p className="pb-4">Foram encontrados {planning.pace.activeMonths} meses com compras entre os últimos seis meses completos. A estimativa requer pelo menos três.</p>
        : !outlook?.months.length ? <p className="pb-4">Faltam dados da distribuição para simular os próximos aportes.</p>
          : <div className="space-y-3 pb-4">
            <p>Aporte mensal estimado em <strong>{money(planning.pace.monthlyAmount)}</strong> pela mediana dos {planning.pace.activeMonths} meses com compras nos últimos seis meses completos.</p>
            <p>Desvio após o aporte atual <strong>{points(outlook.initialDeviation)}</strong></p>
            <div className="overflow-x-auto">
              <table className="w-full text-left text-xs tabular-nums">
                <thead><tr className="text-slate-500"><th className="py-2 pr-3">Mês</th><th>Orçamento por classe</th><th className="text-right">Desvio</th></tr></thead>
                <tbody>{outlook.months.map(row => <tr key={row.month} className="border-t border-slate-100">
                  <td className="whitespace-nowrap py-3 pr-3 font-semibold">{month(row.month)}</td>
                  <td className="py-2 pr-3 leading-5">{row.classes.map(c => classes[c.assetClass] + ' ' + money(c.amount)).join(' · ')}
                    {row.unallocated > 0 && <div>Saldo {money(row.unallocated)}</div>}</td>
                  <td className="whitespace-nowrap text-right">{points(row.deviation)}</td>
                </tr>)}</tbody>
              </table>
            </div>
            <p className="text-xs text-slate-500">Simulação por classe com preços, metas e bloqueios constantes. Compras anteriores podem incluir reinvestimentos. Os valores futuros não consideram arredondamento de lotes nem variações de mercado.</p>
          </div>}
    </details>}
  </div>
}
