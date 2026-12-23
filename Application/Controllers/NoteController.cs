using System;
using System.Data;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PikaNoteAPI.Adapters.Database.Note.Repositories;
using PikaNoteAPI.Domain.ConfirmedActions;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using System.Security.Authentication;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Services.Security;
using PikaNoteAPI.Models;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Application.Controllers
{
    [ApiController]
    [Route("/notes")]
    [Consumes("application/json")]
    [EnableCors("Base")]
    [Authorize]
    public class NotesController : Controller
    {
        private readonly INotes _notes;
        private readonly IBuckets _buckets;
        private readonly NoteAskIndexCoordinator? _indexCoordinator;

        public NotesController(
            INotes notes,
            IBuckets buckets, NoteAskIndexCoordinator? indexCoordinator = null
            )
        {
            _notes = notes;
            _buckets = buckets;
            _indexCoordinator = indexCoordinator;
        }

        [HttpGet]
        [Route("{id}")]
        public async Task<IActionResult> Index(string id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return NotFound();
            }

            var token = ValidatedUserCredential.Get(HttpContext)!;
            try
            {
                var note = await _notes.GetNoteByIdAsUser(token, id);

                if (note == null)
                {
                    return NotFound();
                }
                if (_indexCoordinator != null)
                    await _indexCoordinator.IndexOpenedNote(token, id, note.BucketId, HttpContext.RequestAborted);
                var apiResponse = new ApiResponse
                {
                    Success = true,
                    Payload = note
                };
                return Ok(apiResponse);
            }
            catch (ApplicationException)
            {
                return Unauthorized();

            }
        }

        [HttpPost]
        [Route("/notes")]
        [Authorize(Policy = "AdministratorOrModerator")]
        public async Task<IActionResult> Add(
            [FromBody] NoteAddUpdateDto? note,
            [FromQuery] string bucketId
            )
        {
            // Opt-in via the existing POST /notes contract; ordinary clients
            // and ordinary HTML notes continue through the legacy path.
            if (Request.Headers.ContainsKey("Idempotency-Key"))
                return await AddConfirmed(note, bucketId);

            if (note == null)
            {
                return BadRequest("Note is null");
            }
            note.UpdateBucketId(bucketId);
            var apiResponse = new ApiResponse();
            try
            {
                var token = ValidatedUserCredential.Get(HttpContext)!;
                var id = await _notes.Add(token, note, HttpContext.RequestAborted);
                if (id == null)
                    throw new NoteAskException(503, "NOTE_WRITE_UNCONFIRMED", "The note write could not be confirmed.");
                apiResponse.Success = true;
                apiResponse.Message = "Added note successfully";
                apiResponse.Payload = new
                {
                    Id = id
                };
                return Created($"/notes/{id}", apiResponse);
            }
            catch (NoteAskException exception) { return Failure(exception); }
            catch (AuthenticationException a)
            {
                apiResponse.Message = a.Message;
                apiResponse.Success = false;
                return StatusCode(401, apiResponse);
            }
            catch (InvalidConstraintException ice)
            {
                apiResponse.Message = ice.Message;
                apiResponse.Success = false;
                return StatusCode(422, apiResponse);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                apiResponse.Message = "Couldn't add note";
                apiResponse.Success = false;
                return StatusCode(500, apiResponse);
            }
        }

        private async Task<IActionResult> AddConfirmed(NoteAddUpdateDto? note, string bucketId)
        {
            Response.Headers.CacheControl = "no-store";
            var services = HttpContext.RequestServices;
            if (!services.GetRequiredService<IConfiguration>().GetValue<bool>("ConfirmedNoteCreate:Enabled"))
                return StatusCode(403, new ApiResponse { Success = false, Message = "Confirmed Note creation is disabled." });

            var keys = Request.Headers["Idempotency-Key"];
            if (keys.Count != 1 || !Guid.TryParseExact(keys[0], "D", out var key) || key == Guid.Empty ||
                Request.Query["bucketId"].Count != 1 ||
                !Guid.TryParseExact(bucketId, "D", out var bucket) || bucket == Guid.Empty ||
                note == null || (note.Type != null && note.Type != "note") || note.IndexingEnabled == false ||
                !ConfirmedNotePayload.TryRender(note.Name, note.Content, out _))
                return BadRequest(new ApiResponse { Success = false, Message = "Invalid confirmed Note request." });

            var token = ValidatedUserCredential.Get(HttpContext);
            var identity = services.GetRequiredService<UserTokenValidationSettings>();
            var subjects = User.Identities.Where(i => i.IsAuthenticated)
                .SelectMany(i => i.FindAll("sub")).Select(c => c.Value).Distinct(StringComparer.Ordinal).ToArray();
            if (Startup.CountIdentityCookies(Request) != 0 || string.IsNullOrWhiteSpace(token) ||
                !identity.IsConfigured || subjects.Length != 1 || string.IsNullOrWhiteSpace(subjects[0]))
                return Unauthorized();

            try
            {
                var target = new ConfirmedNoteTarget(token, services.GetRequiredService<INoteRepository>(),
                    services.GetRequiredService<INoteAskMetadata>(), services.GetRequiredService<ICoreNoteReader>(),
                    services.GetRequiredService<NoteStorageHttpClient>());
                var coordinator = new ConfirmedNoteCreate(services.GetRequiredService<IConfirmedNoteLedger>(), target);
                var result = await coordinator.Execute(new(identity.Issuer.AbsoluteUri, subjects[0], key, bucket,
                    note.Name, note.Content), HttpContext.RequestAborted);
                if (result.Outcome == ConfirmedNoteOutcome.Succeeded && result.NoteId is { } id)
                    return Created($"/notes/{id:D}", new ApiResponse
                    {
                        Success = true, Message = "Added note successfully", Payload = new { Id = id.ToString("D") }
                    });
                if (result.Outcome == ConfirmedNoteOutcome.Replayed && result.NoteId is { } existingId)
                    return Ok(new ApiResponse
                    {
                        Success = true, Message = "Note already created.", Payload = new { Id = existingId.ToString("D") }
                    });
                if (result.Outcome == ConfirmedNoteOutcome.Gone)
                    return StatusCode(410, new ApiResponse { Success = false, Message = "The Note created by this confirmation no longer exists. This key cannot be reused." });
                if (result.Outcome == ConfirmedNoteOutcome.Conflict)
                    return Conflict(new ApiResponse { Success = false, Message = "Confirmation key conflicts with an existing request." });
                if (result.Outcome == ConfirmedNoteOutcome.Forbidden)
                    return StatusCode(403, new ApiResponse { Success = false, Message = "Access denied." });
                return StatusCode(202, new ApiResponse { Success = false, Message = "Note creation outcome unknown. Reconcile using the same key." });
            }
            catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // A failed call could have committed. The caller must retain
                // the same key and may only reconcile, not create a new key.
                return StatusCode(503, new ApiResponse { Success = false, Message = "Note creation outcome unknown. Reconcile using the same key." });
            }
        }

        [HttpDelete]
        [Route("{id?}")]
        [Authorize(Policy = "AdministratorOrModerator")]
        public async Task<IActionResult> Remove(string id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return BadRequest();
            }
            var apiResponse = new ApiResponse();
            try
            {
                if (!await _notes.RemoveAsUser(ValidatedUserCredential.Get(HttpContext)!, id, HttpContext.RequestAborted))
                    return NotFound();
                apiResponse.Message = "Successfully deleted note";
                return Ok(apiResponse);
            }
            catch (NoteAskException exception) { return Failure(exception); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                apiResponse.Success = false;
                apiResponse.Message = "Couldn't remove note";
                return StatusCode(500, apiResponse);
            }
        }

        [HttpPut]
        [Route("{id}")]
        [Authorize(Policy = "AdministratorOrModerator")]
        public async Task<IActionResult> Update([FromBody] NoteAddUpdateDto? note, string id)
        {
            if (note == null)
            {
                return BadRequest();
            }

            var token = ValidatedUserCredential.Get(HttpContext)!;
            try
            {
                if (!await _notes.UpdateNoteAsUser(note, id, token, HttpContext.RequestAborted)) return NotFound();
            }
            catch (NoteAskException exception) { return Failure(exception); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return StatusCode(503, new ApiResponse { Success = false, Message = "The note write could not be confirmed." }); }
            return Ok(new ApiResponse
            {
                Success = true,
                Message = "Updated note",
                Payload = new
                {
                    Id = id
                }
            });
        }

        [HttpGet]
        [Route("/notes/")]
        public async Task<IActionResult> List(
                            [FromQuery] string bucketId,
                            [FromQuery] int offset = 0,
                            [FromQuery] int pageSize = 10,
                            [FromQuery] int order = 0,
                            [FromQuery] string date = null
            )
        {
            var token = ValidatedUserCredential.Get(HttpContext)!;
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized();
            }
            if (!string.IsNullOrEmpty(date) && !DateTime.TryParse(date, out _))
                return BadRequest(new ApiResponse { Success = false, Message = "Invalid date" });
            System.Collections.Generic.IList<Pika.Domain.Notes.Data.Note> notes;
            try { notes = await _notes.GetNotesAsUser(token, bucketId, offset, pageSize, order, HttpContext.RequestAborted); }
            catch (NoteAskException exception) { return Failure(exception); }
            if (string.IsNullOrEmpty(date))
                return Ok(new ApiResponse
                {
                    Message = "All notes retrieved successfully",
                    Success = true,
                    Payload = notes
                });
            return Ok(new ApiResponse
            {
                Message = $"All notes by date {date} retrieved successfully",
                Success = true,
                Payload = await _notes.FindByDate(DateTime.Parse(date), notes)
            });
        }

        [HttpGet]
        [Route("/notes/search")]
        [Authorize(Policy = "AdministratorOrModerator")]
        public async Task<IActionResult> Search(
            [FromQuery] string bucketId,
            [FromQuery] string query,
            [FromQuery] int maxResults = 20,
            [FromQuery] int page = 1
        )
        {
            var token = ValidatedUserCredential.Get(HttpContext)!;
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized();
            }
            if (string.IsNullOrEmpty(query) || string.IsNullOrEmpty(bucketId))
            {
                return BadRequest(new ApiResponse { Success = false, Message = "Query and bucketId are required" });
            }
            System.Collections.Generic.IList<Pika.Domain.Notes.Data.Note> notes;
            try { notes = await _notes.SearchNotes(token, bucketId, query, maxResults, page, HttpContext.RequestAborted); }
            catch (NoteAskException exception) { return Failure(exception); }
            return Ok(new ApiResponse
            {
                Success = true,
                Message = "Search results",
                Payload = notes
            });
        }

        private IActionResult Failure(NoteAskException exception) =>
            StatusCode(exception.Status, new ApiResponse { Success = false, Message = exception.Message });

        [HttpGet]
        [ActionName("buckets")]
        [Route("/[controller]/[action]")]
        public async Task<IActionResult> Buckets()
        {
            var token = ValidatedUserCredential.Get(HttpContext)!;
            try
            {
                var buckets = await this._buckets.GetBucketsForTokenAsync(token);
                return Ok(
                new ApiResponse
                {
                    Success = true,
                    Message = "Buckets returned successfully",
                    Payload = buckets
                }
            );
            }
            catch (AggregateException)
            {
                return Unauthorized();
            }
        }
    }
}
