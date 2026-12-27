/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */
import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { ManualImportRequest } from '@/types'

const startManualImport = vi.fn()
const showConfirm = vi.fn()

vi.mock('@/services/api', () => ({ apiService: { startManualImport } }))
vi.mock('@/composables/confirmService', () => ({ showConfirm }))

const request: ManualImportRequest = {
  path: '/in',
  mode: 'interactive',
  action: 'copy',
  items: [
    { fullPath: '/in/a.mp3', matchedAudiobookId: 1 },
    { fullPath: '/in/b.mp3', matchedAudiobookId: 1 },
  ],
}
const firstResponse = {
  importedCount: 1,
  totalCount: 2,
  results: [
    { success: true, sourcePath: '/in/a.mp3' },
    {
      success: false,
      sourcePath: '/in/b.mp3',
      warningCode: 'audiobook_already_has_files',
      error: 'The audiobook already has files',
      audiobook: { title: 'Mistborn' },
    },
  ],
}

describe('startConfirmedManualImport', () => {
  beforeEach(() => vi.resetAllMocks())

  it('sends only the refused files again once the merge is confirmed', async () => {
    const { startConfirmedManualImport } = await import('@/services/manualImport')
    startManualImport.mockResolvedValueOnce(firstResponse).mockResolvedValueOnce({
      importedCount: 1,
      totalCount: 1,
      results: [{ success: true, sourcePath: '/in/b.mp3' }],
    })
    showConfirm.mockResolvedValue(true)

    const response = await startConfirmedManualImport(request)

    expect(showConfirm.mock.calls[0]?.[0]).toContain('"Mistborn" already has files')
    expect(startManualImport).toHaveBeenLastCalledWith({
      ...request,
      items: [request.items![1]],
      allowMergeIntoExistingAudiobook: true,
    })
    expect(response).toMatchObject({ importedCount: 2, totalCount: 2 })
    expect(response.results?.every((result) => result.success)).toBe(true)
  })

  it('keeps the refusal when the merge is declined', async () => {
    const { startConfirmedManualImport } = await import('@/services/manualImport')
    startManualImport.mockResolvedValueOnce(firstResponse)
    showConfirm.mockResolvedValue(false)

    expect(await startConfirmedManualImport(request)).toEqual(firstResponse)
    expect(startManualImport).toHaveBeenCalledTimes(1)
  })

  it('does not ask about other failures', async () => {
    const { startConfirmedManualImport } = await import('@/services/manualImport')
    startManualImport.mockResolvedValueOnce({
      importedCount: 0,
      totalCount: 1,
      results: [{ success: false, sourcePath: '/in/a.mp3', error: 'Source file not found' }],
    })

    await startConfirmedManualImport(request)

    expect(showConfirm).not.toHaveBeenCalled()
  })
})
