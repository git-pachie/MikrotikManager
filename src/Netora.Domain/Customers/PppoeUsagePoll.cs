namespace Netora.Domain.Customers;

public sealed class PppoeUsagePoll
{
    public long Id { get; set; }
    public required string RouterKey { get; init; }
    public DateTimeOffset SampledAtUtc { get; init; }
    public int SkippedInterfaces { get; init; }
    public List<PppoeUsageSample> Samples { get; } = [];
}

public sealed class PppoeUsageSample
{
    public long Id { get; set; }
    public long PollId { get; set; }
    public int? CustomerId { get; init; }
    public required string Username { get; init; }
    public required string ConnectionKey { get; init; }
    public decimal UploadBytes { get; init; }
    public decimal DownloadBytes { get; init; }

    // A null delta means there was no comparable observation for this connection in the previous poll.
    public decimal? UploadDeltaBytes { get; init; }
    public decimal? DownloadDeltaBytes { get; init; }
}
