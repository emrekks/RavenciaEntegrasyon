using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// Tenant plan, task 1.5: what the server keeps in memory between two requests or jobs answers whoever asks with the same key, so a key
// over a tenant's data holds the tenant, or an id that belongs to one tenant (a connection, a session, a job). Every such memory of src is
// listed here with what its key is; a new one turns this red until it is. Counted: the fields that are a ConcurrentDictionary, a
// SingleFlightTokenCache or a ConditionalWeakTable, and the writes into an IMemoryCache.
public sealed partial class MemoryKeyTenantArchitectureTests
{
    // Key: what the key holds. For "tenant" and "connection" it is the code that makes the key, which the file must still have.
    private sealed record Memory(string Kind, string Key);

    private static Memory Tenant(string code) => new("tenant", code);
    // A connection, or its one credential.
    private static Memory Connection(string code) => new("connection", code);
    // The id of one row (a session, a job, a user), or a random connection id of the live channel.
    private static Memory Row(string what) => new("row", what);
    // Nothing of a tenant's data is in it: a platform's name, a log's name, a switch.
    private static Memory Nothing(string what) => new("nothing", what);
    // A store's own address. The same store in two tenants would share it; a store belongs to one tenant once task 3.3 is in.
    private static Memory Store(string what) => new("store", what);

    private const string I = "src/MarketplaceHub.Infrastructure/";
    private const string A = "src/MarketplaceHub.Api/";
    private const string W = "src/MarketplaceHub.Worker/";

    private static readonly Dictionary<string, Memory> Known = new(StringComparer.Ordinal)
    {
        [A + "Common/DeprecatedParameters.cs|lastLogged"] = Nothing("The address and the parameter's name, for the log."),
        [A + "Marketplace/MarketplaceEndpoints.cs|Set((RefusalThrottle, connectionPublicId, refusal)"] = Connection("(RefusalThrottle, connectionPublicId, refusal)"),
        [A + "Marketplace/WebhookRouteGate.cs|Set(key"] = Connection("(nameof(WebhookRouteGate), connectionPublicId, tokenHash)"),
        [A + "Realtime/OperationsHub.cs|entries"] = Row("The browser's own live channel; the entry holds its tenant and the sender asks for it."),
        [A + "Security/RecentReauthentication.cs|Passed"] = Row("The session."),
        [A + "Security/SignInThrottle.cs|accountWindows"] = Row("The person."),
        [A + "Security/SignInThrottle.cs|entries"] = Row("The person and the network."),
        [A + "Security/SignInThrottle.cs|failedGroups"] = Row("The person and the network."),
        [A + "Security/SignInThrottle.cs|trusted"] = Row("The person and the network."),
        [I + "Adapters/Hepsiburada/HepsiburadaCatalogShare.cs|kept"] = Tenant("kept.TryGetValue(tenantId"),
        [I + "Adapters/MarketplaceCircuitBreakerHandler.cs|circuits"] = Nothing("The marketplace's address and the hashed account; it holds only whether calls wait."),
        [I + "Adapters/N11/N11References.cs|CategoryDetails"] = Connection("(Guid ConnectionId, string CategoryId)"),
        [I + "Adapters/Pazarama/PazaramaReferences.cs|CategoryDetails"] = Connection("(Guid ConnectionId, string CategoryId)"),
        [I + "Adapters/Pazarama/PazaramaTokenCache.cs|tokens"] = Connection("tokens.Forget(credentialId)"),
        [I + "Adapters/PttAvm/PttAvmProductWrites.cs|FamilyListRefreshes"] = Connection("Guid connectionId"),
        [I + "Adapters/PttAvm/PttAvmVariants.cs|VariantLists"] = Connection("VariantLists[account.Connection.Id]"),
        [I + "Adapters/Shopify/ShopifyCatalogSaleState.cs|Misses"] = Store("The store's address: when its product count last could not be read."),
        [I + "Adapters/Shopify/ShopifyHttpClient.ProductWrites.cs|OnlineStorePublicationIds"] = Store("The store's address: the id of its online shop channel."),
        [I + "Adapters/Shopify/ShopifyTokenCache.cs|tokens"] = Connection("(Guid ConnectionId, Guid CredentialId)"),
        [I + "Adapters/SingleFlightTokenCache.cs|locks"] = Nothing("The key its owner gives; each owner is listed here."),
        [I + "Adapters/SingleFlightTokenCache.cs|tokens"] = Nothing("The key its owner gives; each owner is listed here."),
        [I + "Adapters/Trendyol/TrendyolResilienceHandler.cs|concurrency"] = Store("The seller's id: its requests under way."),
        [I + "Adapters/TrendyolEFaturam/TrendyolEFaturamTaxpayerCache.cs|entries"] = Connection("(Guid ConnectionId, string TaxId)"),
        [I + "Adapters/TrendyolEFaturam/TrendyolEFaturamTokenCache.cs|tokens"] = Connection("tokens.Forget(credentialId)"),
        [I + "Backups/GoogleAccessTokens.cs|entries"] = Row("The access token itself: who holds it gets its renewal."),
        [I + "Jobs/QuotaBucketOwners.cs|written"] = Connection("(string Key, Guid ConnectionId)"),
        [I + "Jobs/QuotaPressure.cs|learned"] = Connection("(Guid ConnectionId, string JobType)"),
        [I + "Persistence/AttributeFieldHolders.cs|LoadedWarnings"] = Row("The database context of one request."),
        [I + "Persistence/CatalogListGenerations.cs|Generations"] = Tenant("tenantId"),
        [I + "Persistence/CatalogProductQueryService.cs|Set(countKey"] = Tenant("$\"catalog:product-family-count:v3:{tenantId:N}:"),
        [I + "Persistence/CatalogProductQueryService.cs|Set(key"] = Tenant("$\"catalog:family-rule:v1:{tenantId:N}:"),
        [I + "Persistence/CatalogTaxonomyService.cs|Set(tenantId"] = Tenant("requirementsCache?.Set(tenantId"),
        [I + "Persistence/CategoryRequirementsCache.cs|Set(new Key(tenantId, categoryId)"] = Tenant("new Key(tenantId, categoryId)"),
        [I + "Persistence/ConnectionLeftovers.cs|SweepCursors"] = Tenant("var cursorKey = tenantId ?? Guid.Empty;"),
        [I + "Persistence/InlineRunSecrets.cs|LastWarnedAt"] = Connection("LastWarnedAt.GetOrAdd(connectionId"),
        [I + "Persistence/InstantNotificationService.cs|Set(key"] = Tenant("new WebhookStatusCache.Key(connection.TenantId, connection.Id"),
        [I + "Persistence/InvoiceProblemNotices.cs|FailureLogs"] = Nothing("The step's name, for the log."),
        [I + "Persistence/InvoiceWorkspaceReader.cs|WorkspaceSummaryCache"] = Tenant("WorkspaceSummaryCache.TryGetValue(tenantId"),
        [I + "Persistence/InvoiceWorkspaceReader.cs|WorkspaceSummaryGates"] = Tenant("WorkspaceSummaryGates.GetOrAdd(tenantId"),
        [I + "Persistence/JobLeaseService.cs|SkippedLeaseLoggedAt"] = Row("The job."),
        [I + "Persistence/JobLeaseService.cs|SkippedReaps"] = Row("The job."),
        [I + "Persistence/MarketplaceSyncExecutionLock.cs|localGates"] = Nothing("The number of a lock; it holds a gate, no data."),
        [I + "Persistence/OfferWriteModel.Decision.cs|accept"] = Nothing("The marketplace: a switch of the installation."),
        [I + "Persistence/OfferWriteModel.Decision.cs|decideFrom"] = Nothing("The marketplace: a switch of the installation."),
        [I + "Persistence/OfferWriteModel.cs|rotation"] = Connection("rotation.AddOrUpdate(batch.ConnectionId"),
        [I + "Persistence/OfferWriteModel.cs|running"] = Nothing("The tasks under way."),
        [I + "Persistence/OrderQueryService.OrderSummary.cs|OrderFacetsCache"] = Tenant("var key = $\"{tenantId:N}|{JsonSerializer.Serialize(options with"),
        [I + "Persistence/OrderQueryService.OrderSummary.cs|OrderSummaryCache"] = Tenant("var key = $\"{tenantId:N}|{string.Join(',', requested)}"),
        [I + "Persistence/ProductListingHealth.cs|MatchesFilterCompiled"] = Nothing("The filter's name: a compiled condition."),
        [I + "Persistence/PlatformTenantProblemCounts.cs|Set(new Key(tenantId)"] = Tenant("cache.Set(new Key(tenantId)"),
        [I + "Persistence/PlatformTenantProblemCounts.cs|gates"] = Tenant("gates.GetOrAdd(tenantId"),
        [I + "Persistence/ProductTagReads.cs|Generations"] = Tenant("Generations.AddOrUpdate(tenantId"),
        [I + "Persistence/ReportCache.cs|caches"] = Tenant("caches.GetOrAdd(tenantId"),
        [I + "Persistence/ReportsService.cs|Set(tenantId"] = Tenant("ReportCache.Key(tenantId"),
        [I + "Persistence/ReturnQueryService.ReturnDetail.cs|IssueReasonCache"] = Connection("IssueReasonCache.TryGetValue(connectionId"),
        [I + "Persistence/ReturnQueryService.ReturnList.cs|ReturnSummaryCache"] = Tenant("var cacheKey = $\"{tenantId:N}|"),
        [I + "Persistence/SaveHookPolicies.cs|Limits"] = Nothing("The step's name, for the log."),
        [I + "Persistence/ScheduledJobProducer.cs|ProductMediaArchiveIdleBucket"] = Tenant("ProductMediaArchiveIdleBucket[tenantId]"),
        [I + "Persistence/TenantFilterShadow.cs|entries"] = Nothing("The names of the code paths a count is kept for."),
        [I + "Persistence/TenantIsolationChecks.cs|found"] = Nothing("The names of the code paths a count is kept for."),
        [I + "Persistence/TenantQuotas.cs|_limits"] = Tenant("_limits[tenantId]"),
        [I + "Persistence/TenantQuotas.cs|_told"] = Tenant("_told[(tenantId, what)]"),
        [I + "Persistence/WebhookStatusCache.cs|Set(key"] = Tenant("record Key(Guid TenantId, Guid ConnectionId"),
        [I + "Persistence/WebhookWrongTokenSignal.cs|connections"] = Connection("connections.GetOrAdd(connectionId"),
        [I + "Persistence/WriteGateLog.cs|byPath"] = Nothing("The name of the code path."),
        [I + "Persistence/WriteGateLog.cs|lastLogged"] = Nothing("The name of the code path."),
        [W + "LaneRuntime.cs|dispatcherFailureLogged"] = Nothing("The lane's name, for the log."),
        [W + "LaneRuntime.cs|loggedOnce"] = Nothing("The lane's name, for the log."),
        [W + "LaneRuntime.cs|recordingFailures"] = Nothing("The lane's name, for the log."),
        [W + "PeriodicMemory.cs|firstStart"] = Nothing("The upkeep pass's name."),
        [W + "PeriodicMemory.cs|lastPass"] = Nothing("The upkeep pass's name."),
    };

    [GeneratedRegex(@"\b(?:ConcurrentDictionary|SingleFlightTokenCache|ConditionalWeakTable)<[^=;]*>\??\s+(?<name>\w+)\s*(?:=(?!>)|;)")]
    private static partial Regex Field();

    [GeneratedRegex(@"\b\w*[cC]ache\s*\??\s*\.\s*(?:Set|CreateEntry|GetOrCreate|GetOrCreateAsync)\s*(?:<[^(]*>)?\(")]
    private static partial Regex Write();

    internal static IEnumerable<string> Memories(string file, string code)
    {
        foreach (Match match in Field().Matches(code)) yield return $"{file}|{match.Groups["name"].Value}";
        foreach (Match match in Write().Matches(code)) yield return $"{file}|Set({FirstArgument(code, match.Index + match.Length)}";
    }

    private static string FirstArgument(string code, int start)
    {
        var (depth, end) = (0, start);
        for (; end < code.Length; end++)
        {
            if (code[end] is '(' or '[' or '{') depth++;
            else if (code[end] is ')' or ']' or '}') { if (depth-- == 0) break; }
            else if (code[end] == ',' && depth == 0) break;
        }
        return Regex.Replace(code[start..end], @"\s+", " ").Trim();
    }

    [Fact]
    public void Every_memory_between_requests_names_whose_data_its_key_holds()
    {
        var found = ArchitectureSource.Files("src").SelectMany(x => Memories(x.File, x.Code)).ToHashSet(StringComparer.Ordinal);
        var fresh = found.Except(Known.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        Assert.True(fresh.Count == 0, "Kept in memory between requests and not listed. Put the tenant (or the connection) into the key, then list it with what the key holds:\n    " + string.Join("\n    ", fresh));
        var gone = Known.Keys.Except(found, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        Assert.True(gone.Count == 0, "Listed and no longer in the code; remove:\n    " + string.Join("\n    ", gone));
    }

    [Fact]
    public void A_key_over_a_tenants_data_is_still_made_with_the_tenant_or_the_connection()
    {
        var root = TestRepository.Root();
        foreach (var (key, memory) in Known.Where(x => x.Value.Kind is "tenant" or "connection"))
        {
            Assert.Matches(memory.Kind == "tenant" ? "(?i)tenant" : "(?i)connection|credential", memory.Key);
            Assert.True(File.ReadAllText(Path.Combine(root, key[..key.IndexOf('|', StringComparison.Ordinal)])).Contains(memory.Key, StringComparison.Ordinal), $"{key}: the key is no longer made by {memory.Key}");
        }
    }

    [Theory]
    [InlineData("private static readonly ConcurrentDictionary<string, int> Seen = new();", "x.cs|Seen")]
    [InlineData("private readonly SingleFlightTokenCache<(Guid A, Guid B), Token> tokens =\n    new(time);", "x.cs|tokens")]
    [InlineData("cache.Set(key, value, options);", "x.cs|Set(key")]
    [InlineData("memoryCache?.Set((Name, id), true);", "x.cs|Set((Name, id)")]
    [InlineData("await cache.GetOrCreateAsync(Key(tenantId), entry => Read());", "x.cs|Set(Key(tenantId)")]
    public void The_scan_catches_each_shape(string line, string expected) => Assert.Equal([expected], Memories("x.cs", line));
}
