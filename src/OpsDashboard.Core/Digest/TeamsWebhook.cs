using System.Net.Http.Json;
using System.Text.Json.Nodes;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Digest;

/// <summary>
/// The Teams webhook the digest is posted to: the app's only write to anything outside this machine, and only when you
/// turn it on. Anyone with the address can post to the channel, so it's kept on this machine only (never in exported
/// settings) and shown masked.
/// </summary>
public sealed class TeamsWebhook(DocumentStore store)
{
    private const string Collection = "local-secrets";
    private const string Key = "teams-webhook";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public bool HasAddress => Address() is not null;

    /// <summary>"https://example.webhook.office.com/…": enough to recognise it, not enough to use it.</summary>
    public string? Masked => Address() is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://{uri.Host}/…" : null;

    /// <summary>Saves the address, or says why it isn't one.</summary>
    public string? SetAddress(string? url)
    {
        if (Validate(url) is { } problem)
            return problem;
        store.Set(Collection, Key, url!.Trim());
        return null;
    }

    public void Forget() => store.Delete(Collection, Key);

    public static string? Validate(string? url) =>
        !Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ? "That isn't a web address."
        : uri.Scheme != Uri.UriSchemeHttps ? "The webhook address must start with https://."
        : null;

    /// <summary>Posts Markdown to the channel. Returns why it didn't, or null when it did.</summary>
    public async Task<string?> PostAsync(string markdown, CancellationToken cancellationToken)
    {
        if (Address() is not { } url)
            return "No Teams webhook address is set on this machine.";
        try
        {
            using var response = await Http.PostAsJsonAsync(url, Payload(markdown), cancellationToken);
            return response.IsSuccessStatusCode ? null : $"Teams answered {(int)response.StatusCode} {response.ReasonPhrase}.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return ex is TaskCanceledException ? "Teams didn't answer within 30 seconds." : ex.Message;
        }
    }

    /// <summary>An Adaptive Card message: what Teams Workflows webhooks expect (older incoming webhooks accept it too).</summary>
    public static JsonObject Payload(string markdown) => new()
    {
        ["type"] = "message",
        ["attachments"] = new JsonArray(new JsonObject
        {
            ["contentType"] = "application/vnd.microsoft.card.adaptive",
            ["content"] = new JsonObject
            {
                ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
                ["type"] = "AdaptiveCard",
                ["version"] = "1.4",
                ["msteams"] = new JsonObject { ["width"] = "Full" },
                ["body"] = new JsonArray(markdown.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                    .Select(block => (JsonNode)new JsonObject { ["type"] = "TextBlock", ["text"] = block.Trim(), ["wrap"] = true })
                    .ToArray()),
            },
        }),
    };

    private string? Address() => store.Get<string>(Collection, Key);
}
