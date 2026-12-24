using System.Collections.Concurrent;
using Azure.Core;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Keeps each access token in memory until shortly before it expires, and lets concurrent callers share one request.
/// The CLI credentials start a process (<c>az account get-access-token</c>) for every token and cache nothing, so
/// without this every Kubernetes API call ran the CLI, and hundreds at once timed out as AuthenticationFailedException.
/// Tokens are never written anywhere.
/// </summary>
public sealed class CachedTokenCredential(TokenCredential inner, TimeProvider? time = null) : TokenCredential
{
    /// <summary>Refreshed this long before it expires, so a token never runs out mid-request.</summary>
    internal static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Lazy<Task<AccessToken>>> _tokens = new(StringComparer.Ordinal);

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        GetTokenAsync(requestContext, cancellationToken).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        // A claims challenge (e.g. conditional access) needs a new token, never a cached one.
        if (requestContext.Claims is not null)
            return await inner.GetTokenAsync(requestContext, cancellationToken);

        var key = $"{requestContext.TenantId}|{string.Join(' ', requestContext.Scopes.Order(StringComparer.Ordinal))}";
        while (true)
        {
            var lazy = _tokens.GetOrAdd(key, _ => new Lazy<Task<AccessToken>>(() => inner.GetTokenAsync(requestContext, CancellationToken.None).AsTask()));
            AccessToken token;
            try
            {
                token = await lazy.Value.WaitAsync(cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Failures aren't kept: the next call asks again (e.g. after az login).
                _tokens.TryRemove(new KeyValuePair<string, Lazy<Task<AccessToken>>>(key, lazy));
                throw;
            }

            if (token.ExpiresOn - RefreshMargin > _time.GetUtcNow())
                return token;
            _tokens.TryRemove(new KeyValuePair<string, Lazy<Task<AccessToken>>>(key, lazy));
        }
    }

    /// <summary>Drops every cached token, e.g. when the user signs in again.</summary>
    public void Clear() => _tokens.Clear();
}
