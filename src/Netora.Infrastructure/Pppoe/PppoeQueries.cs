using Microsoft.EntityFrameworkCore;
using Netora.Application.Pppoe;
using Netora.Application.Router;
using Netora.Domain.Approvals;
using Netora.Domain.Customers;
using Netora.Infrastructure.Persistence;
using Netora.Infrastructure.Router;

namespace Netora.Infrastructure.Pppoe;

internal sealed class PppoeQueries(NetoraDbContext db, IRouterClient? router = null) : IPppoeQueries
{
    public async Task<PppoeListDto> ListAsync(PppoeListQuery query, bool viewerIsManager, CancellationToken cancellationToken)
    {
        // Visibility first: an account linked to a Manager-only customer is invisible to Staff, also in the counts.
        var visible = db.Customers.AsNoTracking().Where(c => c.PppoeDeletedAtUtc == null);
        if (!viewerIsManager) visible = visible.Where(c => !c.IsManagerOnly);

        var pending = db.ApprovalRequests.AsNoTracking().Where(r => r.Status == ApprovalStatus.Pending);

        var counts = await visible.GroupBy(c => c.Status)
            .Select(g => new { Status = g.Key, Total = g.Count() })
            .ToDictionaryAsync(g => g.Status, g => g.Total, cancellationToken);
        var visibleTotal = counts.Values.Sum();
        var pendingCount = visibleTotal == 0 ? 0
            : await visible.CountAsync(c => pending.Any(r => r.CustomerId == c.Id), cancellationToken);
        var stats = new PppoeStatsDto(visibleTotal, counts.GetValueOrDefault(CustomerStatus.Active),
            counts.GetValueOrDefault(CustomerStatus.Disabled), counts.GetValueOrDefault(CustomerStatus.PendingApproval),
            pendingCount);

        var filtered = visible;
        var search = query.Search?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            filtered = filtered.Where(c => c.PppoeUsername.Contains(search) || c.FirstName.Contains(search)
                                           || c.LastName.Contains(search) || c.Plan.Name.Contains(search));
        }

        filtered = query.State?.Trim().ToLowerInvariant() switch
        {
            "enabled" => filtered.Where(c => c.Status == CustomerStatus.Active),
            "disabled" => filtered.Where(c => c.Status == CustomerStatus.Disabled),
            "notcreated" => filtered.Where(c => c.Status == CustomerStatus.PendingApproval),
            "terminated" => filtered.Where(c => c.Status == CustomerStatus.Terminated),
            "requested" => filtered.Where(c => pending.Any(r => r.CustomerId == c.Id)),
            _ => filtered,
        };

        var pageSize = PppoeListQuery.AllowedPageSizes.Contains(query.PageSize) ? query.PageSize : 10;
        var session = PppoeListQuery.NormalizeSession(query.Session);
        HashSet<string>? active = null;
        if (session is not null)
        {
            active = await ReadActiveNamesAsync(cancellationToken);
            if (active is null)
                return new PppoeListDto([], 0, 1, pageSize, stats, router?.Mode, SessionFilterUnavailable: true);

            var online = session == "online";
            if (online && active.Count == 0)
                return new PppoeListDto([], 0, 1, pageSize, stats, router?.Mode);
            if (active.Count > 0)
            {
                var names = active.ToArray();
                // Match RouterOS usernames exactly even when the database's default collation ignores case.
                filtered = db.Database.IsSqlServer()
                    ? filtered.Where(c => names.Contains(EF.Functions.Collate(c.PppoeUsername, "Latin1_General_100_BIN2")) == online)
                    : filtered.Where(c => names.Contains(c.PppoeUsername) == online);
            }
        }
        var total = ReferenceEquals(visible, filtered) ? visibleTotal : await filtered.CountAsync(cancellationToken);
        if (total == 0)
            return new PppoeListDto([], 0, 1, pageSize, stats, router?.Mode);

        var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        var page = Math.Clamp(query.Page, 1, totalPages);

        var rows = await Sort(filtered, query, pending)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(c => new
            {
                c.Id, c.FirstName, c.LastName, c.PppoeUsername, PlanName = c.Plan.Name, c.Status, c.RouterSyncStatus,
                c.RouterSecretId, RouterProfile = c.PppoeProfileOverride ?? c.Plan.RouterProfile,
                c.PppoeRemoteAddress, c.PppoeLocalAddress, c.ConcurrencyStamp,
                PasswordSet = c.PppoePasswordProtected != null,
                DeletePending = c.PppoeDeletionRequestedAtUtc != null,
                Pending = pending.Where(r => r.CustomerId == c.Id).Select(r => (ApprovalOperation?)r.Operation).FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        PppoeRouterSnapshot? secrets = null;
        if (rows.Count > 0 && router is not null)
        {
            var secretsTask = PppoeRouterSnapshot.ReadAsync(router, cancellationToken);
            if (session is null)
            {
                var activeTask = ReadActiveNamesAsync(cancellationToken);
                await Task.WhenAll(secretsTask, activeTask);
                active = await activeTask;
            }
            secrets = await secretsTask;
        }
        var items = rows.Select(r =>
        {
            var routerStatus = secrets?.Status(r.Id, r.RouterSecretId, r.PppoeUsername, r.Status, r.RouterProfile,
                r.PppoeRemoteAddress, r.PppoeLocalAddress) ?? "Unavailable";
            var canRecreate = viewerIsManager && !r.DeletePending && routerStatus == "Missing"
                && r.Status is CustomerStatus.Active or CustomerStatus.Disabled;
            return new PppoeListItemDto(
                r.Id, Customer.DisplayId(r.Id), Name(r.FirstName, r.LastName), r.PppoeUsername, r.PlanName,
                PppoeStates.AccountState(r.Status), r.RouterSyncStatus.ToString(), r.PasswordSet, r.Pending?.ToString(),
                viewerIsManager && !r.DeletePending, active?.Contains(r.PppoeUsername),
                RecreateConcurrencyStamp: canRecreate ? r.ConcurrencyStamp : null, RouterStatus: routerStatus);
        }).ToList();

        return new PppoeListDto(items, total, page, pageSize, stats, router?.Mode);
    }

    private Task<HashSet<string>?> ReadActiveNamesAsync(CancellationToken ct)
        => router is null ? Task.FromResult<HashSet<string>?>(null) : PppoeRouterSnapshot.TryReadAsync(async token =>
            (await router.ListActivePppoeSessionsAsync(token)).Select(s => s.Name).ToHashSet(StringComparer.Ordinal), ct);

    public async Task<PppoeDetailDto?> GetAsync(int customerId, bool viewerIsManager, CancellationToken cancellationToken)
    {
        var c = await db.Customers.AsNoTracking().Include(x => x.Plan)
            .FirstOrDefaultAsync(x => x.Id == customerId && x.PppoeDeletedAtUtc == null && (viewerIsManager || !x.IsManagerOnly), cancellationToken);
        if (c is null) return null;

        var requests = await db.ApprovalRequests.AsNoTracking()
            .Where(r => r.CustomerId == customerId)
            .OrderByDescending(r => r.RequestedAtUtc).ThenByDescending(r => r.Id)
            .Take(10)
            .ToListAsync(cancellationToken);
        var pending = requests.FirstOrDefault(r => r.Status == ApprovalStatus.Pending);
        var deletionInProgress = c.PppoeDeletionRequestedAtUtc is not null;
        var deletionRequestId = deletionInProgress ? requests.FirstOrDefault(r => r.Operation == ApprovalOperation.DeletePppoe
            && r.Status == ApprovalStatus.Approved && r.ProvisioningStatus is ProvisioningStatus.NotSent or ProvisioningStatus.Failed)?.Id : null;
        var canChange = !deletionInProgress && c.CanBeChangedBy(viewerIsManager);
        PppoeSessionDto? session = null;
        PppoeRouterSnapshot? secrets = null;
        if (router is not null)
        {
            var sessionTask = PppoeRouterSnapshot.TryReadAsync(async ct =>
            {
                var active = await router.FindActiveSessionAsync(c.PppoeUsername, ct);
                return new PppoeSessionDto(active is not null, router.Mode,
                    viewerIsManager && active?.Reference is { } reference ? $"{router.Mode}:{reference}" : null);
            }, cancellationToken);
            var secretsTask = PppoeRouterSnapshot.ReadAsync(router, cancellationToken);
            await Task.WhenAll(sessionTask, secretsTask);
            session = await sessionTask ?? new PppoeSessionDto(null, router.Mode);
            secrets = await secretsTask;
        }
        var (secret, duplicate) = secrets?.Find(c.Id, c.RouterSecretId, c.PppoeUsername) ?? (null, false);
        var routerStatus = secrets is null ? "Unavailable" : duplicate ? "Mismatch"
            : PppoeRouterSnapshot.LiveStatus(c.PppoeUsername, c.Status, c.EffectivePppoeProfile,
                c.PppoeRemoteAddress, c.PppoeLocalAddress, secret);
        var profileOnRouter = PppoeStates.AssignedRouterProfile(secret, c.PppoeUsername);
        var canSaveProfile = viewerIsManager && canChange && pending is null && c.Status is (CustomerStatus.Active or CustomerStatus.Disabled)
            && !string.IsNullOrWhiteSpace(profileOnRouter) && profileOnRouter != c.EffectivePppoeProfile;

        return new PppoeDetailDto(
            c.Id, Customer.DisplayId(c.Id), Name(c.FirstName, c.LastName), c.Status.ToString(), PppoeStates.AccountState(c.Status),
            c.PppoeUsername, c.Plan.Name, c.PppoePasswordProtected != null, c.PppoeRemoteAddress, c.PppoeLocalAddress,
            c.PppoeComment, c.RouterSyncStatus.ToString(), c.ConcurrencyStamp,
            CanEdit: c.PppoeDetailsEditableBy(viewerIsManager),
            ServiceFieldsLocked: c.ServiceFieldsLocked,
            CanRequestDisable: canChange && pending is null && PppoeStates.Fits(ApprovalOperation.DisablePppoe, c.Status),
            CanRequestEnable: canChange && pending is null && PppoeStates.Fits(ApprovalOperation.EnablePppoe, c.Status),
            PendingRequest: pending is null ? null : PppoeStates.ToDto(pending),
            RecentRequests: requests.Select(PppoeStates.ToDto).ToList(),
            CanRequestPlanChange: canChange && pending is null && PppoeStates.Fits(ApprovalOperation.ChangePlan, c.Status),
            CanRequestTerminate: canChange && pending is null && PppoeStates.Fits(ApprovalOperation.TerminatePppoe, c.Status),
            // A rejected creation can be sent for approval again.
            CanResubmitCreate: canChange && pending is null && PppoeStates.Fits(ApprovalOperation.CreatePppoe, c.Status),
            CanDelete: viewerIsManager && canChange,
            DeletionRequestId: deletionRequestId,
            Session: session, RouterStatus: routerStatus, SavedProfile: c.EffectivePppoeProfile,
            ProfileOnRouter: profileOnRouter, CanSaveRouterProfile: canSaveProfile, DeletionInProgress: deletionInProgress);
    }

    private static IOrderedQueryable<Customer> Sort(IQueryable<Customer> source, PppoeListQuery query, IQueryable<ApprovalRequest> pending)
    {
        var desc = query.Descending;
        return query.SortBy?.Trim().ToLowerInvariant() switch
        {
            "username" => desc ? source.OrderByDescending(c => c.PppoeUsername).ThenBy(c => c.Id) : source.OrderBy(c => c.PppoeUsername).ThenBy(c => c.Id),
            "customer" => desc
                ? source.OrderByDescending(c => c.LastName).ThenByDescending(c => c.FirstName).ThenBy(c => c.Id)
                : source.OrderBy(c => c.LastName).ThenBy(c => c.FirstName).ThenBy(c => c.Id),
            "plan" => desc ? source.OrderByDescending(c => c.Plan.Name).ThenBy(c => c.Id) : source.OrderBy(c => c.Plan.Name).ThenBy(c => c.Id),
            "state" => desc ? source.OrderByDescending(c => c.Status).ThenBy(c => c.Id) : source.OrderBy(c => c.Status).ThenBy(c => c.Id),
            "requested" => desc
                ? source.OrderByDescending(c => pending.Any(r => r.CustomerId == c.Id)).ThenBy(c => c.Id)
                : source.OrderBy(c => pending.Any(r => r.CustomerId == c.Id)).ThenBy(c => c.Id),
            _ => source.OrderBy(c => c.PppoeUsername).ThenBy(c => c.Id),
        };
    }

    private static string Name(string first, string last) => string.IsNullOrWhiteSpace(last) ? first : $"{first} {last}";
}
