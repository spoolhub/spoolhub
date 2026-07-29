import { render, screen } from '@testing-library/react'
import { describe, it, expect } from 'vitest'
import ActivityPrintLoadDetail from '@/components/ActivityPrintLoadDetail'
import type { ActivitySnapshot } from '@/types/activity'

const amsSnap: ActivitySnapshot = {
  hasAms: true,
  loadedSpools: [
    {
      slot: 0,
      isLoaded: true,
      colorHex: '#ffffff',
      plannedGrams: 12,
      usedGrams: 12,
      weight: 1000,
      isActive: true,
    },
    { slot: 1, isLoaded: false },
    {
      slot: 2,
      isLoaded: true,
      colorHex: '#c52c18',
      plannedGrams: 0.38,
      usedGrams: 0.38,
      weight: 988,
      isActive: false,
    },
    { slot: 3, isLoaded: false },
  ],
}

describe('ActivityPrintLoadDetail', () => {
  it('shows planned grams with ~ on started mode (no remaining spool weight)', () => {
    render(
      <ActivityPrintLoadDetail
        snap={amsSnap}
        accentColor="#22c55e"
        accentBg="rgba(34,197,94,.15)"
        gramsMode="planned"
        leadingSep={false}
      />,
    )
    expect(screen.getByText('T1')).toBeInTheDocument()
    expect(screen.getByText('~12g')).toBeInTheDocument()
    expect(screen.queryByText('1000g')).not.toBeInTheDocument()
    expect(screen.getByText('T3')).toBeInTheDocument()
    expect(screen.getByText('~0.38g')).toBeInTheDocument()
    expect(screen.queryByText('988g')).not.toBeInTheDocument()
  })

  it('shows used grams without ~ on finished mode (no remaining spool weight)', () => {
    render(
      <ActivityPrintLoadDetail
        snap={amsSnap}
        accentColor="#22c55e"
        accentBg="rgba(34,197,94,.15)"
        gramsMode="used"
        leadingSep={false}
      />,
    )
    expect(screen.getByText('T1')).toBeInTheDocument()
    expect(screen.getByText('12g')).toBeInTheDocument()
    expect(screen.queryByText('~12g')).not.toBeInTheDocument()
    expect(screen.queryByText('1000g')).not.toBeInTheDocument()
    expect(screen.getByText('0.38g')).toBeInTheDocument()
    expect(screen.queryByText('~0.38g')).not.toBeInTheDocument()
  })

  it('renders | separators between trays', () => {
    const { container } = render(
      <ActivityPrintLoadDetail
        snap={amsSnap}
        accentColor="#22c55e"
        accentBg="rgba(34,197,94,.15)"
        leadingSep={false}
      />,
    )
    const seps = Array.from(container.querySelectorAll('span')).filter(el => el.textContent === '|')
    expect(seps.length).toBe(3)
  })

  it('shows empty tray placeholders without spool icon grams', () => {
    render(
      <ActivityPrintLoadDetail
        snap={amsSnap}
        accentColor="#22c55e"
        accentBg="rgba(34,197,94,.15)"
        leadingSep={false}
      />,
    )
    expect(screen.getByText('T2')).toBeInTheDocument()
    expect(screen.getByText('T4')).toBeInTheDocument()
    expect(screen.getAllByText('-').length).toBeGreaterThanOrEqual(2)
  })
})
