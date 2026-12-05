using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Netora.Application.Approvals;
using Netora.Application.Pppoe;
using Netora.Application.Router;
using Netora.Application.Settings;
using Netora.Domain.Approvals;
using Netora.Domain.Customers;
using Netora.Infrastructure.Persistence;
using Netora.Infrastructure.Pppoe;
using Netora.Infrastructure.Router;

namespace Netora.Tests;

/// <summary>In-memory router for tests. Counts writes and can be told to be unreachable.</summary>
public sealed class FakeRouter : IRouterClient
{
    public Dictionary<string, PppoeTrafficCounters> Traffic { get; } = new(StringComparer.Ordinal);
    public List<string> TrafficReads { get; } = [];

    public Task<PppoeTrafficCounters?> ReadPppoeTrafficAsync(string name, CancellationToken cancellationToken)
    {
        TrafficReads.Add(name);
        Check();
        return Task.FromResult(Traffic.GetValueOrDefault(name));
    }

    public Task<IReadOnlyList<RouterPppoeLog>> ReadPppoeLogsAsync(string name, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<RouterPppoeLog>>([]);

    public List<RouterSecret> Secrets { get; } = [];
    public int Creates { get; private set; }
    public int Updates { get; private set; }
    public int Deletes { get; private set; }
    public bool LoseDeleteResponse { get; set; }
    public bool Down { get; set; }
    public HashSet<string> Online { get; } = [];
    public Func<CancellationToken, Task>? BeforeListSecrets { get; set; }
    public Func<CancellationToken, Task>? BeforeSessionRead { get; set; }
    private int next = 1;

    public string Mode { get; set; } = "Mock";

    public Task<RouterIdentity> GetIdentityAsync(CancellationToken ct) => Down
        ? throw new RouterException(RouterErrorKind.Unreachable, "down")
        : Task.FromResult(new RouterIdentity("Test", "7.16", null));

    public async Task<IReadOnlyList<RouterSecret>> ListSecretsAsync(CancellationToken ct, bool includePasswords = true)
    {
        Check();
        if (BeforeListSecrets is { } beforeRead)
            await beforeRead(ct);
        return Secrets.Select(secret => includePasswords ? secret : secret with { Password = null }).ToList();
    }

    public Task<RouterSecret?> FindSecretAsync(string? id, string name, CancellationToken ct)
    {
        Check();
        return Task.FromResult((id is null ? null : Secrets.FirstOrDefault(s => s.Id == id)) ?? Secrets.FirstOrDefault(s => s.Name == name));
    }

    public Task<RouterSecret> CreateSecretAsync(RouterSecretWrite w, CancellationToken ct)
    {
        Check();
        Creates++;
        var s = new RouterSecret($"*{next++:X}", w.Name, w.Password, w.Profile, w.Disabled, w.Comment, w.RemoteAddress, w.LocalAddress, "pppoe");
        Secrets.Add(s);
        return Task.FromResult(s);
    }

    public Task<RouterSecret> UpdateSecretAsync(string id, RouterSecretWrite w, CancellationToken ct)
    {
        Check();
        Updates++;
        var i = Secrets.FindIndex(s => s.Id == id);
        var old = Secrets[i];
        Secrets[i] = old with { Name = w.Name, Password = w.Password ?? old.Password, Profile = w.Profile, Disabled = w.Disabled, Comment = w.Comment };
        return Task.FromResult(Secrets[i]);
    }

    public Task DeleteSecretAsync(string id, CancellationToken cancellationToken)
    {
        Check();
        if (Secrets.RemoveAll(s => s.Id == id) == 0)
            throw new RouterException(RouterErrorKind.NotFound, "The router has no such record.");
        Deletes++;
        if (LoseDeleteResponse)
            throw new RouterException(RouterErrorKind.Timeout, "The router did not answer in time.");
        return Task.CompletedTask;
    }

    public async Task<RouterActiveSession?> FindActiveSessionAsync(string name, CancellationToken ct)
    {
        Check();
        if (BeforeSessionRead is { } beforeRead)
            await beforeRead(ct);
        return Online.Contains(name) ? ActiveSession(name) : null;
    }

    public int ActiveSessionReads { get; private set; }
    public int Disconnects { get; private set; }
    public async Task<IReadOnlyList<RouterActiveSession>> ListActivePppoeSessionsAsync(CancellationToken ct)
    {
        Check();
        if (BeforeSessionRead is { } beforeRead)
            await beforeRead(ct);
        ActiveSessionReads++;
        return Online.Select(ActiveSession).ToList();
    }

    public Task DisconnectPppoeSessionAsync(string id, CancellationToken ct)
    {
        Check();
        if (!Online.Remove(id)) throw new RouterException(RouterErrorKind.NotFound, "The PPPoE session has ended.");
        Disconnects++;
        return Task.CompletedTask;
    }

    private static RouterActiveSession ActiveSession(string name)
        => new(name, "10.0.0.9", "1h", null, name, "session-" + name);

    public List<RouterPppProfile> Profiles { get; } = [new("*P0", "default", null)];
    public int ProfileWrites { get; private set; }

    public RouterPppProfile AddProfile(string name, string? rateLimit = null)
    {
        var p = new RouterPppProfile($"*P{next++:X}", name, rateLimit);
        Profiles.Add(p);
        return p;
    }

    public Task<IReadOnlyList<RouterPppProfile>> ListProfilesAsync(CancellationToken ct)
    {
        Check();
        return Task.FromResult<IReadOnlyList<RouterPppProfile>>(Profiles.ToList());
    }

    public Task<RouterPppProfile> CreateProfileAsync(string name, string rateLimit, CancellationToken ct)
    {
        Check();
        ProfileWrites++;
        return Task.FromResult(AddProfile(name, rateLimit));
    }

    public Task<RouterPppProfile> UpdateProfileRateLimitAsync(string id, string rateLimit, CancellationToken ct)
    {
        Check();
        ProfileWrites++;
        var i = Profiles.FindIndex(p => p.Id == id);
        Profiles[i] = Profiles[i] with { RateLimit = rateLimit };
        return Task.FromResult(Profiles[i]);
    }

    public RouterSecret Add(string name, string profile, bool disabled = false, string? comment = null, string? password = "pw")
    {
        var s = new RouterSecret($"*{next++:X}", name, password, profile, disabled, comment, null, null, "pppoe");
        Secrets.Add(s);
        return s;
    }

    private void Check()
    {
        if (Down) throw new RouterException(RouterErrorKind.Unreachable, "The router at test:443 could not be reached.");
    }
}

public class RouterTests
{
    private static readonly IDataProtectionProvider Keys = new EphemeralDataProtectionProvider();

    private static RouterProvisioner Provisioner(NetoraDbContext db, FakeRouter router)
        => new(db, router, new PppoePasswordProtector(Keys), NullLogger<RouterProvisioner>.Instance);

    private static async Task<long> ApprovedAsync(TestDb t, int customerId, ApprovalOperation op, Action<Customer>? change = null)
    {
        await using var db = t.NewContext();
        var c = await db.Customers.SingleAsync(x => x.Id == customerId);
        change?.Invoke(c);
        var r = new ApprovalRequest
        {
            CustomerId = customerId, Operation = op, Status = ApprovalStatus.Approved, ProvisioningStatus = ProvisioningStatus.NotSent,
            RequestedByUserId = "staff-id", RequestedByUserName = "staff01", RequestedAtUtc = DateTimeOffset.UtcNow,
        };
        db.ApprovalRequests.Add(r);
        await db.SaveChangesAsync();
        return r.Id;
    }

    private static async Task<(ApprovalRequest Request, Customer Customer)> LoadAsync(TestDb t, long requestId)
    {
        await using var db = t.NewContext();
        var r = await db.ApprovalRequests.SingleAsync(x => x.Id == requestId);
        return (r, await db.Customers.SingleAsync(x => x.Id == r.CustomerId));
    }

    private static async Task<ProvisioningResult> ProvisionAsync(TestDb t, FakeRouter router, long id, bool recreateMissing = false)
    {
        await using var db = t.NewContext();
        return await Provisioner(db, router).ProvisionAsync(id, "manager-id", "manager01", default, recreateMissing);
    }

    private static void SetPassword(Customer c) => c.PppoePasswordProtected = new PppoePasswordProtector(Keys).Protect("Secret#123");

    // ----- 04.02 create after approval -----

    [Fact]
    public async Task Legacy_password_masks_never_overwrite_router_credentials()
    {
        using var t = new TestDb();
        var ids = t.Seed();
        var router = new FakeRouter();
        router.Add("maria_santos", "Fiber 100 Mbps", password: "Actual#Password");
        var protector = new PppoePasswordProtector(Keys);
        var disable = await ApprovedAsync(t, ids.Normal, ApprovalOperation.DisablePppoe,
            customer =>
            {
                customer.PppoePasswordProtected = protector.Protect("*****");
                customer.Status = CustomerStatus.Disabled;
            });
        var create = await ApprovedAsync(t, ids.Pending, ApprovalOperation.CreatePppoe,
            customer => customer.PppoePasswordProtected = protector.Protect("*****"));

        Assert.Equal("Succeeded", (await ProvisionAsync(t, router, disable)).Status);
        Assert.Equal("Actual#Password", Assert.Single(router.Secrets).Password);
        Assert.Equal("Failed", (await ProvisionAsync(t, router, create)).Status);
        Assert.Equal(0, router.Creates);
    }

    [Fact]
    public async Task Approved_creation_creates_the_secret_once_and_marks_it_synced()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter();
        var id = await ApprovedAsync(t, ids.Pending, ApprovalOperation.CreatePppoe, c => { SetPassword(c); c.Status = CustomerStatus.Active; });

        var first = await ProvisionAsync(t, router, id);
        var again = await ProvisionAsync(t, router, id);

        Assert.Equal("Succeeded", first.Status);
        Assert.Equal("Succeeded", again.Status);
        Assert.Equal(1, router.Creates);
        Assert.Equal(0, router.Updates);
        var secret = Assert.Single(router.Secrets);
        Assert.Equal("pia_pending", secret.Name);
        Assert.Equal("Secret#123", secret.Password);
        Assert.False(secret.Disabled);
        Assert.Contains(RouterRules.Marker(ids.Pending), secret.Comment);
        var (r, c2) = await LoadAsync(t, id);
        Assert.Equal(1, r.ProvisioningAttempts);
        Assert.Equal(RouterSyncStatus.Synced, c2.RouterSyncStatus);
        Assert.Equal(secret.Id, c2.RouterSecretId);
    }

    [Fact]
    public async Task Creation_never_overwrites_a_secret_netora_did_not_create()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter();
        var foreign = router.Add("pia_pending", "Old Plan", comment: "someone else");
        var id = await ApprovedAsync(t, ids.Pending, ApprovalOperation.CreatePppoe, c => { SetPassword(c); c.Status = CustomerStatus.Active; });

        var result = await ProvisionAsync(t, router, id);

        Assert.Equal("Failed", result.Status);
        Assert.Contains("was not created by Netora", result.Error);
        Assert.Equal(foreign, router.Secrets.Single());
        var (_, c) = await LoadAsync(t, id);
        Assert.Equal(RouterSyncStatus.Failed, c.RouterSyncStatus);
    }

    [Fact]
    public async Task Approved_creation_rechecks_the_subscriber_ip_and_can_retry_after_it_is_free()
    {
        using var fixture = new TestDb();
        var ids = fixture.Seed();
        var router = new FakeRouter();
        router.Online.Add("another_subscriber");
        var id = await ApprovedAsync(fixture, ids.Pending, ApprovalOperation.CreatePppoe, customer =>
        {
            SetPassword(customer);
            customer.Status = CustomerStatus.Active;
            customer.PppoeRemoteAddress = "10.0.0.9";
        });

        var failed = await ProvisionAsync(fixture, router, id);

        Assert.Equal("Failed", failed.Status);
        Assert.Contains("active MikroTik session", failed.Error);
        Assert.Empty(router.Secrets);

        router.Online.Clear();
        Assert.Equal("Succeeded", (await ProvisionAsync(fixture, router, id)).Status);
        Assert.Equal("10.0.0.9", Assert.Single(router.Secrets).RemoteAddress);
    }

    [Fact]
    public async Task A_retry_adopts_the_secret_an_earlier_attempt_created()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter();
        router.Add("pia_pending", "Fiber 50 Mbps", comment: RouterRules.Marker(ids.Pending));
        var id = await ApprovedAsync(t, ids.Pending, ApprovalOperation.CreatePppoe, c => { SetPassword(c); c.Status = CustomerStatus.Active; });

        var result = await ProvisionAsync(t, router, id);

        Assert.Equal("Succeeded", result.Status);
        Assert.Equal(0, router.Creates);
        Assert.Single(router.Secrets);
    }

    // ----- 04.03 and 04.05 -----

    [Fact]
    public async Task Disable_and_terminate_disable_the_secret_and_never_delete_it()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter();
        router.Add("maria_santos", "Fiber 100 Mbps");
        var disable = await ApprovedAsync(t, ids.Normal, ApprovalOperation.DisablePppoe, c => c.Status = CustomerStatus.Disabled);
        Assert.Equal("Succeeded", (await ProvisionAsync(t, router, disable)).Status);
        Assert.True(router.Secrets.Single().Disabled);

        var terminate = await ApprovedAsync(t, ids.Normal, ApprovalOperation.TerminatePppoe, c => c.Status = CustomerStatus.Terminated);
        Assert.Equal("Succeeded", (await ProvisionAsync(t, router, terminate)).Status);
        Assert.Single(router.Secrets);
        Assert.True(router.Secrets.Single().Disabled);
    }

    [Fact]
    public async Task Plan_change_sets_the_profile()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter();
        router.Add("maria_santos", "Fiber 100 Mbps");
        var id = await ApprovedAsync(t, ids.Normal, ApprovalOperation.ChangePlan, c => c.PlanId = t.PlanIds["Fiber 300 Mbps"]);

        Assert.Equal("Succeeded", (await ProvisionAsync(t, router, id)).Status);
        Assert.Equal("Fiber 300 Mbps", router.Secrets.Single().Profile);
    }

    [Fact]
    public async Task Failed_plan_change_can_explicitly_recreate_a_missing_secret_from_saved_settings()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter();
        router.AddProfile("Fiber 300 Mbps");
        var stale = router.Add("another_account", "default");
        var id = await ApprovedAsync(t, ids.Normal, ApprovalOperation.ChangePlan, c =>
        {
            SetPassword(c);
            c.RouterSecretId = stale.Id;
            c.PlanId = t.PlanIds["Fiber 300 Mbps"];
            c.PppoeLocalAddress = "10.0.0.1";
            c.PppoeRemoteAddress = "10.0.0.42";
        });

        Assert.Equal("Failed", (await ProvisionAsync(t, router, id)).Status);
        Assert.Equal(0, router.Creates);
        Assert.Equal(0, router.Updates);
        Assert.Equal("Succeeded", (await ProvisionAsync(t, router, id, recreateMissing: true)).Status);
        var secret = Assert.Single(router.Secrets, s => s.Name == "maria_santos");
        Assert.Equal(("Fiber 300 Mbps", "Secret#123", "10.0.0.1", "10.0.0.42", false),
            (secret.Profile, secret.Password, secret.LocalAddress, secret.RemoteAddress, secret.Disabled));
        Assert.Equal(secret.Id, (await LoadAsync(t, id)).Customer.RouterSecretId);
        Assert.Contains(stale, router.Secrets);
        Assert.Equal("Succeeded", (await ProvisionAsync(t, router, id, recreateMissing: true)).Status);
        Assert.Equal(1, router.Creates);
    }

    [Fact]
    public async Task Recreating_a_missing_secret_never_updates_a_secret_that_has_reappeared()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter();
        var id = await ApprovedAsync(t, ids.Normal, ApprovalOperation.ChangePlan, SetPassword);
        Assert.Equal("Failed", (await ProvisionAsync(t, router, id)).Status);
        var existing = router.Add("maria_santos", "default");

        var result = await ProvisionAsync(t, router, id, recreateMissing: true);
        Assert.Contains("already exists", result.Error);
        Assert.Equal(existing, Assert.Single(router.Secrets));
        Assert.Equal(0, router.Creates);
        Assert.Equal(0, router.Updates);
    }

    [Fact]
    public async Task Manager_can_recreate_missing_disabled_account_without_a_plan_change_request()
    {
        using var t = new TestDb();
        var ids = t.Seed();
        await using var db = t.NewContext();
        var customer = await db.Customers.SingleAsync(x => x.Id == ids.Normal);
        customer.Status = CustomerStatus.Disabled;
        customer.PppoePasswordProtected = t.Passwords.Protect("Secret#123");
        await db.SaveChangesAsync();
        var router = new FakeRouter();
        router.AddProfile("Fiber 100 Mbps");
        var provisioner = new RouterProvisioner(db, router, t.Passwords, NullLogger<RouterProvisioner>.Instance);
        var commands = t.PppoeCommands(db, provisioner);
        var input = new RecreatePppoeRequest(customer.ConcurrencyStamp);

        Assert.Equal(PppoeOutcome.Forbidden, (await commands.RecreateAsync(customer.Id, input, TestDb.Staff, default)).Outcome);
        Assert.Equal(PppoeOutcome.Conflict, (await commands.RecreateAsync(customer.Id, new("stale"), TestDb.Manager, default)).Outcome);
        var result = await commands.RecreateAsync(customer.Id, input, TestDb.Manager, default);

        Assert.Equal(PppoeOutcome.Ok, result.Outcome);
        Assert.Equal("RecreatePppoe", result.Request!.Operation);
        Assert.Equal("Succeeded", result.Request.ProvisioningStatus);
        var secret = Assert.Single(router.Secrets);
        Assert.Equal("Fiber 100 Mbps", secret.Profile);
        Assert.True(secret.Disabled);
        Assert.Equal(secret.Id, (await LoadAsync(t, result.Request.Id)).Customer.RouterSecretId);
        Assert.Equal(PppoeOutcome.Conflict, (await commands.RecreateAsync(customer.Id, input, TestDb.Manager, default)).Outcome);
        Assert.Single(router.Secrets);
    }

    [Fact]
    public async Task Router_failures_are_recorded_and_retried_until_they_succeed_then_never_again()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter { Down = true };
        router.Secrets.Add(new RouterSecret("*99", "maria_santos", "pw", "Fiber 100 Mbps", false, null, null, null, "pppoe"));
        var id = await ApprovedAsync(t, ids.Normal, ApprovalOperation.DisablePppoe, c => c.Status = CustomerStatus.Disabled);

        var failed = await ProvisionAsync(t, router, id);
        Assert.Equal("Failed", failed.Status);
        Assert.Contains("could not be reached", failed.Error);
        await using (var db = t.NewContext())
            Assert.True(ApprovalCommands.CanRetry(await db.ApprovalRequests.SingleAsync(r => r.Id == id)));

        router.Down = false;
        var retried = await ProvisionAsync(t, router, id);
        Assert.Equal("Succeeded", retried.Status);
        Assert.Equal(2, retried.Attempts);
        await using (var db = t.NewContext())
        {
            var r = await db.ApprovalRequests.SingleAsync(x => x.Id == id);
            Assert.False(ApprovalCommands.CanRetry(r));
            Assert.Null(r.ProvisioningError);
            Assert.Equal(2, await db.CustomerActivities.CountAsync(a => a.CustomerId == ids.Normal && a.Action.StartsWith("RouterProvision")));
        }
    }

    [Fact]
    public async Task Pending_and_rejected_requests_are_not_sent()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter();
        await using (var db = t.NewContext())
        {
            db.ApprovalRequests.Add(new ApprovalRequest
            {
                CustomerId = ids.Normal, Operation = ApprovalOperation.DisablePppoe, Status = ApprovalStatus.Rejected,
                RequestedByUserId = "x", RequestedByUserName = "x", RequestedAtUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        long rejected;
        await using (var db = t.NewContext()) rejected = (await db.ApprovalRequests.SingleAsync()).Id;

        var result = await ProvisionAsync(t, router, rejected);

        Assert.Equal("NotApplicable", result.Status);
        Assert.Equal(0, router.Creates + router.Updates);
    }

    [Fact]
    public async Task Approving_a_staff_request_sends_it_to_the_router()
    {
        var t = new TestDb(); var ids = t.Seed();
        await using (var db = t.NewContext())
            await t.PppoeCommands(db).SubmitAsync(ids.Normal, new Netora.Application.Pppoe.SubmitPppoeRequest("Disable", null), TestDb.Staff, default);
        Assert.Empty(t.Provisioner.Calls);

        long id;
        await using (var db = t.NewContext()) id = (await db.ApprovalRequests.SingleAsync()).Id;
        await using (var db = t.NewContext())
            await t.PppoeCommands(db).DecideAsync(ids.Normal, id, new Netora.Application.Pppoe.DecidePppoeRequest(true, null), TestDb.Manager, default);

        Assert.Equal([id], t.Provisioner.Calls);
    }

    // ----- 09.03 / 09.04 status and mismatch -----

    [Fact]
    public async Task Retrying_an_old_creation_cannot_recreate_a_terminated_account()
    {
        using var fixture = new TestDb();
        var ids = fixture.Seed();
        var requestId = await ApprovedAsync(fixture, ids.Terminated, ApprovalOperation.CreatePppoe);
        var router = new FakeRouter();
        await using var db = fixture.NewContext();

        var result = await Provisioner(db, router).ProvisionAsync(requestId, "manager-id", "manager", default);

        Assert.Equal("Superseded", result.Status);
        Assert.Empty(router.Secrets);
        Assert.Equal(0, router.Creates);
    }

    [Fact]
    public async Task Status_reports_mismatches_without_changing_anything()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter();
        router.Add("maria_santos", "Fiber 30 Mbps", disabled: true);
        router.Online.Add("maria_santos");

        await using var db = t.NewContext();
        var status = await new RouterStatusService(db, router).CheckAsync(ids.Normal, viewerIsManager: false, default);

        Assert.NotNull(status);
        Assert.True(status!.Reachable);
        Assert.True(status.SecretFound);
        Assert.Equal("Disabled", status.SecretState);
        Assert.Contains(status.Mismatches, m => m.Field == "PPP Profile" && m.Expected == "Fiber 100 Mbps" && m.Actual == "Fiber 30 Mbps");
        Assert.Contains(status.Mismatches, m => m.Field == "Secret state" && m.Expected == "Enabled");
        Assert.Equal(0, router.Updates);
        Assert.True(status.SessionActive);   // An established session can outlive a change to the secret.
    }

    [Fact]
    public async Task Status_reports_router_addresses_and_profile_defaults_when_the_account_is_offline()
    {
        using var fixture = new TestDb();
        var ids = fixture.Seed();
        var router = new FakeRouter();
        router.Profiles.Add(new("*P1", "Fiber 100 Mbps", null, "10.12.0.1", "subscriber-pool"));
        router.Add("maria_santos", "Fiber 100 Mbps");
        await using var db = fixture.NewContext();
        var service = new RouterStatusService(db, router);

        var inherited = (await service.CheckAsync(ids.Normal, true, default))!;
        Assert.False(inherited.SessionActive);
        Assert.Null(inherited.AssignedIp);
        Assert.Equal(new PppoeRouterAddressesDto("10.12.0.1", "subscriber-pool", true, true), inherited.Addresses);

        router.Secrets[0] = router.Secrets[0] with { RemoteAddress = "10.12.0.42" };
        var overridden = (await service.CheckAsync(ids.Normal, true, default))!;
        Assert.Equal(new PppoeRouterAddressesDto("10.12.0.1", "10.12.0.42", true, false), overridden.Addresses);
    }

    [Fact]
    public async Task Status_flags_missing_secrets_hides_manager_only_and_survives_a_dead_router()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter();
        await using var db = t.NewContext();
        var service = new RouterStatusService(db, router);

        var missing = await service.CheckAsync(ids.Normal, true, default);
        var pending = await service.CheckAsync(ids.Pending, true, default);
        var hidden = await service.CheckAsync(ids.ManagerOnly, viewerIsManager: false, default);
        router.Down = true;
        var down = await service.CheckAsync(ids.Normal, true, default);

        Assert.Contains(missing!.Mismatches, m => m.Field == "PPPoE secret" && m.Actual == "Missing on the router");
        Assert.Empty(pending!.Mismatches);
        Assert.Null(hidden);
        Assert.False(down!.Reachable);
        Assert.Contains("could not be reached", down.Error);
    }

    // ----- 04.04 import -----

    [Fact]
    public async Task Import_does_not_save_a_router_password_mask()
    {
        using var fixture = new TestDb();
        var router = new FakeRouter();
        router.Add("masked_import", "Fiber 50 Mbps", password: "*****");
        await using var db = fixture.NewContext();
        var import = new PppoeImportService(db, router, new PppoePasswordProtector(Keys),
            NullLogger<PppoeImportService>.Instance);

        Assert.Equal(1, (await import.ImportAsync(new ImportRequest(["masked_import"]), "manager", "manager", default)).Imported);
        Assert.Null((await db.Customers.SingleAsync()).PppoePasswordProtected);
    }

    [Fact]
    public async Task Import_scans_on_demand_skips_existing_usernames_and_imports_with_unknown_nap()
    {
        var t = new TestDb(); var ids = t.Seed();
        var router = new FakeRouter();
        router.Add("maria_santos", "Fiber 100 Mbps");
        router.Add("rosa_new", "Fiber 50 Mbps", disabled: true, comment: "Rosa Dela Cruz");
        router.Add("bad name!", "x");

        await using (var db = t.NewContext())
        {
            var scan = await new PppoeImportService(db, router, new PppoePasswordProtector(Keys), NullLogger<PppoeImportService>.Instance).ScanAsync(default);
            Assert.Equal(1, scan.NewCount);
            Assert.Equal("Already imported", scan.Items.Single(i => i.Name == "maria_santos").State);
            Assert.Equal("Cannot import", scan.Items.Single(i => i.Name == "bad name!").State);
            Assert.Equal(0, await db.Customers.CountAsync(c => c.PppoeUsername == "rosa_new"));
        }

        await using (var db = t.NewContext())
        {
            var import = new PppoeImportService(db, router, new PppoePasswordProtector(Keys), NullLogger<PppoeImportService>.Instance);
            var result = await import.ImportAsync(new ImportRequest(["rosa_new", "maria_santos"]), "manager-id", "manager01", default);
            Assert.Equal(1, result.Imported);
            Assert.Equal(1, result.Skipped);
        }

        await using (var db = t.NewContext())
        {
            var c = await db.Customers.SingleAsync(x => x.PppoeUsername == "rosa_new");
            Assert.Equal(t.NapIds[Customer.UnknownNap], c.NapBoxId);
            Assert.Equal(t.PlanIds["Fiber 50 Mbps"], c.PlanId);   // the plan whose profile the secret uses
            Assert.Equal(CustomerStatus.Disabled, c.Status);
            Assert.Equal(("Rosa", "Dela Cruz"), (c.FirstName, c.LastName));
            Assert.Equal(router.Secrets.Single(s => s.Name == "rosa_new").Id, c.RouterSecretId);
            Assert.Equal("pw", new PppoePasswordProtector(Keys).Unprotect(c.PppoePasswordProtected!));
            var again = await new PppoeImportService(db, router, new PppoePasswordProtector(Keys), NullLogger<PppoeImportService>.Instance)
                .ImportAsync(new ImportRequest(["rosa_new"]), "manager-id", "manager01", default);
            Assert.Equal(0, again.Imported);
        }
        Assert.Equal(0, router.Updates + router.Creates);
    }

    // ----- helpers -----

    [Fact]
    public async Task Import_reuses_an_archived_username_and_lists_the_new_customer_and_account()
    {
        using var fixture = new TestDb();
        var ids = fixture.Seed();
        await using var db = fixture.NewContext();
        var archived = await db.Customers.SingleAsync(c => c.Id == ids.Normal);
        archived.Status = CustomerStatus.Terminated;
        archived.PppoeDeletedAtUtc = DateTimeOffset.UtcNow;
        archived.DeletedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        var username = archived.PppoeUsername;
        var router = new FakeRouter();
        router.Add(username, "Fiber 100 Mbps");
        var import = new PppoeImportService(db, router, new PppoePasswordProtector(Keys),
            NullLogger<PppoeImportService>.Instance);

        Assert.Equal("New", Assert.Single((await import.ScanAsync(default)).Items).State);
        Assert.Equal(1, (await import.ImportAsync(new ImportRequest([username]), "manager", "manager", default)).Imported);

        var customer = Assert.Single((await fixture.Queries(db).ListAsync(new(Search: username), true, default)).Items);
        var account = Assert.Single((await new PppoeQueries(db).ListAsync(new(Search: username), true, default)).Items);
        Assert.NotEqual(archived.Id, customer.Id);
        Assert.Equal(customer.Id, account.CustomerId);
        Assert.NotNull((await db.Customers.IgnoreQueryFilters().SingleAsync(c => c.Id == archived.Id)).DeletedAtUtc);
        Assert.Equal(0, (await import.ImportAsync(new ImportRequest([username]), "manager", "manager", default)).Imported);
        Assert.Equal(0, router.Creates + router.Updates + router.Deletes);
    }

    [Theory]
    [InlineData("Home router [netora:NET-0005]", "Home router")]
    [InlineData("[netora:NET-0005]", null)]
    [InlineData(null, null)]
    public void Marker_is_removed_from_comments(string? comment, string? expected)
        => Assert.Equal(expected, RouterRules.StripMarker(comment));

    [Theory]
    [InlineData("AB:CD", false)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("01 23 45 67 89 AB CD EF 01 23 45 67 89 AB CD EF 01 23 45 67 89 AB CD EF 01 23 45 67 89 AB CD EF", true)]
    public void Certificate_fingerprint_must_be_sha256(string value, bool valid)
    {
        var result = new UpdateRouterSettingsRequestValidator().Validate(new UpdateRouterSettingsRequest("r", "10.0.0.1", 443, "u", null, false, value));
        Assert.Equal(valid, result.IsValid);
    }
}
