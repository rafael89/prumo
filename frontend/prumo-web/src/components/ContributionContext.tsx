export function ContributionContext({ paragraphs }: { paragraphs: readonly string[] }) {
  return <div className="max-w-[78ch] space-y-4 text-[15px] leading-[1.75] text-slate-800 sm:text-base sm:leading-7">
    {paragraphs.flatMap(text => text.split(/\r?\n[ \t]*\r?\n/)).map((block, index) => {
      const text = block.trim()
      if (!text) return null
      const heading = /^##[ \t]+([^\r\n]+)(?:\r?\n|$)/.exec(text)
      const body = heading ? text.slice(heading[0].length).trim() : text
      return <div key={index} className="wrap-anywhere">
        {heading && <h3 className="font-semibold text-slate-900">{heading[1]}</h3>}
        {body && <p className="whitespace-pre-line">{body}</p>}
      </div>
    })}
  </div>
}
