using Microsoft.EntityFrameworkCore;
using Netora.Application.Pppoe;
using Netora.Application.Router;
using Netora.Domain.Customers;
using Netora.Infrastructure.Pppoe;
using Netora.Infrastructure.Router;

namespace Netora.Tests;

public class CustomerRouterStatusTests
{
    [Fact]
    public async Task Customer_list_reports_external_pppoe_deletion_and_router_outage()
    {
        using var t = new TestDb();
        var ids = t.Seed();
        await using var db = t.NewContext();
        var customer = await db.Customers.Include(c => c.Plan).SingleAsync(c => c.Id == ids.Normal);
        customer.RouterSecretId = "*A";
        customer.RouterSyncStatus = RouterSyncStatus.Synced;
        await db.SaveChangesAsync();

        var router = new FakeRouter { Mode = "RouterOS" };
        var secret = new RouterSecret("*A", customer.PppoeUsername, null, customer.Plan.RouterProfile,
            false, null, null, null, "pppoe");
        router.Secrets.Add(secret);
        var queries = t.Queries(db, router);

        var before = await queries.ListAsync(new(), false, default);
        Assert.Equal("RouterOS", before.RouterMode);
        Assert.Equal("Synced", Assert.Single(before.Items, c => c.Id == ids.Normal).RouterStatus);
        Assert.Equal("NotCreated", Assert.Single(before.Items, c => c.Id == ids.Pending).RouterStatus);

        router.Secrets[0] = secret with { Name = "unrelated_account" };
        var after = await queries.ListAsync(new(Status: "Active"), false, default);
        var row = Assert.Single(after.Items);
        Assert.Equal(ids.Normal, row.Id);
        Assert.Equal("Active", row.Status);
        Assert.Equal("Missing", row.RouterStatus);
        Assert.Equal(before.Stats, after.Stats);

        router.Down = true;
        var unavailable = await queries.ListAsync(new(Status: "Active"), false, default);
        Assert.Equal("Unavailable", Assert.Single(unavailable.Items).RouterStatus);
    }

    [Fact]
    public async Task Mismatch_diagnostics_uses_the_same_secret_as_the_customer_list()
    {
        using var t = new TestDb();
        var ids = t.Seed();
        await using var db = t.NewContext();
        var customer = await db.Customers.Include(c => c.Plan).SingleAsync(c => c.Id == ids.Normal);
        customer.RouterSecretId = "*A";
        await db.SaveChangesAsync();

        var router = new FakeRouter();
        router.Secrets.Add(new("*A", "unrelated_account", null, "default", false, null, null, null, "pppoe"));
        var actual = new RouterSecret("*B", customer.PppoeUsername, null, "default", false, null, null, null, "any");
        router.Secrets.Add(actual);

        var query = new Netora.Application.Customers.CustomerListQuery(Search: customer.PppoeUsername);
        var result = await t.Queries(db, router).ListAsync(query, false, default);
        Assert.Equal("Mismatch", Assert.Single(result.Items).RouterStatus);

        var status = new RouterStatusService(db, router);
        var diagnostic = await status.DiagnoseAsync(customer.Id, false, includeLogs: false, default);
        Assert.Equal(new RouterMismatchDto("PPP Profile", customer.Plan.RouterProfile, "default"),
            Assert.Single(diagnostic!.Status.Mismatches));
        var comparison = diagnostic.Status.Comparison!;
        Assert.Equal(6, comparison.Count);
        Assert.Equal(new RouterSettingComparisonDto("PPP Profile", customer.Plan.RouterProfile, "default", false),
            Assert.Single(comparison, item => !item.Matches));
        Assert.Contains(comparison, item => item.Field == "PPP Service" && item.Actual == "any" && item.Matches);

        router.Secrets.Add(actual with { Id = "*C" });
        diagnostic = await status.DiagnoseAsync(customer.Id, false, includeLogs: false, default);
        Assert.Equal("Multiple secrets with this username", Assert.Single(diagnostic!.Status.Mismatches).Actual);
    }

    [Fact]
    public async Task Manager_can_save_the_assigned_profile_without_changing_the_plan_or_router()
    {
        using var t = new TestDb();
        var ids = t.Seed();
        await using var db = t.NewContext();
        var customer = await db.Customers.Include(c => c.Plan).SingleAsync(c => c.Id == ids.Normal);
        var planId = customer.PlanId;
        var planProfile = customer.Plan.RouterProfile;
        const string routerProfile = "Custom profile on MikroTik";
        var router = new FakeRouter { Mode = "RouterOS" };
        router.Secrets.Add(new("*1", customer.PppoeUsername, null, routerProfile, false, null, null, null, "pppoe"));
        var queries = new PppoeQueries(db, router);
        var before = (await queries.GetAsync(customer.Id, true, default))!;
        Assert.True(before.CanSaveRouterProfile);
        Assert.Equal(planProfile, before.SavedProfile);
        Assert.Equal(routerProfile, before.ProfileOnRouter);
        Assert.False((await queries.GetAsync(customer.Id, false, default))!.CanSaveRouterProfile);

        var commands = t.PppoeCommands(db, router: router);
        var request = new SavePppoeRouterProfileRequest(routerProfile, before.ConcurrencyStamp);
        Assert.Equal(PppoeOutcome.Forbidden, (await commands.SaveRouterProfileAsync(customer.Id, request, TestDb.Staff, default)).Outcome);
        Assert.Equal(PppoeOutcome.RouterProfileChanged, (await commands.SaveRouterProfileAsync(customer.Id,
            request with { Profile = "Outdated profile" }, TestDb.Manager, default)).Outcome);
        router.Down = true;
        Assert.Equal(PppoeOutcome.RouterProfileUnavailable, (await commands.SaveRouterProfileAsync(customer.Id, request, TestDb.Manager, default)).Outcome);
        router.Down = false;

        Assert.Equal(PppoeOutcome.Ok, (await commands.SaveRouterProfileAsync(customer.Id, request, TestDb.Manager, default)).Outcome);
        Assert.Equal(PppoeOutcome.Conflict, (await commands.SaveRouterProfileAsync(customer.Id, request, TestDb.Manager, default)).Outcome);
        await using var read = t.NewContext();
        var saved = await read.Customers.Include(c => c.Plan).SingleAsync(c => c.Id == customer.Id);
        Assert.Equal(planId, saved.PlanId);
        Assert.Equal(planProfile, saved.Plan.RouterProfile);
        Assert.Equal(routerProfile, saved.EffectivePppoeProfile);
        Assert.Equal(0, router.Updates + router.Creates + router.Deletes);
        Assert.Single(await read.CustomerActivities.Where(a => a.CustomerId == saved.Id && a.Action == "PppoeProfileSavedFromRouter").ToListAsync());

        Assert.Equal("Synced", (await queries.GetAsync(customer.Id, true, default))!.RouterStatus);
        var diagnostic = (await new RouterStatusService(read, router).DiagnoseAsync(saved.Id, true, false, default))!;
        Assert.Empty(diagnostic.Status.Mismatches);
        Assert.Equal(routerProfile, diagnostic.Status.ExpectedProfile);
        var newPlan = await read.InternetPlans.SingleAsync(p => p.Name == "Fiber 50 Mbps");
        saved.SetPlan(newPlan);
        Assert.Equal(newPlan.RouterProfile, saved.EffectivePppoeProfile);
    }
}
