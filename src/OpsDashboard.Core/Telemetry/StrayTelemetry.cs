using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Telemetry;

/// <summary>A service name reporting to an environment's App Insights, with how much it sent and from where.</summary>
public sealed record TelemetryRole(string Name, long Items, string Instances);

/// <summary>Requests a service received on localhost or a loopback address, leaving out containers (their health probes use localhost).</summary>
public sealed record LocalTraffic(string Name, long Requests, string Instances, string Hosts);

public enum StrayKind { NewService, Unnamed, Localhost }

public sealed record StrayTelemetry(StrayKind Kind, string Service, Severity Severity, string Title, string Detail);

/// <summary>
/// Telemetry that probably shouldn't be there: a service that's never reported to this environment before, one with
/// no name (OpenTelemetry's "unknown_service:..."), or one serving requests on localhost, which means it's running on
/// someone's machine with this environment's connection string. Pure, so it is unit tested.
/// </summary>
public static class StrayTelemetryRules
{
    /// <param name="known">Names seen before in this environment; null on the first check, which only records them.</param>
    /// <param name="catalogued">Names in the service catalogue: a new one of those is expected, not stray.</param>
    /// <param name="hidden">Names hidden in the catalogue: known noise, never reported.</param>
    /// <param name="strict">Production-like environment: localhost and unnamed services there are errors.</param>
    public static List<StrayTelemetry> Find(
        IReadOnlyList<TelemetryRole> roles, IReadOnlyList<LocalTraffic> local, IReadOnlySet<string>? known,
        IReadOnlySet<string> catalogued, IReadOnlySet<string> hidden, string environment, bool strict)
    {
        var found = new List<StrayTelemetry>();
        var serious = strict ? Severity.Error : Severity.Warning;
        foreach (var role in roles.Where(r => !hidden.Contains(r.Name)))
        {
            var from = role.Instances.Length > 0 ? $" from {role.Instances}" : "";
            if (IsUnnamed(role.Name))
            {
                found.Add(new StrayTelemetry(StrayKind.Unnamed, role.Name, serious, $"An app with no service name is reporting to {environment}",
                    $"'{role.Name}' sent {role.Items:N0} items{from}. Set OTEL_SERVICE_NAME (or AddService(\"name\")) in it; open it on the Services map to see where it runs."));
            }
            else if (known is not null && !known.Contains(role.Name) && !catalogued.Contains(role.Name))
            {
                found.Add(new StrayTelemetry(StrayKind.NewService, role.Name, strict ? Severity.Warning : Severity.Info, $"New service reporting to {environment}: {role.Name}",
                    $"Never seen here before; {role.Items:N0} items{from}. Expected (a new service)? Add it to the service catalogue. Noise? Hide it there."));
            }
        }
        foreach (var traffic in local.Where(l => !hidden.Contains(l.Name)))
        {
            found.Add(new StrayTelemetry(StrayKind.Localhost, traffic.Name, serious, $"{traffic.Name} is running on someone's machine against {environment}",
                $"{traffic.Requests:N0} requests on {traffic.Hosts}{(traffic.Instances.Length > 0 ? $", from {traffic.Instances}" : "")}. " +
                $"A local run is using {environment}'s telemetry connection string, and probably its databases and services too."));
        }
        return found;
    }

    /// <summary>OpenTelemetry's default when no service name is set: "unknown_service" or "unknown_service:dotnet".</summary>
    public static bool IsUnnamed(string name) => name.StartsWith("unknown_service", StringComparison.OrdinalIgnoreCase);

    /// <summary>Production-like environments, where stray telemetry is an error rather than a warning.</summary>
    public static bool IsStrict(string environment, IEnumerable<string> strictEnvironments) =>
        strictEnvironments.Any(s => environment.Equals(s, StringComparison.OrdinalIgnoreCase));
}
