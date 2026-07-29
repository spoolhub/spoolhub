import { spoolsApi } from '@/api/spools'
import { printJobsApi } from '@/api/printJobs'
import { printersApi } from '@/api/printers'
import type { Activity, ActivitySnapshot, LoadedSpoolSnapshot } from '@/types/activity'
import type { PrintJobResponse } from '@/types/printJob'
import type { PrinterResponse, TraySpoolSummary } from '@/types/printer'

const NFC_EVENTS = new Set(['NfcTagRegistered', 'NfcTagRemoved'])
const SPOOL_EVENTS = new Set([
  'SpoolCreated', 'SpoolActivated', 'SpoolDeactivated', 'SpoolUpdated',
  'SpoolDeleted', 'SpoolScanned', 'SpoolAssigned', 'SpoolUnassigned',
])
export const PRINT_EVENTS = new Set([
  'PrintStarted', 'PrintPaused', 'PrintResumed',
  'PrintCompleted', 'PrintFailed', 'PrintCancelled',
])

type SpoolSnapshot = {
  brand: string
  colorName: string
  colorHex: string
  material: string
  stockLocation?: string
  currentWeightG?: number
}

export type SpoolCache = Map<string, SpoolSnapshot>

function needsEnrich(a: Activity): boolean {
  if (!a.resourceId) return false
  if (NFC_EVENTS.has(a.eventType) && !a.snapshot) return true
  if (SPOOL_EVENTS.has(a.eventType) && a.snapshot && !a.snapshot.stockLocation) return true
  return false
}

function needsPrintEnrich(a: Activity): boolean {
  return PRINT_EVENTS.has(a.eventType)
    && !!a.resourceId
    && (!a.snapshot?.loadedSpools || a.snapshot.loadedSpools.length === 0)
}

function trayToLoaded(
  tray: TraySpoolSummary | null,
  slot: number,
  activeSpoolId: string | null | undefined,
): LoadedSpoolSnapshot | null {
  if (!tray) return null
  return {
    slot,
    brand: tray.brand,
    colorName: tray.colorName,
    colorHex: tray.colorHex,
    material: tray.material,
    isActive: activeSpoolId != null && tray.id === activeSpoolId,
  }
}

function jobActiveTraySlots(job: PrintJobResponse): number[] {
  const slots: number[] = []
  if (job.tray1Active) slots.push(0)
  if (job.tray2Active) slots.push(1)
  if (job.tray3Active) slots.push(2)
  if (job.tray4Active) slots.push(3)
  if (job.extraActive) slots.push(254)
  return slots
}

function pickerTrayForSlot(printer: PrinterResponse, slot: number, activeSpoolId?: string | null): LoadedSpoolSnapshot | null {
  if (slot === 0) return trayToLoaded(printer.tray1Spool, 0, activeSpoolId)
  if (slot === 1) return trayToLoaded(printer.tray2Spool, 1, activeSpoolId)
  if (slot === 2) return trayToLoaded(printer.tray3Spool, 2, activeSpoolId)
  if (slot === 3) return trayToLoaded(printer.tray4Spool, 3, activeSpoolId)
  if (slot === 254) return trayToLoaded(printer.extraSpool, 254, activeSpoolId)
  return null
}

function spoolIdForPrinterSlot(printer: PrinterResponse | undefined, slot: number): string | null {
  if (!printer) return null
  if (slot === 0) return printer.tray1Spool?.id ?? null
  if (slot === 1) return printer.tray2Spool?.id ?? null
  if (slot === 2) return printer.tray3Spool?.id ?? null
  if (slot === 3) return printer.tray4Spool?.id ?? null
  if (slot === 254) return printer.extraSpool?.id ?? null
  return null
}

function printerToLoadedSpools(printer: PrinterResponse, activeSpoolId?: string | null): LoadedSpoolSnapshot[] {
  if (printer.hasAms) {
    return [
      trayToLoaded(printer.tray1Spool, 0, activeSpoolId),
      trayToLoaded(printer.tray2Spool, 1, activeSpoolId),
      trayToLoaded(printer.tray3Spool, 2, activeSpoolId),
      trayToLoaded(printer.tray4Spool, 3, activeSpoolId),
    ].filter((s): s is LoadedSpoolSnapshot => s != null)
  }
  const extra = trayToLoaded(printer.extraSpool, 0, activeSpoolId)
  return extra ? [extra] : []
}

function applyPrinterToSnapshot(
  snap: ActivitySnapshot | null | undefined,
  printer: PrinterResponse,
  activeSpoolId?: string | null,
  preferredSlots?: number[],
): ActivitySnapshot {
  const loaded = (() => {
    if (preferredSlots && preferredSlots.length > 0 && snap?.loadedSpools?.length) {
      return snap.loadedSpools
        .filter(s => preferredSlots.includes(s.slot))
        .sort((a, b) => a.slot - b.slot)
    }
    if (snap?.loadedSpools?.length) return snap.loadedSpools
    if (preferredSlots && preferredSlots.length > 0) {
      return preferredSlots
        .map(slot => pickerTrayForSlot(printer, slot, activeSpoolId))
        .filter((s): s is LoadedSpoolSnapshot => s != null)
    }
    return printerToLoadedSpools(printer, activeSpoolId)
  })()
  const active = loaded.find(s => s.isActive) ?? loaded[0]
  return {
    ...(snap ?? {}),
    hasAms: snap?.hasAms ?? printer.hasAms,
    loadedSpools: loaded.length > 0 ? loaded : undefined,
    brand:         snap?.brand     ?? active?.brand,
    colorName:     snap?.colorName ?? active?.colorName,
    colorHex:      snap?.colorHex  ?? active?.colorHex,
    material:      snap?.material  ?? active?.material,
    weight:        snap?.weight    ?? active?.weight,
    printerName:   snap?.printerName ?? printer.name,
  }
}

function filamentGramsSum(job: PrintJobResponse): number {
  return (job.filaments ?? []).reduce((sum, f) => sum + (f.gramsUsed || 0), 0)
}

function trayWeightSum(job: PrintJobResponse): number {
  return (job.tray1Weight ?? 0)
    + (job.tray2Weight ?? 0)
    + (job.tray3Weight ?? 0)
    + (job.tray4Weight ?? 0)
    + (job.extraWeight ?? 0)
}

function plannedGramsForSlot(job: PrintJobResponse, slot: number): number | undefined {
  const trayWeight = slot === 0 ? job.tray1Weight
    : slot === 1 ? job.tray2Weight
      : slot === 2 ? job.tray3Weight
        : slot === 3 ? job.tray4Weight
          : slot === 254 ? job.extraWeight
            : null
  const segs = (job.filaments ?? []).filter(f => f.slotIndex === slot && f.gramsUsed > 0)
  const filamentSum = segs.reduce((sum, f) => sum + (f.gramsUsed || 0), 0)
  if (filamentSum > 0) {
    // Mid-print runout: closed segments + remaining Tray*Weight (when leftover not yet a filament row).
    const coversRemaining = trayWeight != null && trayWeight > 0
      && segs.some(f => Math.abs(f.gramsUsed - trayWeight) < 0.01)
    if (trayWeight != null && trayWeight > 0 && !coversRemaining)
      return filamentSum + trayWeight
    return filamentSum
  }
  if (trayWeight != null && trayWeight > 0) return trayWeight
  return undefined
}

function usedGramsForSlot(job: PrintJobResponse, slot: number): number | undefined {
  const grams = (job.filaments ?? [])
    .filter(f => f.slotIndex === slot)
    .reduce((sum, f) => sum + (f.gramsUsed || 0), 0)
  return grams > 0 ? grams : undefined
}

// Keep activity "will use" consistent with Print History fallbacks.
function plannedGramsForActivity(job: PrintJobResponse): number | undefined {
  if (job.estimatedGrams != null && job.estimatedGrams > 0) return job.estimatedGrams
  const traySum = trayWeightSum(job)
  if (traySum > 0) return traySum
  const filamentSum = filamentGramsSum(job)
  if (filamentSum > 0) return filamentSum
  return undefined
}

function applyJobToSnapshot(
  a: Activity,
  job: PrintJobResponse,
  printer: PrinterResponse | undefined,
  spoolById: SpoolCache,
): Activity {
  const remainingMins = job.estimatedFinishTime ?? undefined
  const durationMins = job.finishedAt
    ? Math.max(0, Math.round((new Date(job.finishedAt).getTime() - new Date(job.startedAt).getTime()) / 60_000))
    : undefined
  const planned = plannedGramsForActivity(job)
  const used = job.gramsUsed > 0 ? job.gramsUsed : filamentGramsSum(job)
  const activeSlots = jobActiveTraySlots(job)
  const slotsToShow = printer?.hasAms ? [0, 1, 2, 3] : (activeSlots.length > 0 ? activeSlots : [0])
  const bySlotFromSnapshot = new Map((a.snapshot?.loadedSpools ?? []).map(s => [s.slot, s]))
  const filaments = (job.filaments ?? []).filter(f => f.slotIndex >= 0 || f.slotIndex === 254)
  const hasMultiSeg = slotsToShow.some(slot => filaments.filter(f => f.slotIndex === slot).length > 1)
    || (job.filamentDeducted && filaments.length > activeSlots.length)

  // Same tray source as Print History: PrintJob active tray flags.
  // Mid-print runout may produce multiple real spools on one tray — emit one chip per filament.
  const loadedFromJob: LoadedSpoolSnapshot[] = hasMultiSeg
    ? (() => {
        const primarySlot = filaments
          .filter(f => f.spoolId === job.spoolId)
          .sort((a, b) => b.gramsUsed - a.gramsUsed)[0]?.slotIndex
          ?? activeSlots[0]
        const fromFilaments = filaments
          .filter(f => slotsToShow.includes(f.slotIndex) || activeSlots.includes(f.slotIndex))
          .sort((a, b) => a.slotIndex - b.slotIndex || b.gramsUsed - a.gramsUsed)
          .map(f => {
            const slotSpool = f.spoolId ? spoolById.get(f.spoolId) : undefined
            const snapSlot = bySlotFromSnapshot.get(f.slotIndex)
            return {
              slot: f.slotIndex,
              isLoaded: !!f.spoolId,
              brand: slotSpool?.brand ?? snapSlot?.brand,
              colorName: f.colorName ?? slotSpool?.colorName ?? snapSlot?.colorName,
              colorHex: f.colorHex ?? slotSpool?.colorHex ?? snapSlot?.colorHex,
              material: f.material ?? slotSpool?.material ?? snapSlot?.material,
              weight: slotSpool?.currentWeightG ?? snapSlot?.weight,
              plannedGrams: f.gramsUsed > 0 ? f.gramsUsed : plannedGramsForSlot(job, f.slotIndex),
              usedGrams: f.gramsUsed > 0 ? f.gramsUsed : undefined,
              isActive: activeSlots.includes(f.slotIndex) && f.slotIndex === primarySlot,
            } as LoadedSpoolSnapshot
          })
        // Keep empty AMS tray placeholders when we only have segments for some trays.
        if (!printer?.hasAms) return fromFilaments
        const seen = new Set(fromFilaments.map(s => s.slot))
        const empties = slotsToShow
          .filter(slot => !seen.has(slot))
          .map(slot => ({
            slot,
            isLoaded: false,
            plannedGrams: plannedGramsForSlot(job, slot),
            usedGrams: usedGramsForSlot(job, slot),
            isActive: false,
          } as LoadedSpoolSnapshot))
        return [...fromFilaments, ...empties].sort((a, b) => a.slot - b.slot)
      })()
    : slotsToShow.map(slot => {
      const snapSlot = bySlotFromSnapshot.get(slot)
      const filSlot = filaments.find(f => f.slotIndex === slot)
      const traySlot = printer ? pickerTrayForSlot(printer, slot, job.spoolId) : null
      const slotSpoolId = filSlot?.spoolId ?? spoolIdForPrinterSlot(printer, slot)
      const slotSpool = slotSpoolId ? spoolById.get(slotSpoolId) : undefined
      // DB-only truth: loaded means we have a linked spool id
      // from PrintJobFilaments (preferred) or Printers.Tray*SpoolId.
      const isLoaded = !!slotSpoolId
      return {
        slot,
        isLoaded,
        brand: isLoaded ? (snapSlot?.brand ?? slotSpool?.brand ?? traySlot?.brand) : undefined,
        colorName: isLoaded ? (snapSlot?.colorName ?? filSlot?.colorName ?? slotSpool?.colorName ?? traySlot?.colorName) : undefined,
        colorHex: isLoaded ? (snapSlot?.colorHex ?? filSlot?.colorHex ?? slotSpool?.colorHex ?? traySlot?.colorHex) : undefined,
        material: isLoaded ? (snapSlot?.material ?? filSlot?.material ?? slotSpool?.material ?? traySlot?.material) : undefined,
        // Remaining grams are from spool table (currentWeightG) for loaded trays.
        weight: isLoaded ? (slotSpool?.currentWeightG ?? snapSlot?.weight) : undefined,
        plannedGrams: plannedGramsForSlot(job, slot),
        usedGrams: usedGramsForSlot(job, slot),
        isActive: activeSlots.includes(slot) && slot === (filaments
          .filter(f => f.spoolId === job.spoolId && (f.slotIndex >= 0 || f.slotIndex === 254))
          .sort((a, b) => b.gramsUsed - a.gramsUsed)[0]?.slotIndex ?? activeSlots[0]),
      } as LoadedSpoolSnapshot
    })
  const base: ActivitySnapshot = {
    ...(a.snapshot ?? {}),
    brand:         job.spoolBrand     ?? a.snapshot?.brand,
    colorName:     job.spoolColorName ?? a.snapshot?.colorName,
    colorHex:      job.spoolColorHex  ?? a.snapshot?.colorHex,
    material:      job.spoolMaterial  ?? a.snapshot?.material,
    estimatedMins: remainingMins      ?? a.snapshot?.estimatedMins,
    durationMins: durationMins        ?? a.snapshot?.durationMins,
    estimatedGrams: planned ?? a.snapshot?.estimatedGrams,
    printFileName: job.printFileName  ?? a.snapshot?.printFileName,
    gramsUsed:     used > 0 ? used : a.snapshot?.gramsUsed,
    printerName:   job.printerName    ?? a.snapshot?.printerName,
    loadedSpools:  loadedFromJob.length > 0 ? loadedFromJob : a.snapshot?.loadedSpools,
  }
  return {
    ...a,
    // Keep Activity aligned with Print History: for print events with a resolved PrintJob,
    // tray icons come from PrintJob active slots, not from all currently loaded AMS trays.
    snapshot: loadedFromJob.length > 0
      ? base
      : printer
        ? applyPrinterToSnapshot(base, printer, job.spoolId, activeSlots)
        : base,
  }
}

export async function enrichActivities(
  activities: Activity[],
  spoolCache?: SpoolCache,
): Promise<Activity[]> {
  const toEnrich    = activities.filter(needsEnrich)
  const printEvts   = activities.filter(a => PRINT_EVENTS.has(a.eventType) && a.snapshot?.printJobId)
  const printLoad   = activities.filter(needsPrintEnrich)
  if (toEnrich.length === 0 && printEvts.length === 0 && printLoad.length === 0) return activities

  const spoolIds = [...new Set(toEnrich.map(a => a.resourceId!))]
  const jobIds   = [...new Set(printEvts.map(a => a.snapshot!.printJobId!))]
  const printerIds = [...new Set(
    activities
      .filter(a => PRINT_EVENTS.has(a.eventType) && a.resourceId && a.snapshot?.printJobId)
      .map(a => a.resourceId!),
  )]
  const spoolById: SpoolCache = new Map(spoolCache ?? [])
  const jobById = new Map<string, PrintJobResponse>()
  const printerById = new Map<string, PrinterResponse>()

  await Promise.all([
    ...spoolIds.filter(id => !spoolById.has(id)).map(async id => {
      try {
        const s = await spoolsApi.getById(id)
        spoolById.set(id, {
          brand: s.brand,
          colorName: s.colorName,
          colorHex: s.colorHex,
          material: s.material,
          stockLocation: s.stockLocation ?? undefined,
        })
      } catch { /* deleted or not found */ }
    }),
    ...jobIds.map(async id => {
      try { jobById.set(id, await printJobsApi.getById(id)) } catch { /* not found */ }
    }),
    ...printerIds.filter(id => !printerById.has(id)).map(async id => {
      try { printerById.set(id, await printersApi.getById(id)) } catch { /* not found */ }
    }),
  ])

  // Ensure spool cache contains spool ids referenced by print-job trays
  // (job filament slot spool first, printer tray slot fallback).
  const extraSpoolIds = new Set<string>()
  for (const a of activities) {
    if (!PRINT_EVENTS.has(a.eventType) || !a.snapshot?.printJobId) continue
    const job = jobById.get(a.snapshot.printJobId)
    if (!job) continue
    const printer = a.resourceId ? printerById.get(a.resourceId) : undefined
    const slots = (printer?.hasAms ? [0, 1, 2, 3] : [0])
    for (const slot of slots) {
      const fromFilament = (job.filaments ?? []).find(f => f.slotIndex === slot)?.spoolId ?? null
      const fromPrinter = spoolIdForPrinterSlot(printer, slot)
      const sid = fromFilament ?? fromPrinter
      if (sid) extraSpoolIds.add(sid)
    }
  }
  await Promise.all(
    [...extraSpoolIds]
      .filter(id => !spoolById.has(id))
      .map(async id => {
        try {
          const s = await spoolsApi.getById(id)
          spoolById.set(id, {
            brand: s.brand,
            colorName: s.colorName,
            colorHex: s.colorHex,
            material: s.material,
            stockLocation: s.stockLocation ?? undefined,
            currentWeightG: s.currentWeightG,
          })
        } catch { /* ignore */ }
      }),
  )

  return activities.map(a => {
    if (PRINT_EVENTS.has(a.eventType) && a.snapshot?.printJobId) {
      const job = jobById.get(a.snapshot.printJobId)
      if (job) {
        const printer = a.resourceId ? printerById.get(a.resourceId) : undefined
        return applyJobToSnapshot(a, job, printer, spoolById)
      }
    }
    if (needsPrintEnrich(a) && a.resourceId) {
      const printer = printerById.get(a.resourceId)
      if (printer) {
        return { ...a, snapshot: applyPrinterToSnapshot(a.snapshot, printer, a.snapshot?.printJobId ? jobById.get(a.snapshot.printJobId)?.spoolId : undefined) }
      }
    }
    if (!a.resourceId) return a
    const s = spoolById.get(a.resourceId)
    if (!s) return a
    if (NFC_EVENTS.has(a.eventType) && !a.snapshot) return { ...a, snapshot: s }
    if (SPOOL_EVENTS.has(a.eventType) && a.snapshot && !a.snapshot.stockLocation && s.stockLocation) {
      return { ...a, snapshot: { ...a.snapshot, stockLocation: s.stockLocation } }
    }
    return a
  })
}
