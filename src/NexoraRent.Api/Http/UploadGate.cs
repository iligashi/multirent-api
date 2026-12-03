using NexoraRent.Core.Drivers;
using NexoraRent.Core.Uploads;

namespace NexoraRent.Api.Http;

/// <summary>
/// At most a fixed number of requests of one kind are processed at once; the rest are turned away
/// with a 503 instead of queueing, since each one holds images in memory.
/// </summary>
internal abstract class ConcurrencyGate(int slots) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(slots, slots);

    /// <summary>A slot to release when the request ends, or null when every slot is taken.</summary>
    public IDisposable? TryEnter() => _slots.Wait(0) ? new Slot(_slots) : null;

    public void Dispose()
    {
        _slots.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                slots.Release();
            }
        }
    }
}

/// <summary>Port of <c>limitUploadConcurrency</c>: at most two uploads at once, since decoding images takes memory and CPU.</summary>
internal sealed class UploadGate() : ConcurrencyGate(ImageUploadRules.MaxConcurrentRequests);

/// <summary>
/// Scan files being served (ADR 15). Each is held in memory by the handler and again by the audit
/// middleware until its row is written, so only a few are served at once.
/// </summary>
internal sealed class DocumentScanReadGate() : ConcurrencyGate(DocumentScanRules.MaxConcurrentReads);
