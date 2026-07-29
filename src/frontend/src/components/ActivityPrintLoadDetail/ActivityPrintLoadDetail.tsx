import { SpoolIcon } from '@/components/icons'
import type { ActivitySnapshot, LoadedSpoolSnapshot } from '@/types/activity'
import styles from '@/components/ActivityCard/ActivityCard.module.css'

interface Props {
  snap: ActivitySnapshot | null | undefined
  accentColor: string
  accentBg: string
  leadingSep?: boolean
  gramsMode?: 'planned' | 'used'
}

function activeLoadedSpool(loaded: LoadedSpoolSnapshot[]): LoadedSpoolSnapshot | undefined {
  return loaded.find(s => s.isActive) ?? loaded[0]
}

function formatWeight(weight?: number): string | null {
  if (weight == null || weight <= 0) return null
  return `${Math.round(weight)}g`
}

function trayLabel(slot: number): string {
  if (slot === 254) return 'EXT'
  return `T${slot + 1}`
}

function formatGrams(grams?: number): string | null {
  if (grams == null || grams <= 0) return null
  const val = grams.toFixed(2).replace(/\.00$/, '').replace(/(\.\d)0$/, '$1')
  return `${val}g`
}

function formatPlannedGrams(grams?: number): string | null {
  const val = formatGrams(grams)
  return val ? `~${val}` : null
}

export default function ActivityPrintLoadDetail({ snap, leadingSep = true, gramsMode = 'planned' }: Props) {
  const loaded = snap?.loadedSpools ?? []
  const hasAms = snap?.hasAms === true || loaded.length > 1
  const sep = leadingSep ? <span className={styles.flatSep}>·</span> : null
  const displayGrams = (s: LoadedSpoolSnapshot | undefined): string => {
    if (gramsMode === 'used') return formatGrams(s?.usedGrams) ?? formatGrams(s?.plannedGrams) ?? '-'
    return formatPlannedGrams(s?.plannedGrams) ?? '-'
  }

  if (hasAms && loaded.length > 0) {
    const multiSeg = [0, 1, 2, 3].some(slot => loaded.filter(s => s.slot === slot && s.isLoaded).length > 1)
    // Mid-print runout: show every real spool segment (may repeat T1, T1, …).
    const chips = multiSeg
      ? loaded
          .filter(s => s.isLoaded || (s.usedGrams != null && s.usedGrams > 0) || (s.plannedGrams != null && s.plannedGrams > 0))
          .sort((a, b) => a.slot - b.slot)
      : [0, 1, 2, 3].map(slot => loaded.find(s => s.slot === slot) ?? { slot, isLoaded: false } as LoadedSpoolSnapshot)

    return (
      <>
        {sep}
        {chips.map((s, idx) => (
          <span key={`${s.slot}-${s.colorHex ?? 'empty'}-${s.usedGrams ?? s.plannedGrams ?? 0}-${idx}`} className={styles.trayLoadChip}>
            {idx > 0 && <span className={styles.flatSep}>|</span>}
            <span className={styles.flatDesc}>{trayLabel(s.slot)}</span>
            {s.isLoaded ? (
              <SpoolIcon color={s.colorHex ?? '#9ca3af'} size={16} />
            ) : null}
            <span className={styles.flatWeightSplit}>
              <span className={styles.flatWeightPrimary}>{displayGrams(s)}</span>
              <span className={styles.flatWeightSep}>/</span>
              <span className={styles.flatWeightSecondary}>{formatWeight(s?.weight) ?? '—'}</span>
            </span>
          </span>
        ))}
      </>
    )
  }

  const spool = loaded.length > 0
    ? activeLoadedSpool(loaded)
    : snap?.brand || snap?.colorHex
      ? {
          slot: 0,
          brand: snap.brand,
          colorName: snap.colorName,
          colorHex: snap.colorHex,
          material: snap.material,
          weight: snap.weight,
          isActive: true,
        } satisfies LoadedSpoolSnapshot
      : undefined

  if (!spool?.brand && !spool?.colorHex) return null

  return (
    <>
      {sep}
      <span className={styles.flatDesc}>{trayLabel(spool.slot)}</span>
      {spool.colorHex && <SpoolIcon color={spool.colorHex} size={16} />}
      <span className={styles.flatWeightSplit}>
        <span className={styles.flatWeightPrimary}>{displayGrams(spool)}</span>
        <span className={styles.flatWeightSep}>/</span>
        <span className={styles.flatWeightSecondary}>{formatWeight(spool.weight) ?? '—'}</span>
      </span>
    </>
  )
}
