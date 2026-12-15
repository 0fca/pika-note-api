using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using PikaNoteAPI.Application.Controllers;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Application.Middlewares;

public sealed class NoteAskErrors(RequestDelegate next)
{
    private static readonly Meter Meter = new("PikaNote.NoteAsk");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("note_ask.duration", "ms");
    private static readonly Counter<long> Outcomes = Meter.CreateCounter<long>("note_ask.outcomes");

    public async Task InvokeAsync(HttpContext context, IOptions<NoteAskOptions> options, ILogger<NoteAskErrors> logger)
    {
        var controller = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.AsType();
        if (controller != typeof(NoteAskController) && controller != typeof(NoteIndexSyncController))
        {
            await next(context);
            return;
        }
        context.Response.Headers.CacheControl = "no-store";
        var original = context.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(original);
        deadline.CancelAfter(TimeSpan.FromSeconds(controller == typeof(NoteIndexSyncController)
            ? options.Value.AutoBackfillBatchTimeoutSeconds : options.Value.RequestTimeoutSeconds));
        context.RequestAborted = deadline.Token;
        var started = Stopwatch.GetTimestamp();
        try
        {
            await next(context);
            if (context.Response.StatusCode >= 400 && !context.Response.HasStarted && context.Response.ContentLength is null or 0)
                await Error(context, context.Response.StatusCode, "NOTE_ASK_REJECTED", "The request could not be authorized or processed.", original);
        }
        catch (NoteAskException exception)
        {
            if (exception.Status >= 500)
                logger.LogWarning("NoteAsk failed. TraceId={TraceId} Code={Code} Status={Status}",
                    context.TraceIdentifier, exception.Code, exception.Status);
            await Error(context, exception.Status, exception.Code, exception.Message, original);
        }
        catch (OperationCanceledException) when (!original.IsCancellationRequested)
        {
            await Error(context, 504, "NOTE_ASK_TIMEOUT", "NoteAsk timed out.", original);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            logger.LogWarning("NoteAsk unavailable. TraceId={TraceId} ExceptionType={ExceptionType} InnerType={InnerType} SqlState={SqlState}",
                context.TraceIdentifier, exception.GetType().Name, exception.InnerException?.GetType().Name,
                NoteAskDiagnostics.SqlState(exception));
            await Error(context, 503, "NOTE_ASK_UNAVAILABLE", "NoteAsk is unavailable.", original);
        }
        finally
        {
            context.RequestAborted = original;
            Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Outcomes.Add(1, new System.Collections.Generic.KeyValuePair<string, object?>("status", context.Response.StatusCode));
        }
    }

    private static async Task Error(HttpContext context, int status, string code, string message, CancellationToken ct)
    {
        if (context.Response.HasStarted) return;
        context.Response.Clear();
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new NoteAskError(code, message, context.TraceIdentifier), ct);
    }
}
