import { render, screen, waitFor, fireEvent, act } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import AddSpoolPage from '@/pages/AddSpoolPage'
import { withNotificationsProvider } from '../utils/withNotificationsProvider'

vi.mock('@/api/spools', () => ({ spoolsApi: { add: vi.fn(), getAll: vi.fn(), assignPrinter: vi.fn() } }))
vi.mock('@/api/spoolProfiles', () => ({ spoolProfilesApi: { getAll: vi.fn() } }))
vi.mock('@/api/nfc', () => ({ scanTag: vi.fn(), registerTag: vi.fn() }))
vi.mock('@/api/filaments', () => ({ filamentsApi: { getAll: vi.fn(), refresh: vi.fn() } }))
vi.mock('@/api/brands', () => ({ brandsApi: { getAll: vi.fn(), searchOfd: vi.fn(), add: vi.fn() } }))
vi.mock('@/api/printers', () => ({ printersApi: { getAll: vi.fn() } }))
vi.mock('@/api/locations', () => ({ locationsApi: { getAll: vi.fn(), add: vi.fn() } }))

// Mock the SpoolHub Agent hook: expose the tag callback so tests can fire scans,
// and let each test control the reader state.
let agentState = 'ready'
let fireTagScan: ((uid: string) => void) | null = null
vi.mock('@/hooks/useAgentNfc', () => ({
  useAgentNfc: (onTagFound: (uid: string) => void) => {
    fireTagScan = onTagFound
    return {
      state: agentState,
      readerName: 'ACS ACR122U',
      reload: vi.fn(),
      dismissInstallPrompt: vi.fn(),
      disconnect: vi.fn(),
    }
  },
}))

import { spoolsApi } from '@/api/spools'
import { spoolProfilesApi } from '@/api/spoolProfiles'
import { scanTag, registerTag } from '@/api/nfc'
import { filamentsApi } from '@/api/filaments'
import { brandsApi } from '@/api/brands'
import { printersApi } from '@/api/printers'
import { locationsApi } from '@/api/locations'

const MOCK_FILAMENT = {
  brand: 'Bambu Lab',
  filamentName: 'PLA Basic',
  material: 'PLA',
  colorName: 'Jade White',
  colorHex: '#E8E8E8',
  density: 1.24,
  extruderMin: 190,
  extruderMax: 230,
  bedMin: 35,
  bedMax: 60,
  variantColors: null,
  diameterTolerance: null,
  discontinued: false,
  dataSheetUrl: null,
  safetySheetUrl: null,
}

const MOCK_PROFILE = {
  id: 'profile-1',
  name: 'Bambu PLA Jade White',
  brand: 'Bambu Lab',
  material: 'PLA',
  colorName: 'Jade White',
  colorHex: '#E8E8E8',
  initialWeightG: 1000,
  spoolWeightG: 250,
  lowStockThresholdG: 120,
  density: 1.24,
  diameterTolerance: 1.75,
  extruderMin: 190,
  extruderMax: 230,
  bedMin: 35,
  bedMax: 60,
  price: 29.99,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
  spoolCount: 3,
}

const MOCK_LOCATION = {
  id: 'loc-1',
  name: 'Shelf A1',
  type: 'shelf' as const,
  capacity: 12,
  humidity: null,
  createdAt: '2026-01-01T00:00:00Z',
}

const createdSpool = {
  id: 'spool-999',
  brand: 'Bambu Lab',
  material: 'PLA',
  colorName: 'Jade White',
  colorHex: '#E8E8E8',
  initialWeightG: 1000,
  currentWeightG: 1000,
  spoolWeightG: 200,
  lowStockThresholdG: 100,
  isActive: false,
  isArchived: false,
  createdAt: '2026-01-01T00:00:00Z',
  lastScannedAt: null,
  notes: null,
  density: 1.24,
  extruderMin: 190,
  extruderMax: 230,
  bedMin: 35,
  bedMax: 60,
  hasNfcTag: false,
  nfcTagUid: null,
  nfcTagUids: [],
  printerId: null,
  printerName: null,
  amsSlot: null,
  price: null,
  stockLocation: null,
}

const MOCK_PRINTER_AMS = {
  id: 'printer-1', name: 'X1 Carbon', brand: 'Bambu Lab', model: 'X1C',
  serialNumber: null, ipAddress: '', port: null, protocol: 'lan', hasAms: true,
  createdAt: '2026-01-01T00:00:00Z',
  tray1Spool: { id: 's1', brand: 'Bambu Lab', material: 'PLA', colorName: 'Galaxy Black', colorHex: '#222222' },
  tray2Spool: null, tray3Spool: null, tray4Spool: null, extraSpool: null,
  tray1RemainPct: null, tray2RemainPct: null, tray3RemainPct: null, tray4RemainPct: null,
  tray1Occupied: false, tray2Occupied: false, tray3Occupied: false, tray4Occupied: false,
  extraSpoolOccupied: null, extraSpoolRemainPct: null,
  tray1Mqtt: null, tray2Mqtt: null, tray3Mqtt: null, tray4Mqtt: null, extraMqtt: null,
}

const MOCK_PRINTER_NO_AMS = {
  ...MOCK_PRINTER_AMS, id: 'printer-2', name: 'Ender 3', brand: 'Creality', model: 'Ender-3',
  hasAms: false, tray1Spool: null,
}

// Include all routes that AddSpoolPage navigates between
function renderPage(path = '/spools/add') {
  return render(
    withNotificationsProvider(
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/spools/add" element={<AddSpoolPage />} />
          <Route path="/spools/add/manual" element={<AddSpoolPage />} />
          <Route path="/spools/add/nfctag" element={<AddSpoolPage />} />
          <Route path="/spools/:id" element={<div>Spool detail</div>} />
          <Route path="/scan" element={<div>Scan result</div>} />
          <Route path="/spools" element={<div>Spools list</div>} />
          <Route path="/" element={<div>Home</div>} />
        </Routes>
      </MemoryRouter>,
    ),
  )
}

// From the pick step: choose brand + material, then click the filament card
async function selectFilament() {
  await waitFor(() => screen.getByText('Select brand…'))
  fireEvent.change(screen.getByDisplayValue('Select brand…'), { target: { value: 'Bambu Lab' } })
  await waitFor(() => expect(screen.getByDisplayValue('Select material…')).not.toBeDisabled())
  fireEvent.change(screen.getByDisplayValue('Select material…'), { target: { value: 'PLA Basic' } })
  await waitFor(() => screen.getByText('Jade White', { selector: 'div' }))
  fireEvent.click(screen.getByText('Jade White', { selector: 'div' }))
  await waitFor(() => screen.getByRole('button', { name: /Add spool/ }))
  // Placement is required before save — pick a storage location
  fireEvent.change(screen.getByDisplayValue('Select location…'), { target: { value: 'Shelf A1' } })
  // Spool value is required
  fireEvent.change(screen.getByPlaceholderText('Required'), { target: { value: '24.99' } })
}

function mockDefaults() {
  vi.clearAllMocks()
  agentState = 'ready'
  fireTagScan = null
  vi.mocked(filamentsApi.getAll).mockResolvedValue([MOCK_FILAMENT])
  vi.mocked(filamentsApi.refresh).mockResolvedValue(undefined)
  vi.mocked(brandsApi.getAll).mockResolvedValue([])
  vi.mocked(brandsApi.searchOfd).mockResolvedValue([])
  vi.mocked(brandsApi.add).mockResolvedValue({ id: 'brand-1', name: 'eSUN', domain: '', ofdSlug: 'esun', createdAt: '2026-01-01T00:00:00Z' })
  vi.mocked(spoolProfilesApi.getAll).mockResolvedValue([MOCK_PROFILE])
  vi.mocked(printersApi.getAll).mockResolvedValue([])
  vi.mocked(spoolsApi.getAll).mockResolvedValue([])
  vi.mocked(locationsApi.getAll).mockResolvedValue([MOCK_LOCATION])
  vi.mocked(scanTag).mockResolvedValue({ status: 'unknown', tagUid: '', spool: null, message: null })
}

describe('AddSpoolPage — choose step', () => {
  beforeEach(mockDefaults)

  it('shows the NFC and manual choice cards', () => {
    renderPage()
    expect(screen.getByText('Scan NFC tag')).toBeInTheDocument()
    expect(screen.getByText('Enter manually')).toBeInTheDocument()
  })

  it('shows the scan step listening on the reader when NFC is chosen', async () => {
    renderPage()
    fireEvent.click(screen.getByText('Scan NFC tag'))
    await waitFor(() => expect(screen.getByText('Tap a tag to scan')).toBeInTheDocument())
  })

  it('shows the filament pick step when manual is chosen', async () => {
    renderPage()
    fireEvent.click(screen.getByText('Enter manually'))
    await waitFor(() => expect(screen.getByText('Select brand…')).toBeInTheDocument())
  })

  it('returns to the choose step when back is clicked in the manual pick step', async () => {
    renderPage()
    fireEvent.click(screen.getByText('Enter manually'))
    await waitFor(() => screen.getByText('Select brand…'))
    fireEvent.click(screen.getByRole('button', { name: 'Back' }))
    await waitFor(() => expect(screen.getByText('Enter manually')).toBeInTheDocument())
  })

  it('returns to the scan step when back is clicked in the NFC pick step', async () => {
    renderPage()
    fireEvent.click(screen.getByText('Scan NFC tag'))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('04:AA:BB:CC') })
    await waitFor(() => screen.getByText('Select brand…'))
    fireEvent.click(screen.getByRole('button', { name: 'Back' }))
    await waitFor(() => expect(screen.getByText('Tap a tag to scan')).toBeInTheDocument())
  })
})

describe('AddSpoolPage — scan step (real reader via agent)', () => {
  beforeEach(mockDefaults)

  it('shows the no-reader help when the agent reports no reader', async () => {
    agentState = 'no-reader'
    renderPage()
    fireEvent.click(screen.getByText('Scan NFC tag'))
    await waitFor(() => expect(screen.getByText(/Agent connected — no reader detected/)).toBeInTheDocument())
  })

  it('looks up a scanned tag and moves to pick for an unknown tag', async () => {
    renderPage()
    fireEvent.click(screen.getByText('Scan NFC tag'))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('04:AA:BB:CC') })
    await waitFor(() => expect(scanTag).toHaveBeenCalledWith('04:AA:BB:CC'))
    expect(screen.getByText('Tags on this spool')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Link the other side' })).toBeInTheDocument()
  })

  it('navigates to the scan result when the scanned tag is already registered', async () => {
    vi.mocked(scanTag).mockResolvedValue({ status: 'found', tagUid: '04:AA:BB:CC', spool: createdSpool, message: null })
    renderPage()
    fireEvent.click(screen.getByText('Scan NFC tag'))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('04:AA:BB:CC') })
    await waitFor(() => screen.getByText('Scan result'))
  })

  it('moves to pick with the NFC badge when tagUid arrives via URL', async () => {
    renderPage('/spools/add/nfctag?tagUid=04:AA:BB:CC')
    await waitFor(() => expect(scanTag).toHaveBeenCalledWith('04:AA:BB:CC'))
    await waitFor(() => expect(screen.getByText('Tags on this spool')).toBeInTheDocument())
    expect(screen.getByRole('button', { name: 'Link the other side' })).toBeInTheDocument()
  })
})

describe('AddSpoolPage — link other side', () => {
  beforeEach(mockDefaults)

  async function scanFirstTag(uid = '04:AA:BB:CC') {
    renderPage()
    fireEvent.click(screen.getByText('Scan NFC tag'))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!(uid) })
    await waitFor(() => screen.getByRole('button', { name: 'Link the other side' }))
  }

  it('creates with one tag when the user never scans the other side', async () => {
    vi.mocked(spoolsApi.add).mockResolvedValue(createdSpool)
    vi.mocked(registerTag).mockResolvedValue(undefined)
    await scanFirstTag('04:AA:BB:CC')
    await selectFilament()
    fireEvent.click(screen.getByRole('button', { name: /Add spool/ }))
    await waitFor(() => expect(registerTag).toHaveBeenCalledTimes(1))
    expect(registerTag).toHaveBeenCalledWith('04:AA:BB:CC', 'spool-999')
  })

  it('opens the second-side scan from the add form', async () => {
    await scanFirstTag()
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(screen.getByText('Scan the other side')).toBeInTheDocument())
    expect(screen.getByText(/Flip the spool/)).toBeInTheDocument()
  })

  it('rejects the same UID on the other side', async () => {
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('04:AA:BB:CC') })
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent(/Different side required/))
    expect(screen.getByText('Scan the other side')).toBeInTheDocument()
  })

  it('shows both tags on the form after a distinct second-side scan', async () => {
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('7C:9D:E7:E6') })
    await waitFor(() => expect(screen.getByText('Both sides will be registered.')).toBeInTheDocument())
    expect(screen.queryByRole('button', { name: 'Link the other side' })).not.toBeInTheDocument()
    expect(screen.getByText('7C:9D:E7:E6')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Rescan Side A' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Rescan Side B' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Remove Side B' })).toBeInTheDocument()
  })

  it('rescans Side A and replaces only the primary UID', async () => {
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('7C:9D:E7:E6') })
    await waitFor(() => expect(screen.getByText('Both sides will be registered.')).toBeInTheDocument())

    fireEvent.click(screen.getByRole('button', { name: 'Rescan Side A' }))
    await waitFor(() => expect(screen.getByRole('heading', { name: 'Rescan Side A' })).toBeInTheDocument())
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('11:22:33:44') })
    await waitFor(() => expect(screen.getByText('11:22:33:44')).toBeInTheDocument())
    expect(screen.getByText('7C:9D:E7:E6')).toBeInTheDocument()
  })

  it('rescans Side B and replaces only the secondary UID', async () => {
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('7C:9D:E7:E6') })
    await waitFor(() => expect(screen.getByText('Both sides will be registered.')).toBeInTheDocument())

    fireEvent.click(screen.getByRole('button', { name: 'Rescan Side B' }))
    await waitFor(() => expect(screen.getByRole('heading', { name: 'Rescan Side B' })).toBeInTheDocument())
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('AA:BB:CC:DD') })
    await waitFor(() => expect(screen.getByText('AA:BB:CC:DD')).toBeInTheDocument())
    expect(screen.getByText('04:AA:BB:CC')).toBeInTheDocument()
    expect(screen.queryByText('7C:9D:E7:E6')).not.toBeInTheDocument()
  })

  it('registers both tags when the user scans the other side from the form', async () => {
    vi.mocked(spoolsApi.add).mockResolvedValue(createdSpool)
    vi.mocked(registerTag).mockResolvedValue(undefined)
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('7C:9D:E7:E6') })
    await selectFilament()
    fireEvent.click(screen.getByRole('button', { name: /Add spool/ }))
    await waitFor(() => expect(registerTag).toHaveBeenCalledTimes(2))
    expect(registerTag).toHaveBeenCalledWith('04:AA:BB:CC', 'spool-999')
    expect(registerTag).toHaveBeenCalledWith('7C:9D:E7:E6', 'spool-999')
  })

  it('shows the one-side lead message before linking Side B', async () => {
    await scanFirstTag()
    expect(screen.getByText(/One side is linked/)).toBeInTheDocument()
  })

  it('removes Side B and restores the link-other-side card', async () => {
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('7C:9D:E7:E6') })
    await waitFor(() => expect(screen.getByText('Both sides will be registered.')).toBeInTheDocument())

    fireEvent.click(screen.getByRole('button', { name: 'Remove Side B' }))
    await waitFor(() => expect(screen.getByRole('button', { name: 'Link the other side' })).toBeInTheDocument())
    expect(screen.queryByText('Both sides will be registered.')).not.toBeInTheDocument()
    expect(screen.queryByText('7C:9D:E7:E6')).not.toBeInTheDocument()
    expect(screen.getByText('04:AA:BB:CC')).toBeInTheDocument()
  })

  it('registers only the primary tag after Side B is removed', async () => {
    vi.mocked(spoolsApi.add).mockResolvedValue(createdSpool)
    vi.mocked(registerTag).mockResolvedValue(undefined)
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('7C:9D:E7:E6') })
    await waitFor(() => expect(screen.getByText('Both sides will be registered.')).toBeInTheDocument())
    fireEvent.click(screen.getByRole('button', { name: 'Remove Side B' }))
    await waitFor(() => expect(screen.getByRole('button', { name: 'Link the other side' })).toBeInTheDocument())
    await selectFilament()
    fireEvent.click(screen.getByRole('button', { name: /Add spool/ }))
    await waitFor(() => expect(registerTag).toHaveBeenCalledTimes(1))
    expect(registerTag).toHaveBeenCalledWith('04:AA:BB:CC', 'spool-999')
  })

  it('rejects a Side B UID that is already linked to another spool', async () => {
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    vi.mocked(scanTag).mockResolvedValue({
      status: 'found',
      tagUid: '7C:9D:E7:E6',
      spool: createdSpool,
      message: null,
    })
    await act(async () => { fireTagScan!('7C:9D:E7:E6') })
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent(/already linked to another spool/))
    expect(screen.getByText('Scan the other side')).toBeInTheDocument()
  })

  it('rejects rescan of Side A when the UID matches Side B', async () => {
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('7C:9D:E7:E6') })
    await waitFor(() => expect(screen.getByText('Both sides will be registered.')).toBeInTheDocument())

    fireEvent.click(screen.getByRole('button', { name: 'Rescan Side A' }))
    await waitFor(() => expect(screen.getByRole('heading', { name: 'Rescan Side A' })).toBeInTheDocument())
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('7C:9D:E7:E6') })
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent(/already linked as Side B/))
    expect(screen.getByRole('heading', { name: 'Rescan Side A' })).toBeInTheDocument()
  })

  it('rejects rescan of Side A when the tag is already linked', async () => {
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('7C:9D:E7:E6') })
    await waitFor(() => expect(screen.getByText('Both sides will be registered.')).toBeInTheDocument())

    fireEvent.click(screen.getByRole('button', { name: 'Rescan Side A' }))
    await waitFor(() => expect(screen.getByRole('heading', { name: 'Rescan Side A' })).toBeInTheDocument())
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    vi.mocked(scanTag).mockResolvedValue({
      status: 'found',
      tagUid: '11:22:33:44',
      spool: createdSpool,
      message: null,
    })
    await act(async () => { fireTagScan!('11:22:33:44') })
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent(/already linked to another spool/))
    expect(screen.getByRole('heading', { name: 'Rescan Side A' })).toBeInTheDocument()
  })

  it('returns to the form when back is clicked during scan other side', async () => {
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(screen.getByText('Scan the other side')).toBeInTheDocument())
    fireEvent.click(screen.getByRole('button', { name: 'Back' }))
    await waitFor(() => expect(screen.getByRole('button', { name: 'Link the other side' })).toBeInTheDocument())
    expect(screen.getByText('04:AA:BB:CC')).toBeInTheDocument()
  })

  it('keeps both tags when navigating back from Rescan Side B without a new scan', async () => {
    await scanFirstTag('04:AA:BB:CC')
    fireEvent.click(screen.getByRole('button', { name: 'Link the other side' }))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('7C:9D:E7:E6') })
    await waitFor(() => expect(screen.getByText('Both sides will be registered.')).toBeInTheDocument())

    fireEvent.click(screen.getByRole('button', { name: 'Rescan Side B' }))
    await waitFor(() => expect(screen.getByRole('heading', { name: 'Rescan Side B' })).toBeInTheDocument())
    fireEvent.click(screen.getByRole('button', { name: 'Back' }))
    await waitFor(() => expect(screen.getByText('Both sides will be registered.')).toBeInTheDocument())
    expect(screen.getByText('04:AA:BB:CC')).toBeInTheDocument()
    expect(screen.getByText('7C:9D:E7:E6')).toBeInTheDocument()
  })
})

describe('AddSpoolPage — profiles and catalog', () => {
  beforeEach(mockDefaults)

  it('shows saved profiles by default with a segmented Saved profiles / Catalog control', async () => {
    renderPage('/spools/add/manual')
    await waitFor(() => expect(screen.getByText('Jade White', { selector: 'div' })).toBeInTheDocument())
    expect(screen.getByRole('button', { name: 'Saved profiles' })).toHaveAttribute('aria-pressed', 'true')
    expect(screen.getByRole('button', { name: 'Catalog' })).toHaveAttribute('aria-pressed', 'false')
    expect(screen.getByText('Bambu Lab', { selector: 'div' })).toBeInTheDocument()
    expect(screen.getByText('PLA', { selector: 'span' })).toBeInTheDocument()
    expect(screen.getByText('1000g spool')).toBeInTheDocument()
  })

  it('switches to catalog filaments when a material is selected', async () => {
    renderPage('/spools/add/manual')
    await waitFor(() => screen.getByText('Select brand…'))
    fireEvent.change(screen.getByDisplayValue('Select brand…'), { target: { value: 'Bambu Lab' } })
    await waitFor(() => expect(screen.getByDisplayValue('Select material…')).not.toBeDisabled())
    fireEvent.change(screen.getByDisplayValue('Select material…'), { target: { value: 'PLA Basic' } })
    await waitFor(() => expect(screen.getByRole('button', { name: 'Catalog' })).toHaveAttribute('aria-pressed', 'true'))
    expect(screen.getByText('1 filament')).toBeInTheDocument()
    expect(screen.queryByText('1000g spool')).not.toBeInTheDocument()
  })

  it('returns to saved profiles when the Saved profiles segment is clicked', async () => {
    renderPage('/spools/add/manual')
    await waitFor(() => screen.getByText('Select brand…'))
    fireEvent.change(screen.getByDisplayValue('Select brand…'), { target: { value: 'Bambu Lab' } })
    fireEvent.change(screen.getByDisplayValue('Select material…'), { target: { value: 'PLA Basic' } })
    await waitFor(() => expect(screen.getByRole('button', { name: 'Catalog' })).toHaveAttribute('aria-pressed', 'true'))
    fireEvent.click(screen.getByRole('button', { name: 'Saved profiles' }))
    await waitFor(() => expect(screen.getByRole('button', { name: 'Saved profiles' })).toHaveAttribute('aria-pressed', 'true'))
    expect(screen.getByText('1000g spool')).toBeInTheDocument()
    expect(screen.getByDisplayValue('Select material…')).toHaveValue('')
  })

  it('opens the details form with profile data when a saved profile card is clicked', async () => {
    renderPage('/spools/add/manual')
    await waitFor(() => screen.getByText('Jade White', { selector: 'div' }))
    fireEvent.click(screen.getByText('Jade White', { selector: 'div' }))
    await waitFor(() => screen.getByRole('button', { name: /Add spool/ }))
    expect(screen.getByDisplayValue('190')).toBeInTheDocument()
    expect(screen.getByDisplayValue('230')).toBeInTheDocument()
  })

  it('can add a new storage location from the details form', async () => {
    vi.mocked(locationsApi.add).mockResolvedValue({
      ...MOCK_LOCATION,
      id: 'loc-2',
      name: 'Server Room',
    })
    renderPage('/spools/add/manual')
    await selectFilament()
    fireEvent.change(screen.getByDisplayValue('Shelf A1'), { target: { value: '__add_new' } })
    const input = screen.getByPlaceholderText('Enter new location...')
    fireEvent.change(input, { target: { value: 'Server Room' } })
    fireEvent.click(screen.getByRole('button', { name: 'Add "Server Room"' }))
    await waitFor(() => expect(locationsApi.add).toHaveBeenCalledWith({ name: 'Server Room' }))
    expect(screen.getByDisplayValue('Server Room')).toBeInTheDocument()
  })
})

describe('AddSpoolPage — storage location', () => {
  beforeEach(mockDefaults)

  it('lists database locations and a add-new option in the dropdown', async () => {
    renderPage('/spools/add/manual')
    await selectFilament()
    const dropdown = screen.getByDisplayValue('Shelf A1')
    expect(dropdown).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Shelf A1' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: '+ Add new location' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: 'Drybox 1' })).not.toBeInTheDocument()
  })

  it('shows inline add controls under the dropdown like other location forms', async () => {
    renderPage('/spools/add/manual')
    await selectFilament()
    fireEvent.change(screen.getByDisplayValue('Shelf A1'), { target: { value: '__add_new' } })
    expect(screen.getByDisplayValue('Shelf A1')).toBeInTheDocument()
    expect(screen.getByPlaceholderText('Enter new location...')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Cancel' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Add ""' })).toBeDisabled()
  })

  it('hides the add controls when cancel is clicked', async () => {
    renderPage('/spools/add/manual')
    await selectFilament()
    fireEvent.change(screen.getByDisplayValue('Shelf A1'), { target: { value: '__add_new' } })
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    expect(screen.getByDisplayValue('Shelf A1')).toBeInTheDocument()
    expect(screen.queryByPlaceholderText('Enter new location...')).not.toBeInTheDocument()
  })
})

describe('AddSpoolPage — form', () => {
  beforeEach(mockDefaults)

  it('shows filament cards after selecting brand and material', async () => {
    renderPage('/spools/add/manual')
    await waitFor(() => screen.getByText('Select brand…'))
    fireEvent.change(screen.getByDisplayValue('Select brand…'), { target: { value: 'Bambu Lab' } })
    await waitFor(() => expect(screen.getByDisplayValue('Select material…')).not.toBeDisabled())
    fireEvent.change(screen.getByDisplayValue('Select material…'), { target: { value: 'PLA Basic' } })
    await waitFor(() => screen.getByText('Jade White', { selector: 'div' }))
    expect(screen.getByText('Jade White', { selector: 'div' })).toBeInTheDocument()
  })

  it('shows the details form after clicking a filament card', async () => {
    renderPage('/spools/add/manual')
    await selectFilament()
    expect(screen.getByRole('button', { name: /Add spool/ })).toBeInTheDocument()
  })

  it('disables Add spool until a storage location or printer is chosen', async () => {
    vi.mocked(spoolsApi.add).mockResolvedValue(createdSpool)
    renderPage('/spools/add/manual')
    await waitFor(() => screen.getByText('Select brand…'))
    fireEvent.change(screen.getByDisplayValue('Select brand…'), { target: { value: 'Bambu Lab' } })
    await waitFor(() => expect(screen.getByDisplayValue('Select material…')).not.toBeDisabled())
    fireEvent.change(screen.getByDisplayValue('Select material…'), { target: { value: 'PLA Basic' } })
    await waitFor(() => screen.getByText('Jade White', { selector: 'div' }))
    fireEvent.click(screen.getByText('Jade White', { selector: 'div' }))
    const addBtn = await screen.findByRole('button', { name: /Add spool/ })
    expect(addBtn).toBeDisabled()
    fireEvent.click(addBtn)
    expect(spoolsApi.add).not.toHaveBeenCalled()
    fireEvent.change(screen.getByDisplayValue('Select location…'), { target: { value: 'Shelf A1' } })
    expect(addBtn).not.toBeDisabled()
  })

  it('requires an AMS slot when the chosen printer has an AMS, and shows occupied slots', async () => {
    vi.mocked(printersApi.getAll).mockResolvedValue([MOCK_PRINTER_AMS, MOCK_PRINTER_NO_AMS])
    renderPage('/spools/add/manual')
    await selectFilament()
    fireEvent.click(screen.getByText('Loaded in printer'))
    const addBtn = screen.getByRole('button', { name: /Add spool/ })
    expect(addBtn).toBeDisabled()
    fireEvent.change(screen.getByDisplayValue('Select printer…'), { target: { value: 'printer-1' } })
    await waitFor(() => screen.getByText('Choose AMS slot'))
    // Printer picked but no slot yet — still blocked
    expect(addBtn).toBeDisabled()
    // Slot 1 is occupied and shows its assigned spool; clicking it doesn't select
    fireEvent.click(screen.getByText('Galaxy Black'))
    expect(addBtn).toBeDisabled()
    // Picking a free slot unblocks the save
    fireEvent.click(screen.getAllByText('Empty')[0])
    expect(addBtn).not.toBeDisabled()
  })

  it('does not require a slot for a printer without an AMS', async () => {
    vi.mocked(printersApi.getAll).mockResolvedValue([MOCK_PRINTER_AMS, MOCK_PRINTER_NO_AMS])
    renderPage('/spools/add/manual')
    await selectFilament()
    fireEvent.click(screen.getByText('Loaded in printer'))
    fireEvent.change(screen.getByDisplayValue('Select printer…'), { target: { value: 'printer-2' } })
    await waitFor(() => expect(screen.getByRole('button', { name: /Add spool/ })).not.toBeDisabled())
    expect(screen.queryByText('Choose AMS slot')).not.toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('warns when a non-AMS printer already has a spool loaded', async () => {
    const loadedPrinter = {
      ...MOCK_PRINTER_NO_AMS,
      extraSpool: { id: 's2', brand: 'Prusament', material: 'PETG', colorName: 'Orange', colorHex: '#ff7700' },
    }
    vi.mocked(printersApi.getAll).mockResolvedValue([loadedPrinter])
    renderPage('/spools/add/manual')
    await selectFilament()
    fireEvent.click(screen.getByText('Loaded in printer'))
    fireEvent.change(screen.getByDisplayValue('Select printer…'), { target: { value: 'printer-2' } })
    await waitFor(() => expect(screen.getByRole('alert')).toBeInTheDocument())
    expect(screen.getByRole('alert')).toHaveTextContent('already has Orange loaded')
    // Still allowed to save — it's a warning, not a blocker
    expect(screen.getByRole('button', { name: /Add spool/ })).not.toBeDisabled()
  })

  it('calls spoolsApi.add with correct data on submit', async () => {
    vi.mocked(spoolsApi.add).mockResolvedValue(createdSpool)
    renderPage('/spools/add/manual')
    await selectFilament()
    fireEvent.click(screen.getByRole('button', { name: /Add spool/ }))
    await waitFor(() => expect(spoolsApi.add).toHaveBeenCalledWith(expect.objectContaining({
      brand: 'Bambu Lab',
      material: 'PLA Basic',
      colorName: 'Jade White',
      initialWeightG: 1000,
      price: 24.99,
    })))
  })

  it('shakes and blocks save when spool value is empty', async () => {
    vi.mocked(spoolsApi.add).mockResolvedValue(createdSpool)
    renderPage('/spools/add/manual')
    await selectFilament()
    fireEvent.change(screen.getByPlaceholderText('Required'), { target: { value: '' } })
    fireEvent.click(screen.getByRole('button', { name: /Add spool/ }))
    expect(spoolsApi.add).not.toHaveBeenCalled()
    expect(screen.getByPlaceholderText('Required')).toHaveAttribute('aria-invalid', 'true')
  })

  it('adds as many spools as the quantity field says', async () => {
    vi.mocked(spoolsApi.add).mockResolvedValue(createdSpool)
    renderPage('/spools/add/manual')
    await selectFilament()
    fireEvent.change(screen.getByDisplayValue('1'), { target: { value: '10' } })
    fireEvent.click(screen.getByRole('button', { name: /Add 10 spools/ }))
    await waitFor(() => expect(spoolsApi.add).toHaveBeenCalledTimes(10))
  })

  it('does not call registerTag in manual mode', async () => {
    vi.mocked(spoolsApi.add).mockResolvedValue(createdSpool)
    renderPage('/spools/add/manual')
    await selectFilament()
    fireEvent.click(screen.getByRole('button', { name: /Add spool/ }))
    await waitFor(() => expect(spoolsApi.add).toHaveBeenCalled())
    expect(registerTag).not.toHaveBeenCalled()
  })

  it('registers the scanned tag against the created spool', async () => {
    vi.mocked(spoolsApi.add).mockResolvedValue(createdSpool)
    vi.mocked(registerTag).mockResolvedValue(undefined)
    renderPage()
    fireEvent.click(screen.getByText('Scan NFC tag'))
    await waitFor(() => expect(fireTagScan).not.toBeNull())
    await act(async () => { fireTagScan!('04:AA:BB:CC') })
    await selectFilament()
    fireEvent.click(screen.getByRole('button', { name: /Add spool/ }))
    await waitFor(() => expect(registerTag).toHaveBeenCalledWith('04:AA:BB:CC', 'spool-999'))
  })

  it('shows the saving spinner, then navigates straight to /spools without a confirmation screen', async () => {
    vi.mocked(spoolsApi.add).mockResolvedValue(createdSpool)
    renderPage('/spools/add/manual')
    await selectFilament()
    fireEvent.click(screen.getByRole('button', { name: /Add spool/ }))
    await waitFor(() => expect(screen.getByText('Adding…')).toBeInTheDocument())
    await waitFor(() => screen.getByText('Spools list'), { timeout: 3000 })
    expect(screen.queryByText('Spool added')).not.toBeInTheDocument()
  })
})

describe('AddSpoolPage — add brand', () => {
  beforeEach(mockDefaults)

  it('lists synced brands with filament counts and an add-brand option', async () => {
    renderPage('/spools/add/manual')
    await waitFor(() => screen.getByText('Select brand…'))
    expect(screen.getByRole('option', { name: 'Bambu Lab (1 filament)' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: '+ Add brand' })).toBeInTheDocument()
  })

  it('opens OFD search when add brand is chosen', async () => {
    renderPage('/spools/add/manual')
    await waitFor(() => screen.getByText('Select brand…'))
    fireEvent.change(screen.getByDisplayValue('Select brand…'), { target: { value: '__add__' } })
    expect(screen.getByPlaceholderText('Search Open Filament Database…')).toBeInTheDocument()
  })

  it('searches OFD and syncs a selected brand', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.mocked(brandsApi.searchOfd).mockResolvedValue([
      { name: 'eSUN', slug: 'esun', materialCount: 42 },
    ])
    vi.mocked(filamentsApi.getAll)
      .mockResolvedValueOnce([MOCK_FILAMENT])
      .mockResolvedValue([
        MOCK_FILAMENT,
        { ...MOCK_FILAMENT, brand: 'eSUN', filamentName: 'PLA+', colorName: 'Blue' },
      ])

    renderPage('/spools/add/manual')
    await waitFor(() => screen.getByText('Select brand…'))
    fireEvent.change(screen.getByDisplayValue('Select brand…'), { target: { value: '__add__' } })
    fireEvent.change(screen.getByPlaceholderText('Search Open Filament Database…'), { target: { value: 'esun' } })
    await waitFor(() => expect(brandsApi.searchOfd).toHaveBeenCalledWith('esun', expect.any(AbortSignal)))
    await waitFor(() => screen.getByRole('button', { name: /42 materials/ }))
    fireEvent.click(screen.getByRole('button', { name: /42 materials/ }))
    await waitFor(() => expect(brandsApi.add).toHaveBeenCalledWith({ name: 'eSUN', domain: '', ofdSlug: 'esun' }))
    await waitFor(() => expect(filamentsApi.refresh).toHaveBeenCalled())
    await act(async () => { vi.advanceTimersByTime(2500) })
    await waitFor(() => expect(screen.getByRole('option', { name: 'eSUN (1 filament)' }).selected).toBe(true))
    vi.useRealTimers()
  })
})
