using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpsDashboard.Core.Snapshots;

/// <summary>
/// Flattens a resource's configuration to path → value. Fields that change by themselves (timestamps, etags, provisioning
/// state…) are dropped, so only configuration changes show, and anything that could be a secret is replaced by
/// <see cref="Hidden"/> before it's compared or stored. Pure, so it's unit tested.
/// </summary>
public static partial class ResourceProperties
{
    public const string Hidden = "(hidden)";
    private const int MaxDepth = 8;
    private const int MaxValue = 400;

    /// <summary>A resource with more settings than this (a long firewall list, a workflow definition) is cut off here.</summary>
    private const int MaxProperties = 1500;

    [GeneratedRegex("((?<!run)time(?!out|zone)|(?<!up|vali|candi|man)date|updated(?!omain)|lastupdate|etag|lastmodified|provisioningstate|createdat|changedat|^status$|statusmessage|instanceview)", RegexOptions.IgnoreCase)]
    private static partial Regex Volatile();

    [GeneratedRegex("(password|passwd|pwd$|secret|connectionstring|credential|token|accesskey|accountkey|sharedkey|primarykey|secondarykey|privatekey|apikey|licensekey|instrumentationkey|encryptionkey$|customdata|userdata|protectedsettings|publickey|^keydata$|^certificate$)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();

    // Connection strings, SAS URLs, user:password@ URLs, PEM blocks and JWTs, whatever they're called.
    [GeneratedRegex(@"(AccountKey|SharedAccessKey|SharedAccessSignature|Password|Pwd|Secret)\s*=|[?&](sig|code|key|token)=|://[^/\s:@]+:[^/\s@]+@|-----BEGIN|\beyJ[\w-]{10,}\.", RegexOptions.IgnoreCase)]
    private static partial Regex SecretValue();

    public static IReadOnlyDictionary<string, string> Flatten(JsonElement? properties)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (properties is { ValueKind: JsonValueKind.Object } p)
            Walk(p, "", result, 0);
        return new Dictionary<string, string>(result);
    }

    private static void Walk(JsonElement element, string path, SortedDictionary<string, string> into, int depth)
    {
        if (into.Count >= MaxProperties)
            return;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object or JsonValueKind.Array when depth > MaxDepth:
                into[path] = "(nested too deep to compare)";
                break;
            case JsonValueKind.Object:
                // An environment variable or app setting ({ "name": "DB_PASSWORD", "value": "…" }): the name can't be relied on to say it's a secret.
                var isSetting = element.TryGetProperty("name", out _) && element.TryGetProperty("value", out _);
                foreach (var property in element.EnumerateObject())
                {
                    if (Volatile().IsMatch(property.Name))
                        continue;
                    var child = path.Length == 0 ? property.Name : $"{path}.{property.Name}";
                    var simple = property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number;
                    if ((SecretName().IsMatch(property.Name) && property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)) || (isSetting && simple && property.NameEquals("value")))
                        into[child] = Hidden;
                    else
                        Walk(property.Value, child, into, depth + 1);
                }
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray())
                    Walk(item, $"{path}[{i++}]", into, depth + 1);
                if (i == 0)
                    into[path] = "[]";
                break;
            case JsonValueKind.Null or JsonValueKind.Undefined:
                break;
            default:
                var value = element.ToString();
                into[path] = SecretValue().IsMatch(value) ? Hidden : value.Length > MaxValue ? value[..MaxValue] + "…" : value;
                break;
        }
    }
}
