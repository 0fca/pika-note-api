using System;
using System.Linq;
using System.Threading;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PikaNoteAPI.Application.Services;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using PikaNoteAPI.Infrastructure.Services.Security;

namespace PikaNoteAPI.Application.Controllers;

public sealed class NoteAskRequest
{
    [Required]
    public Guid BucketId { get; init; }
    [Required, StringLength(500, MinimumLength = 1)]
    public string Question { get; init; } = string.Empty;
}

public sealed record NoteAskError(string Code, string Message, string TraceId);

[ApiController]
[Route("/notes/ask")]
[EnableCors("Base")]
[Authorize(Policy = "AdministratorOrModerator")]
[Tags("NoteAsk")]
public sealed class NoteAskController(NoteAskService service, PdfExportRequestAuthorization origin) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType(typeof(NoteAskResponse), 200)]
    [ProducesResponseType(typeof(NoteAskError), 400)]
    [ProducesResponseType(typeof(NoteAskError), 401)]
    [ProducesResponseType(typeof(NoteAskError), 403)]
    [ProducesResponseType(typeof(NoteAskError), 413)]
    [ProducesResponseType(typeof(NoteAskError), 429)]
    [ProducesResponseType(typeof(NoteAskError), 502)]
    [ProducesResponseType(typeof(NoteAskError), 503)]
    [ProducesResponseType(typeof(NoteAskError), 504)]
    public Task<IActionResult> Ask() => ReadRequest(false, false);

    [HttpPost("evidence")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public Task<IActionResult> Evidence() => ReadRequest(true, false);

    [HttpPost("delegate")]
    [DisableCors]
    [ApiExplorerSettings(IgnoreApi = true)]
    public Task<IActionResult> DelegateEvidence() => ReadRequest(false, true);

    // Authorization-only endpoint for previously disclosed Workspace turns.
    // No evidence, content, titles or grants are returned.
    [HttpPost("delegate/history")]
    [DisableCors]
    [ApiExplorerSettings(IgnoreApi = true)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [RequestSizeLimit(16384)]
    public async Task<IActionResult> AuthorizeHistory()
    {
        var token = ValidatedUserCredential.Get(HttpContext);
        if (string.IsNullOrEmpty(token))
            throw new NoteAskException(401, "NOTE_ASK_AUTHENTICATION", "Valid credentials are required.");
        if (!await origin.IsTrustedMutation(HttpContext) || Startup.CountIdentityCookies(Request) != 0 ||
            Request.Headers.ContainsKey("Origin"))
            throw new NoteAskException(403, "NOTE_EVIDENCE_DELEGATION_DENIED", "Delegation requires bearer authentication.");
        if (Request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
            throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "A JSON request is required.");
        JsonDocument document;
        try { document = await BoundedJson.Read(Request.Body, 16384, HttpContext.RequestAborted); }
        catch (NoteAskException exception) when (exception.Status == 502)
        { throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "Invalid history scope."); }
        using var json = document;
        var root = json.RootElement;
        if (!BoundedJson.HasExactProperties(root, "bucketId", "noteIds") ||
            root.GetProperty("bucketId").ValueKind != JsonValueKind.String ||
            !root.GetProperty("bucketId").TryGetGuid(out var bucket) || bucket == Guid.Empty ||
            root.GetProperty("noteIds").ValueKind != JsonValueKind.Array ||
            root.GetProperty("noteIds").GetArrayLength() > 384)
            throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "Invalid history scope.");
        var ids = new System.Collections.Generic.HashSet<Guid>();
        foreach (var item in root.GetProperty("noteIds").EnumerateArray())
            if (item.ValueKind != JsonValueKind.String || !item.TryGetGuid(out var id) ||
                id == Guid.Empty || !ids.Add(id))
                throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "Invalid history scope.");
        var settings = HttpContext.RequestServices.GetRequiredService<IOptions<NoteAskOptions>>().Value;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.RetrievalSeconds));
        await service.AuthorizeDelegation(token, bucket, deadline.Token);
        var coordinator = HttpContext.RequestServices.GetRequiredService<NoteAskIndexCoordinator>();
        using var gate = NoteAskCapacity.Enter(HttpContext.RequestServices.GetRequiredService<NoteAskCapacity>().Ask);
        await coordinator.AuthorizeHistory(token, bucket, ids.ToArray(), deadline.Token);
        return NoContent();
    }

    private async Task<IActionResult> ReadRequest(bool evidenceOnly, bool issueGrant)
    {
        var token = ValidatedUserCredential.Get(HttpContext);
        if (string.IsNullOrEmpty(token))
            throw new NoteAskException(401, "NOTE_ASK_AUTHENTICATION", "Valid credentials are required.");
        if (!await origin.IsTrustedMutation(HttpContext))
            throw new NoteAskException(403, "NOTE_ASK_ORIGIN", "The request origin is not allowed.");
        if (Request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
            throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "A JSON request is required.");
        if (Request.ContentLength > 8192)
            throw new NoteAskException(413, "NOTE_ASK_TOO_LARGE", "The request exceeds the supported limit.");
        JsonDocument json;
        try { json = await BoundedJson.Read(Request.Body, 8192, HttpContext.RequestAborted); }
        catch (NoteAskException exception) when (exception.Status == 502)
        {
            throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "The request is invalid.");
        }
        using (json)
        {
            var root = json.RootElement;
            if (!BoundedJson.HasExactProperties(root, "bucketId", "question")
                || root.GetProperty("bucketId").ValueKind != JsonValueKind.String
                || !root.GetProperty("bucketId").TryGetGuid(out var bucketId) || bucketId == Guid.Empty
                || root.GetProperty("question").ValueKind != JsonValueKind.String)
                throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "A valid selected bucket and question are required.");
            var question = root.GetProperty("question").GetString()!.Trim();
            if (question.Length is < 1 or > 500 || string.IsNullOrWhiteSpace(question.Trim('*'))
                || question.IndexOf('\0') >= 0)
                throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "The question must contain 1 to 500 characters.");
            if (issueGrant)
            {
                // Delegation is a service-to-service bearer request, not a browser cookie operation.
                if (Startup.CountIdentityCookies(Request) != 0 || Request.Headers.ContainsKey("Origin"))
                    throw new NoteAskException(403, "NOTE_EVIDENCE_DELEGATION_DENIED", "Delegation requires bearer authentication.");
                var codec = HttpContext.RequestServices.GetRequiredService<NoteEvidenceGrantCodec>();
                await service.AuthorizeDelegation(token, bucketId, HttpContext.RequestAborted);
                return Ok(new { accessToken = codec.Issue(token, bucketId, question) });
            }
            if (evidenceOnly)
            {
                var settings = HttpContext.RequestServices.GetRequiredService<IOptions<NoteAskOptions>>().Value;
                var grant = HttpContext.Items[NoteEvidenceGrantCodec.ContextKey] as NoteEvidenceGrant;
                if (settings.DelegationEnabled && settings.RequireDelegatedEvidence && grant is null)
                    throw new NoteAskException(403, "NOTE_EVIDENCE_GRANT_REQUIRED", "A scoped evidence grant is required.");
                if (grant is not null && !grant.Matches(bucketId, question))
                    throw new NoteAskException(403, "NOTE_EVIDENCE_SCOPE_DENIED", "Evidence grant scope does not match.");
                return Ok(await service.RetrieveEvidence(token, bucketId, question, HttpContext.RequestAborted));
            }
            var executionOptions = HttpContext.RequestServices.GetRequiredService<IOptions<NoteAskOptions>>().Value;
            if (executionOptions.UseAgentExecution)
            {
                var client = HttpContext.RequestServices.GetRequiredService<NoteAgentExecutionClient>();
                return Ok(await client.Ask(token, bucketId, question, HttpContext.TraceIdentifier, HttpContext.RequestAborted));
            }
            return Ok(await service.Ask(token, bucketId, question, Request.Headers.AcceptLanguage.ToString(),
                HttpContext.TraceIdentifier, HttpContext.RequestAborted));
        }
    }
}
