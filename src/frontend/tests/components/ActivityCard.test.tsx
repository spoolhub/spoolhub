import { render, screen } from '@testing-library/react'
import { describe, it, expect } from 'vitest'
import ActivityCard from '@/components/ActivityCard'
import type { Activity } from '@/types/activity'

function makeActivity(overrides: Partial<Activity> = {}): Activity {
  // Use a fixed date for "today" to avoid timezone boundary issues in tests
  const now = new Date()
  const todayNoon = new Date(now.getFullYear(), now.getMonth(), now.getDate(), 12, 0, 0).toISOString()
  return {
    id: 'a1',
    eventType: 'SpoolScanned',
    action: 'Scanned',
    resourceType: 'Spool',
    resourceName: 'Bambu Lab Jade White',
    resourceId: 's1',
    description: null,
    icon: null,
    snapshot: {
      brand: 'Bambu Lab',
      colorName: 'Jade White',
      colorHex: '#E8E8E8',
      material: 'PLA',
      weight: 750,
    },
    createdAt: todayNoon, // noon today - guaranteed to be "Today"
    ...overrides,
  }
}

function renderFlat(activity: Activity) {
  return render(<ActivityCard activity={activity} flat />)
}

describe('ActivityCard flat — spool event', () => {
  it('shows the action label in line 1', () => {
    renderFlat(makeActivity())
    expect(screen.getByText('Spool scanned')).toBeInTheDocument()
  })

  it('shows a day label (Today) in line 1', () => {
    renderFlat(makeActivity())
    expect(screen.getByText('Today')).toBeInTheDocument()
  })

  it('shows the brand name in line 2', () => {
    renderFlat(makeActivity())
    expect(screen.getByText('Bambu Lab')).toBeInTheDocument()
  })

  it('shows the color name in line 2', () => {
    renderFlat(makeActivity())
    expect(screen.getByText('Jade White')).toBeInTheDocument()
  })

  it('does not show the material badge in line 2', () => {
    renderFlat(makeActivity())
    expect(screen.queryByText('PLA')).not.toBeInTheDocument()
  })

  it('shows relative time in line 2', () => {
    // Use a date 2 minutes ago for this test
    const twoMinAgo = new Date(Date.now() - 2 * 60 * 1000).toISOString()
    renderFlat(makeActivity({ createdAt: twoMinAgo }))
    expect(screen.getByText('2 min ago')).toBeInTheDocument()
  })

  it('shows remaining weight in line 3', () => {
    renderFlat(makeActivity())
    expect(screen.getByText('750g')).toBeInTheDocument()
  })

  it('shows stock location in line 3', () => {
    const a = makeActivity({ snapshot: { brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 750, stockLocation: 'Shelf A' } })
    renderFlat(a)
    expect(screen.getByText('Shelf A')).toBeInTheDocument()
  })

  it('does not show weight row when snapshot has no weight', () => {
    const a = makeActivity({ snapshot: { brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA' } })
    renderFlat(a)
    expect(screen.queryByText(/remaining/i)).not.toBeInTheDocument()
  })
})

describe('ActivityCard flat — print completed (new design)', () => {
  it('shows the print completed action label', () => {
    renderFlat(makeActivity({
      eventType: 'PrintCompleted',
      resourceName: 'Bambu X1C',
      description: 'Bracket_v2.3mf — 15.3g used',
      snapshot: { brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 600 },
    }))
    expect(screen.getByText('Print completed!')).toBeInTheDocument()
  })

  it('shows printer name in line 1', () => {
    renderFlat(makeActivity({ eventType: 'PrintCompleted', resourceName: 'Bambu X1C', description: 'Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Bambu X1C')).toBeInTheDocument()
  })

  it('shows tray used grams in line 2 (no remaining spool weight)', () => {
    renderFlat(makeActivity({
      eventType: 'PrintCompleted',
      resourceName: 'Bambu X1C',
      description: 'Bracket_v2.3mf — 15.3g used',
      snapshot: {
        brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 600,
        gramsUsed: 15.3,
        loadedSpools: [{
          slot: 0, isLoaded: true, colorHex: '#E8E8E8', plannedGrams: 15.3, usedGrams: 15.3, weight: 600, isActive: true,
        }],
      },
    }))
    expect(screen.getByText('T1')).toBeInTheDocument()
    expect(screen.getByText('15.3g')).toBeInTheDocument()
    expect(screen.queryByText('600g')).not.toBeInTheDocument()
  })

  it('shows grams used badge from description', () => {
    renderFlat(makeActivity({
      eventType: 'PrintCompleted',
      resourceName: 'Bambu X1C',
      description: 'Bracket_v2.3mf — 15.3g used',
      snapshot: {
        brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 600,
        gramsUsed: 15.3,
        loadedSpools: [{
          slot: 0, isLoaded: true, colorHex: '#E8E8E8', usedGrams: 15.3, weight: 600, isActive: true,
        }],
      },
    }))
    expect(screen.getByText('15.3g')).toBeInTheDocument()
    expect(screen.getByText('used')).toBeInTheDocument()
  })

  it('shows file name in line 3', () => {
    renderFlat(makeActivity({ eventType: 'PrintCompleted', resourceName: 'Bambu X1C', description: 'Bracket_v2.3mf — 15.3g used', snapshot: null }))
    expect(screen.getByText('Bracket_v2.3mf')).toBeInTheDocument()
  })
})

describe('ActivityCard flat — print started (new design)', () => {
  it('shows the print started action label', () => {
    renderFlat(makeActivity({ eventType: 'PrintStarted', resourceName: 'Bambu X1C', description: 'printing - Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Print started')).toBeInTheDocument()
  })

  it('shows printer name in line 1', () => {
    renderFlat(makeActivity({ eventType: 'PrintStarted', resourceName: 'Bambu X1C', description: 'printing - Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Bambu X1C')).toBeInTheDocument()
  })

  it('shows tray planned grams with ~ in line 2', () => {
    renderFlat(makeActivity({
      eventType: 'PrintStarted',
      resourceName: 'Bambu X1C',
      description: 'printing - Bracket_v2.3mf',
      snapshot: {
        brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 800,
        loadedSpools: [{
          slot: 0, isLoaded: true, brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8',
          material: 'PLA', weight: 800, plannedGrams: 12, isActive: true,
        }],
      },
    }))
    expect(screen.getByText('T1')).toBeInTheDocument()
    expect(screen.getByText('~12g')).toBeInTheDocument()
    expect(screen.queryByText('800g')).not.toBeInTheDocument()
  })

  it('shows Printing badge and stripped file name in line 3', () => {
    renderFlat(makeActivity({ eventType: 'PrintStarted', resourceName: 'Bambu X1C', description: 'printing - Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Printing')).toBeInTheDocument()
    expect(screen.getByText('Bracket_v2.3mf')).toBeInTheDocument()
  })

  it('shows estimated time before Printing badge in line 3', () => {
    renderFlat(makeActivity({
      eventType: 'PrintStarted',
      resourceName: 'Bambu X1C',
      description: 'printing - Bracket_v2.3mf',
      snapshot: { brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 800, estimatedMins: 135 },
    }))
    expect(screen.getByText('2h 15m')).toBeInTheDocument()
    expect(screen.getByText('Printing')).toBeInTheDocument()
    expect(screen.getByText('Bracket_v2.3mf')).toBeInTheDocument()
  })

  it('does not show remaining spool weight next to planned grams', () => {
    renderFlat(makeActivity({
      eventType: 'PrintStarted',
      resourceName: 'Bambu X1C',
      description: 'printing - Bracket_v2.3mf',
      snapshot: {
        brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 800,
        loadedSpools: [{
          slot: 0, isLoaded: true, colorHex: '#E8E8E8', weight: 800, plannedGrams: 12, isActive: true,
        }],
      },
    }))
    expect(screen.getByText('~12g')).toBeInTheDocument()
    expect(screen.queryByText('800g')).not.toBeInTheDocument()
  })

  it('does not show used weight badge', () => {
    renderFlat(makeActivity({
      eventType: 'PrintStarted',
      resourceName: 'Bambu X1C',
      description: 'printing - Bracket_v2.3mf',
      snapshot: { brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 800 },
    }))
    expect(screen.queryByText('used')).not.toBeInTheDocument()
  })
})

describe('ActivityCard flat — print paused (new design)', () => {
  it('shows print paused action label', () => {
    renderFlat(makeActivity({ eventType: 'PrintPaused', resourceName: 'Bambu X1C', description: 'paused Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Print paused')).toBeInTheDocument()
  })

  it('shows printer name in line 1', () => {
    renderFlat(makeActivity({ eventType: 'PrintPaused', resourceName: 'Bambu X1C', description: 'paused Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Bambu X1C')).toBeInTheDocument()
  })

  it('shows remaining time and label in line 2 when snapshot has estimatedMins', () => {
    renderFlat(makeActivity({
      eventType: 'PrintPaused',
      resourceName: 'Bambu X1C',
      description: 'paused Bracket_v2.3mf',
      snapshot: { estimatedMins: 90 },
    }))
    expect(screen.getByText('1h 30m')).toBeInTheDocument()
    expect(screen.getByText('remains')).toBeInTheDocument()
  })

  it('shows 0h Xm format when under 60 minutes', () => {
    renderFlat(makeActivity({
      eventType: 'PrintPaused',
      resourceName: 'Bambu X1C',
      description: 'paused Bracket_v2.3mf',
      snapshot: { estimatedMins: 15 },
    }))
    expect(screen.getByText('0h 15m')).toBeInTheDocument()
  })

  it('does not show spool brand in line 2', () => {
    renderFlat(makeActivity({
      eventType: 'PrintPaused',
      resourceName: 'Bambu X1C',
      description: 'paused Bracket_v2.3mf',
      snapshot: { brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 800, estimatedMins: 90 },
    }))
    expect(screen.queryByText('Bambu Lab')).not.toBeInTheDocument()
  })

  it('shows file name in line 3 with prefix stripped', () => {
    renderFlat(makeActivity({ eventType: 'PrintPaused', resourceName: 'Bambu X1C', description: 'paused Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Bracket_v2.3mf')).toBeInTheDocument()
  })

  it('does not show used weight badge', () => {
    renderFlat(makeActivity({ eventType: 'PrintPaused', resourceName: 'Bambu X1C', description: 'paused Bracket_v2.3mf', snapshot: null }))
    expect(screen.queryByText('used')).not.toBeInTheDocument()
  })
})

describe('ActivityCard flat — print resumed (new design)', () => {
  it('shows print resumed action label', () => {
    renderFlat(makeActivity({ eventType: 'PrintResumed', resourceName: 'Bambu X1C', description: 'resumed Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Print resumed')).toBeInTheDocument()
  })

  it('shows printer name in line 1', () => {
    renderFlat(makeActivity({ eventType: 'PrintResumed', resourceName: 'Bambu X1C', description: 'resumed Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Bambu X1C')).toBeInTheDocument()
  })

  it('shows tray planned grams in line 2', () => {
    renderFlat(makeActivity({
      eventType: 'PrintResumed',
      resourceName: 'Bambu X1C',
      description: 'resumed Bracket_v2.3mf',
      snapshot: {
        brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 800,
        loadedSpools: [{
          slot: 0, isLoaded: true, colorHex: '#E8E8E8', plannedGrams: 12, weight: 800, isActive: true,
        }],
      },
    }))
    expect(screen.getByText('T1')).toBeInTheDocument()
    expect(screen.getByText('~12g')).toBeInTheDocument()
  })

  it('shows file name in line 3 with prefix stripped', () => {
    renderFlat(makeActivity({ eventType: 'PrintResumed', resourceName: 'Bambu X1C', description: 'resumed Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Bracket_v2.3mf')).toBeInTheDocument()
  })

  it('does not show used weight badge', () => {
    renderFlat(makeActivity({ eventType: 'PrintResumed', resourceName: 'Bambu X1C', description: 'resumed Bracket_v2.3mf', snapshot: null }))
    expect(screen.queryByText('used')).not.toBeInTheDocument()
  })
})

describe('ActivityCard flat — print failed (new design)', () => {
  it('shows print failed action label', () => {
    renderFlat(makeActivity({ eventType: 'PrintFailed', resourceName: 'Bambu X1C', description: 'failed: Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Print failed')).toBeInTheDocument()
  })

  it('shows printer name in line 1', () => {
    renderFlat(makeActivity({ eventType: 'PrintFailed', resourceName: 'Bambu X1C', description: 'failed: Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Bambu X1C')).toBeInTheDocument()
  })

  it('shows tray planned grams in line 2', () => {
    renderFlat(makeActivity({
      eventType: 'PrintFailed',
      resourceName: 'Bambu X1C',
      description: 'failed: Bracket_v2.3mf',
      snapshot: {
        brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 800,
        loadedSpools: [{
          slot: 0, isLoaded: true, colorHex: '#E8E8E8', plannedGrams: 12, weight: 800, isActive: true,
        }],
      },
    }))
    expect(screen.getByText('T1')).toBeInTheDocument()
    expect(screen.getByText('~12g')).toBeInTheDocument()
  })

  it('shows file name in line 3 with prefix stripped', () => {
    renderFlat(makeActivity({ eventType: 'PrintFailed', resourceName: 'Bambu X1C', description: 'failed: Bracket_v2.3mf', snapshot: null }))
    expect(screen.getByText('Bracket_v2.3mf')).toBeInTheDocument()
  })

  it('does not show used weight badge', () => {
    renderFlat(makeActivity({ eventType: 'PrintFailed', resourceName: 'Bambu X1C', description: 'failed: Bracket_v2.3mf', snapshot: null }))
    expect(screen.queryByText('used')).not.toBeInTheDocument()
  })
})

describe('ActivityCard flat — printer/brand event', () => {
  it('shows the resource summary in line 2', () => {
    renderFlat(makeActivity({
      eventType: 'PrinterAdded',
      resourceName: 'Bambu X1C',
      resourceType: 'Printer',
      snapshot: null,
    }))
    expect(screen.getByText(/Bambu X1C/)).toBeInTheDocument()
  })

  it('does not show a weight row', () => {
    renderFlat(makeActivity({
      eventType: 'PrinterAdded',
      resourceName: 'Bambu X1C',
      resourceType: 'Printer',
      snapshot: null,
    }))
    expect(screen.queryByText(/remaining/i)).not.toBeInTheDocument()
  })
})

describe('ActivityCard flat — NFC event', () => {
  const nfcActivity = makeActivity({
    eventType: 'NfcTagRegistered',
    resourceName: '04:97:EC:A0:77:26:81',
    resourceType: 'NfcTag',
    description: 'Registered NFC tag 04:97:EC:A0:77:26:81 to Bambu Lab Jade White PLA',
    snapshot: {
      brand: 'Bambu Lab',
      colorName: 'Jade White',
      colorHex: '#E8E8E8',
      material: 'PLA',
      weight: 750,
    },
  })

  it('shows the NFC registered action label', () => {
    renderFlat(nfcActivity)
    expect(screen.getByText('NFC tag registered')).toBeInTheDocument()
  })

  it('shows brand and color name in line 2 from snapshot', () => {
    renderFlat(nfcActivity)
    expect(screen.getByText('Bambu Lab')).toBeInTheDocument()
    expect(screen.getByText('Jade White')).toBeInTheDocument()
  })

  it('does not show material badge in line 2 from snapshot', () => {
    renderFlat(nfcActivity)
    expect(screen.queryByText('PLA')).not.toBeInTheDocument()
  })

  it('shows tag UID in line 3', () => {
    renderFlat(nfcActivity)
    expect(screen.getByText('04:97:EC:A0:77:26:81')).toBeInTheDocument()
    expect(screen.getByText(/Tag UID/i)).toBeInTheDocument()
  })

  it('shows tag UID even when no snapshot', () => {
    renderFlat({ ...nfcActivity, snapshot: null })
    expect(screen.getByText('04:97:EC:A0:77:26:81')).toBeInTheDocument()
  })

  it('shows full spool name from description in line 2 when no snapshot (no material badge)', () => {
    const noSnap = {
      ...nfcActivity,
      snapshot: null,
      description: 'Registered NFC tag 04:97:EC:A0:77:26:81 to Bambu Lab Jade White PLA',
    }
    renderFlat(noSnap)
    expect(screen.getByText('Bambu Lab Jade White PLA')).toBeInTheDocument()
  })
})

describe('ActivityCard row — single line (activity log)', () => {
  function renderRow(activity: Activity) {
    return render(<ActivityCard activity={activity} row />)
  }

  it('shows print started with DB load detail, file, planned grams, and duration', () => {
    renderRow(makeActivity({
      eventType: 'PrintStarted',
      resourceName: 'Bambu X1C',
      description: 'printing - Bracket_v2.3mf',
      snapshot: {
        brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8', material: 'PLA', weight: 800,
        estimatedMins: 135, estimatedGrams: 12,
        printFileName: 'Bracket_v2.3mf',
        hasAms: false,
        loadedSpools: [{
          slot: 0, isLoaded: true, brand: 'Bambu Lab', colorName: 'Jade White', colorHex: '#E8E8E8',
          material: 'PLA', weight: 800, plannedGrams: 12, isActive: true,
        }],
      },
    }))
    expect(screen.getByText('Print started')).toBeInTheDocument()
    expect(screen.getByText('Bambu X1C')).toBeInTheDocument()
    // INFO: 12.00g will use · 2h 15m · Bracket_v2.3mf
    expect(screen.getByText('12.00g')).toBeInTheDocument()
    expect(screen.getByText('will use')).toBeInTheDocument()
    expect(screen.getByText('2h 15m')).toBeInTheDocument()
    expect(screen.getByText('Bracket_v2.3mf')).toBeInTheDocument()
    // Non-AMS: load detail shows tray chip + planned grams only (no remaining spool weight)
    expect(screen.getByText('T1')).toBeInTheDocument()
    expect(screen.getByText('~12g')).toBeInTheDocument()
    expect(screen.queryByText('800g')).not.toBeInTheDocument()
  })

  it('shows AMS trays from DB snapshot on print started', () => {
    renderRow(makeActivity({
      eventType: 'PrintStarted',
      resourceName: 'Garage A1',
      description: 'printing - part.3mf',
      snapshot: {
        brand: 'Polymaker', colorName: 'White', colorHex: '#fff', material: 'PLA', weight: 800,
        estimatedMins: 60, estimatedGrams: 12.38,
        printFileName: 'part.3mf',
        hasAms: true,
        loadedSpools: [
          { slot: 0, isLoaded: true, colorHex: '#fff', plannedGrams: 12, weight: 1000, isActive: true },
          { slot: 1, isLoaded: false },
          { slot: 2, isLoaded: true, colorHex: '#c52c18', plannedGrams: 0.38, weight: 988, isActive: false },
          { slot: 3, isLoaded: false },
        ],
      },
    }))
    expect(screen.getByText('Garage A1')).toBeInTheDocument()
    expect(screen.getByText('T1')).toBeInTheDocument()
    expect(screen.getByText('T3')).toBeInTheDocument()
    expect(screen.getByText('~12g')).toBeInTheDocument()
    expect(screen.getByText('~0.38g')).toBeInTheDocument()
    // INFO: 12.38g will use · 1h · part.3mf
    expect(screen.getByText('12.38g')).toBeInTheDocument()
    expect(screen.getByText('1h')).toBeInTheDocument()
    expect(screen.getByText('part.3mf')).toBeInTheDocument()
  })

  it('shows used tray grams without ~ on print completed', () => {
    renderRow(makeActivity({
      eventType: 'PrintCompleted',
      resourceName: 'Garage A1',
      description: 'part.3mf — 12.38g used',
      snapshot: {
        hasAms: true,
        gramsUsed: 12.38,
        durationMins: 45,
        printFileName: 'part.3mf',
        loadedSpools: [
          { slot: 0, isLoaded: true, colorHex: '#fff', plannedGrams: 12, usedGrams: 12, weight: 988, isActive: true },
          { slot: 1, isLoaded: false },
          { slot: 2, isLoaded: true, colorHex: '#c52c18', plannedGrams: 0.38, usedGrams: 0.38, weight: 987.62, isActive: false },
          { slot: 3, isLoaded: false },
        ],
      },
    }))
    expect(screen.getByText('Print completed!')).toBeInTheDocument()
    expect(screen.getByText('T1')).toBeInTheDocument()
    expect(screen.getByText('12g')).toBeInTheDocument()
    expect(screen.queryByText('~12g')).not.toBeInTheDocument()
    expect(screen.getByText('0.38g')).toBeInTheDocument()
    expect(screen.queryByText('~0.38g')).not.toBeInTheDocument()
    expect(screen.getByText('used')).toBeInTheDocument()
  })

  it('shows spool scanned with weight and location inline', () => {
    renderRow(makeActivity({
      snapshot: { brand: 'Polymaker', colorName: 'White', colorHex: '#fff', material: 'PLA', weight: 1000, stockLocation: 'Drawer B1' },
    }))
    expect(screen.getByText('Spool scanned')).toBeInTheDocument()
    expect(screen.getByText('Polymaker')).toBeInTheDocument()
    expect(screen.getByText('1000g')).toBeInTheDocument()
    expect(screen.getByText('Drawer B1')).toBeInTheDocument()
  })
})
