using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Netora.Application.Router;
using Netora.Infrastructure.Router;

namespace Netora.UsageWorker;

internal sealed class UsageOptions
{
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(10);
}

internal sealed class UsageRouterOptions
{
    public string Address { get; set; } = "";
    public int Port { get; set; } = 443;
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public string? CertificateThumbprint { get; set; }
}

internal sealed class UsageRouterConnection(IOptionsSnapshot<UsageRouterOptions> options) : IRouterConnectionProvider
{
    public string RouterKey => $"{options.Value.Address.ToLowerInvariant()}:{options.Value.Port}";

    public Task<RouterConnection?> GetAsync(CancellationToken cancellationToken)
    {
        var router = options.Value;
        return Task.FromResult<RouterConnection?>(new(router.Address, router.Port, router.UserName, router.Password,
            router.CertificateThumbprint, null));
    }
}

internal sealed class UsageWorker(IServiceScopeFactory scopes, IOptions<UsageOptions> options, TimeProvider time,
    ILogger<UsageWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.PollInterval;
        logger.LogInformation("Collecting PPPoE usage every {PollInterval}", interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            var startedAt = time.GetTimestamp();
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var key = services.GetRequiredService<UsageRouterConnection>().RouterKey;
                await services.GetRequiredService<IPppoeUsageCollector>().CollectAsync(key, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (RouterException ex)
            {
                logger.LogWarning("PPPoE usage poll failed on RouterOS. Error kind {ErrorKind}", ex.Kind);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "PPPoE usage poll failed");
            }

            var remaining = interval - time.GetElapsedTime(startedAt);
            // If a poll overruns its interval, wait a full interval before retrying.
            await Task.Delay(remaining > TimeSpan.Zero ? remaining : interval, time, stoppingToken);
        }
    }
}
