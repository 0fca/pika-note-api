using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using PikaNoteAPI.Application.Services;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using PikaNoteAPI.Infrastructure.Services.Security;

namespace PikaNoteAPI.Application.Controllers;

// Ordinary authorized bucket synchronization, not an administrative operation.
[ApiController]
[Route("/notes/index/sync")]
[EnableCors("Base")]
[Authorize(Policy = "AdministratorOrModerator")]
[Tags("NoteAskIndex")]
public sealed class NoteIndexSyncController(NoteAskIndexCoordinator coordinator, NoteAskCapacity capacity,
    PdfExportRequestAuthorization origin) : ControllerBase
{
    [HttpPost]
    [RequestSizeLimit(1024)]
    [ProducesResponseType(typeof(NoteAskSyncResult), 200)]
    public async Task<IActionResult> Sync()
    {
        var token = ValidatedUserCredential.Get(HttpContext);
        if (string.IsNullOrEmpty(token))
            throw new NoteAskException(401, "NOTE_ASK_AUTHENTICATION", "Valid credentials are required.");
        if (!await origin.IsTrustedMutation(HttpContext))
            throw new NoteAskException(403, "NOTE_ASK_ORIGIN", "The request origin is not allowed.");
        if (!Request.HasJsonContentType())
            throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "A JSON request is required.");
        JsonDocument json;
        try { json = await BoundedJson.Read(Request.Body, 1024, HttpContext.RequestAborted); }
        catch (NoteAskException exception) when (exception.Status == 502)
        { throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "The request is invalid."); }
        using (json)
        {
            var root = json.RootElement;
            if (!BoundedJson.HasExactProperties(root, "bucketId") ||
                root.GetProperty("bucketId").ValueKind != JsonValueKind.String ||
                !root.GetProperty("bucketId").TryGetGuid(out var bucketId) || bucketId == Guid.Empty)
                throw new NoteAskException(400, "NOTE_ASK_INVALID_REQUEST", "A valid selected bucket is required.");
            return Ok(await coordinator.Synchronize(token, bucketId, capacity, HttpContext.RequestAborted));
        }
    }
}
