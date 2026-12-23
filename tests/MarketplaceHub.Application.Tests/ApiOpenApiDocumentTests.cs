using MarketplaceHub.Api.Common;
using MarketplaceHub.Application.Tests.Contracts;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// API-GUVENLIK-8: the OpenAPI description of the panel's API, kept in the repository as the contract the web's typed
// client is to be generated from (ApiContract/openapi.v1.json next to this file). No route serves the document; it
// is generated here from the API's endpoints. A route or a request/response type that changes changes the file: run
// with MARKETPLACEHUB_UPDATE_OPENAPI=1 once and commit the result.
public sealed class ApiOpenApiDocumentTests(ApiPipelineHost fixture) : IClassFixture<ApiPipelineHost>
{
    private const string ContractFile = "ApiContract/openapi.v1.json";

    private async Task<string> GenerateAsync()
    {
        _ = fixture.Host.CreateClient();
        var document = await fixture.Host.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1").GetOpenApiDocumentAsync();
        var json = await document.SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_1);
        return json.ReplaceLineEndings("\n").TrimEnd() + "\n";
    }

    [Fact]
    public async Task TheContractFileIsTheGeneratedDocument()
    {
        var actual = await GenerateAsync();
        var path = Path.Combine(Here(), ContractFile);
        // The switch names this one file; GoldenUpdatePolicy refuses the rewrite on CI.
        var update = GoldenUpdatePolicy.Decide(ContractFile, Environment.GetEnvironmentVariable("MARKETPLACEHUB_UPDATE_OPENAPI") == "1" ? ContractFile : null, null, Environment.GetEnvironmentVariable("CI"));
        Assert.True(update.Refusal is null, update.Refusal);
        if (update.Rewrite)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, actual);
            return;
        }
        var expected = (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n");
        Assert.True(expected == actual, $"{ContractFile} is out of date; run this test with MARKETPLACEHUB_UPDATE_OPENAPI=1 and commit the file.");
    }

    [Fact]
    public async Task TheDocumentIsStable() => Assert.Equal(await GenerateAsync(), await GenerateAsync());

    // Every panel route is in the document with its method.
    [Fact]
    public async Task EveryPanelRouteIsDescribed()
    {
        _ = fixture.Host.CreateClient();
        var document = await fixture.Host.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1").GetOpenApiDocumentAsync();
        var missing = ApiRouteTable.Routes(fixture.Host)
            .Where(route => route.Pattern.StartsWith("/api/v1/", StringComparison.Ordinal) && route.Method != "*")
            .Where(route =>
            {
                var path = System.Text.RegularExpressions.Regex.Replace(route.Pattern, @"\{\*{0,2}([^}:]+)(:[^}]+)?\}", "{$1}");
                // A group's root route ("/api/v1/jobs/") is described without its trailing slash.
                return !(document.Paths.TryGetValue(path, out var item) || document.Paths.TryGetValue(path.TrimEnd('/'), out item)) || item.Operations is null
                    || !item.Operations.ContainsKey(HttpMethod.Parse(route.Method));
            })
            .Select(route => $"{route.Method} {route.Pattern}").ToList();
        Assert.True(missing.Count == 0, "Not in the OpenAPI document:\n" + string.Join("\n", missing));
        Assert.Equal("Ravencia Marketplace Hub API", document.Info.Title);
        Assert.Null(document.Servers is { Count: > 0 } ? document.Servers : null);
    }

    // A client generator names its functions by operationId: every operation has one, derived from nothing but its
    // method and route (so it stays put while the handler changes), and no two share one, not even by case.
    [Fact]
    public async Task EveryOperationHasAUniqueOperationIdFromItsMethodAndRoute()
    {
        _ = fixture.Host.CreateClient();
        var document = await fixture.Host.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1").GetOpenApiDocumentAsync();
        var ids = new List<string>();
        foreach (var (path, item) in document.Paths)
        {
            foreach (var (method, operation) in item.Operations ?? [])
            {
                Assert.Equal(OpenApiOperationContract.OperationId(method.Method, path), operation.OperationId);
                ids.Add(operation.OperationId!);
            }
        }
        Assert.True(ids.Count > 300, $"{ids.Count} operations");
        var shared = ids.GroupBy(id => id, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).Select(group => group.Key).ToList();
        Assert.True(shared.Count == 0, "Shared operationIds: " + string.Join(", ", shared));

        Assert.Equal("getCatalogCategoriesById", OpenApiOperationContract.OperationId("GET", "/api/v1/catalog/categories/{id}"));
        Assert.Equal("getCatalogCategoriesById", OpenApiOperationContract.OperationId("GET", "/api/v1/catalog/categories/{id:guid}"));
        Assert.Equal("getJobs", OpenApiOperationContract.OperationId("GET", "/api/v1/jobs/"));
        Assert.Equal("getProductsTransferExportXlsx", OpenApiOperationContract.OperationId("GET", "/api/v1/products/transfer/export.xlsx"));
        Assert.Equal("postHooksByConnectionPublicIdByRouteTokenByEventPath", OpenApiOperationContract.OperationId("POST", "/api/v1/hooks/{connectionPublicId}/{routeToken}/{**eventPath}"));
    }

    // The document is not served: no route of the API answers it, in production or in tests.
    [Fact]
    public void NoRouteServesTheDocument() =>
        Assert.DoesNotContain(ApiRouteTable.Routes(fixture.Host), route => route.Pattern.Contains("openapi", StringComparison.OrdinalIgnoreCase));

    private static string Here() => TestRepository.TestProject();
}
