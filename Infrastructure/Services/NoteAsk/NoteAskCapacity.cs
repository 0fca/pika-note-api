using System;
using System.Threading;
using Microsoft.Extensions.Options;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

public sealed class NoteAskCapacity : IDisposable
{
    public SemaphoreSlim Ask { get; }
    public SemaphoreSlim Readers { get; }
    public SemaphoreSlim Inference { get; }
    public SemaphoreSlim Backfill { get; }

    public NoteAskCapacity(IOptions<NoteAskOptions> options)
    {
        options.Value.Validate();
        Ask = new(Math.Clamp(options.Value.AskCapacity, 1, 32));
        Readers = new(Math.Clamp(options.Value.ReadCapacity, 1, 4));
        Inference = new(Math.Clamp(options.Value.InferenceCapacity, 1, 2));
        Backfill = new(Math.Clamp(options.Value.AutoBackfillConcurrency, 1, 2));
    }

    public static IDisposable Enter(SemaphoreSlim gate)
    {
        if (!gate.Wait(0))
            throw new NoteAskException(429, "NOTE_ASK_CAPACITY", "NoteAsk capacity is exhausted. Retry later.");
        return new Lease(gate);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    public void Dispose()
    {
        Ask.Dispose();
        Readers.Dispose();
        Inference.Dispose();
        Backfill.Dispose();
    }
}
