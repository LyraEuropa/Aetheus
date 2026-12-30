// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Http;

namespace Aetheus.Back.Components.Git;

/// <summary>A git request body went over its limit while it was read. A push answers it with
/// <see cref="GitPushRefusal"/>; anywhere else it stays an HTTP 413.</summary>
internal sealed class GitRequestTooLargeException() : BadHttpRequestException(
    "The decompressed Git request body exceeds the permitted size.", StatusCodes.Status413PayloadTooLarge);
