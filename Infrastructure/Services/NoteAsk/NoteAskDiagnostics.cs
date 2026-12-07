using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Npgsql;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

internal static class NoteAskDiagnostics
{
    private static readonly Meter Meter = new("PikaNote.NoteAsk");
    private static readonly Histogram<double> StageDuration = Meter.CreateHistogram<double>("note_ask.stage.duration", "ms");
    public static IDisposable Measure(string stage) => new Timing(stage);
    public static string? SqlState(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
            if (current is PostgresException pg) return pg.SqlState;
        return null;
    }
    private sealed class Timing(string stage) : IDisposable
    {
        private readonly long started = Stopwatch.GetTimestamp();
        public void Dispose() => StageDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            new System.Collections.Generic.KeyValuePair<string, object?>("stage", stage));
    }
}
