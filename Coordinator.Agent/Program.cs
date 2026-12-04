using Microsoft.Extensions.Options;

var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
var configPath = Path.Combine(programData, "TeamConnect", "Agent", "appsettings.json");
var legacyConfigPath = Path.Combine(programData, "EasyConnect", "Agent", "appsettings.json");
if (!File.Exists(configPath) && File.Exists(legacyConfigPath))
{
    Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
    File.Copy(legacyConfigPath, configPath);
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    ContentRootPath = AppContext.BaseDirectory
});
builder.Services.AddWindowsService(options => options.ServiceName = "TeamConnectCoordinatorAgent");
builder.Configuration.AddJsonFile(configPath, optional: false, reloadOnChange: true);
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));
builder.Services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromSeconds(10) });
builder.Services.AddSingleton<CoordinatorHeartbeatClient>();
builder.Services.AddSingleton<RdpSessionCollector>();
builder.Services.AddHostedService<HeartbeatWorker>();

await builder.Build().RunAsync();
