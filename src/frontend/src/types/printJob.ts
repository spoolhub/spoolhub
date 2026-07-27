export interface PrintJobFilamentResponse {
  id: string
  spoolId: string | null
  colorName: string | null
  colorHex: string | null
  material: string | null
  gramsUsed: number
  slotIndex: number
}

export interface PrintJobResponse {
  id: string
  printerId: string
  printerName: string | null
  spoolId: string | null
  spoolBrand: string | null
  spoolColorName: string | null
  spoolColorHex: string | null
  spoolMaterial: string | null
  /** AMS tray flags on this job. Spool UID comes from Printer.TrayNSpoolId when active. */
  tray1Active: boolean
  tray1Weight: number | null
  tray2Active: boolean
  tray2Weight: number | null
  tray3Active: boolean
  tray3Weight: number | null
  tray4Active: boolean
  tray4Weight: number | null
  extraActive: boolean
  extraWeight: number | null
  printFileName: string | null
  taskId: string | null
  status: 'running' | 'paused' | 'finished' | 'failed' | 'cancelled' | 'unknown'
  gramsUsed: number
  /** Slicer/cloud planned usage (g), available while the print is still running. */
  estimatedGrams: number | null
  filamentDeducted: boolean
  startedAt: string
  finishedAt: string | null
  estimatedFinishTime: number | null
  source: string
  notes: string | null
  filaments: PrintJobFilamentResponse[]
}

export interface PrintJobPagedResponse {
  total: number
  page: number
  limit: number
  jobs: PrintJobResponse[]
}
