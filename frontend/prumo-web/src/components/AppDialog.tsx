import { useEffect, useLayoutEffect, useRef, useState, type FormEvent } from 'react'
import { FontAwesomeIcon } from '@fortawesome/react-fontawesome'
import { faTriangleExclamation, faXmark } from '@fortawesome/free-solid-svg-icons'
import { maskDecimalInput } from '../utils/decimalInput'

export type AppDialogField = { name: string; label: string; defaultValue?: string; placeholder?: string; inputMode?: 'decimal' | 'numeric' | 'text'; decimalPlaces?: 2; readOnly?: boolean; getValue?: (values: Record<string, string>) => string }
const maskFieldValue = (value: string, fixed = false) => value.trimStart().startsWith('-') ? value : maskDecimalInput(value, fixed)

type AppDialogProps = { title: string; description?: string; fields?: AppDialogField[]; confirmLabel: string; cancelLabel?: string; tone?: 'danger' | 'primary'; onConfirm: (values: Record<string, string>) => string | void; onCancel?: () => void; onClose: () => void; confirmError?: string; confirmPending?: boolean }

export function AppDialog({ title, description, fields = [], confirmLabel, cancelLabel = 'Cancelar', tone = 'primary', onConfirm, onCancel, onClose, confirmError, confirmPending }: AppDialogProps) {
  const [values, setValues] = useState<Record<string, string>>(() => Object.fromEntries(fields.map(field => [field.name, field.defaultValue ?? ''])))
  const [error, setError] = useState<string | null>(null)
  const formRef = useRef<HTMLFormElement>(null)
  const cancelRef = useRef<HTMLButtonElement>(null)
  useLayoutEffect(() => {
    const previousFocus = document.activeElement
    const previousOverflow = document.body.style.overflow
    document.body.style.overflow = 'hidden'
    const form = formRef.current
    const initialFocus = form?.querySelector<HTMLElement>('input:not([readonly])') ?? cancelRef.current
    initialFocus?.focus({ preventScroll: true })
    return () => {
      document.body.style.overflow = previousOverflow
      if (previousFocus instanceof HTMLElement && previousFocus.isConnected) previousFocus.focus({ preventScroll: true })
    }
  }, [])
  useEffect(() => {
    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') onClose()
      if (event.key !== 'Tab') return
      const form = formRef.current
      const controls = form?.querySelectorAll<HTMLElement>('button:not([disabled]), input:not([disabled])')
      if (!form || !controls?.length) return
      const first = controls[0]
      const last = controls[controls.length - 1]
      const outside = !form.contains(document.activeElement)
      if (event.shiftKey && (outside || document.activeElement === first)) {
        event.preventDefault()
        last.focus()
      } else if (!event.shiftKey && (outside || document.activeElement === last)) {
        event.preventDefault()
        first.focus()
      }
    }
    document.addEventListener('keydown', handleKeyDown)
    return () => document.removeEventListener('keydown', handleKeyDown)
  }, [onClose])
  const submit = (event: FormEvent) => {
    event.preventDefault()
    if (confirmPending) return
    setError(onConfirm(values) ?? null)
  }
  return <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-950/50 p-4" role="dialog" aria-modal="true" aria-labelledby="app-dialog-title" onMouseDown={event => { if (event.target === event.currentTarget) onClose() }}>
    <form ref={formRef} onSubmit={submit} onChange={() => setError(null)} className="max-h-full w-full max-w-md overflow-y-auto overscroll-contain rounded-3xl bg-white p-6 shadow-2xl">
      <div className="flex items-start gap-4"><span className={`flex h-10 w-10 shrink-0 items-center justify-center rounded-xl ${tone === 'danger' ? 'bg-rose-100 text-rose-700' : 'bg-amber-100 text-amber-700'}`}><FontAwesomeIcon icon={faTriangleExclamation} /></span><div className="min-w-0 flex-1"><h2 id="app-dialog-title" className="text-lg font-semibold text-slate-950">{title}</h2>{description && <p className="mt-2 text-sm leading-6 text-slate-600">{description}</p>}</div><button type="button" aria-label="Fechar" onClick={onClose} className="rounded-full p-2 text-slate-400 hover:bg-slate-100 hover:text-slate-700"><FontAwesomeIcon icon={faXmark} /></button></div>
      {fields.length > 0 && <div className="mt-5 space-y-4">{fields.map(field => <label key={field.name} className="block text-sm font-medium text-slate-700">{field.label}<input readOnly={field.readOnly} inputMode={field.inputMode} value={field.getValue ? field.getValue(values) : values[field.name] ?? ''} onChange={event => setValues(current => ({ ...current, [field.name]: field.decimalPlaces ? maskFieldValue(event.target.value) : event.target.value }))} onBlur={event => { if (field.decimalPlaces) setValues(current => ({ ...current, [field.name]: maskFieldValue(event.target.value, true) })) }} placeholder={field.placeholder} className={`mt-2 w-full rounded-xl border border-slate-300 px-4 py-3 outline-none ${field.readOnly ? 'cursor-default bg-slate-100 text-slate-600' : 'bg-stone-50 focus:border-amber-500 focus:bg-white'}`} /></label>)}</div>}
      {(error || confirmError) && <p role="alert" className="mt-2 text-sm text-rose-700">{error || confirmError}</p>}
      <div className="mt-6 flex justify-end gap-3"><button ref={cancelRef} type="button" onClick={onCancel ?? onClose} className="rounded-xl border border-slate-300 px-4 py-2.5 text-sm font-semibold text-slate-700 hover:bg-slate-50">{cancelLabel}</button><button type="submit" aria-disabled={confirmPending || undefined} className={`rounded-xl px-4 py-2.5 text-sm font-semibold text-white aria-disabled:opacity-50 ${tone === 'danger' ? 'bg-rose-700 hover:bg-rose-800' : 'bg-slate-900 hover:bg-amber-700'}`}>{confirmLabel}</button></div>
    </form>
  </div>
}
