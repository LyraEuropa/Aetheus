// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.Components.Git;

[ApiController]
[Route("git")]
public class GitSmartHttpController(
    IGitSmartHttpService smartHttp, IResourceAuthorizationService authz, IOptions<GitLightOptions> options,
    TimeProvider timeProvider)
    : ControllerBase
{
    [Authorize(AuthenticationSchemes = GitBasicAuthenticationHandler.SchemeName)]
    [HttpGet("{projectId:int}/{slug}.git/info/refs")]
    public async Task<IActionResult> GetInfoRefs(int projectId, string slug, [FromQuery] string service, CancellationToken ct)
    {
        var required = string.Equals(service, "git-receive-pack", StringComparison.Ordinal) ? Permission.Write : Permission.Read;
        if (!(required == Permission.Read && IsRunScoped(projectId))
            && !await authz.HasPermissionAsync(User, ResourceType.Project, projectId, required, ct))
            return Forbid();

        var result = await smartHttp.GetInfoRefsAsync(projectId, slug, service, ct);
        if (result is null) return NotFound();

        return File(result.Value.Body, result.Value.ContentType);
    }

    [Authorize(AuthenticationSchemes = GitBasicAuthenticationHandler.SchemeName)]
    [HttpPost("{projectId:int}/{slug}.git/git-upload-pack")]
    public async Task<IActionResult> UploadPack(int projectId, string slug, CancellationToken ct)
    {
        if (!IsRunScoped(projectId)
            && !await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Read, ct))
            return Forbid();

        var result = await ExecuteServiceAsync(
            projectId, slug, "git-upload-pack", GitSmartHttpRequestBody.MaximumDecompressedBytes, ct);
        if (result is null) return NotFound();

        return new FileStreamResult(result.Body, result.ContentType);
    }

    [Authorize(AuthenticationSchemes = GitBasicAuthenticationHandler.SchemeName)]
    [HttpPost("{projectId:int}/{slug}.git/git-receive-pack")]
    // Git pushes carry packfiles in the HTTP body, far over the Kestrel default (10 MiB). The limit of a push is
    // GitLightOptions.MaximumPushBytes, enforced while the body is read so that git is told why; Kestrel's own bound,
    // scoped to receive-pack, only caps what a refused push may still send.
    [RequestSizeLimit(GitSmartHttpRequestBody.MaximumRefusedPushBytes)]
    public async Task<IActionResult> ReceivePack(int projectId, string slug, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, projectId, Permission.Write, ct))
            return Forbid();

        var result = await ExecuteServiceAsync(
            projectId, slug, "git-receive-pack", options.Value.MaximumPushBytes, ct);
        if (result is null) return NotFound();

        if (result.NothingPushed)
        {
            // What a refused push still sends: git, and Apache in front of us, read the answer only once the whole
            // body is sent.
            await DiscardBodyAsync(ct);
        }
        else
        {
            // Mark as pushed after successful receive
            await smartHttp.MarkPushedAsync(projectId, slug, result.UpdatedRefs, ct, User.Identity?.Name);
        }

        return new FileStreamResult(result.Body, result.ContentType);
    }

    private async Task DiscardBodyAsync(CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(BackendRuntimeDefaults.GitRefusedPushDiscardTimeout, timeProvider);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await Request.Body.CopyToAsync(Stream.Null, either.Token);
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new BadHttpRequestException(
                "The rest of a refused Git push took too long to arrive.", StatusCodes.Status408RequestTimeout, ex);
        }
    }

    // A pipeline-run clone token (GitRunCloneToken) authorises READ access to exactly the project it
    // was minted for - never write - so the run can clone its own mirror without a real user grant.
    private bool IsRunScoped(int projectId) =>
        User.HasClaim(GitBasicAuthenticationHandler.RunScopeClaim, projectId.ToString());

    private async Task<GitSmartHttpResponse?> ExecuteServiceAsync(
        int projectId,
        string slug,
        string service,
        long maximumBytes,
        CancellationToken ct)
    {
        await using var body = GitSmartHttpRequestBody.Open(Request, maximumBytes);
        return await smartHttp.ExecuteServiceAsync(projectId, slug, service, body, ct);
    }
}
