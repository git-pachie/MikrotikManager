using System.Security.Cryptography;
using FluentValidation;
using Microsoft.Extensions.Logging;
using Netora.Application.Approvals;
using Netora.Application.Customers;
using Netora.Domain.Approvals;
using Netora.Domain.Customers;

namespace Netora.Application.Pppoe;

/// <summary>
/// PPPoE account rules, agreed 2026-11-25:
/// <list type="bullet">
/// <item>Staff and Managers edit PPPoE details. Terminated: Managers only, and PPPoE Username and Plan stay fixed.</item>
/// <item>An Active account must be disabled first; disabling (and re-enabling) needs a Manager's approval.
/// A Manager's own request is approved by that Manager at once.</item>
/// <item>Changes are stored in the database and marked "not sent to router"; the router is updated by module 09.</item>
/// <item>Module 08 adds Create (opened when a customer is added; always waits for a Manager), Change Plan (Active accounts)
/// and Terminate (Active or Disabled). The Manager can set account details when approving creation.</item>
/// </list>
/// </summary>
internal sealed class PppoeCommands(
    IValidator<UpdatePppoeRequest> validator,
    ICustomerRepository customers,
    IApprovalRepository approvals,
    IPppoePasswordProtector passwords,
    IApprovalNotifier notifier,
    Router.IRouterProvisioner provisioner,
    ILogger<PppoeCommands> logger,
    Router.IRouterClient router) : IPppoeCommands
{
    public async Task<PppoeResult> SaveRouterProfileAsync(int customerId, SavePppoeRouterProfileRequest request,
        CustomerActor actor, CancellationToken cancellationToken)
    {
        if (!actor.IsManager) return new(PppoeOutcome.Forbidden);
        var customer = await customers.FindForUpdateAsync(customerId, includeManagerOnly: true, cancellationToken);
        if (customer is null || customer.PppoeDeletedAtUtc is not null) return new(PppoeOutcome.NotFound);
        if (customer.PppoeDeletionRequestedAtUtc is not null) return new(PppoeOutcome.DeletionInProgress);
        if (customer.Status is not (CustomerStatus.Active or CustomerStatus.Disabled)) return new(PppoeOutcome.NotAllowedInCurrentState);
        if (!string.Equals(customer.ConcurrencyStamp, request.ConcurrencyStamp, StringComparison.Ordinal)) return new(PppoeOutcome.Conflict);
        if (await approvals.FindPendingAsync(customerId, cancellationToken) is not null) return new(PppoeOutcome.RequestAlreadyPending);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        Router.RouterSecret? secret;
        try
        {
            var matches = (await router.ListSecretsAsync(budget.Token, includePasswords: false))
                .Where(s => string.Equals(s.Name, customer.PppoeUsername, StringComparison.Ordinal)).Take(2).ToList();
            secret = matches.Count == 1 ? matches[0] : null;
        }
        catch (Router.RouterException) { return new(PppoeOutcome.RouterProfileUnavailable); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(PppoeOutcome.RouterProfileUnavailable);
        }

        var profile = PppoeStates.AssignedRouterProfile(secret, customer.PppoeUsername);
        if (profile is null) return new(PppoeOutcome.RouterProfileUnavailable);
        if (!string.Equals(profile, request.Profile, StringComparison.Ordinal)) return new(PppoeOutcome.RouterProfileChanged);
        if (string.Equals(customer.EffectivePppoeProfile, profile, StringComparison.Ordinal)) return new(PppoeOutcome.NoChanges);

        var now = DateTimeOffset.UtcNow;
        customer.PppoeProfileOverride = profile == customer.Plan.RouterProfile ? null : profile;
        customer.UpdatedAtUtc = now;
        customer.UpdatedByUserId = actor.UserId;
        var activity = Activity(customerId, "PppoeProfileSavedFromRouter", "Changed: MikroTik PPP profile", actor, now);
        var saved = await customers.UpdateAsync(customer, request.ConcurrencyStamp, activity, cancellationToken);
        return new(saved == CustomerSaveResult.Saved ? PppoeOutcome.Ok : PppoeOutcome.Conflict);
    }

    public async Task<PppoePasswordResult> RevealPasswordAsync(int customerId, CustomerActor actor, CancellationToken cancellationToken)
    {
        if (!actor.IsManager) return new(PppoeOutcome.Forbidden);
        var customer = await customers.FindForUpdateAsync(customerId, includeManagerOnly: true, cancellationToken);
        if (customer is null || customer.PppoeDeletedAtUtc is not null) return new(PppoeOutcome.NotFound);
        if (string.IsNullOrEmpty(customer.PppoePasswordProtected)) return new(PppoeOutcome.PasswordUnavailable);

        try
        {
            var password = passwords.Unprotect(customer.PppoePasswordProtected);
            if (PppoePasswordMask.IsMasked(password)) return new(PppoeOutcome.PasswordUnavailable);
            logger.LogInformation("PppoePasswordRevealed CustomerId={CustomerId} ActorUserId={ActorUserId}", customerId, actor.UserId);
            return new(PppoeOutcome.Ok, new(password));
        }
        catch (CryptographicException)
        {
            return new(PppoeOutcome.PasswordUnavailable);
        }
    }

    public async Task<PppoeResult> DeleteAsync(int customerId, DeletePppoeRequest request, CustomerActor actor,
        CancellationToken cancellationToken)
    {
        if (!actor.IsManager) return new(PppoeOutcome.Forbidden);
        var customer = await customers.FindForUpdateAsync(customerId, includeManagerOnly: true, cancellationToken);
        if (customer is null || customer.PppoeDeletedAtUtc is not null) return new(PppoeOutcome.NotFound);
        if (customer.PppoeDeletionRequestedAtUtc is not null) return new(PppoeOutcome.DeletionInProgress);
        if (!string.Equals(customer.ConcurrencyStamp, request.ConcurrencyStamp, StringComparison.Ordinal))
            return new(PppoeOutcome.Conflict);

        var now = DateTimeOffset.UtcNow;
        var approval = PppoeStates.NewRequest(customer, ApprovalOperation.DeletePppoe, null, null, actor, now);
        MarkApproved(approval, actor, now, null);
        customer.PppoeDeletionRequestedAtUtc = now;
        customer.RouterSyncStatus = RouterSyncStatus.NotSent;
        var activities = new[] { Activity(customerId, "PppoeDeleteApproved", null, actor, now, "Approved") };
        if (!await approvals.AddAsync(approval, customer, request.ConcurrencyStamp, activities, cancellationToken))
            return new(PppoeOutcome.Conflict);

        return new(PppoeOutcome.Ok, Request: await ProvisionIfApprovedAsync(approval, actor, cancellationToken));
    }

    public async Task<PppoeResult> RecreateAsync(int customerId, RecreatePppoeRequest request, CustomerActor actor,
        CancellationToken cancellationToken)
    {
        if (!actor.IsManager) return new(PppoeOutcome.Forbidden);
        var customer = await customers.FindForUpdateAsync(customerId, includeManagerOnly: true, cancellationToken);
        if (customer is null || customer.PppoeDeletedAtUtc is not null) return new(PppoeOutcome.NotFound);
        if (customer.PppoeDeletionRequestedAtUtc is not null) return new(PppoeOutcome.DeletionInProgress);
        if (customer.Status is not (CustomerStatus.Active or CustomerStatus.Disabled)) return new(PppoeOutcome.NotAllowedInCurrentState);
        if (!string.Equals(customer.ConcurrencyStamp, request.ConcurrencyStamp, StringComparison.Ordinal))
            return new(PppoeOutcome.Conflict);

        var now = DateTimeOffset.UtcNow;
        var approval = PppoeStates.NewRequest(customer, ApprovalOperation.RecreatePppoe, null, null, actor, now);
        MarkApproved(approval, actor, now, null);
        customer.RouterSyncStatus = RouterSyncStatus.NotSent;
        var activities = new[] { Activity(customerId, "PppoeRecreateApproved", null, actor, now, "Approved") };
        if (!await approvals.AddAsync(approval, customer, request.ConcurrencyStamp, activities, cancellationToken))
            return new(PppoeOutcome.Conflict);

        return new(PppoeOutcome.Ok, Request: await ProvisionIfApprovedAsync(approval, actor, cancellationToken));
    }

    public async Task<PppoeResult> UpdateAsync(int customerId, UpdatePppoeRequest request, CustomerActor actor,
        CancellationToken cancellationToken)
    {
        var validation = await validator.ValidateAsync(request, cancellationToken);
        if (!validation.IsValid)
        {
            return new(PppoeOutcome.ValidationFailed, validation.Errors.GroupBy(e => e.PropertyName)
                .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray()));
        }

        var customer = await customers.FindForUpdateAsync(customerId, actor.IsManager, cancellationToken);
        if (customer is null || customer.PppoeDeletedAtUtc is not null) return new(PppoeOutcome.NotFound);
        if (customer.PppoeDeletionRequestedAtUtc is not null) return new(PppoeOutcome.DeletionInProgress);
        if (customer.Status == CustomerStatus.Active) return new(PppoeOutcome.AccountActive);
        if (!customer.PppoeDetailsEditableBy(actor.IsManager)) return new(PppoeOutcome.CustomerLocked);
        if (!string.Equals(request.ConcurrencyStamp, customer.ConcurrencyStamp, StringComparison.Ordinal))
            return new(PppoeOutcome.Conflict);

        var username = request.PppoeUsername.Trim();
        var planName = request.PlanName.Trim();
        var usernameChanged = !string.Equals(username, customer.PppoeUsername, StringComparison.Ordinal);
        var planChanged = !string.Equals(planName, customer.Plan.Name, StringComparison.Ordinal);

        if (customer.ServiceFieldsLocked && (usernameChanged || planChanged))
        {
            var errors = new Dictionary<string, string[]>();
            const string message = "This cannot be changed for a terminated account.";
            if (usernameChanged) errors[nameof(UpdatePppoeRequest.PppoeUsername)] = [message];
            if (planChanged) errors[nameof(UpdatePppoeRequest.PlanName)] = [message];
            return new(PppoeOutcome.ServiceFieldsLocked, errors);
        }

        // A new plan must be active (05); the current one is kept even if it was deactivated since.
        var plan = planChanged ? await customers.FindPlanAsync(planName, cancellationToken) : customer.Plan;
        if (plan is null || (planChanged && !plan.IsActive))
            return Invalid(nameof(UpdatePppoeRequest.PlanName), "Choose an active Internet Plan.");

        if (usernameChanged && await customers.PppoeUsernameExistsAsync(username, customer.Id, cancellationToken))
            return Duplicate();

        var changed = new List<string>();
        void Set<T>(string label, T current, T next, Action<T> assign)
        {
            if (EqualityComparer<T>.Default.Equals(current, next)) return;
            assign(next);
            changed.Add(label);
        }

        Set("PPPoE Username", customer.PppoeUsername, username, v => customer.PppoeUsername = v);
        Set("Internet Plan", customer.PlanId, plan.Id, _ => customer.SetPlan(plan));
        Set("Remote Address", customer.PppoeRemoteAddress, Clean(request.RemoteAddress), v => customer.PppoeRemoteAddress = v);
        Set("Local Address", customer.PppoeLocalAddress, Clean(request.LocalAddress), v => customer.PppoeLocalAddress = v);
        Set("Router Comment", customer.PppoeComment, Clean(request.Comment), v => customer.PppoeComment = v);
        if (!string.IsNullOrEmpty(request.NewPassword))
        {
            // Always counted as a change: the old password is never decrypted to compare.
            customer.PppoePasswordProtected = passwords.Protect(request.NewPassword);
            changed.Add("Password");
        }

        if (changed.Count == 0) return new(PppoeOutcome.NoChanges);

        var now = DateTimeOffset.UtcNow;
        var expectedStamp = customer.ConcurrencyStamp;
        customer.UpdatedAtUtc = now;
        customer.UpdatedByUserId = actor.UserId;
        customer.RouterSyncStatus = RouterSyncStatus.NotSent;

        // Field names only. The password value is never logged or stored in history.
        var activity = Activity(customer.Id, "PppoeUpdated", "Changed: " + string.Join(", ", changed), actor, now);
        var saved = await customers.UpdateAsync(customer, expectedStamp, activity, cancellationToken);
        switch (saved)
        {
            case CustomerSaveResult.Saved:
                logger.LogInformation("PppoeUpdated CustomerId={CustomerId} ActorUserId={ActorUserId} Fields={Fields}",
                    customer.Id, actor.UserId, string.Join(",", changed));
                return new(PppoeOutcome.Ok);
            case CustomerSaveResult.DuplicatePppoeUsername:
                return Duplicate();
            default:
                return new(PppoeOutcome.Conflict);
        }
    }

    public async Task<PppoeResult> SubmitAsync(int customerId, SubmitPppoeRequest request, CustomerActor actor,
        CancellationToken cancellationToken)
    {
        if (!PppoeStates.TryParseOperation(request.Operation, out var operation))
            return Invalid(nameof(SubmitPppoeRequest.Operation), "Choose Create, Disable, Enable, Change Plan or Terminate.");

        var reason = Clean(request.Reason);
        if (!IsOneLine(reason, 500))
            return Invalid(nameof(SubmitPppoeRequest.Reason), "Reason must be at most 500 characters on one line.");

        Domain.Plans.InternetPlan? targetPlan = null;
        if (operation == ApprovalOperation.ChangePlan)
        {
            var targetName = Clean(request.TargetPlan);
            if (targetName is null || !IsOneLine(targetName, 100))
                return Invalid(nameof(SubmitPppoeRequest.TargetPlan), "Choose the new Internet Plan.");
            targetPlan = await customers.FindPlanAsync(targetName, cancellationToken);
            if (targetPlan is not { IsActive: true })
                return Invalid(nameof(SubmitPppoeRequest.TargetPlan), "Choose an active Internet Plan.");
        }

        var customer = await customers.FindForUpdateAsync(customerId, actor.IsManager, cancellationToken);
        if (customer is null || customer.PppoeDeletedAtUtc is not null) return new(PppoeOutcome.NotFound);
        if (customer.PppoeDeletionRequestedAtUtc is not null) return new(PppoeOutcome.DeletionInProgress);
        if (!customer.CanBeChangedBy(actor.IsManager)) return new(PppoeOutcome.CustomerLocked);
        if (!PppoeStates.Fits(operation, customer.Status)) return new(PppoeOutcome.NotAllowedInCurrentState);
        if (operation == ApprovalOperation.ChangePlan && targetPlan!.Id == customer.PlanId)
            return Invalid(nameof(SubmitPppoeRequest.TargetPlan), "Choose a plan different from the current one.");
        if (await approvals.FindPendingAsync(customer.Id, cancellationToken) is not null)
            return new(PppoeOutcome.RequestAlreadyPending);

        var now = DateTimeOffset.UtcNow;
        var approval = PppoeStates.NewRequest(customer, operation, reason, targetPlan, actor, now);
        var label = Label(operation);
        var activity = new List<CustomerActivity>
        {
            Activity(customer.Id, $"Pppoe{label}Requested", reason, actor, now, "Pending"),
        };

        Customer? changed = null;
        string? expectedStamp = null;

        // A Manager's own request is approved by that Manager at once. Account creation is the exception:
        // a new customer always waits in Pending Approvals for a Manager's review (agreed 2026-11-24).
        if (actor.IsManager && operation != ApprovalOperation.CreatePppoe)
        {
            MarkApproved(approval, actor, now, "Approved by the requesting Manager.");
            expectedStamp = customer.ConcurrencyStamp;
            Apply(customer, approval, targetPlan, actor, now);
            changed = customer;
            activity[0].Outcome = "Approved";
            activity.Add(Activity(customer.Id, $"Pppoe{label}Approved", "Not sent to router yet", actor, now));
        }

        if (!await approvals.AddAsync(approval, changed ?? customer, expectedStamp ?? customer.ConcurrencyStamp, activity, cancellationToken))
            return new(PppoeOutcome.RequestAlreadyPending);

        logger.LogInformation("ApprovalRequestSubmitted CustomerId={CustomerId} RequestId={RequestId} Operation={Operation} Status={Status} ActorUserId={ActorUserId}",
            customer.Id, approval.Id, operation, approval.Status, actor.UserId);
        if (approval.Status == ApprovalStatus.Pending)
            Notify(() => notifier.RequestSubmitted(ApprovalNotice.From(approval)), approval.Id);
        return new(PppoeOutcome.Ok, Request: await ProvisionIfApprovedAsync(approval, actor, cancellationToken));
    }

    public async Task<PppoeResult> DecideAsync(int customerId, long requestId, DecidePppoeRequest decision, CustomerActor actor,
        CancellationToken cancellationToken)
    {
        if (!actor.IsManager) return new(PppoeOutcome.Forbidden);

        var note = Clean(decision.Note);
        if (!IsOneLine(note, 500))
            return Invalid(nameof(DecidePppoeRequest.Note), "Note must be at most 500 characters on one line.");

        var customer = await customers.FindForUpdateAsync(customerId, includeManagerOnly: true, cancellationToken);
        var approval = customer is null ? null : await approvals.FindAsync(customerId, requestId, cancellationToken);
        if (customer is null || approval is null) return new(PppoeOutcome.NotFound);
        if (approval.Status != ApprovalStatus.Pending) return new(PppoeOutcome.AlreadyDecided);

        var now = DateTimeOffset.UtcNow;
        var label = Label(approval.Operation);

        Customer? changed = null;
        string? expectedStamp = null;
        CustomerActivity activity;
        if (decision.Approve)
        {
            // The account may have changed since the request was made, so the rules are checked again.
            var blocked = PppoeStates.ApproveBlocker(approval, customer);
            if (blocked is not null) return new(blocked.Value);

            // A create request is approved as the account is now (details may be edited while it waits).
            if (approval.Operation == ApprovalOperation.CreatePppoe)
            {
                var failure = await ApplyCreationSettingsAsync(customer, decision.Creation, cancellationToken);
                if (failure is not null) return failure;
                approval.After = PppoeStates.CreateSummary(customer);
            }

            // The plan chosen at request time is applied, even if it was deactivated while the request waited.
            var targetPlan = approval.TargetPlanId is { } planId ? await customers.FindPlanByIdAsync(planId, cancellationToken) : null;
            if (approval.Operation == ApprovalOperation.ChangePlan && targetPlan is null)
                return new(PppoeOutcome.NotAllowedInCurrentState);

            MarkApproved(approval, actor, now, note);
            expectedStamp = customer.ConcurrencyStamp;
            Apply(customer, approval, targetPlan, actor, now);
            changed = customer;
            activity = Activity(customer.Id, $"Pppoe{label}Approved", Join("Not sent to router yet", note), actor, now);
        }
        else
        {
            approval.Status = ApprovalStatus.Rejected;
            approval.DecidedByUserId = actor.UserId;
            approval.DecidedByUserName = actor.UserName;
            approval.DecidedAtUtc = now;
            approval.DecisionNote = note;
            approval.ProvisioningStatus = ProvisioningStatus.NotApplicable;
            activity = Activity(customer.Id, $"Pppoe{label}Rejected", note, actor, now, "Rejected");
        }

        if (!await approvals.SaveDecisionAsync(approval, changed, expectedStamp, activity, cancellationToken))
            return new(PppoeOutcome.AlreadyDecided);

        logger.LogInformation("ApprovalRequestDecided CustomerId={CustomerId} RequestId={RequestId} Operation={Operation} Status={Status} ActorUserId={ActorUserId}",
            customer.Id, approval.Id, approval.Operation, approval.Status, actor.UserId);
        Notify(() => notifier.RequestDecided(ApprovalNotice.From(approval)), approval.Id);
        if (decision.Approve && approval.Operation == ApprovalOperation.CreatePppoe)
        {
            var details = new ApprovedPppoeDetails($"{customer.FirstName} {customer.LastName}".Trim(),
                customer.Address, customer.MobileNumber, customer.PppoeUsername,
                customer.PppoePasswordProtected!, customer.PppoeRemoteAddress);
            Notify(() => notifier.PppoeCreationApproved(ApprovalNotice.From(approval), details), approval.Id);
        }
        return new(PppoeOutcome.Ok, Request: await ProvisionIfApprovedAsync(approval, actor, cancellationToken));
    }

    private async Task<PppoeResult?> ApplyCreationSettingsAsync(Customer customer, CreatePppoeApprovalInput? input,
        CancellationToken cancellationToken)
    {
        if (input is not null)
        {
            if (input.ConcurrencyStamp != customer.ConcurrencyStamp)
                return new(PppoeOutcome.Conflict);
            if (PppoePasswordMask.IsMasked(input.NewPassword))
                return Invalid(nameof(input.NewPassword), "Enter the actual PPPoE password instead of asterisks.");
            if (!string.IsNullOrEmpty(input.NewPassword)
                && (input.NewPassword.Length is < UpdatePppoeRequestValidator.PasswordMinLength or > UpdatePppoeRequestValidator.PasswordMaxLength
                    || !input.NewPassword.All(UpdatePppoeRequestValidator.IsPasswordCharacter)))
                return Invalid(nameof(input.NewPassword), "Use 8 to 64 letters, numbers or symbols without spaces.");
            if (!UpdatePppoeRequestValidator.BeIPv4OrEmpty(input.LocalAddress))
                return Invalid(nameof(input.LocalAddress), "Enter a valid local IPv4 address or leave it blank to inherit the profile setting.");
            if (!UpdatePppoeRequestValidator.BeIPv4OrEmpty(input.RemoteAddress))
                return Invalid(nameof(input.RemoteAddress), "Enter a valid remote IPv4 address or leave it blank.");

            var plan = await customers.FindPlanByIdAsync(input.PlanId, cancellationToken);
            if (plan is null || (!plan.IsActive && plan.Id != customer.PlanId))
                return Invalid(nameof(input.PlanId), "Choose an available profile.");
            var nap = input.NapCode is { Length: > 0 and <= 50 }
                ? await customers.FindNapAsync(input.NapCode, cancellationToken) : null;
            if (nap is null || (!nap.IsActive && nap.Id != customer.NapBoxId))
                return Invalid(nameof(input.NapCode), "Choose an available NAP box.");

            customer.SetPlan(plan);
            customer.SetNap(nap);
            customer.PppoeLocalAddress = Clean(input.LocalAddress);
            customer.PppoeRemoteAddress = Clean(input.RemoteAddress);
        }

        if (input?.NewPassword is { Length: > 0 } supplied)
            customer.PppoePasswordProtected = passwords.Protect(supplied);
        else
        {
            string? saved = null;
            if (!string.IsNullOrEmpty(customer.PppoePasswordProtected))
            {
                try { saved = passwords.Unprotect(customer.PppoePasswordProtected); }
                catch (CryptographicException)
                {
                    return Invalid(nameof(CreatePppoeApprovalInput.NewPassword), "The saved PPPoE password cannot be read. Enter a new password.");
                }
            }
            if (string.IsNullOrEmpty(saved) || PppoePasswordMask.IsMasked(saved))
                customer.PppoePasswordProtected = passwords.Protect(CreatePppoeApprovalInput.DefaultPassword);
        }
        return null;
    }

    /// <summary>
    /// The decision is saved first; only then is the change sent to the router (08.04). A router failure is recorded
    /// on the request (Failed, with the error) and never undoes the approval.
    /// </summary>
    private async Task<ApprovalRequestDto> ProvisionIfApprovedAsync(ApprovalRequest approval, CustomerActor actor, CancellationToken cancellationToken)
    {
        var dto = PppoeStates.ToDto(approval);
        if (approval.Status != ApprovalStatus.Approved) return dto;
        try
        {
            var result = await provisioner.ProvisionAsync(approval.Id, actor.UserId, actor.UserName, cancellationToken);
            return dto with { ProvisioningStatus = result.Status };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "RouterProvisioningNotStarted RequestId={RequestId}", approval.Id);
            return dto;
        }
    }

    private static void MarkApproved(ApprovalRequest approval, CustomerActor actor, DateTimeOffset now, string? note)
    {
        approval.Status = ApprovalStatus.Approved;
        approval.DecidedByUserId = actor.UserId;
        approval.DecidedByUserName = actor.UserName;
        approval.DecidedAtUtc = now;
        approval.DecisionNote = note;
        // Approved is not the same as done on the router (08.04). Module 09 sends it and records the outcome.
        approval.ProvisioningStatus = ProvisioningStatus.NotSent;
    }

    /// <summary>Applies an approved change to the database. The router is not touched (module 09).</summary>
    private static void Apply(Customer customer, ApprovalRequest approval, Domain.Plans.InternetPlan? targetPlan,
        CustomerActor actor, DateTimeOffset now)
    {
        switch (approval.Operation)
        {
            case ApprovalOperation.DisablePppoe:
                customer.Status = CustomerStatus.Disabled;
                break;
            case ApprovalOperation.EnablePppoe:
            case ApprovalOperation.CreatePppoe:
                customer.Status = CustomerStatus.Active;
                break;
            case ApprovalOperation.ChangePlan:
                customer.SetPlan(targetPlan!);
                break;
            case ApprovalOperation.TerminatePppoe:
                customer.Status = CustomerStatus.Terminated;
                break;
        }
        customer.RouterSyncStatus = RouterSyncStatus.NotSent;
        customer.UpdatedAtUtc = now;
        customer.UpdatedByUserId = actor.UserId;
    }

    /// <summary>Emails are best effort: a notifier failure is logged and never changes the saved outcome (08.03).</summary>
    private void Notify(Action send, long requestId)
    {
        try
        {
            send();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "ApprovalNotificationFailed RequestId={RequestId}", requestId);
        }
    }

    private static string Label(ApprovalOperation operation) => operation switch
    {
        ApprovalOperation.DisablePppoe => "Disable",
        ApprovalOperation.EnablePppoe => "Enable",
        ApprovalOperation.CreatePppoe => "Create",
        ApprovalOperation.ChangePlan => "ChangePlan",
        ApprovalOperation.TerminatePppoe => "Terminate",
        _ => operation.ToString(),
    };

    private static CustomerActivity Activity(int customerId, string action, string? detail, CustomerActor actor,
        DateTimeOffset at, string outcome = "Completed") => new()
    {
        CustomerId = customerId,
        Action = action,
        Detail = detail,
        ActorUserId = actor.UserId,
        ActorUserName = actor.UserName,
        Outcome = outcome,
        OccurredAtUtc = at,
    };

    private static bool IsOneLine(string? value, int max) => value is null || (value.Length <= max && !value.Any(char.IsControl));

    private static PppoeResult Invalid(string field, string message) => new(PppoeOutcome.ValidationFailed,
        new Dictionary<string, string[]> { [field] = [message] });

    private static string? Join(string first, string? second) => string.IsNullOrEmpty(second) ? first : $"{first}. {second}";

    private static PppoeResult Duplicate() => new(PppoeOutcome.DuplicatePppoeUsername, new Dictionary<string, string[]>
    {
        [nameof(UpdatePppoeRequest.PppoeUsername)] = ["This PPPoE Username is already in use."],
    });

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
