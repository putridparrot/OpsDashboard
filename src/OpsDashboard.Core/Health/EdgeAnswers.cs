namespace OpsDashboard.Core.Health;

/// <summary>Who wrote an answer that came through a CDN or proxy in front of a service.</summary>
public enum AnsweredBy
{
    /// <summary>It came through the edge, but nothing says who wrote it.</summary>
    Unclear,

    /// <summary>The service's own server; the edge passed it on.</summary>
    Origin,

    /// <summary>The edge, because it couldn't get a proper answer from the server.</summary>
    EdgeOriginFailed,

    /// <summary>The edge itself: it blocked or redirected the request, or had a problem of its own.</summary>
    Edge,

    /// <summary>The edge's cache, without asking the server.</summary>
    EdgeCache,
}

/// <summary>What the edge in front of a service says about one answer.</summary>
/// <param name="Edge">Its name, e.g. "Cloudflare".</param>
/// <param name="Meaning">Who answered and why, in a sentence or two.</param>
public sealed record EdgeAnswer(string Edge, AnsweredBy By, string Meaning)
{
    /// <summary>The edge's id for the request, with its name for it, e.g. "Ray ID 8f2c…-LHR": its support and logs find the request by it.</summary>
    public string? RequestId { get; init; }

    public string Summary => RequestId is null ? Meaning : $"{Meaning} ({RequestId})";
}

/// <summary>
/// Reads an HTTP answer for signs of a CDN or proxy in front of the service. Registered by provider plugins; pure (it only looks at
/// an answer the app already has).
/// </summary>
public interface IEdgeDetector
{
    /// <summary>Null when the answer didn't come through this edge.</summary>
    /// <param name="headers">Response headers, by name ignoring case.</param>
    EdgeAnswer? Read(int statusCode, IReadOnlyDictionary<string, string> headers, string body);
}
