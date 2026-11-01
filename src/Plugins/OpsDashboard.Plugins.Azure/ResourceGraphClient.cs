using Azure.ResourceManager;
using Azure.ResourceManager.ResourceGraph;
using Azure.ResourceManager.ResourceGraph.Models;
using Azure.ResourceManager.Resources;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Runs a Resource Graph query across subscriptions, following pages up to a maximum.</summary>
public sealed class ResourceGraphClient(ArmClient arm)
{
    private const int PageSize = 1000;
    private TenantResource? _tenant;

    /// <returns>Each page's rows as a JSON array, and whether more rows were left out.</returns>
    public async Task<(IReadOnlyList<string> Pages, int Rows, bool Truncated)> QueryAsync(
        string kql, IReadOnlyList<string> subscriptionIds, int maxRows, CancellationToken cancellationToken)
    {
        var tenant = await TenantAsync(cancellationToken);
        var content = new ResourceQueryContent(kql);
        foreach (var id in subscriptionIds)
            content.Subscriptions.Add(id);

        var pages = new List<string>();
        var rows = 0;
        string? skipToken = null;
        do
        {
            content.Options = new ResourceQueryRequestOptions
            {
                ResultFormat = ResultFormat.ObjectArray,
                Top = Math.Min(PageSize, maxRows - rows),
                SkipToken = skipToken,
            };
            var page = (await tenant.GetResourcesAsync(content, cancellationToken)).Value;
            pages.Add(page.Data.ToString());
            rows += (int)page.Count;
            skipToken = page.SkipToken;

            if (rows >= maxRows && (skipToken is not null || page.TotalRecords > rows))
                return (pages, rows, true);
        }
        while (skipToken is not null);

        return (pages, rows, false);
    }

    private async Task<TenantResource> TenantAsync(CancellationToken cancellationToken)
    {
        if (_tenant is not null)
            return _tenant;
        await foreach (var tenant in arm.GetTenants().GetAllAsync(cancellationToken))
            return _tenant = tenant;
        throw new InvalidOperationException("Your Azure sign-in can't see any tenant.");
    }
}
