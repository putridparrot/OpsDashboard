using Azure.Core;

namespace OpsDashboard.Plugins.Azure.Tests;

public sealed class CachedTokenCredentialTests
{
    private static readonly TokenRequestContext Aks = new(["6dae42f8-4368-4678-94ff-3960e28e3630/.default"]);
    private static readonly TokenRequestContext Arm = new(["https://management.azure.com/.default"]);

    /// <summary>Stands in for the CLI: counts calls, optionally slow or failing.</summary>
    private sealed class FakeCli(FakeTimeProvider time) : TokenCredential
    {
        public int Calls;
        public TaskCompletionSource? Gate { get; set; }
        public bool Fail { get; set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();

        public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref Calls);
            if (Gate is { } gate)
                await gate.Task;
            if (Fail)
                throw new InvalidOperationException("az timed out");
            return new AccessToken($"token-{n}", time.GetUtcNow().AddHours(1));
        }
    }

    [Fact]
    public async Task Concurrent_callers_share_one_cli_call_and_later_ones_reuse_it()
    {
        var time = new FakeTimeProvider();
        var cli = new FakeCli(time) { Gate = new TaskCompletionSource() };
        var credential = new CachedTokenCredential(cli, time);

        var waiting = Enumerable.Range(0, 50).Select(_ => credential.GetTokenAsync(Aks, TestContext.Current.CancellationToken).AsTask()).ToList();
        cli.Gate.SetResult();
        var tokens = await Task.WhenAll(waiting);

        Assert.Equal(1, cli.Calls);
        Assert.All(tokens, t => Assert.Equal("token-1", t.Token));
        Assert.Equal("token-1", (await credential.GetTokenAsync(Aks, TestContext.Current.CancellationToken)).Token);
        Assert.Equal("token-2", (await credential.GetTokenAsync(Arm, TestContext.Current.CancellationToken)).Token);
    }

    [Fact]
    public async Task Tokens_are_renewed_before_they_expire()
    {
        var time = new FakeTimeProvider();
        var cli = new FakeCli(time);
        var credential = new CachedTokenCredential(cli, time);
        await credential.GetTokenAsync(Aks, TestContext.Current.CancellationToken);

        time.Advance(TimeSpan.FromHours(1) - CachedTokenCredential.RefreshMargin);

        Assert.Equal("token-2", (await credential.GetTokenAsync(Aks, TestContext.Current.CancellationToken)).Token);
    }

    [Fact]
    public async Task Failures_are_not_kept_so_signing_in_again_works()
    {
        var time = new FakeTimeProvider();
        var cli = new FakeCli(time) { Fail = true };
        var credential = new CachedTokenCredential(cli, time);
        await Assert.ThrowsAsync<InvalidOperationException>(() => credential.GetTokenAsync(Aks, TestContext.Current.CancellationToken).AsTask());

        cli.Fail = false;

        Assert.Equal("token-2", (await credential.GetTokenAsync(Aks, TestContext.Current.CancellationToken)).Token);
    }

    [Fact]
    public async Task Clearing_asks_the_cli_again()
    {
        var time = new FakeTimeProvider();
        var cli = new FakeCli(time);
        var credential = new CachedTokenCredential(cli, time);
        await credential.GetTokenAsync(Aks, TestContext.Current.CancellationToken);

        credential.Clear();

        Assert.Equal("token-2", (await credential.GetTokenAsync(Aks, TestContext.Current.CancellationToken)).Token);
    }
}

internal sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
