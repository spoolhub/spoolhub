import { useState, useEffect, type MouseEvent } from 'react'
import { Link } from 'react-router-dom'
import { useTranslation } from 'react-i18next'
import { printersApi } from '@/api/printers'
import { printJobsApi } from '@/api/printJobs'
import { getPrinterImage } from '@/utils/printerImages'
import { getPrinterStatusClass, getPrinterStatusLabel } from '@/utils/printerStatus'
import { countLoadedAmsTrays, isExtraTrayClickable, isExtraTrayEmptyMqtt, isExtraTrayLoaded, isExtraTrayPendingLoad, isTrayClickable, isTrayEmptyMqtt, isTrayLoaded, isTrayPendingLoad } from '@/utils/printerAms'
import { SpoolIcon } from '@/components/icons'
import { BrandLogo } from '@/components/BrandCard'
import SelectSpoolPanel from '@/components/SelectSpoolPanel'
import AmsConflictModal from '@/components/AmsConflictModal/AmsConflictModal'
import { getSlotOccupant } from '@/utils/slotOccupant'
import type { PrinterResponse, PrinterStatus, TraySpoolSummary } from '@/types/printer'
import type { SpoolResponse } from '@/types/spool'
import type { PrintJobResponse } from '@/types/printJob'
import styles from './PrinterDrawer.module.css'

const PLUS = (
  <svg viewBox="0 0 24 24" width="10" height="10" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round"><path d="M12 5v14M5 12h14"/></svg>
)
const NOZZLE_ICON = (
  <svg viewBox="0 0 24 24" fill="currentColor">
    <path d="M7,2H17V7H19V13H16.5L13,17H11L7.5,13H5V7H7V2M10,22H2V20H10A1,1 0 0,0 11,19V18H13V19A3,3 0 0,1 10,22M7,9V11H8.5L12,15L15.5,11H17V9H15V4H9V9H7Z"/>
  </svg>
)
const BED_ICON = (
  <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round">
    <rect x="3" y="11" width="18" height="4" rx="1"/>
    <path d="M6 8c.5-1 1.5-1 2 0s1.5 1 2 0M14 8c.5-1 1.5-1 2 0s1.5 1 2 0"/>
    <path d="M4.5 18.5h15"/>
  </svg>
)

function jobDate(iso: string) {
  const d = new Date(iso)
  const now = new Date()
  const isToday = d.toDateString() === now.toDateString()
  const time = d.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit', hour12: false })
  return isToday ? `Today, ${time}` : d.toLocaleDateString('en-US', { month: 'short', day: 'numeric' })
}

function formatJobMinutes(totalMinutes: number): string {
  const mins = Math.max(0, Math.round(totalMinutes))
  if (mins < 60) return `${mins}m`
  const h = Math.floor(mins / 60)
  const m = mins % 60
  return m > 0 ? `${h}h ${m}m` : `${h}h`
}

function jobDuration(job: PrintJobResponse) {
  if (job.status === 'failed' || job.status === 'cancelled' || job.status === 'finished') {
    if (!job.finishedAt) return '—'
    const ms = new Date(job.finishedAt).getTime() - new Date(job.startedAt).getTime()
    return formatJobMinutes(ms / 60_000)
  }
  if (job.finishedAt) {
    const ms = new Date(job.finishedAt).getTime() - new Date(job.startedAt).getTime()
    return formatJobMinutes(ms / 60_000)
  }
  if (job.estimatedFinishTime != null && job.estimatedFinishTime > 0) {
    return `~${formatJobMinutes(job.estimatedFinishTime)}`
  }
  return '—'
}

function jobRowClass(job: PrintJobResponse) {
  if (job.status === 'finished') return styles.done
  if (job.status === 'failed') return styles.failed
  if (job.status === 'running' || job.status === 'paused') return styles.printing
  return ''
}

interface Props {
  printer: PrinterResponse
  spools: SpoolResponse[]
  status?: PrinterStatus | null
  onClose: () => void
  onSpoolClick?: (spool: SpoolResponse) => void
  onDisconnected?: (id: string) => void
  onTrayAssigned?: () => void
}

export default function PrinterDrawer({ printer, spools, status, onClose, onSpoolClick, onDisconnected, onTrayAssigned }: Props) {
  const { t } = useTranslation()
  const [jobs, setJobs] = useState<PrintJobResponse[]>([])
  const [confirmDisconnect, setConfirmDisconnect] = useState(false)
  const [disconnecting, setDisconnecting] = useState(false)
  const [assigningSlot, setAssigningSlot] = useState<number | null>(null)
  const [assigningExtra, setAssigningExtra] = useState(false)
  const [assigning, setAssigning] = useState(false)
  const [assignError, setAssignError] = useState<string | null>(null)
  const [pendingSpool, setPendingSpool] = useState<SpoolResponse | null>(null)
  const [pendingOccupant, setPendingOccupant] = useState<TraySpoolSummary | null>(null)

  useEffect(() => {
    let cancelled = false
    printJobsApi.getByPrinter(printer.id).then(j => { if (!cancelled) setJobs(j) }).catch(() => {})
    return () => { cancelled = true }
  }, [printer.id])

  const imgSrc = getPrinterImage(printer.brand, printer.model)
  const stLabel = getPrinterStatusLabel(status, printer.protocol)
  const stClass = getPrinterStatusClass(status, printer.protocol)
  const isRunning = status?.gcodeState?.toUpperCase() === 'RUNNING'
  const isPaused = status?.gcodeState?.toUpperCase() === 'PAUSE'
  const isActive = isRunning || isPaused
  const progressPct = status?.progressPercent ?? 0

  const eta = status && status.remainingMinutes > 0
    ? new Date(new Date(status.updatedAt).getTime() + status.remainingMinutes * 60_000).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit', hour12: false })
    : null

  const trayOccupied = [printer.tray1Occupied, printer.tray2Occupied, printer.tray3Occupied, printer.tray4Occupied]
  const traySummaries = printer.hasAms
    ? [printer.tray1Spool, printer.tray2Spool, printer.tray3Spool, printer.tray4Spool]
    : []
  const findSpool = (id: string | undefined) => id ? (spools.find(s => s.id === id) ?? null) : null
  const singleSpool = !printer.hasAms ? findSpool(printer.extraSpool?.id) : null
  const loadedCount = countLoadedAmsTrays(trayOccupied, traySummaries)

  const openSpool = (s: SpoolResponse) => (e: MouseEvent) => {
    if (onSpoolClick) { e.preventDefault(); e.stopPropagation(); onSpoolClick(s) }
  }

  const handleAssignSlot = (slot: number) => {
    setAssignError(null)
    setAssigningSlot(slot)
    setAssigningExtra(false)
  }

  const handleAssignExtra = () => {
    setAssignError(null)
    setAssigningExtra(true)
    setAssigningSlot(null)
  }

  const performAssign = async (spool: SpoolResponse, displacedStockLocation?: string) => {
    if (assigning) return
    setAssigning(true)
    setAssignError(null)
    try {
      if (assigningSlot !== null) {
        await printersApi.assignTraySpool(printer.id, assigningSlot + 1, spool.id, displacedStockLocation)
        setAssigningSlot(null)
      } else {
        await printersApi.assignExtraSpool(printer.id, spool.id, displacedStockLocation)
        setAssigningExtra(false)
      }
      onTrayAssigned?.()
    } catch {
      setAssignError(t('selectSpool.assignError'))
    } finally {
      setAssigning(false)
    }
  }

  const handleSelectSpool = async (spool: SpoolResponse) => {
    if (assigning) return
    const slot = assigningSlot !== null ? assigningSlot + 1 : null
    const occupant = getSlotOccupant(printer, slot, spool.id)
    if (occupant) {
      setPendingSpool(spool)
      setPendingOccupant(occupant)
      return
    }
    await performAssign(spool)
  }

  const showPicker = assigningSlot !== null || assigningExtra
  const pickerAmsSlot = assigningSlot !== null ? assigningSlot + 1 : null

  async function handleDisconnect() {
    setDisconnecting(true)
    try {
      await printersApi.remove(printer.id)
      onDisconnected?.(printer.id)
      onClose()
    } finally {
      setDisconnecting(false)
      setConfirmDisconnect(false)
    }
  }

  return (
    <>
      <div className={`${styles.scrim} ${styles.scrimOn}`} onClick={onClose} />
      <aside className={`${styles.drawer} ${styles.drawerOn}`}>
        <div className={styles.pdfixed}>
          <div className={styles.pdtop}>
            <h2>
              {showPicker
                ? (pickerAmsSlot != null
                  ? t('selectSpool.titleWithSlot', { slot: pickerAmsSlot })
                  : t('selectSpool.title'))
                : t('printerDetail.title')}
            </h2>
            <button className={styles.pdclose} onClick={() => {
              if (showPicker) { setAssigningSlot(null); setAssigningExtra(false); setAssignError(null) }
              else onClose()
            }} aria-label="Close">
              <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round"><path d="M6 6l12 12M18 6 6 18"/></svg>
            </button>
          </div>

          {!showPicker && (
            <>
              <div className={styles.pdheroband}>
                <div className={styles.pdhero}>
                  {imgSrc && <img className={styles.pimg} src={imgSrc} alt={printer.model} onError={e => { e.currentTarget.remove() }} />}
                </div>
                <div className={styles.pdherotext}>
                  <div className={styles.pdbrandrow}><BrandLogo brand={printer.brand} size={14} />{printer.brand}</div>
                  <div className={styles.pdname}>{printer.name}</div>
                  <div className={styles.pdmodel}>{printer.model}</div>
                  <div className={styles.pdstatusrow}>
                    <span className={`${styles.pstatus} ${styles[stClass]}`}><i></i>{stLabel}</span>
                  </div>
                </div>
              </div>
            </>
          )}
        </div>

        <div className={`${styles.pdbody} ${showPicker ? styles.pdbodyPicker : ''}`}>
          {showPicker ? (
            <SelectSpoolPanel
              printer={printer}
              spools={spools}
              amsSlot={pickerAmsSlot}
              assigning={assigning}
              error={assignError}
              onSelect={handleSelectSpool}
              variant="drawer"
            />
          ) : (
            <>
              <div>
                <div className={styles.pdsec}>{t('printerDetail.sectionCurrentJob')}</div>
                {isActive ? (
                  <div className={styles.pdjob}>
                    <div className={styles.jname}>{status?.subtaskName ?? t('printerDetail.unnamed')}</div>
                    <div className={styles.pprogtrack}><div className={`${styles.pprogfill}${isPaused ? ` ${styles.pprogfillPaused}` : ''}`} style={{ width: `${progressPct}%` }} /></div>
                    <div className={styles.jmeta}>
                      {status && status.totalLayerNum > 0 && <span>{t('printerDetail.labelLayer')} <b>{status.layerNum}/{status.totalLayerNum}</b></span>}
                      {eta && <span>ETA <b>{eta}</b></span>}
                      <span><b>{progressPct}%</b></span>
                    </div>
                  </div>
                ) : (
                  <div className={styles.pdnone}>{t('printerDetail.noActiveJob')}</div>
                )}
              </div>

              <div>
                <div className={styles.pdsec}>{t('printerDetail.sectionDetails')}</div>
                <div className={styles.pdgrid}>
                  <div className={styles.pdtemp}>
                    <span className={styles.ic}>{NOZZLE_ICON}</span>
                    <div><div className={styles.v}>{status && status.nozzleTempC > 0 ? `${status.nozzleTempC}°C` : '—'}</div><div className={styles.l}>{t('printerDetail.labelNozzle')}</div></div>
                  </div>
                  <div className={styles.pdtemp}>
                    <span className={styles.ic}>{BED_ICON}</span>
                    <div><div className={styles.v}>{status && status.bedTempC > 0 ? `${status.bedTempC}°C` : '—'}</div><div className={styles.l}>{t('printerDetail.labelBed')}</div></div>
                  </div>
                  {printer.serialNumber && (
                    <div className={styles.pdinfo}>
                      <span className={styles.pdinfoLabel}>{t('printerDetail.labelSerialNumber')}</span>
                      <span className={styles.pdinfoValue}>{printer.serialNumber}</span>
                    </div>
                  )}
                  <div className={styles.pdinfo}>
                    <span className={styles.pdinfoLabel}>{t('printerDetail.labelIpAddress')}</span>
                    <span className={styles.pdinfoValue}>{printer.ipAddress}{printer.port ? `:${printer.port}` : ''}</span>
                  </div>
                </div>
              </div>

              <div>
                <div className={styles.pdsec}>
                  {printer.hasAms ? `AMS · ${t('printerCard.amsLoaded', { count: loadedCount })}` : t('printerDetail.sectionSpool')}
                </div>
                {printer.hasAms ? (
                  <div className={styles.ams}>
                    {traySummaries.map((summary, i) => {
                      const spool = findSpool(summary?.id)
                      const loaded = isTrayLoaded(trayOccupied[i], summary)
                      const pending = isTrayPendingLoad(trayOccupied[i], summary)
                      const empty = isTrayEmptyMqtt(trayOccupied[i]) && !pending
                      const clickable = isTrayClickable(trayOccupied[i], summary)
                      return (
                      <div key={i}>
                        {summary ? (
                          <Link to={`/spools/${summary.id}`} className={`${styles.tray}${pending ? ` ${styles.trayPending}` : ''}`} onClick={spool ? openSpool(spool) : undefined}>
                            <span className={styles.slotn}>{i + 1}</span>
                            <div className={styles.ti}><SpoolIcon color={summary.colorHex} size={20} /></div>
                            <span className={styles.tn}>
                              {pending ? t('printerCard.reserved') : summary.colorName}
                            </span>
                          </Link>
                        ) : empty ? (
                          <div className={`${styles.tray} ${styles.empty} ${styles.trayDisabled}`}>
                            <span className={styles.slotn}>{i + 1}</span>
                            <div className={styles.ti}>{PLUS}</div>
                            <span className={styles.tn}>{t('printerDetail.empty')}</span>
                          </div>
                        ) : loaded && clickable ? (
                          <button className={`${styles.tray} ${styles.trayBtn}`} onClick={() => handleAssignSlot(i)}>
                            <span className={styles.slotn}>{i + 1}</span>
                            <div className={styles.ti}>{PLUS}</div>
                            <span className={styles.tn}>{t('printerDetail.loaded')}</span>
                          </button>
                        ) : (
                          <div className={`${styles.tray} ${styles.empty} ${styles.trayDisabled}`}>
                            <span className={styles.slotn}>{i + 1}</span>
                            <div className={styles.ti}>{PLUS}</div>
                            <span className={styles.tn}>{t('printerDetail.empty')}</span>
                          </div>
                        )}
                      </div>
                      )
                    })}
                  </div>
                ) : (
                  <div>
                    {(() => {
                      const loaded = isExtraTrayLoaded(printer.extraSpoolOccupied, singleSpool)
                      const pending = isExtraTrayPendingLoad(printer.extraSpoolOccupied, printer.extraSpool)
                      const empty = isExtraTrayEmptyMqtt(printer.extraSpoolOccupied) && !pending
                      const clickable = isExtraTrayClickable(printer.extraSpoolOccupied, printer.extraSpool)
                      if (printer.extraSpool) {
                        return (
                          <Link to={`/spools/${printer.extraSpool.id}`} className={`${styles.tray} ${styles.single}${pending ? ` ${styles.trayPending}` : ''}`} onClick={singleSpool ? openSpool(singleSpool) : undefined}>
                            <div className={styles.ti}><SpoolIcon color={printer.extraSpool.colorHex} size={24} /></div>
                            <span className={styles.tn}>
                              {pending
                                ? t('printerCard.reserved')
                                : `${printer.extraSpool.colorName} · ${printer.extraSpool.material}`}
                            </span>
                          </Link>
                        )
                      }
                      if (empty) {
                        return (
                          <div className={`${styles.tray} ${styles.empty} ${styles.single} ${styles.trayDisabled}`}>
                            <div className={styles.ti}>{PLUS}</div>
                            <span className={styles.tn}>{t('printerDetail.empty')}</span>
                          </div>
                        )
                      }
                      if (loaded && clickable) {
                        return (
                          <button className={`${styles.tray} ${styles.trayBtn} ${styles.single}`} onClick={handleAssignExtra}>
                            <div className={styles.ti}>{PLUS}</div>
                            <span className={styles.tn}>{t('printerDetail.loaded')}</span>
                          </button>
                        )
                      }
                      return (
                        <button className={`${styles.tray} ${styles.empty} ${styles.single} ${styles.trayBtn}`} onClick={handleAssignExtra}>
                          <div className={styles.ti}>{PLUS}</div>
                          <span className={styles.tn}>{t('printerDetail.noSpoolLoaded')}</span>
                        </button>
                      )
                    })()}
                  </div>
                )}
              </div>

              <div>
                <div className={styles.pdsec}>{t('printerDetail.sectionRecentJobs')}</div>
                {jobs.length === 0 ? (
                  <div className={styles.pdnone}>{t('printerDetail.noJobs')}</div>
                ) : (
                  <>
                    <div className={styles.pdjoblist}>
                      {jobs.slice(0, 10).map(job => (
                        <div key={job.id} className={`${styles.pdjobrow} ${jobRowClass(job)}`}>
                          <i></i>
                          <div className={styles.jrMain}>
                            <div className={styles.jrName}>{job.printFileName ?? t('printerDetail.unnamed')}</div>
                            <div className={styles.jrSub}><span>{jobDate(job.finishedAt ?? job.startedAt)}</span><span>{jobDuration(job)}</span></div>
                            {job.filaments.length > 0 && (
                              <div className={styles.jrFilaments}>
                                {job.filaments.map(f => (
                                  <span key={f.id} className={styles.jrFil}>
                                    {(f.slotIndex >= 0 || f.slotIndex === 254) && (
                                      <span className={styles.jrTray}>
                                        {f.slotIndex === 254
                                          ? t('printHistory.trayExtra')
                                          : `T${f.slotIndex + 1}`}
                                      </span>
                                    )}
                                    <SpoolIcon color={f.colorHex ?? '#888'} size={10} />
                                    {(f.gramsUsed > 0 || (job.estimatedGrams ?? 0) > 0) && (
                                      <span>
                                        {f.gramsUsed > 0
                                          ? `${f.gramsUsed.toFixed(2)}g`
                                          : job.filaments.length === 1 && job.estimatedGrams
                                            ? `~${job.estimatedGrams.toFixed(2)}g`
                                            : null}
                                      </span>
                                    )}
                                  </span>
                                ))}
                              </div>
                            )}
                          </div>
                          <span className={styles.jrUsed}>
                            {job.gramsUsed > 0
                              ? `${job.gramsUsed.toFixed(2)} g`
                              : job.estimatedGrams != null && job.estimatedGrams > 0
                                ? `~${job.estimatedGrams.toFixed(2)} g`
                                : (job.status === 'running' || job.status === 'paused')
                                  ? '—'
                                  : '0.0 g'}
                          </span>
                        </div>
                      ))}
                    </div>
                    <Link className={styles.pdhistlink} to="/print-history">{t('printerDetail.viewAllHistory')}</Link>
                  </>
                )}
              </div>
            </>
          )}
        </div>

        {!showPicker && (
        <div className={styles.pdact}>
          {confirmDisconnect ? (
            <>
              <button className={styles.btn} onClick={() => setConfirmDisconnect(false)} disabled={disconnecting}>{t('common.cancel')}</button>
              <button className={`${styles.btn} ${styles.danger}`} onClick={handleDisconnect} disabled={disconnecting}>
                {disconnecting ? t('common.deleting') : t('printerDetail.disconnectConfirmBtn')}
              </button>
            </>
          ) : (
            <button className={`${styles.btn} ${styles.danger}`} onClick={() => setConfirmDisconnect(true)}>
              {t('printerDetail.disconnectPrinter')}
            </button>
          )}
        </div>
        )}
      </aside>
      {pendingSpool && pendingOccupant && (
        <AmsConflictModal
          printerImgSrc={imgSrc}
          printerBrand={printer.brand}
          printerModel={printer.model}
          traySlot={assigningSlot !== null ? assigningSlot + 1 : undefined}
          occupantSpool={pendingOccupant}
          onCancel={() => {
            setPendingSpool(null)
            setPendingOccupant(null)
          }}
          onConfirm={(loc) => {
            const spool = pendingSpool
            setPendingSpool(null)
            setPendingOccupant(null)
            void performAssign(spool, loc)
          }}
        />
      )}
    </>
  )
}