using System.Net;
using System.Net.Sockets;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class ExplanationTests
{
    private static readonly ExplanationEngine Engine = new(CommonRules.All);

    private static string RuleFor(Exception ex) => Engine.Explain(ex, "Listing things").RuleId;

    [Fact]
    public void Status_429_is_throttling() =>
        Assert.Equal("core.throttled", RuleFor(new SdkStyleException(429, "TooManyRequests", "slow down")));

    [Fact]
    public void Status_403_is_no_permission() =>
        Assert.Equal("core.forbidden", RuleFor(new SdkStyleException(403, "Forbidden", "nope")));

    [Fact]
    public void Status_401_is_sign_in_rejected() =>
        Assert.Equal("core.unauthorized", RuleFor(new HttpRequestException("no", null, HttpStatusCode.Unauthorized)));

    [Fact]
    public void Server_errors_are_provider_side() =>
        Assert.Equal("core.provider-error", RuleFor(new SdkStyleException(503, "ServiceUnavailable", "down")));

    [Fact]
    public void Timeouts_are_recognised() =>
        Assert.Equal("core.timeout", RuleFor(new TaskCanceledException("timed out")));

    [Fact]
    public void Network_failure_without_a_status_is_unreachable() =>
        Assert.Equal("core.unreachable", RuleFor(new HttpRequestException("failed", new SocketException())));

    [Fact]
    public void Unknown_errors_fall_back_and_quote_the_message()
    {
        var why = Engine.Explain(new InvalidOperationException("something odd"), "Listing things");

        Assert.Equal("core.unrecognised", why.RuleId);
        Assert.Contains("something odd", why.LikelyCause);
    }

    [Fact]
    public void Explained_exceptions_keep_their_explanation()
    {
        var why = Why("thrower.knows");

        Assert.Same(why, Engine.Explain(new ExplainedException(why), "x"));
    }

    [Fact]
    public void Lower_order_rules_win_over_common_rules()
    {
        var specific = new PatternRule("provider.forbidden", 10, p => p.StatusCode == 403, _ => Why("provider.forbidden"));
        var engine = new ExplanationEngine([.. CommonRules.All, specific]);

        Assert.Equal("provider.forbidden", engine.Explain(new SdkStyleException(403, "x", "y"), "op").RuleId);
    }

    [Fact]
    public void Context_reads_sdk_style_status_and_error_code_through_the_chain()
    {
        var ex = new InvalidOperationException("outer", new SdkStyleException(404, "ResourceNotFound", "inner"));

        var context = ProblemContext.FromException(ex, "op", "fake", "target");

        Assert.Equal(404, context.StatusCode);
        Assert.Equal("ResourceNotFound", context.ErrorCode);
        Assert.Equal(["InvalidOperationException", "SdkStyleException"], context.ErrorTypes);
        Assert.Contains("outer", context.Message);
        Assert.Contains("inner", context.Message);
        Assert.Equal("target", context.Target);
    }
}
