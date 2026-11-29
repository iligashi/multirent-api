using NexoraRent.Core.Uploads;

namespace NexoraRent.Api.Http;

/// <summary>
/// Port of <c>limitUploadConcurrency</c>: at most two upload requests are processed at once, and
/// the rest are turned away with a 503 instead of queueing, since decoding images takes memory and CPU.
/// </summary>
internal sealed class UploadGate : IDisposable
{
    private readonly SemaphoreSlim _slots = new(ImageUploadRules.MaxConcurrentRequests, ImageUploadRules.MaxConcurrentRequests);

    /// <summary>A slot to release when the request ends, or null when every slot is taken.</summary>
    public IDisposable? TryEnter() => _slots.Wait(0) ? new Slot(_slots) : null;

    public void Dispose() => _slots.Dispose();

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
