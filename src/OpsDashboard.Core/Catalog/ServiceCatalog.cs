using OpsDashboard.Core.Settings;

namespace OpsDashboard.Core.Catalog;

/// <summary>
/// Who owns a service and where to look when it breaks: owner, team, repository, runbook, on-call and links. Kept
/// with the settings (it holds no secrets), so it's exported and imported with them and can be passed to a colleague.
/// </summary>
public sealed class ServiceInfo
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The service's name as telemetry reports it (e.g. App Insights cloud_RoleName).</summary>
    public string Name { get; set; } = "";

    /// <summary>Other names it goes by: Kubernetes workload, app service name, host name...</summary>
    public List<string> Aliases { get; set; } = [];

    public string? Description { get; set; }
    public string? Owner { get; set; }
    public string? Team { get; set; }
    public string? OnCall { get; set; }

    /// <summary>Repository URL, e.g. https://dev.azure.com/org/project/_git/repo.</summary>
    public string? Repository { get; set; }

    public string? Runbook { get; set; }
    public List<ServiceLink> Links { get; set; } = [];
    public string? Notes { get; set; }

    /// <summary>
    /// Known noise, e.g. a developer's machine or a test harness reporting to shared telemetry: left off the services
    /// map, issues, the timeline and alerts unless the user asks to see hidden services.
    /// </summary>
    public bool Hidden { get; set; }

    /// <summary>Health endpoints the app calls (GET only) to check the service is up, per environment.</summary>
    public List<HealthCheckTarget> HealthChecks { get; set; } = [];

    /// <summary>What "working well" means for it (a service level objective), judged from its request telemetry.</summary>
    public ServiceTarget? Target { get; set; }

    public IEnumerable<string> Names => Aliases.Prepend(Name).Where(n => n.Length > 0);

    public bool Matches(string name) => Names.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Anything worth showing on an owner card beyond the name.</summary>
    public bool HasOwnership =>
        new[] { Owner, Team, OnCall, Repository, Runbook, Description, Notes }.Any(s => !string.IsNullOrWhiteSpace(s)) || Links.Count > 0;
}

/// <summary>A service level objective: availability and/or latency over a rolling window, the same in every environment.</summary>
public sealed class ServiceTarget
{
    /// <summary>Share of requests that should succeed, e.g. 99.5. Null: no availability target.</summary>
    public double? AvailabilityPercent { get; set; }

    /// <summary>Requests slower than this count against the latency target. Null: no latency target.</summary>
    public double? LatencyMs { get; set; }

    /// <summary>Share of requests that should be faster than <see cref="LatencyMs"/>, e.g. 95.</summary>
    public double LatencyPercent { get; set; } = 95;

    /// <summary>The rolling window the target is measured over, usually 30 days.</summary>
    public int WindowDays { get; set; } = 30;

    public bool IsSet => AvailabilityPercent is > 0 and < 100 || LatencyMs is > 0;
}

public sealed record ServiceLink(string Title, string Url);

/// <param name="EnvironmentName">The environment the URL belongs to, e.g. prod.</param>
/// <param name="Url">A health endpoint, e.g. https://orders.contoso.com/health. Called with GET and no credentials.</param>
public sealed record HealthCheckTarget(string EnvironmentName, string Url);

/// <summary>Reads and edits the service catalogue (the app's own data; nothing in the cloud changes).</summary>
public sealed class ServiceCatalogService
{
    private readonly SettingsService _settings;

    public ServiceCatalogService(SettingsService settings)
    {
        _settings = settings;
        _settings.Changed += () => Changed?.Invoke();
    }

    public event Action? Changed;

    public IReadOnlyList<ServiceInfo> All() =>
        _settings.Current.Services.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The entry whose name or one of whose aliases matches, ignoring case.</summary>
    public ServiceInfo? Find(string? serviceName) =>
        string.IsNullOrWhiteSpace(serviceName) ? null : _settings.Current.Services.FirstOrDefault(s => s.Matches(serviceName));

    /// <summary>Names (and aliases) of services marked hidden: known noise to leave off maps, issues, timelines and alerts.</summary>
    public HashSet<string> HiddenNames() =>
        _settings.Current.Services.Where(s => s.Hidden).SelectMany(s => s.Names).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public bool IsHidden(string serviceName) => Find(serviceName)?.Hidden == true;

    /// <summary>Adds or replaces the entry with the same id.</summary>
    public void Save(ServiceInfo service)
    {
        if (string.IsNullOrWhiteSpace(service.Name))
            throw new ArgumentException("A service needs a name.", nameof(service));
        _settings.Update(s =>
        {
            s.Services.RemoveAll(x => x.Id == service.Id);
            s.Services.Add(service);
        });
    }

    public void Delete(Guid id) => _settings.Update(s => s.Services.RemoveAll(x => x.Id == id));

    /// <summary>Marks a service hidden or shown, adding a catalogue entry for it if it has none.</summary>
    public void SetHidden(string serviceName, bool hidden)
    {
        var entry = Copy(Find(serviceName)) ?? new ServiceInfo { Name = serviceName };
        entry.Hidden = hidden;
        Save(entry);
    }

    /// <summary>An editable copy, so changes only apply on <see cref="Save"/>.</summary>
    public static ServiceInfo? Copy(ServiceInfo? service) => service is null
        ? null
        : System.Text.Json.JsonSerializer.Deserialize<ServiceInfo>(
            System.Text.Json.JsonSerializer.Serialize(service, Storage.LocalDatabase.Json), Storage.LocalDatabase.Json);
}
