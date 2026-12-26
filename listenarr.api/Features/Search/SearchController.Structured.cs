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
using System.Text.Json;
using Listenarr.Application.Metadata.Core;
using Microsoft.AspNetCore.Mvc;

namespace Listenarr.Api.Features.Search
{
    public partial class SearchController
    {
        /// <summary>
        /// Perform a combined metadata and indexer search using a structured request body.
        /// Supports simple (metadata-only) and advanced (indexer) search modes.
        /// </summary>
        /// <param name="reqJson">Search request JSON with query, mode, region, and optional filters.</param>
        /// <param name="simplified">When true (default), return simplified metadata for the "Add New" workflow.</param>
        [HttpPost]
        public async Task<ActionResult<object>> Search([FromBody] JsonElement reqJson, [FromQuery] bool? simplified = null)
        {
            using var providerFailures = MetadataLookupFailureScope.Begin();
            var result = await _structuredSearchWorkflow.ExecuteAsync(reqJson, simplified, HttpContext);
            if (!result.Succeeded)
            {
                return BadRequest(result.Payload);
            }

            // Every fallback has had its turn by now. Answering a provider outage with 200 and an
            // empty array would tell the caller that the book does not exist, and Library Import
            // would mark the row searched and never come back to it.
            if (providerFailures.HasFailure && result.Payload is System.Collections.ICollection { Count: 0 })
            {
                _logger.LogWarning("Metadata search found nothing while a provider was failing; reporting unavailable rather than zero matches");
                return StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new { message = "The metadata provider did not respond. This is not a confirmed zero-match; retry shortly." });
            }

            return Ok(result.Payload);
        }
    }
}
