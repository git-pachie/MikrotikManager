using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Netora.Application.Approvals;
using Netora.Application.Logging;
using Netora.Application.Pppoe;
using Netora.Application.Router;
using Netora.Domain.Approvals;
using Netora.Domain.Customers;
using Netora.Infrastructure.Persistence;

namespace Netora.Infrastructure.Router;

/// <summary>
/// Sends approved requests to the router (04.02, 04.03, 08.04) and records the outcome on the request (04.05).
/// <list type="bullet">
/// <item>Desired state, not replay: the router secret is set to what SQL Server holds now, so sending twice changes
/// nothing more. A request that already succeeded is never sent again.</item>
/// <item>Create never overwrites a secret Netora did not create: an existing secret is adopted only when its comment
/// carries Netora's marker for this customer (left by an earlier attempt whose answer was lost).</item>
/// <item>Terminate disables the secret. Only an explicit Delete operation removes it.</item>
/// <item>One request at a time per API instance, so two retries cannot race.</item>
/// </list>
/// </summary>
internal sealed class RouterProvisioner(
    NetoraDbContext db,
    IRouterClient router,
    IPppoePasswordProtector passwords,
    ILogger<RouterProvisioner> logger,
    IActivityLog? activity = null,
    IApprovalNotifier? notifier = null) : IRouterProvisioner
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<ProvisioningResult> ProvisionAsync(long requestId, string actorUserId, string actorUserName, CancellationToken cancellationToken,
        bool recreateMissing = false)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            db.ChangeTracker.Clear();
            var request = await db.ApprovalRequests.FirstOrDefaultAsync(r => r.Id == requestId, cancellationToken);
            if (request is null) return new ProvisioningResult(nameof(ProvisioningStatus.NotApplicable), "Request not found.", 0);
            if (request.Status != ApprovalStatus.Approved
                || request.ProvisioningStatus is not (ProvisioningStatus.NotSent or ProvisioningStatus.Failed))
                return new ProvisioningResult(request.ProvisioningStatus.ToString(), request.ProvisioningError, request.ProvisioningAttempts);

            var customer = await db.Customers.Include(c => c.Plan)
                .FirstOrDefaultAsync(c => c.Id == request.CustomerId, cancellationToken);
            if (customer is null)
                return new ProvisioningResult(nameof(ProvisioningStatus.Superseded), null, request.ProvisioningAttempts);
            var deleting = request.Operation == ApprovalOperation.DeletePppoe;
            var recreating = recreateMissing || request.Operation == ApprovalOperation.RecreatePppoe;
            var superseded = (!deleting && customer.PppoeDeletionRequestedAtUtc is not null)
                || (request.Operation == ApprovalOperation.CreatePppoe && customer.Status == CustomerStatus.Terminated)
                || await db.ApprovalRequests.AnyAsync(r => r.CustomerId == customer.Id && r.Id > request.Id
                    && r.Status == ApprovalStatus.Approved
                    && (recreating || r.ProvisioningStatus == ProvisioningStatus.Succeeded), cancellationToken);
            if (superseded)
            {
                if (!recreateMissing)
                {
                    request.ProvisioningStatus = ProvisioningStatus.Superseded;
                    request.ProvisioningError = null;
                    await db.SaveChangesAsync(cancellationToken);
                }
                return new ProvisioningResult(nameof(ProvisioningStatus.Superseded), null, request.ProvisioningAttempts);
            }
            if (recreateMissing && (request.Operation != ApprovalOperation.ChangePlan || request.ProvisioningStatus != ProvisioningStatus.Failed
                || customer.Status != CustomerStatus.Active || customer.PppoeDeletedAtUtc is not null))
                return new ProvisioningResult(nameof(ProvisioningStatus.Failed),
                    "Only an active PPPoE account with a failed, approved plan change can be re-created.", request.ProvisioningAttempts);
            if (recreating && (customer.Status is not (CustomerStatus.Active or CustomerStatus.Disabled)
                || customer.PppoeDeletedAtUtc is not null))
                return new ProvisioningResult(nameof(ProvisioningStatus.Superseded), "This account can no longer be re-created.", request.ProvisioningAttempts);
            var now = DateTimeOffset.UtcNow;
            string? error = null;
            string? errorKind = null;
            string detail;
            Exception? crash = null;
            try
            {
                detail = deleting
                    ? await DeleteAsync(customer, cancellationToken)
                    : await SendAsync(request, customer, recreating, cancellationToken);
            }
            catch (RouterException ex)
            {
                error = ex.Message;
                errorKind = ex.Kind.ToString();
                detail = ex.Message;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                crash = ex;
                error = "Unexpected error while talking to the router. See the API log.";
                errorKind = "Unexpected";
                detail = error;
            }

            request.ProvisioningAttempts++;
            request.ProvisioningLastAttemptAtUtc = now;
            request.ProvisioningStatus = error is null ? ProvisioningStatus.Succeeded : ProvisioningStatus.Failed;
            request.ProvisioningError = error is null ? null : Truncate(error, 500);
            customer.RouterSyncStatus = error is null ? RouterSyncStatus.Synced : RouterSyncStatus.Failed;
            if (deleting && error is null)
            {
                customer.Status = CustomerStatus.Terminated;
                customer.PppoeDeletedAtUtc = now;
                customer.PppoePasswordProtected = null;
                customer.PppoeRemoteAddress = null;
                customer.PppoeLocalAddress = null;
                customer.PppoeComment = null;
                customer.RouterSecretId = null;
                customer.UpdatedAtUtc = now;
                customer.UpdatedByUserId = actorUserId;
                customer.ConcurrencyStamp = Guid.NewGuid().ToString("N");

                var pending = await db.ApprovalRequests.FirstOrDefaultAsync(r => r.CustomerId == customer.Id
                    && r.Status == ApprovalStatus.Pending, cancellationToken);
                if (pending is not null)
                {
                    pending.Status = ApprovalStatus.Rejected;
                    pending.DecidedAtUtc = now;
                    pending.DecidedByUserId = actorUserId;
                    pending.DecidedByUserName = actorUserName;
                    pending.DecisionNote = "Closed because the PPPoE account was deleted.";
                    db.CustomerActivities.Add(new CustomerActivity
                    {
                        CustomerId = customer.Id, Action = "PppoePendingRequestClosed",
                        Detail = ApprovalRequest.DisplayId(pending.Id), ActorUserId = actorUserId,
                        ActorUserName = actorUserName, Outcome = "Rejected", OccurredAtUtc = now,
                    });
                }
            }
            db.CustomerActivities.Add(new CustomerActivity
            {
                CustomerId = customer.Id,
                Action = error is not null ? "RouterProvisioningFailed" : deleting ? "PppoeDeleted" : "RouterProvisioned",
                Detail = Truncate($"{ApprovalRequest.DisplayId(request.Id)} {request.Operation}: {detail} ({router.Mode})", 500),
                ActorUserId = actorUserId,
                ActorUserName = actorUserName,
                Outcome = error is null ? "Completed" : "Failed",
                OccurredAtUtc = now,
            });
            await db.SaveChangesAsync(cancellationToken);

            logger.LogInformation("RouterProvisioning RequestId={RequestId} CustomerId={CustomerId} Operation={Operation} Status={Status} Attempt={Attempt} Mode={Mode}",
                request.Id, customer.Id, request.Operation, request.ProvisioningStatus, request.ProvisioningAttempts, router.Mode);
            Log(request, customer.Id, errorKind, crash);
            if (deleting && error is null)
            {
                try
                {
                    notifier?.PppoeDeleted(ApprovalNotice.From(request), router.Mode, actorUserName);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "PppoeDeletionEmailQueueFailed RequestId={RequestId}", request.Id);
                }
            }
            return new ProvisioningResult(request.ProvisioningStatus.ToString(), request.ProvisioningError, request.ProvisioningAttempts);
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<string> DeleteAsync(Customer customer, CancellationToken cancellationToken)
    {
        bool IsOwned(RouterSecret secret)
        {
            var marker = RouterRules.Marker(customer.Id);
            if (secret.Comment?.TrimEnd().EndsWith(marker, StringComparison.Ordinal) == true) return true;
            return secret.Comment?.Contains("[netora:", StringComparison.Ordinal) != true
                && string.Equals(customer.RouterSecretId, secret.Id, StringComparison.Ordinal)
                && string.Equals(customer.PppoeUsername, secret.Name, StringComparison.Ordinal);
        }

        var secret = await router.FindSecretAsync(customer.RouterSecretId, customer.PppoeUsername, cancellationToken);
        if (secret is null) return "PPPoE secret already absent";
        if (!IsOwned(secret) && !string.Equals(secret.Name, customer.PppoeUsername, StringComparison.Ordinal))
            secret = await router.FindSecretAsync(null, customer.PppoeUsername, cancellationToken);
        if (secret is null || !IsOwned(secret) || (secret.Service is not (null or "" or "pppoe" or "any")))
            throw new RouterException(RouterErrorKind.Rejected, "The router record could not be verified as this customer's PPPoE secret.");

        try
        {
            await router.DeleteSecretAsync(secret.Id, cancellationToken);
            return "PPPoE secret deleted";
        }
        catch (RouterException ex) when (ex.Kind == RouterErrorKind.NotFound)
        {
            var remaining = await router.FindSecretAsync(null, secret.Name, cancellationToken);
            if (remaining is not null)
                throw new RouterException(RouterErrorKind.Rejected, "The router record changed during deletion. Review the account and retry.");
            return "PPPoE secret already absent";
        }
    }

    /// <summary>Makes the router match SQL Server for this customer. Returns a short description of what was done.</summary>
    private async Task<string> SendAsync(ApprovalRequest request, Customer customer, bool recreateMissing, CancellationToken ct)
    {
        var password = customer.PppoePasswordProtected is null ? null : passwords.Unprotect(customer.PppoePasswordProtected);
        var desired = new RouterSecretWrite(
            customer.PppoeUsername,
            PppoePasswordMask.IsMasked(password) ? null : password,
            // Provisioning expects the account's effective profile to exist already.
            customer.EffectivePppoeProfile,
            Disabled: customer.Status is CustomerStatus.Disabled or CustomerStatus.Terminated,
            RouterRules.Comment(customer.Id, customer.PppoeComment),
            customer.PppoeRemoteAddress,
            customer.PppoeLocalAddress);

        if (recreateMissing)
        {
            if (string.IsNullOrEmpty(desired.Password))
                throw new RouterException(RouterErrorKind.Rejected, "Set a usable PPPoE password in Netora before re-creating this account.");

            // Look up the exact username first. A stale RouterOS ID can refer to another subscriber's secret.
            var existingByName = await router.FindSecretAsync(null, customer.PppoeUsername, ct);
            if (existingByName is not null)
            {
                // The router may have created the secret before a previous attempt lost its response.
                if (existingByName.Comment?.TrimEnd().EndsWith(RouterRules.Marker(customer.Id), StringComparison.Ordinal) == true
                    && RouterStatusService.Compare(customer, existingByName).Count == 0)
                {
                    customer.RouterSecretId = existingByName.Id;
                    return $"Secret {existingByName.Name} already exists and matches the saved account settings";
                }
                throw new RouterException(RouterErrorKind.Rejected, "The PPPoE secret already exists on the router. Refresh Router Status and verify its settings.");
            }
            if (customer.RouterSecretId is { } savedId
                && await router.FindSecretAsync(savedId, customer.PppoeUsername, ct) is { } byId
                && byId.Comment?.TrimEnd().EndsWith(RouterRules.Marker(customer.Id), StringComparison.Ordinal) == true)
                throw new RouterException(RouterErrorKind.Rejected, "This account's router secret exists under a different username. Verify it before retrying.");

            var profiles = await router.ListProfilesAsync(ct);
            if (!profiles.Any(profile => string.Equals(profile.Name, desired.Profile, StringComparison.Ordinal)))
                throw new RouterException(RouterErrorKind.NotFound, $"PPP profile '{desired.Profile}' is missing. Use Send to Router on the Internet Plans page, then re-create the account.");

            var created = await router.CreateSecretAsync(desired, ct);
            customer.RouterSecretId = created.Id;
            return $"Secret {created.Name} re-created with profile {created.Profile}";
        }

        if (request.Operation == ApprovalOperation.CreatePppoe && string.IsNullOrEmpty(desired.Password))
            throw new RouterException(RouterErrorKind.Rejected, "Enter a usable PPPoE password before sending account creation to the router.");

        var existing = await router.FindSecretAsync(customer.RouterSecretId, customer.PppoeUsername, ct);
        if (request.Operation == ApprovalOperation.ChangePlan && existing is not null
            && !string.Equals(existing.Name, desired.Name, StringComparison.Ordinal)
            && existing.Comment?.TrimEnd().EndsWith(RouterRules.Marker(customer.Id), StringComparison.Ordinal) != true)
            existing = await router.FindSecretAsync(null, customer.PppoeUsername, ct);

        if (request.Operation == ApprovalOperation.CreatePppoe)
        {
            var ownedSecret = existing is not null
                && existing.Comment?.Contains(RouterRules.Marker(customer.Id), StringComparison.Ordinal) == true;
            if (desired.RemoteAddress is { } remote && (existing is null || ownedSecret))
                await CheckCreateAddressAsync(customer.Id, desired.Name, remote, ownedSecret ? existing?.Id : null, ct);

            if (existing is null)
            {
                var created = await router.CreateSecretAsync(desired, ct);
                customer.RouterSecretId = created.Id;
                return $"Secret {created.Name} created";
            }
            if (!ownedSecret)
            {
                throw new RouterException(RouterErrorKind.Rejected,
                    $"A PPPoE secret named {existing.Name} already exists on the router and was not created by Netora. " +
                    "It was not changed. Import it, or choose another PPPoE username.");
            }
            // Created by an earlier attempt whose answer was lost: adopt it and set the desired values.
            var adopted = await router.UpdateSecretAsync(existing.Id, desired, ct);
            customer.RouterSecretId = adopted.Id;
            return $"Secret {adopted.Name} already existed from an earlier attempt; values updated";
        }

        if (existing is null)
        {
            if (request.Operation == ApprovalOperation.TerminatePppoe)
                return "No secret on the router, so there was nothing to disable";
            throw new RouterException(RouterErrorKind.NotFound,
                $"No PPPoE secret named {customer.PppoeUsername} exists on the router. Import it or check the username.");
        }

        var updated = await router.UpdateSecretAsync(existing.Id, desired, ct);
        customer.RouterSecretId = updated.Id;
        return request.Operation switch
        {
            ApprovalOperation.DisablePppoe => $"Secret {updated.Name} disabled",
            ApprovalOperation.EnablePppoe => $"Secret {updated.Name} enabled",
            ApprovalOperation.ChangePlan => $"Secret {updated.Name} profile set to {updated.Profile}",
            ApprovalOperation.TerminatePppoe => $"Secret {updated.Name} disabled (terminated, not deleted)",
            _ => $"Secret {updated.Name} updated",
        };
    }

    private async Task CheckCreateAddressAsync(int customerId, string username, string address, string? ownedId, CancellationToken ct)
    {
        var reserved = await db.Customers.AnyAsync(c => c.Id != customerId && c.PppoeDeletedAtUtc == null
            && (c.PppoeRemoteAddress == address || c.PppoeLocalAddress == address), ct);
        if (reserved)
            throw new RouterException(RouterErrorKind.Rejected, "The subscriber IP address is already assigned in Netora.");

        var secrets = await router.ListSecretsAsync(ct, includePasswords: false);
        if (secrets.Any(s => s.Id != ownedId && RouterRules.UsesAddress(s, address)))
            throw new RouterException(RouterErrorKind.Rejected, "The subscriber IP address is already assigned on MikroTik.");

        var sessions = await router.ListActivePppoeSessionsAsync(ct);
        if (sessions.Any(s => (ownedId is null || s.Name != username) && s.Address?.Trim() == address))
            throw new RouterException(RouterErrorKind.Rejected, "The subscriber IP address is in use by an active MikroTik session.");
    }

    /// <summary>
    /// File log (18.02): the provisioning result under Approvals, and on success the PPPoE account event. A failure
    /// carries the error kind only (Unreachable, Unauthorized, ...), never the router's message or credentials.
    /// </summary>
    private void Log(ApprovalRequest request, int customerId, string? errorKind, Exception? crash)
    {
        var log = activity ?? NullActivityLog.Instance;
        var detail = $"{request.Operation} {ActivityTargets.Customer(customerId)} attempt={request.ProvisioningAttempts} mode={router.Mode}";
        if (errorKind is not null)
        {
            log.Write(new ActivityEvent(ActivityCategories.Approvals, "ProvisioningFailed", ActivityOutcomes.Failure,
                ActivityTargets.Request(request.Id), $"{detail} error={errorKind}",
                crash is null ? ActivityLevel.Warning : ActivityLevel.Error, Exception: crash));
            if (crash is null)
                log.Write(new ActivityEvent(ActivityCategories.MikroTik, "RouterError", ActivityOutcomes.Failure,
                    ActivityTargets.Request(request.Id), $"kind={errorKind} mode={router.Mode}", ActivityLevel.Warning));
            return;
        }

        log.Write(new ActivityEvent(ActivityCategories.Approvals, "ProvisioningSucceeded", ActivityOutcomes.Success,
            ActivityTargets.Request(request.Id), detail));
        var accountEvent = request.Operation switch
        {
            ApprovalOperation.CreatePppoe => "AccountCreated",
            ApprovalOperation.DisablePppoe => "AccountSuspended",
            ApprovalOperation.EnablePppoe => "AccountReactivated",
            ApprovalOperation.ChangePlan => "PlanChanged",
            ApprovalOperation.TerminatePppoe => "AccountTerminated",
            ApprovalOperation.DeletePppoe => "AccountDeleted",
            ApprovalOperation.RecreatePppoe => "AccountRecreated",
            _ => null,
        };
        if (accountEvent is not null)
            log.Write(new ActivityEvent(ActivityCategories.Pppoe, accountEvent, ActivityOutcomes.Success,
                ActivityTargets.Customer(customerId), $"{ApprovalRequest.DisplayId(request.Id)} mode={router.Mode}"));
    }

    private static string Truncate(string v, int max) => v.Length <= max ? v : v[..max];
}
