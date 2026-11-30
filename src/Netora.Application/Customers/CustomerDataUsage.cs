namespace Netora.Application.Customers;

public enum CustomerUsagePeriod
{
    Hours,
    Day,
    Week,
    Month,
    Year,
}

public sealed record CustomerUsageBucket(DateTimeOffset StartsAt, decimal? UploadBytes, decimal? DownloadBytes);

public sealed record CustomerUsageDto(IReadOnlyList<CustomerUsageBucket> Buckets);
