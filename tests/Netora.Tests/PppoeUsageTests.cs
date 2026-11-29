using System.Text.Json;
using Netora.Infrastructure.Router;

namespace Netora.Tests;

public sealed class PppoeUsageTests
{
    [Fact]
    public void ReadsRouterTxAsDownloadAndFlagsADisappearingInterface()
    {
        using var bindings = JsonDocument.Parse("""
            [
              {".id":"*1","name":"<pppoe-alice>","user":"alice","running":"true"},
              {".id":"*2","name":"<pppoe-bob>","user":"bob","running":"true"}
            ]
            """);
        using var interfaces = JsonDocument.Parse("""
            [
              {".id":"*1","name":"<pppoe-alice>","running":"true","type":"pppoe-in",
               "last-link-up-time":"2026-11-29 10:00:00","link-downs":"0","tx-byte":"18446744073709551615","rx-byte":"1000"}
            ]
            """);

        var snapshot = RouterOsRestClient.ParsePppoeUsageSnapshot(bindings.RootElement, interfaces.RootElement);

        var sample = Assert.Single(snapshot.Counters);
        Assert.Equal("alice", sample.Username);
        Assert.Equal(1000m, sample.UploadBytes);
        Assert.Equal((decimal)ulong.MaxValue, sample.DownloadBytes);
        Assert.Equal(1, snapshot.SkippedInterfaces);
    }

    [Fact]
    public void BaselinesSeparateSessionsAndNeverSubtractAcrossAReset()
    {
        var baseline = PppoeUsageCollector.CreateSample(new("alice", "one", 100, 200), 7, null);
        Assert.Null(baseline.UploadDeltaBytes);
        Assert.Null(baseline.DownloadDeltaBytes);

        var next = PppoeUsageCollector.CreateSample(new("alice", "one", 125, 200), 7, baseline);
        Assert.Equal(25m, next.UploadDeltaBytes);
        Assert.Equal(0m, next.DownloadDeltaBytes);

        var reset = PppoeUsageCollector.CreateSample(new("alice", "one", 1, 210), 7, next);
        Assert.Null(reset.UploadDeltaBytes);
        Assert.Equal(10m, reset.DownloadDeltaBytes);

        var reconnect = PppoeUsageCollector.CreateSample(new("alice", "two", 1000, 2000), 7, reset);
        Assert.Null(reconnect.UploadDeltaBytes);
        Assert.Null(reconnect.DownloadDeltaBytes);

        var reassigned = PppoeUsageCollector.CreateSample(new("alice", "one", 150, 300), 8, next);
        Assert.Null(reassigned.UploadDeltaBytes);
        Assert.Null(reassigned.DownloadDeltaBytes);
    }
}
