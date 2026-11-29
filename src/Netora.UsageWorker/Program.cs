using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Netora.Infrastructure.Persistence;
using Netora.Infrastructure.Router;
using Netora.UsageWorker;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Configuration.AddJsonFile("appsettings.Secrets.json", optional: true)
    .AddEnvironmentVariables().AddCommandLine(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("Set ConnectionStrings:DefaultConnection for the Netora SQL Server database.");

builder.Services.AddDbContext<NetoraDbContext>(options => options.UseSqlServer(connectionString));
builder.Services.Configure<RouterOptions>(builder.Configuration.GetSection("Router"));
builder.Services.AddOptions<UsageRouterOptions>().Bind(builder.Configuration.GetSection("Router"))
    .Validate(options => Uri.CheckHostName(options.Address) != UriHostNameType.Unknown && options.Address.Length <= 255,
        "Set Router:Address to the MikroTik IP address or hostname without a URL scheme or port.")
    .Validate(options => options.Port is >= 1 and <= 65535, "Set Router:Port to a valid HTTPS port (1–65535).")
    .Validate(options => !string.IsNullOrWhiteSpace(options.UserName), "Set Router:UserName to the MikroTik REST account name.")
    .Validate(options => !string.IsNullOrEmpty(options.Password), "Set Router:Password to the MikroTik REST account password.")
    .Validate(options => options.CertificateThumbprint is null || options.CertificateThumbprint.Length == 64
        && options.CertificateThumbprint.All(Uri.IsHexDigit),
        "Set Router:CertificateThumbprint to 64 hexadecimal characters without colons or spaces, or leave it unset.")
    .ValidateOnStart();
builder.Services.AddOptions<UsageOptions>().Bind(builder.Configuration.GetSection("Usage"))
    .Validate(options => options.PollInterval.TotalMilliseconds is >= 1 and <= uint.MaxValue - 1,
        "Usage:PollInterval must be a positive TimeSpan supported by Task.Delay.")
    .ValidateOnStart();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<UsageRouterConnection>();
builder.Services.AddScoped<IRouterConnectionProvider>(services => services.GetRequiredService<UsageRouterConnection>());
builder.Services.AddPppoeUsageCollection();
builder.Services.AddHostedService<UsageWorker>();

await builder.Build().RunAsync();
