const sentences = new Intl.Segmenter('pt-BR', { granularity: 'sentence' })

export function ContributionContext({ paragraphs }: { paragraphs: readonly string[] }) {
  const blocks = paragraphs.flatMap(text => text.split(/\r?\n[ \t]*\r?\n/)).map(block => {
    const text = block.trim()
    const heading = /^##[ \t]+([^\r\n]+)(?:\r?\n|$)/.exec(text)
    return { title: heading?.[1], body: heading ? text.slice(heading[0].length).trim() : text }
  })
  const first = blocks.findIndex(block => block.body)
  if (first < 0) return null
  const { body } = blocks[first]
  const summary = Array.from(sentences.segment(body)).slice(0, 2).map(part => part.segment).join('')
  const rest = blocks.slice(first + 1)
  if (summary.length < body.length) rest.unshift({ title: undefined, body: body.slice(summary.length) })

  return <div className="max-w-[78ch] space-y-3 text-sm leading-6 text-slate-800 wrap-anywhere">
    {blocks.slice(0, first + 1).map(({ title }, index) => title && <h3 key={index} className="font-semibold text-slate-900">{title}</h3>)}
    <p className="whitespace-pre-line">{summary.trim()}</p>
    {rest.length > 0 && <details className="space-y-3">
      <summary className="cursor-pointer font-semibold text-slate-700">Ver análise completa</summary>
      {rest.map(({ title, body }, index) => <div key={index}>
        {title && <h3 className="font-semibold text-slate-900">{title}</h3>}
        {body && <p className="whitespace-pre-line">{body}</p>}
      </div>
      )}
    </details>}
  </div>
}
