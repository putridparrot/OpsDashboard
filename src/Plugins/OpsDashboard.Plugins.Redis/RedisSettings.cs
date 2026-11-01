using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Redis;

/// <summary>Redis endpoints added by hand (any Redis anywhere). Never holds a password: that's asked for each session.</summary>
public sealed class RedisSettings
{
    public List<RedisEndpoint> Endpoints { get; set; } = [];
}

public sealed class RedisEndpoint
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 6380;
    public bool Tls { get; set; } = true;

    /// <summary>The ACL user; empty means "default".</summary>
    public string? User { get; set; }

    /// <summary>Shown only when this environment is selected; empty means always.</summary>
    public string? EnvironmentId { get; set; }
}

/// <summary>Something this app can connect to: a configured endpoint or a cloud cache.</summary>
public sealed record RedisTarget(string Id, string Name, string Host, int Port, bool Tls, string Source)
{
    public string? User { get; init; }

    /// <summary>The cloud provider, for caches found in a cloud (and for Entra/identity sign-in).</summary>
    public string? Provider { get; init; }

    public bool IdentityAuth { get; init; }

    public static RedisTarget From(RedisEndpoint e) =>
        new(e.Id, string.IsNullOrWhiteSpace(e.Name) ? e.Host : e.Name, e.Host, e.Port, e.Tls, "Added by you") { User = e.User };

    public static RedisTarget? From(CacheInstance c) =>
        c.Host is { Length: > 0 } host && (c.TlsPort ?? c.Port) is { } port
            ? new(c.Id, c.Name, host, port, c.TlsPort is not null, c.Source) { Provider = c.Provider, IdentityAuth = c.IdentityAuth == true }
            : null;

    /// <summary>The redis-cli command that shows the same thing (asks for the password rather than putting it on the command line).</summary>
    public string Cli(string command) =>
        $"redis-cli -h {Host} -p {Port}{(Tls ? " --tls" : "")}{(User is { Length: > 0 } u ? $" --user {u}" : "")} --askpass {command}";
}
