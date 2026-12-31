using OpsDashboard.Demo;

// Keep this machine's own clusters out of the demo.
Environment.SetEnvironmentVariable("KUBECONFIG", Path.Combine(AppContext.BaseDirectory, "no-such-kubeconfig"));

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://127.0.0.1:{builder.Configuration["port"] ?? "5199"}").UseStaticWebAssets();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// Settings and history live in memory, so the demo never touches the app's own database.
var database = LocalDatabase.InMemory();
var settings = new SettingsService(new SettingsStore(database));
var off = (builder.Configuration["off"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
settings.Update(s =>
{
    s.Environments = [new() { Name = "prod", Scopes = [new("azure", ScopeKinds.Subscription, "shop-prod", "Shop production")] }];
    s.DisabledPlugins = [.. off.Where(id => !id.Contains('/'))];
    s.DisabledParts = [.. off.Where(id => id.Contains('/'))];
});
settings.UpdatePlugin<SignalSettings>("signals", s =>
{
    s.DisabledSources = ["Kubernetes limits"];
    s.Rules.Add(new()
    {
        Name = "Database full within 2 weeks", Metric = "metric.sql.storage", Condition = SignalCondition.ReachesLimitWithin,
        Threshold = 14, WindowHours = 72, Severity = Severity.Error,
    });
});

var plugins = PluginCatalog.Discover(AppContext.BaseDirectory, settings.Current.DisabledPlugins).All.Select(p => p with
{
    Plugin = p.Id switch
    {
        "azure" when p.Plugin is not null => new DemoAzure(p.Plugin),
        "aws" or "gcp" or "cloudflare" when p.Plugin is not null => new Offline(p.Plugin),
        _ => p.Plugin,
    },
}).ToList();
await using var startup = new AppStartup(database, new PluginCatalog(plugins, settings.Current.DisabledParts));
startup.ConfigureServices(builder.Services, new DemoDesktop());

var app = builder.Build();
DemoHistory.Run(app.Services);
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<Shell>().AddInteractiveServerRenderMode();
startup.Start(app.Services);
_ = DemoHistory.AgeFindingsAsync(app.Services);
app.Run();
