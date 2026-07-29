import { useState, useEffect, useCallback, useMemo } from 'react'
import { useTranslation } from 'react-i18next'
import { printJobsApi } from '@/api/printJobs'
import { printersApi } from '@/api/printers'
import { spoolsApi } from '@/api/spools'
import { SpoolIcon } from '@/components/icons'
import NotificationBell from '@/components/NotificationBell'
import SpoolDetailDrawer from '@/components/SpoolDetailDrawer'
import type { PrintJobFilamentResponse, PrintJobResponse } from '@/types/printJob'
import type { PrinterResponse, TraySpoolSummary } from '@/types/printer'
import type { SpoolResponse } from '@/types/spool'
import styles from './PrintHistoryPage.module.css'

type FilterKey = 'all' | 'done' | 'printing' | 'failed'

const FILTERS: { key: FilterKey; labelKey: string }[] = [
  { key: 'all',      labelKey: 'printHistory.filterAll' },
  { key: 'done',     labelKey: 'printHistory.filterCompleted' },
  { key: 'printing', labelKey: 'printHistory.filterInProgress' },
  { key: 'failed',   labelKey: 'printHistory.filterFailed' },
]

type UsageRow = {
  key: string
  spoolId: string | null
  colorHex: string | null
  colorName: string
  material: string | null
  slotIndex: number | null
  grams: number
}

function statusToFilter(status: string): FilterKey {
  if (status === 'finished') return 'done'
  if (status === 'running' || status === 'paused') return 'printing'
  return 'failed'
}

function statusLabel(job: PrintJobResponse, t: (k: string) => string): string {
  switch (job.status) {
    case 'finished':  return t('printHistory.statusCompleted')
    case 'failed':    return t('printHistory.statusFailed')
    case 'cancelled': return t('printHistory.statusCancelled')
    case 'running':   return t('printHistory.statusPrinting')
    case 'paused':    return t('printHistory.statusPaused')
    default:          return t('printHistory.statusUnknown')
  }
}

function formatMinutes(totalMinutes: number): string {
  const mins = Math.max(0, Math.round(totalMinutes))
  if (mins < 60) return `${mins}m`
  const h = Math.floor(mins / 60)
  const m = mins % 60
  return m > 0 ? `${h}h ${m}m` : `${h}h`
}

function formatElapsed(startedAt: string, finishedAt: string): string {
  const ms = new Date(finishedAt).getTime() - new Date(startedAt).getTime()
  return formatMinutes(ms / 60_000)
}

/** Actual elapsed when the job has ended; ~ETA only while still printing. */
function jobDurationDisplay(job: PrintJobResponse): { text: string; planned: boolean } {
  if (job.status === 'failed' || job.status === 'cancelled' || job.status === 'finished') {
    if (job.finishedAt)
      return { text: formatElapsed(job.startedAt, job.finishedAt), planned: false }
    return { text: '—', planned: false }
  }
  if (job.finishedAt) {
    return { text: formatElapsed(job.startedAt, job.finishedAt), planned: false }
  }
  if (job.estimatedFinishTime != null && job.estimatedFinishTime > 0) {
    return { text: `~${formatMinutes(job.estimatedFinishTime)}`, planned: true }
  }
  return { text: '—', planned: false }
}

function formatDate(iso: string, t: (k: string) => string, locale: string): string {
  const d = new Date(iso)
  const now = new Date()
  const todayStart = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime()
  const dayStart = new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime()
  const diffDays = Math.round((todayStart - dayStart) / 86_400_000)
  const time = d.toLocaleTimeString(locale, { hour: '2-digit', minute: '2-digit', hour12: false })

  if (diffDays <= 0) return `${t('common.today')}, ${time}`
  if (diffDays === 1) return `${t('common.yesterday')}, ${time}`
  if (diffDays <= 6) {
    const dayName = d.toLocaleDateString(locale, { weekday: 'short' })
    return `${dayName} ${time}`
  }
  return d.toLocaleDateString(locale, { day: 'numeric', month: 'short', year: 'numeric' })
}

function filamentGramsSum(job: PrintJobResponse): number {
  return (job.filaments ?? []).reduce((sum, f) => sum + (f.gramsUsed || 0), 0)
}

function jobTraySlots(job: PrintJobResponse): { slotIndex: number; active: boolean; weight: number | null }[] {
  return [
    { slotIndex: 0, active: job.tray1Active, weight: job.tray1Weight },
    { slotIndex: 1, active: job.tray2Active, weight: job.tray2Weight },
    { slotIndex: 2, active: job.tray3Active, weight: job.tray3Weight },
    { slotIndex: 3, active: job.tray4Active, weight: job.tray4Weight },
    { slotIndex: 254, active: job.extraActive, weight: job.extraWeight },
  ]
}

function traySlotLabel(
  t: (key: string, opts?: Record<string, unknown>) => string,
  slotIndex: number | null,
): string | null {
  if (slotIndex == null) return null
  if (slotIndex === 254) return t('printHistory.trayExtra')
  if (slotIndex >= 0 && slotIndex <= 3) return t('printHistory.trayN', { n: slotIndex + 1 })
  return null
}

function trayWeightSum(job: PrintJobResponse): number {
  return jobTraySlots(job).reduce((sum, t) => sum + (t.weight && t.weight > 0 ? t.weight : 0), 0)
}

function isInProgress(job: PrintJobResponse): boolean {
  return job.status === 'running' || job.status === 'paused'
}

/** Grams labels come only from PrintJobs / PrintJobFilaments API fields (DB). */
function jobDisplayGrams(job: PrintJobResponse): { grams: number; planned: boolean } {
  const filamentSum = filamentGramsSum(job)
  const traySum = trayWeightSum(job)

  // Failed/cancelled: show cloud/plan tray weights still stored on the job (not deducted).
  if (job.status === 'failed' || job.status === 'cancelled') {
    const grams = job.gramsUsed > 0
      ? job.gramsUsed
      : (traySum > 0 ? traySum : (filamentSum > 0 ? filamentSum : (job.estimatedGrams ?? 0)))
    return { grams, planned: job.gramsUsed <= 0 && grams > 0 }
  }

  if (!isInProgress(job)) {
    const grams = job.gramsUsed > 0 ? job.gramsUsed : (traySum > 0 ? traySum : filamentSum)
    return { grams, planned: false }
  }

  if (job.estimatedGrams != null && job.estimatedGrams > 0)
    return { grams: job.estimatedGrams, planned: true }
  if (traySum > 0)
    return { grams: traySum, planned: true }
  if (filamentSum > 0)
    return { grams: filamentSum, planned: true }
  if (job.gramsUsed > 0)
    return { grams: job.gramsUsed, planned: false }
  return { grams: 0, planned: true }
}

function printerTraySpool(printer: PrinterResponse | undefined, slotIndex: number): TraySpoolSummary | null {
  if (!printer) return null
  switch (slotIndex) {
    case 0: return printer.tray1Spool
    case 1: return printer.tray2Spool
    case 2: return printer.tray3Spool
    case 3: return printer.tray4Spool
    case 254: return printer.extraSpool
    default: return null
  }
}

/**
 * Tray chips from PrintJob Tray*Active (+ filament snapshots).
 * Spool icon/color: PrintJobFilament first, else Printers.TrayNSpoolId for that active slot only.
 * Do not invent trays from all currently assigned/occupied printer trays (except brief heat-up
 * while a print is still running and Active flags are not in the DB yet).
 */
function buildUsageRows(
  job: PrintJobResponse,
  printer?: PrinterResponse,
): UsageRow[] {
  let activeTrays = jobTraySlots(job).filter(t => t.active)

  // Running only: if Active not written yet, show occupied assigned trays as a temporary hint.
  // Failed/finished never use this — icons must come from job Tray*Active / filaments in DB.
  if (activeTrays.length === 0 && isInProgress(job) && printer) {
    const provisional = [0, 1, 2, 3]
      .map(slotIndex => ({ slotIndex, spool: printerTraySpool(printer, slotIndex) }))
      .filter(({ spool, slotIndex }) => {
        if (!spool) return false
        const occupied = slotIndex === 0 ? printer.tray1Occupied
          : slotIndex === 1 ? printer.tray2Occupied
          : slotIndex === 2 ? printer.tray3Occupied
          : printer.tray4Occupied
        return occupied
      })
      .map(({ slotIndex }) => ({
        slotIndex,
        active: true,
        weight: null as number | null,
      }))
    if (provisional.length > 0)
      activeTrays = provisional
  }

  if (activeTrays.length > 0) {
    const activeSet = new Set(activeTrays.map(t => t.slotIndex))
    const segs = (job.filaments ?? []).filter(f => activeSet.has(f.slotIndex))
    const hasMultiSeg = segs.length > activeTrays.length
      || [...activeSet].some(s => segs.filter(f => f.slotIndex === s).length > 1)

    // Mid-print runout: multiple real spools on one tray — one History row per filament segment.
    if (hasMultiSeg && segs.length > 0) {
      return segs
        .slice()
        .sort((a, b) => a.slotIndex - b.slotIndex || b.gramsUsed - a.gramsUsed)
        .map((f: PrintJobFilamentResponse) => {
          const traySpool = printerTraySpool(printer, f.slotIndex)
          return {
            key: f.id,
            spoolId: f.spoolId ?? traySpool?.id ?? null,
            colorHex: f.colorHex ?? traySpool?.colorHex ?? null,
            colorName: f.colorName ?? traySpool?.colorName ?? '—',
            material: f.material
              ?? (traySpool ? [traySpool.brand, traySpool.material].filter(Boolean).join(' · ') || null : null),
            slotIndex: f.slotIndex,
            grams: f.gramsUsed,
          }
        })
    }

    const bySlot = new Map(segs.map(f => [f.slotIndex, f]))
    const single = activeTrays.length === 1
    return activeTrays.map(t => {
      const f = bySlot.get(t.slotIndex)
      // Color from job filament snapshot, else the spool linked on that printer tray column.
      const traySpool = printerTraySpool(printer, t.slotIndex)
      return {
        key: `${job.id}-t${t.slotIndex}`,
        spoolId: f?.spoolId ?? traySpool?.id ?? (single ? job.spoolId : null),
        colorHex: f?.colorHex ?? traySpool?.colorHex ?? (single ? job.spoolColorHex : null),
        colorName: f?.colorName
          ?? traySpool?.colorName
          ?? (single ? (job.spoolColorName ?? '—') : '—'),
        material: f?.material
          ?? (traySpool ? [traySpool.brand, traySpool.material].filter(Boolean).join(' · ') || null : null)
          ?? (single ? ([job.spoolBrand, job.spoolMaterial].filter(Boolean).join(' · ') || null) : null),
        slotIndex: t.slotIndex,
        grams: t.weight ?? f?.gramsUsed ?? 0,
      }
    })
  }

  const filaments = job.filaments ?? []
  if (filaments.length > 0) {
    return filaments
      .slice()
      .sort((a, b) => a.slotIndex - b.slotIndex)
      .map((f: PrintJobFilamentResponse) => {
        const traySpool = printerTraySpool(printer, f.slotIndex)
        return {
          key: f.id,
          spoolId: f.spoolId ?? traySpool?.id ?? null,
          colorHex: f.colorHex ?? traySpool?.colorHex ?? null,
          colorName: f.colorName ?? traySpool?.colorName ?? '—',
          material: f.material
            ?? (traySpool ? [traySpool.brand, traySpool.material].filter(Boolean).join(' · ') || null : null),
          slotIndex: f.slotIndex >= 0 || f.slotIndex === 254 ? f.slotIndex : null,
          grams: f.gramsUsed,
        }
      })
  }

  const { grams } = jobDisplayGrams(job)
  if (!job.spoolId && grams <= 0) return []

  return [{
    key: job.id,
    spoolId: job.spoolId,
    colorHex: job.spoolColorHex,
    colorName: job.spoolColorName ?? '—',
    material: [job.spoolBrand, job.spoolMaterial].filter(Boolean).join(' · ') || null,
    slotIndex: null,
    grams,
  }]
}

function formatGrams(grams: number, planned: boolean): string {
  if (grams <= 0) return '—'
  const value = grams.toFixed(2)
  return planned ? `~${value}g` : `${value}g`
}

export default function PrintHistoryPage() {
  const { t, i18n } = useTranslation()
  const [jobs, setJobs] = useState<PrintJobResponse[]>([])
  const [loading, setLoading] = useState(true)
  const [activeFilter, setActiveFilter] = useState<FilterKey>('all')
  const [searchQuery, setSearchQuery] = useState('')
  const [selectedSpool, setSelectedSpool] = useState<SpoolResponse | null>(null)
  const [printers, setPrinters] = useState<PrinterResponse[]>([])

  const loadJobs = useCallback(async (silent = false) => {
    if (!silent) setLoading(true)
    try {
      const res = await printJobsApi.getAll({ limit: 100, sortBy: 'startedAt_desc' })
      setJobs(res.jobs)
    } catch {
      /* keep previous */
    } finally {
      if (!silent) setLoading(false)
    }
  }, [])

  useEffect(() => {
    // eslint-disable-next-line react-hooks/set-state-in-effect -- initial page fetch
    void loadJobs()
  }, [loadJobs])

  useEffect(() => {
    printersApi.getAll().then(setPrinters).catch(() => {})
  }, [])

  const openSpoolDrawer = useCallback(async (spoolId: string) => {
    try {
      const spool = await spoolsApi.getById(spoolId)
      setSelectedSpool(spool)
    } catch {
      /* ignore */
    }
  }, [])

  // Poll while printing, and while a finished job still awaits filament deduction.
  const needsPoll = useMemo(() => {
    return jobs.some(j =>
      isInProgress(j) || (j.status === 'finished' && !j.filamentDeducted))
  }, [jobs])

  useEffect(() => {
    if (!needsPoll) return
    const id = window.setInterval(() => { void loadJobs(true) }, 8_000)
    return () => window.clearInterval(id)
  }, [needsPoll, loadJobs])

  const filtered = useMemo(() => {
    return jobs.filter(j => {
      if (activeFilter !== 'all' && statusToFilter(j.status) !== activeFilter) return false
      if (searchQuery) {
        const trayText = (j.filaments ?? [])
          .map(f => `tray ${f.slotIndex + 1} ${f.colorName ?? ''} ${f.material ?? ''}`)
          .join(' ')
        const hay = [
          j.printFileName, j.printerName, j.spoolBrand, j.spoolColorName, j.spoolMaterial, trayText,
        ].filter(Boolean).join(' ').toLowerCase()
        if (!hay.includes(searchQuery.toLowerCase())) return false
      }
      return true
    })
  }, [jobs, activeFilter, searchQuery])

  const handleSearchChange = useCallback((e: React.ChangeEvent<HTMLInputElement>) => {
    setSearchQuery(e.target.value)
  }, [])

  return (
    <div className={`${styles.page} page`}>
      <header className={styles.topbar}>
        <div className={styles.topbarH}>
          <h1>{t('printHistory.title')}</h1>
          <div className={styles.sub}>{t('printHistory.subtitle')}</div>
        </div>
        <label className={styles.search}>
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2">
            <circle cx="11" cy="11" r="7" />
            <path d="m20 20-3-3" />
          </svg>
          <input
            placeholder={t('printHistory.searchPlaceholder')}
            value={searchQuery}
            onChange={handleSearchChange}
          />
          <span className={styles.k}>⌘K</span>
        </label>
        <NotificationBell variant="bordered" />
      </header>

      <section className={styles.invbar}>
        <div className={styles.chips}>
          {FILTERS.map(f => (
            <button
              key={f.key}
              className={`${styles.chip}${activeFilter === f.key ? ` ${styles.chipOn}` : ''}`}
              onClick={() => setActiveFilter(f.key)}
            >
              {t(f.labelKey)}
            </button>
          ))}
        </div>
      </section>

      <section className={styles.panel}>
        <div className={styles.ph}>
          <h2>{t('printHistory.jobsSectionTitle')}</h2>
          <span className={styles.phMeta}>
            {filtered.length} {filtered.length === 1 ? t('printHistory.job') : t('printHistory.jobs')}
          </span>
        </div>

        {loading ? (
          <div className={styles.loading}>{t('common.loading')}</div>
        ) : (
          <div className={styles.jtablewrap}>
            <table className={styles.jtable}>
              <thead>
                <tr>
                  <th>{t('printHistory.colPart')}</th>
                  <th>{t('printHistory.colPrinter')}</th>
                  <th>{t('printHistory.colTray')}</th>
                  <th>{t('printHistory.colGrams')}</th>
                  <th>{t('printHistory.colDuration')}</th>
                  <th>{t('printHistory.colDate')}</th>
                  <th>{t('printHistory.colStatus')}</th>
                </tr>
              </thead>
              <tbody>
                {filtered.length === 0 ? (
                  <tr>
                    <td colSpan={7}>
                      <div className={styles.emptyNote}>{t('printHistory.emptyFilter')}</div>
                    </td>
                  </tr>
                ) : (
                  filtered.map(job => {
                    const st = job.status === 'finished' ? 'done'
                      : job.status === 'failed' || job.status === 'cancelled' ? 'failed'
                      : 'printing'
                    const statusClass = st === 'done' ? styles.jstatusDone
                      : st === 'failed' ? styles.jstatusFailed
                      : styles.jstatusPrinting
                    const { grams: totalGrams, planned } = jobDisplayGrams(job)
                    const printer = printers.find(p => p.id === job.printerId)
                    const usageRows = buildUsageRows(job, printer)

                    return (
                      <tr key={job.id} className={styles.jrow}>
                        <td>
                          <div className={styles.jpart}>{job.printFileName ?? '—'}</div>
                          {(job.taskId || job.id) && (
                            <div className={styles.jid} title={job.taskId ? `Task ${job.taskId}` : job.id}>
                              {job.taskId ? `#${job.taskId}` : job.id.slice(0, 8)}
                            </div>
                          )}
                        </td>
                        <td className={styles.jprinter}>{job.printerName ?? '—'}</td>
                        <td>
                          {usageRows.length === 0 ? (
                            <span className={styles.muted}>—</span>
                          ) : (
                            <div className={styles.trayRow} title={usageRows.map(r => {
                              const tn = traySlotLabel(t, r.slotIndex) ?? ''
                              return [tn, r.colorName, r.material].filter(Boolean).join(' ')
                            }).join(' · ')}>
                              {usageRows.map(row => {
                                const trayLabel = traySlotLabel(t, row.slotIndex)
                                const tip = [trayLabel, row.colorName, row.material].filter(Boolean).join(' · ')
                                const content = (
                                  <>
                                    {trayLabel
                                      ? <span className={styles.trayLabel}>{trayLabel}</span>
                                      : <span className={styles.trayLabel}>—</span>}
                                    <SpoolIcon color={row.colorHex ?? '#888'} size={18} />
                                  </>
                                )
                                return row.spoolId ? (
                                  <button
                                    key={row.key}
                                    type="button"
                                    className={styles.trayChip}
                                    title={tip}
                                    onClick={() => { void openSpoolDrawer(row.spoolId!) }}
                                  >
                                    {content}
                                  </button>
                                ) : (
                                  <div key={row.key} className={styles.trayChip} title={tip}>
                                    {content}
                                  </div>
                                )
                              })}
                            </div>
                          )}
                        </td>
                        <td className={styles.jnum}>
                          {usageRows.some(r => r.slotIndex != null) ? (
                            <div className={styles.gramsRow}>
                              {usageRows.map(row => (
                                <span
                                  key={row.key}
                                  className={planned && row.grams > 0 ? styles.plannedGrams : undefined}
                                >
                                  {row.slotIndex != null && (
                                    <span className={styles.gramsTrayLabel}>
                                      {traySlotLabel(t, row.slotIndex)}
                                    </span>
                                  )}
                                  {' '}
                                  {formatGrams(row.grams, planned)}
                                </span>
                              ))}
                            </div>
                          ) : (
                            <span className={planned && totalGrams > 0 ? styles.plannedGrams : undefined}>
                              {formatGrams(totalGrams, planned)}
                            </span>
                          )}
                        </td>
                        <td className={styles.jnum}>
                          {(() => {
                            const dur = jobDurationDisplay(job)
                            return (
                              <span className={dur.planned ? styles.plannedGrams : undefined}>
                                {dur.text}
                              </span>
                            )
                          })()}
                        </td>
                        <td className={`${styles.jnum} ${styles.muted}`}>
                          {formatDate(job.finishedAt ?? job.startedAt, t, i18n.language)}
                        </td>
                        <td>
                          <span className={`${styles.jstatus} ${statusClass}`}>
                            <i />
                            {statusLabel(job, t)}
                          </span>
                        </td>
                      </tr>
                    )
                  })
                )}
              </tbody>
            </table>
          </div>
        )}
      </section>

      {selectedSpool && (
        <SpoolDetailDrawer
          spool={selectedSpool}
          printers={printers}
          onClose={() => setSelectedSpool(null)}
          onUpdated={updated => setSelectedSpool(updated)}
          onDeleted={() => setSelectedSpool(null)}
        />
      )}
    </div>
  )
}
