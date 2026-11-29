export const importanceLabels: Record<string, string> = {
  Critical: 'Crítico',
  Relevant: 'Relevante',
  Informative: 'Informativo',
  NoAction: 'Sem ação',
}

export function analysisTone(importance: string) {
  if (importance === 'Critical') return 'level-critical'
  if (importance === 'Relevant') return 'level-medium'
  if (importance === 'Informative') return 'level-informative'
  return 'level-low'
}

export function newsPreview(summary: string) {
  const text = summary.replace(/\s+/g, ' ').trim()
  if (text.length <= 160) return text

  const excerpt = text.slice(0, 159)
  const lastSpace = excerpt.lastIndexOf(' ')
  return `${(lastSpace > 0 ? excerpt.slice(0, lastSpace) : excerpt).replace(/[,;:]+$/, '')}…`
}
