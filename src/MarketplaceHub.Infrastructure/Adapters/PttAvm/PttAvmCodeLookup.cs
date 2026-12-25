using System.Xml.Linq;
using MarketplaceHub.Application;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Adapters.PttAvm;

// Code lookup. BarkodKontrol(Barkod) answers the product a code belongs to (StokKontrolDetay; the service schema and
// the documentation name the parameter Barkod). GetProductsWithVariants lists a model's variants without their
// codes, so the product mapping asks PTT AVM about the panel's own barcode and stock code instead of guessing a
// variant from its name: a code PTT AVM answers under the model's product id is the code it keeps the variant by.
// An unknown code answers nil or a request fault; both read as "not found".
public sealed partial class PttAvmHttpClient : IProductVisualLookupPort, IListingCodeCheckPort
{
    // The link verification's question: a nil answer is "not held", an answer naming a product is "held"; a request
    // fault (which PTT AVM also gives for some unknown codes) and any other shape stay unknown.
    public async Task<AdapterResult<bool?>> HoldsCodeAsync(AdapterContext context, string code, CancellationToken cancellationToken)
    {
        var value = code.Trim();
        if (value.Length == 0 || value.Length > PttAvmPriceInventoryRules.MaxBarcodeLength) return AdapterResult<bool?>.Success(null);
        var load = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (load.Account is null) return CredentialFailure<bool?>(load);
        var result = await SendSoapAsync(load.Account, CodeCheck, [new("Barkod", value)], cancellationToken);
        if (!result.IsSuccess) return AdapterResult<bool?>.Failure(result.Error!, result.RateLimit);
        if (IsNil(result.Value!)) return AdapterResult<bool?>.Success(false, result.RateLimit);
        return AdapterResult<bool?>.Success(PttAvmProductMapper.CodeCheckProduct(value, result.Value!) is not null ? true : null, result.RateLimit);
    }

    public async Task<AdapterResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>> ProductsHoldingAsync(AdapterContext context, IReadOnlyList<string> barcodes, CancellationToken cancellationToken)
    {
        var load = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (load.Account is null) return CredentialFailure<IReadOnlyDictionary<string, IReadOnlyList<string>>>(load);
        var list = await VariantListAsync(load.Account, refresh: false, cancellationToken);
        return list.IsSuccess ? AdapterResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>.Success(PttAvmProductMapper.ProductsHolding(list.Value!, barcodes), list.RateLimit)
            : AdapterResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>.Failure(list.Error!, list.RateLimit);
    }

    internal const string CodeCheck = "BarkodKontrol";
    private static int codeCheckShapeLogged;

    public async Task<AdapterResult<RemoteProduct?>> FindByBarcodeAsync(AdapterContext context, string barcode, CancellationToken cancellationToken)
    {
        var code = barcode.Trim();
        if (code.Length == 0 || code.Length > PttAvmPriceInventoryRules.MaxBarcodeLength) return AdapterResult<RemoteProduct?>.Success(null);
        var load = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (load.Account is null) return CredentialFailure<RemoteProduct?>(load);
        var result = await SendSoapAsync(load.Account, CodeCheck, [new("Barkod", code)], cancellationToken);
        if (!result.IsSuccess)
            return result.Error!.Code == "PTTAVM_REQUEST_REJECTED"
                ? AdapterResult<RemoteProduct?>.Success(null, result.RateLimit)
                : AdapterResult<RemoteProduct?>.Failure(result.Error!, result.RateLimit);
        // The element names of the first answer show the live shape (never its values).
        if (Interlocked.Exchange(ref codeCheckShapeLogged, 1) == 0)
            logger.LogInformation("PTT AVM code check answered. ConnectionId: {ConnectionId}, Shape: {Shape}", load.Account.Connection.Id, ElementShape(result.Value));
        return AdapterResult<RemoteProduct?>.Success(PttAvmProductMapper.CodeCheckProduct(code, result.Value!), result.RateLimit);
    }
}
