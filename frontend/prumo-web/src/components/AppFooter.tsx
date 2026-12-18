import { useQuery } from '@tanstack/react-query'
import { type buildIdentity, fetchLatestStableTag, isNewerVersion } from '../utils/appVersion'

const copyrightYear = new Date().getFullYear()
const { version: installedVersion, edgeCommit, checkUpdates }: ReturnType<typeof buildIdentity> = import.meta.env.VITE_APP_BUILD
const versionLabel = installedVersion === 'dev' ? 'desenvolvimento' : `v${installedVersion}`
const checkInterval = 60 * 60 * 1000

export function AppFooter() {
  const { data: latestTag } = useQuery({
    queryKey: ['latest-stable-tag'],
    queryFn: ({ signal }) => fetchLatestStableTag(signal),
    staleTime: checkInterval,
    refetchInterval: checkInterval,
    retry: false,
    enabled: checkUpdates,
  })
  const updateAvailable = checkUpdates && latestTag && isNewerVersion(latestTag, installedVersion)

  return <footer className="app-footer mt-auto min-w-0 border-t border-slate-200 bg-white/70 px-3 py-4 sm:px-6">
    <div className="mx-auto flex min-h-6 max-w-6xl flex-wrap items-center gap-1.5 text-[11px] text-[#667b99] sm:gap-3 sm:text-sm">
      <div className="flex flex-wrap items-center gap-1.5 sm:gap-3">
        <p>© {copyrightYear} <a href="https://rafaelrabello.com.br" target="_blank" rel="noopener noreferrer" className="text-[#a6b8d0] transition hover:text-[#c8d4e3]">rafaelrabello.com.br</a></p>
        <span className="inline-flex items-center gap-1.5 sm:gap-3"><span aria-hidden="true">·</span><span className="text-[#a6b8d0]">{versionLabel}</span></span>
        {edgeCommit && <span title={`Commit ${edgeCommit}`} className="font-semibold text-violet-400">Edge</span>}
      </div>
      {updateAvailable && <span className="order-last inline-flex basis-full items-center gap-3 sm:order-none sm:basis-auto">
        <span aria-hidden="true" className="hidden sm:inline">·</span>
        <a href={`https://github.com/rafael89/prumo/releases/tag/${encodeURIComponent(latestTag)}`} target="_blank" rel="noopener noreferrer" className="wrap-anywhere font-semibold text-[#ffab00] transition hover:text-[#ffc247]">Atualização disponível: v{latestTag.replace(/^v/, '')}</a>
      </span>}
      <a href="https://github.com/rafael89/prumo" target="_blank" rel="noopener noreferrer" className="ml-auto text-[#a6b8d0] transition hover:text-[#c8d4e3]">GitHub</a>
    </div>
  </footer>
}
