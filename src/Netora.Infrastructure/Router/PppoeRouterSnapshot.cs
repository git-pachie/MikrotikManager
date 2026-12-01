using Netora.Application.Router;
using Netora.Domain.Customers;

namespace Netora.Infrastructure.Router;

internal sealed class PppoeRouterSnapshot(IReadOnlyList<RouterSecret> secrets)
{
    private readonly ILookup<string, RouterSecret> byName = secrets.ToLookup(s => s.Name, StringComparer.Ordinal);
    private readonly ILookup<string, RouterSecret> byId = secrets.ToLookup(s => s.Id, StringComparer.Ordinal);

    public string Status(int customerId, string? secretId, string username, CustomerStatus status,
        string profile, string? remote, string? local)
    {
        var (secret, duplicate) = Find(customerId, secretId, username);
        return duplicate ? "Mismatch" : LiveStatus(username, status, profile, remote, local, secret);
    }

    public (RouterSecret? Secret, bool Duplicate) Find(int customerId, string? secretId, string username)
    {
        var matches = byName[username];
        if (matches.Skip(1).Any()) return (null, true);

        var secret = matches.FirstOrDefault() ?? (secretId is null ? null : byId[secretId].FirstOrDefault(s =>
            s.Comment?.TrimEnd().EndsWith(RouterRules.Marker(customerId), StringComparison.Ordinal) == true));
        return (secret, false);
    }

    public static Task<PppoeRouterSnapshot?> ReadAsync(IRouterClient router, CancellationToken cancellationToken)
        => TryReadAsync(ct => LoadAsync(router, ct), cancellationToken);

    public static async Task<PppoeRouterSnapshot> LoadAsync(IRouterClient router, CancellationToken cancellationToken)
        => new(await router.ListSecretsAsync(cancellationToken, includePasswords: false));

    public static string LiveStatus(string username, CustomerStatus status, string profile, string? remote, string? local,
        RouterSecret? secret)
        => secret is null
            ? status == CustomerStatus.PendingApproval ? "NotCreated" : "Missing"
            : RouterStatusService.Compare(username, status, profile, remote, local, secret).Count == 0 ? "Synced" : "Mismatch";

    public static async Task<T?> TryReadAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct) where T : class
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try { return await read(budget.Token); }
        catch (RouterException) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }
}
