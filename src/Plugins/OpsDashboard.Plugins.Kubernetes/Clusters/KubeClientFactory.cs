using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using k8s;
using k8s.Authentication;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Kubernetes.Clusters;

/// <summary>An API server's answer to a GET: its status and body.</summary>
public sealed record KubeResponse(int Status, string Body)
{
    public bool Ok => Status is >= 200 and < 300;

    /// <summary>The failure as an exception to explain, created but not thrown.</summary>
    public KubeApiException Error(string path) => new(Status, path, KubeErrors.StatusMessage(Body));
}

/// <summary>One API client per cluster, built from the provider's connection (cloud identity) or a kubeconfig context.</summary>
public sealed class KubeClientFactory(IEnumerable<IKubernetesClusterProvider> providers) : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<Task<k8s.Kubernetes>>> _clients = new();

    /// <param name="streaming">For log streams: no overall request timeout.</param>
    public Task<k8s.Kubernetes> GetAsync(KubernetesCluster cluster, CancellationToken cancellationToken, bool streaming = false)
    {
        var key = $"{ClusterKeys.Of(cluster)}|{streaming}";
        var lazy = _clients.GetOrAdd(key, _ => new Lazy<Task<k8s.Kubernetes>>(() => CreateAsync(cluster, streaming)));
        var task = lazy.Value;
        if (task.IsFaulted || task.IsCanceled)
        {
            // Don't keep a failed connection: the next refresh tries again.
            _clients.TryRemove(new KeyValuePair<string, Lazy<Task<k8s.Kubernetes>>>(key, lazy));
        }
        return task.WaitAsync(cancellationToken);
    }

    /// <summary>Drops a cluster's clients, e.g. after the sign-in changed.</summary>
    public void Forget(KubernetesCluster cluster)
    {
        foreach (var key in _clients.Keys.Where(k => k.StartsWith(ClusterKeys.Of(cluster) + "|", StringComparison.Ordinal)))
            _clients.TryRemove(key, out _);
    }

    private async Task<k8s.Kubernetes> CreateAsync(KubernetesCluster cluster, bool streaming)
    {
        KubernetesClientConfiguration config;
        if (cluster.Provider == KubeconfigSource.ProviderName)
        {
            config = KubeconfigSource.Configuration(cluster);
        }
        else
        {
            var provider = providers.FirstOrDefault(p => p.Provider == cluster.Provider)
                ?? throw new InvalidOperationException($"No enabled plugin connects to {cluster.Provider} clusters.");
            var connection = await provider.ConnectAsync(cluster, CancellationToken.None);
            config = new KubernetesClientConfiguration
            {
                Host = connection.Server,
                SslCaCerts = Certificates(connection.CertificateAuthorityData),
                TokenProvider = new DelegateTokenProvider(connection.GetToken),
            };
        }

        if (streaming)
            config.HttpClientTimeout = Timeout.InfiniteTimeSpan;
        var raw = new RawRequestHandler();
        var client = new k8s.Kubernetes(config, raw);
        _raw.AddOrUpdate(client, raw);
        return client;
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<k8s.Kubernetes, RawRequestHandler> _raw = new();

    /// <summary>
    /// A GET (optionally with an Accept header, e.g. metadata only) sent through the client's own pipeline, so its
    /// TLS settings, client certificate and credentials all apply. It reports the status instead of throwing on a
    /// refusal or missing API. Listing with
    /// namespace-scoped access meets many 403s; as exceptions they cost time, and under a debugger each one pauses
    /// the whole app, UI included. Only a failure to reach the server at all throws.
    /// </summary>
    public async Task<KubeResponse> GetAsync(k8s.Kubernetes client, string path, CancellationToken cancellationToken, string accept = "application/json")
    {
        if (!_raw.TryGetValue(client, out var handler))
            throw new InvalidOperationException("That client wasn't created by this factory.");

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(client.BaseUri, path));
        request.Headers.Accept.Add(MediaTypeWithQualityHeaderValue.Parse(accept));
        if (client.Credentials is { } credentials)
            await credentials.ProcessHttpRequestAsync(request, cancellationToken);

        using var response = await handler.SendRawAsync(request, cancellationToken);
        return new KubeResponse((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
    }

    /// <summary>Sits in the client's handler chain only so requests can be sent through the rest of it.</summary>
    private sealed class RawRequestHandler : DelegatingHandler
    {
        public Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            base.SendAsync(request, cancellationToken);
    }

    private static X509Certificate2Collection? Certificates(string? base64Pem)
    {
        if (string.IsNullOrWhiteSpace(base64Pem))
            return null;
        var certificates = new X509Certificate2Collection();
        certificates.ImportFromPem(Encoding.UTF8.GetString(Convert.FromBase64String(base64Pem)));
        return certificates;
    }

    public void Dispose()
    {
        foreach (var lazy in _clients.Values.Where(l => l.IsValueCreated && l.Value.IsCompletedSuccessfully))
            lazy.Value.Result.Dispose();
        _clients.Clear();
    }

    private sealed class DelegateTokenProvider(Func<CancellationToken, ValueTask<string>> getToken) : ITokenProvider
    {
        public async Task<AuthenticationHeaderValue> GetAuthenticationHeaderAsync(CancellationToken cancellationToken) =>
            new("Bearer", await getToken(cancellationToken));
    }
}
