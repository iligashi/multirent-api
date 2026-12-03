using NexoraRent.Api.Http;
using NexoraRent.Core.Drivers;

namespace NexoraRent.IntegrationTests;

/// <summary>The gates that bound how many image-holding requests run at once.</summary>
public class ConcurrencyGateTests
{
    [Fact]
    public void Scan_reads_are_turned_away_once_every_slot_is_taken()
    {
        using var gate = new DocumentScanReadGate();
        var slots = Enumerable.Range(0, DocumentScanRules.MaxConcurrentReads).Select(_ => gate.TryEnter()).ToList();
        Assert.All(slots, Assert.NotNull);
        Assert.Null(gate.TryEnter());

        // A slot released twice frees one place, not two.
        slots[0]!.Dispose();
        slots[0]!.Dispose();
        Assert.NotNull(gate.TryEnter());
        Assert.Null(gate.TryEnter());
    }

    [Fact]
    public void Scan_reads_and_uploads_do_not_share_slots()
    {
        using var reads = new DocumentScanReadGate();
        using var uploads = new UploadGate();
        for (var i = 0; i < DocumentScanRules.MaxConcurrentReads; i++)
        {
            reads.TryEnter();
        }

        Assert.NotNull(uploads.TryEnter());
    }
}
