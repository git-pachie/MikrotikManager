using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Netora.Domain.Customers;
using Netora.Infrastructure.Persistence;

namespace Netora.Infrastructure.Router;

public interface IPppoeUsageCollector
{
    Task CollectAsync(string routerKey, CancellationToken cancellationToken);
}

public static class PppoeUsageRegistration
{
    // The worker supplies its own read-only router credentials and database connection.
    public static IServiceCollection AddPppoeUsageCollection(this IServiceCollection services)
    {
        services.AddScoped<RouterOsRestClient>();
        return services.AddScoped<IPppoeUsageCollector, PppoeUsageCollector>();
    }
}

internal sealed class PppoeUsageCollector(NetoraDbContext db, RouterOsRestClient router, TimeProvider time,
    ILogger<PppoeUsageCollector> logger) : IPppoeUsageCollector
{
    public async Task CollectAsync(string routerKey, CancellationToken cancellationToken)
    {
        var snapshot = await router.ReadPppoeUsageSnapshotAsync(cancellationToken);
        var sampledAt = time.GetUtcNow();

        // Serialize the baseline read and insert so overlapping workers cannot count the same interval twice.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var previous = await db.PppoeUsagePolls.AsNoTracking().Where(p => p.RouterKey == routerKey)
            .OrderByDescending(p => p.SampledAtUtc).Select(p => new { p.Id, p.SampledAtUtc }).FirstOrDefaultAsync(cancellationToken);
        if (previous is not null && previous.SampledAtUtc >= sampledAt) return;

        var baselines = previous is null ? new Dictionary<string, PppoeUsageSample>(StringComparer.Ordinal)
            : await db.PppoeUsageSamples.AsNoTracking().Where(s => s.PollId == previous.Id)
                .ToDictionaryAsync(s => s.ConnectionKey, StringComparer.Ordinal, cancellationToken);
        var names = snapshot.Counters.Select(c => c.Username).Distinct(StringComparer.Ordinal).ToArray();
        var customers = await db.Customers.AsNoTracking().Where(c => c.PppoeDeletedAtUtc == null && names.Contains(c.PppoeUsername))
            .Select(c => new { c.PppoeUsername, c.Id })
            .ToDictionaryAsync(c => c.PppoeUsername, c => c.Id, StringComparer.Ordinal, cancellationToken);

        var poll = new PppoeUsagePoll { RouterKey = routerKey, SampledAtUtc = sampledAt, SkippedInterfaces = snapshot.SkippedInterfaces };
        foreach (var counter in snapshot.Counters)
        {
            int? customerId = customers.TryGetValue(counter.Username, out var id) ? id : null;
            poll.Samples.Add(CreateSample(counter, customerId, baselines.GetValueOrDefault(counter.ConnectionKey)));
        }

        db.PppoeUsagePolls.Add(poll);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Saved PPPoE usage poll {PollId} with {SampleCount} samples", poll.Id, poll.Samples.Count);
        if (poll.SkippedInterfaces > 0)
            logger.LogWarning(
                "Usage poll {PollId} could not match counters for {SkippedCount} PPPoE interfaces", poll.Id, poll.SkippedInterfaces);
    }

    internal static PppoeUsageSample CreateSample(RouterUsageCounter current, int? customerId, PppoeUsageSample? previous)
    {
        if (previous is not null && (previous.ConnectionKey != current.ConnectionKey
            || previous.CustomerId != customerId || !string.Equals(previous.Username, current.Username, StringComparison.Ordinal)))
            previous = null;
        return new PppoeUsageSample
        {
            CustomerId = customerId,
            Username = current.Username,
            ConnectionKey = current.ConnectionKey,
            UploadBytes = current.UploadBytes,
            DownloadBytes = current.DownloadBytes,
            UploadDeltaBytes = Difference(current.UploadBytes, previous?.UploadBytes),
            DownloadDeltaBytes = Difference(current.DownloadBytes, previous?.DownloadBytes),
        };
    }

    private static decimal? Difference(decimal current, decimal? previous) => current >= previous ? current - previous : null;
}
