using System.Diagnostics;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.App;

/// <summary>Hands http(s) links to the operating system, which opens the default browser (Windows, macOS and Linux).</summary>
internal sealed class ExternalLinks : IExternalLinks
{
    public void Open(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return;
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}
