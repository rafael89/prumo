const terms: Record<string, string> = {
  classDeviationGain: 'redução do desvio em relação às metas',
  'Real Estate': 'imóveis',
  Utilities: 'serviços públicos',
  Financials: 'serviços financeiros',
  Energy: 'energia',
  Industrials: 'indústria',
  'Consumer Staples': 'consumo essencial',
  'Consumer Discretionary': 'consumo não essencial',
  'Information Technology': 'tecnologia da informação',
  'Health Care': 'saúde',
  Materials: 'materiais básicos',
  'Communication Services': 'comunicações',
  portfolio: 'carteira',
  valuation: 'avaliação de preço',
  target: 'meta',
  build: 'formação de posição',
  underweight: 'peso abaixo da meta',
  overweight: 'peso acima da meta',
  assessments: 'avaliações de impacto',
}

export function translateContributionContext(text: string): string {
  return Object.entries(terms).reduce((value, [term, label]) =>
    value.replace(new RegExp(`\\b${term}\\b`, 'gi'), label), text
      .replace(/\bdo target\b/gi, 'da meta')
      .replace(/\bao target\b/gi, 'à meta')
      .replace(/\bum target\b/gi, 'uma meta')).trim()
}

export function contributionContext(reasons: readonly string[], considerations: readonly string[] = []) {
  // Keep the author's paragraphs and financial figures intact, including legacy explanations.
  const paragraphs = [...new Set(reasons.map(text => text.trim()).filter(Boolean))]
  const review = [...new Set(considerations.map(text => text.trim()).filter(text =>
    text && !paragraphs.some(paragraph => paragraph.includes(text))))]
  return { paragraphs, review }
}
