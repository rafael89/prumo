export function ContributionContext({ paragraphs }: { paragraphs: readonly string[] }) {
  return <div className="max-w-[78ch] space-y-4 text-[15px] leading-[1.75] text-slate-800 sm:text-base sm:leading-7">
    {paragraphs.map(text => <p key={text} className="whitespace-pre-line wrap-anywhere">{text}</p>)}
  </div>
}
