using Microsoft.Extensions.Options;

var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
var configPath = Path.Combine(programData, "TeamConnect", "Agent", "appsettings.json");

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    ContentRootPath = AppContext.BaseDirectory
});
builder.Services.AddWindowsService(options => options.ServiceName = "TeamConnectCoordinatorAgent");
builder.Configuration.AddJsonFile(configPath, optional: false, reloadOnChange: true);
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));
builder.Services.AddSingleton<RdpSessionCollector>();
builder.Services.AddSingleton<AgentStatusServer>();
builder.Services.AddHostedService<HeartbeatWorker>();

await builder.Build().RunAsync();
