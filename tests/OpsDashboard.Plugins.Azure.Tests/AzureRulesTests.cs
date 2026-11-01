using System.Text;
using Azure;
using Azure.Identity;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure.Tests;

public sealed class AzureRulesTests
{
    private static readonly ExplanationEngine Engine = new([.. CommonRules.All, .. AzureRules.All]);

    private static string RuleFor(Exception ex, string? target = null) =>
        Engine.Explain(ex, "Listing resources", ProviderNames.Azure, target).RuleId;

    [Fact]
    public void Cli_not_logged_in_is_not_signed_in() =>
        Assert.Equal("azure.not-signed-in", RuleFor(new CredentialUnavailableException("ERROR: Please run 'az login' to setup account.")));

    [Fact]
    public void Expired_refresh_token_is_recognised_before_the_generic_sign_in_rule() =>
        Assert.Equal("azure.token-expired",
            RuleFor(new AuthenticationFailedException("AADSTS700082: The refresh token has expired. Please run 'az login'.")));

    [Fact]
    public void Mfa_requirement_suggests_the_tenant_from_the_target()
    {
        var tenant = Guid.NewGuid().ToString();

        var why = Engine.Explain(new AuthenticationFailedException("AADSTS50076: multi-factor authentication required"), "Signing in", ProviderNames.Azure, tenant);

        Assert.Equal("azure.mfa-required", why.RuleId);
        Assert.Contains($"--tenant {tenant}", why.Command);
    }

    [Fact]
    public void Missing_cli_is_recognised() =>
        Assert.Equal("azure.cli-not-installed", RuleFor(new CredentialUnavailableException("Azure CLI not installed")));

    [Fact]
    public void AuthorizationFailed_beats_the_generic_forbidden_rule() =>
        Assert.Equal("azure.authorization-failed", RuleFor(new RequestFailedException(403, "denied", "AuthorizationFailed", null)));

    [Fact]
    public void Subscription_not_found_names_the_subscription()
    {
        var why = Engine.Explain(new RequestFailedException(404, "missing", "SubscriptionNotFound", null), "Listing", ProviderNames.Azure, "sub-123");

        Assert.Equal("azure.subscription-not-visible", why.RuleId);
        Assert.Contains("sub-123", why.LikelyCause);
    }

    [Fact]
    public void Throttling_falls_through_to_the_common_rule() =>
        Assert.Equal("core.throttled", RuleFor(new RequestFailedException(429, "slow", "TooManyRequests", null)));

    [Fact]
    public void Token_claims_show_who_is_signed_in()
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"upn":"me@example.com","tid":"t-1","name":"Me"}"""))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var claims = TokenClaims.Read($"header.{payload}.signature");

        Assert.Equal("me@example.com", claims.Account);
        Assert.Equal("t-1", claims.TenantId);
    }

    [Fact]
    public void Unreadable_tokens_give_no_claims_rather_than_failing() =>
        Assert.Equal(new TokenClaims(null, null), TokenClaims.Read("not-a-jwt"));
}
