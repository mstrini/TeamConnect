using Microsoft.Extensions.Options;
using Serilog;

var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
var configPath = Path.Combine(programData, "TeamConnect", "Agent", "appsettings.json");

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    ContentRootPath = AppContext.BaseDirectory
});
builder.Configuration.AddJsonFile(configPath, optional: false, reloadOnChange: true);
builder.Services.AddSerilog((_, loggerConfiguration) =>
{
    var configuredDirectory = builder.Configuration["FileLogging:Directory"];
    var logDirectory = string.IsNullOrWhiteSpace(configuredDirectory)
        ? Path.Combine(programData, "TeamConnect", "Agent", "logs")
        : Path.GetFullPath(Environment.ExpandEnvironmentVariables(configuredDirectory), AppContext.BaseDirectory);
    Directory.CreateDirectory(logDirectory);

    loggerConfiguration
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.File(
            Path.Combine(logDirectory, "teamconnect-agent-.log"),
            rollingInterval: RollingInterval.Day,
            fileSizeLimitBytes: 10 * 1024 * 1024,
            rollOnFileSizeLimit: true,
            retainedFileCountLimit: 10);
});
builder.Services.AddWindowsService(options => options.ServiceName = "TeamConnectCoordinatorAgent");
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));
builder.Services.AddSingleton<RdpSessionCollector>();
builder.Services.AddSingleton<AgentStatusServer>();
builder.Services.AddHostedService<HeartbeatWorker>();

await builder.Build().RunAsync();
