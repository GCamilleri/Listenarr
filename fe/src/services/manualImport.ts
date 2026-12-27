/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 */
import { showConfirm } from '@/composables/confirmService'
import { apiService } from '@/services/api'
import type { ManualImportRequest, ManualImportResult } from '@/types'

const ALREADY_HAS_FILES = 'audiobook_already_has_files'

type ManualImportResponse = Awaited<ReturnType<typeof apiService.startManualImport>>

function mergeQuestion(refused: ManualImportResult[]): string {
  const titles = [...new Set(refused.map((result) => result.audiobook?.title).filter(Boolean))]
  const book = titles.length === 1 ? `"${titles[0]}"` : 'The matched book'
  const files = refused.length === 1 ? 'the new file is' : `the ${refused.length} new files are`
  return (
    `${book} already has files, and nothing in the tags or names shows that ${files} the same book. ` +
    'If the match is wrong, two books end up mixed in one folder.'
  )
}

// Runs a manual import. The server refuses files that would join a book that already has files
// without showing that they are the same book; ask, and send only those again when confirmed.
export async function startConfirmedManualImport(
  request: ManualImportRequest,
): Promise<ManualImportResponse> {
  const response = await apiService.startManualImport(request)
  const refused = (response.results ?? []).filter(
    (result) => !result.success && result.warningCode === ALREADY_HAS_FILES,
  )
  if (refused.length === 0) return response

  const refusedPaths = new Set(refused.map((result) => result.sourcePath))
  const items = request.items?.filter((item) => refusedPaths.has(item.fullPath)) ?? []
  if (
    items.length === 0 ||
    !(await showConfirm(mergeQuestion(refused), 'Add to a book that has files?', {
      confirmText: 'Add files',
      danger: true,
    }))
  ) {
    return response
  }

  const retry = await apiService.startManualImport({
    ...request,
    items,
    allowMergeIntoExistingAudiobook: true,
  })
  return {
    ...response,
    importedCount: response.importedCount + retry.importedCount,
    results: [
      ...(response.results ?? []).filter((result) => !refused.includes(result)),
      ...(retry.results ?? []),
    ],
  }
}
