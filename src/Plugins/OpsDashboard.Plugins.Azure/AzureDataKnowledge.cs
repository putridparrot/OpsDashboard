using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Releases;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// What Cost Management, Azure AI Search and Blob storage errors mean, including failed indexer runs and watched folders that
/// went quiet. Each set of rules only reads text that names its service, as their wording ("quota", "timed out") is common.
/// Pure, so it's unit tested.
/// </summary>
public sealed class AzureDataKnowledge : IErrorKnowledge
{
    private const int Most = 6;

    public Dependency? Describe(string host, int? port) => null;

    public IEnumerable<KnownError> Known(string text) => Recognise(text);

    public static IReadOnlyList<KnownError> Recognise(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        var known = Match(AnyText, text);
        if (text.Contains("Cost Management", StringComparison.OrdinalIgnoreCase))
            known = known.Concat(Match(Cost, text));
        if (text.Contains(".search.windows.net", StringComparison.OrdinalIgnoreCase))
            known = known.Concat(Match(Search, text));
        if (text.Contains(".blob.", StringComparison.OrdinalIgnoreCase))
            known = known.Concat(Match(Blob, text));
        return known.DistinctBy(k => k.Code).Take(Most).ToList();
    }

    /// <summary>The "Why?" for error text from one of these services: these rules first, then the shared ones.</summary>
    public static Explanation Explain(string operation, string text, string? command) =>
        ErrorInsightRule.Explain(operation, ReleaseErrorRules.With(ErrorWording.Diagnose(text, [new AzureErrorKnowledge()]), Recognise(text)), text) with { Command = command };

    internal static ExplainedException Failure(string operation, string text, string? command) => new(Explain(operation, text, command));

    private static IEnumerable<KnownError> Match((Regex Pattern, Func<Match, KnownError> Explain)[] rules, string text) =>
        rules.SelectMany(r => r.Pattern.Matches(text).Take(1).Select(r.Explain));

    private static readonly (Regex Pattern, Func<Match, KnownError> Explain)[] AnyText =
    [
        (new(@"No new file for '|Has the job that writes it stopped", RegexOptions.IgnoreCase),
            _ => new("Writer stopped?", "No new file in time usually means the job that writes here has stopped or is failing, its schedule changed, it now writes somewhere else (a new folder or naming pattern), or its source had nothing to send. Check that job's last runs and logs.")),
        (new(@"No files for '|^Nothing under ", RegexOptions.IgnoreCase | RegexOptions.Multiline),
            _ => new("Folder empty", "There are no files at all under this folder: a wrong prefix (it's case-sensitive and has no leading slash), files removed by a lifecycle management rule, or the job never wrote here.")),
        (new(@"The JSON isn't valid|The JSON must be an object", RegexOptions.IgnoreCase),
            _ => new("Invalid JSON", "The request body isn't valid JSON: check the quotes (double quotes around names and strings), commas and brackets.")),
    ];

    private static readonly (Regex Pattern, Func<Match, KnownError> Explain)[] Cost =
    [
        (new(@"\bIndirectCostDisabled\b|view charges", RegexOptions.IgnoreCase),
            _ => new("Charges hidden", "On an Enterprise Agreement, cost is hidden from account owners until an enterprise administrator turns on \"AO view charges\" (and \"DA view charges\") in the billing settings.")),
        (new(@"SubscriptionTypeNotSupported|offer (?:type )?(?:\S+ )?is not supported|not supported for (?:this|the) (?:subscription|offer)|Unsupported ?offer|\bBillingAccountNotSupported\b", RegexOptions.IgnoreCase),
            _ => new("Offer not supported", "Cost Management doesn't serve cost for this subscription's offer type through its API (e.g. some sponsorship or CSP offers). For CSP, the partner must enable Azure Cost Management for the customer.")),
        (new(@"\bRBACAccessDenied\b|Microsoft\.CostManagement/[\w/]*(?:read|action)|HTTP (?:401|403)\b", RegexOptions.IgnoreCase),
            _ => new("No cost access", "Your sign-in can't read cost for that subscription: it needs Cost Management Reader (or Reader) on it. The resources are still read; only cost is missing.")),
        (new(@"HTTP 429\b|Too ?Many ?Requests", RegexOptions.IgnoreCase),
            _ => new("Cost throttled", "Cost Management limits how often it can be asked, per subscription and per person, for a few minutes at a time. The app waited and retried; take the snapshot again in a few minutes.")),
        (new(@"HTTP 50[0234]\b|\bServiceUnavailable\b", RegexOptions.IgnoreCase),
            _ => new("Cost Management unavailable", "Cost Management was briefly unavailable. Take the snapshot again later; the list of resources isn't affected.")),
    ];

    private static readonly (Regex Pattern, Func<Match, KnownError> Explain)[] Search =
    [
        // Indexers.
        (new(@"too large|exceeds the maximum (?:allowed )?size|Request Entity Too Large|document size|maximum (?:blob|document) size", RegexOptions.IgnoreCase),
            _ => new("Document too large", "The document is over the indexer's size limit, which depends on the service's tier. Exclude large files (excludedFileNameExtensions), split them, or set indexStorageMetadataOnlyForOversizedDocuments so they're indexed without their content.")),
        (new(@"term that is too large|max length for UTF-8 encoded terms|larger than the maximum length", RegexOptions.IgnoreCase),
            _ => new("Value too long", "A field that's filterable, sortable or facetable has a value over 32 KB. Make that field searchable only, or trim the value.")),
        (new(@"Could not parse document|could not be parsed|Error (?:extracting|parsing)|Could not extract|Unable to (?:parse|extract)|password[- ]protected|encrypted", RegexOptions.IgnoreCase),
            _ => new("Could not parse document", "The indexer couldn't read the file's content: corrupt, password-protected or encrypted, a format it doesn't support, or the wrong parsingMode (e.g. json for a file that isn't JSON). Fix or exclude the file, or allow failures with failOnUnprocessableDocument false.")),
        (new(@"field ?mapping|fieldMappings|\bmismatch|has an invalid value|is not a valid value|Cannot convert|could not be converted|incompatible|(?:type|edm)\.\w+.*(?:expected|invalid)|The data field '(?<f>[^']+)'", RegexOptions.IgnoreCase),
            m => new("Field mapping or type", $"A source value doesn't fit the index{(m.Groups["f"].Success ? $" field '{m.Groups["f"].Value}'" : "")}: text into a date or number field, a list into a single-value field, or a mapping to a field that doesn't exist. Check the indexer's field mappings against the index's fields and the source data.")),
        (new(@"Invalid document key|document key|key field .* (?:invalid|contains)", RegexOptions.IgnoreCase),
            _ => new("Invalid document key", "Document keys may only contain letters, digits, underscores, dashes and equals signs. Map the key with the base64Encode mapping function.")),
        (new(@"Credentials provided in the connection string are invalid|data ?source|Failed to connect|Unable to connect|could not connect|Error accessing|AuthenticationFailed|Login failed|not authorized to perform this operation|AuthorizationPermissionMismatch|firewall|managed identity", RegexOptions.IgnoreCase),
            _ => new("Data source refused or unreachable", "The indexer couldn't read its data source: an expired key or SAS in the data source's connection string, a missing role for the search service's managed identity (e.g. Storage Blob Data Reader, or read access to the database), or a firewall blocking the search service (allow trusted Azure services, use a shared private link, or allow its outbound IPs).")),
        (new(@"skill(?:set)?\b|Web ?Api|Could not execute skill|enrichment|cognitive ?services|AI services", RegexOptions.IgnoreCase),
            _ => new("Skillset error", "A skill in the indexer's skillset failed for this document: a custom Web API skill erroring or timing out, an AI services key or quota problem, or a skill input that doesn't exist in this document. The message names the skill.")),
        (new(@"throttl|Too Many Requests|\b429\b|request rate|quota|exceeded the free|Request rate is large", RegexOptions.IgnoreCase),
            _ => new("Throttled or over a limit", "The search service or the source (Cosmos DB request units, AI services) is throttling, or the service reached a tier limit (documents, storage, indexer run time, or the free daily enrichment allowance). Spread the schedule, add capacity, or check the service's usage.")),
        (new(@"execution time|maximum (?:allowed )?(?:time|duration)|run time limit|time ?out|timed out", RegexOptions.IgnoreCase),
            _ => new("Ran out of time", "The run or a call inside it took too long: lots of new or changed documents, slow skills, or a slow source. An indexer that stops at its time limit carries on from where it got to on the next run.")),
        (new(@"index '(?<i>[^']+)' (?:for the request )?was not found|No index with the name '(?<i>[^']+)'", RegexOptions.IgnoreCase),
            m => new("Index not found", $"The index '{m.Groups["i"].Value}' doesn't exist (any more) on this service: deleted, renamed, or the wrong service.")),

        // Saved queries.
        (new(@"Invalid expression|Syntax error|\$filter|Expected .* at position", RegexOptions.IgnoreCase),
            _ => new("Filter syntax", "The OData filter isn't valid. Strings need single quotes ('active'), dates none (2026-10-01T00:00:00Z), comparisons are eq, ne, gt, lt, ge and le, and collections need any or all, e.g. tags/any(t: t eq 'x').")),
        (new(@"Could not find a property named '(?<f>[^']+)'|property '(?<f>[^']+)' does not exist|Unknown field '(?<f>[^']+)'|field '(?<f>[^']+)' (?:does not exist|was not found)", RegexOptions.IgnoreCase),
            m => new("Unknown field", $"The index has no field '{m.Groups["f"].Value}'. Field names are case-sensitive; the index's fields are on the service in the portal.")),
        (new(@"not (?:a )?(?:filterable|sortable|facetable|searchable|retrievable)|isn't (?:filterable|sortable|facetable)", RegexOptions.IgnoreCase),
            _ => new("Field not enabled for that", "The field exists, but isn't marked filterable, sortable, facetable or retrievable for what the query does. That's set in the index definition and changing it means rebuilding the index; query another field instead.")),
        (new(@"refused your sign-in", RegexOptions.IgnoreCase),
            _ => new("Search roles", "Reader on the search service shows indexes and indexers; searching documents needs Search Index Data Reader. Either way the service must allow Entra sign-in (API access control: Role-based or Both). New role assignments can take a few minutes.")),
        (new(@"semantic|vector", RegexOptions.IgnoreCase),
            _ => new("Semantic or vector query", "The query asks for semantic ranking or vectors the service or index isn't set up for: semantic ranker off on the service, no semantic configuration with that name, or a vector field or dimensions that don't match.")),
    ];

    private static readonly (Regex Pattern, Func<Match, KnownError> Explain)[] Blob =
    [
        (new(@"AuthorizationPermissionMismatch", RegexOptions.IgnoreCase),
            _ => new("Data role missing", "Reader on the account only covers its settings. Reading blobs with your sign-in needs Storage Blob Data Reader (or Contributor or Owner) on the account or container. New role assignments can take a few minutes.")),
        (new(@"\bAuthorizationFailure\b|network rules", RegexOptions.IgnoreCase),
            _ => new("Firewall or network rule", "The account's network rules don't allow this machine: public access off, or limited to selected networks. Connect through the VPN to its private endpoint, add your IP, or browse from inside the network.")),
        (new(@"InvalidAuthenticationInfo|Server failed to authenticate|KeyBasedAuthenticationNotPermitted|AuthenticationFailed", RegexOptions.IgnoreCase),
            _ => new("Sign-in rejected", "Storage didn't accept the sign-in: sign in again (az login), check you're in the right tenant, or the account doesn't allow Entra sign-in.")),
        (new(@"ContainerNotFound", RegexOptions.IgnoreCase),
            _ => new("Container not found", "The container doesn't exist (any more): deleted, renamed, or the watch points at the wrong account.")),
        (new(@"BlobNotFound", RegexOptions.IgnoreCase),
            _ => new("File gone", "The file was deleted or moved after the folder was listed (a lifecycle rule or the job that writes it may tidy up). Refresh the folder.")),
        (new(@"AccountIsDisabled", RegexOptions.IgnoreCase),
            _ => new("Account disabled", "The storage account is disabled, usually because its subscription is disabled or suspended.")),
    ];
}
