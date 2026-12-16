using System.Globalization;
using System.Net;
using System.Security;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.Http;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Adapters.PttAvm;

// SOAP 1.1 client for the PTT AVM web service (https://ws.pttavm.com:93/service.svc, WCF binding
// WsSecured_IService). The envelope follows the WSDL and the samples on developers.pttavm.com:
// document/literal, target namespace http://tempuri.org/ with qualified child elements (prefix tem),
// SOAPAction http://tempuri.org/IService/<Operation>, and a WS-Security header with a Timestamp and a
// UsernameToken (PasswordText) over HTTPS. A null value is always written as i:nil="true": WCF answers a
// malformed element with the same "error ... verifying security" fault it gives for a wrong password.
public sealed partial class PttAvmHttpClient
{
    internal const string ServiceNamespace = "http://tempuri.org/";
    internal const string SoapActionPrefix = "http://tempuri.org/IService/";
    internal const string EnvelopeNamespace = "http://schemas.xmlsoap.org/soap/envelope/";
    internal const string SecurityNamespace = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    internal const string UtilityNamespace = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
    internal const string PasswordTextType = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordText";
    internal const string InstanceNamespace = "http://www.w3.org/2001/XMLSchema-instance";
    internal const string ContractNamespace = "http://schemas.datacontract.org/2004/07/ePttAVMService";
    internal const string ArrayNamespace = "http://schemas.microsoft.com/2003/10/Serialization/Arrays";
    // The service rejects a request whose Timestamp has expired; five minutes is what its own answers carry.
    internal static readonly TimeSpan TimestampLifetime = TimeSpan.FromMinutes(5);

    // One request parameter: <tem:Name>value</tem:Name>, or <tem:Name i:nil="true"/> for null. A raw parameter carries
    // markup already built (an arr:int list), which goes in unescaped.
    internal readonly record struct SoapParameter(string Name, string? Value, bool Raw = false);

    internal static string SoapEnvelope(string operation, PttAvmRequestContext account, DateTimeOffset now, IReadOnlyList<SoapParameter> parameters)
    {
        var created = now.ToUniversalTime();
        var body = new StringBuilder();
        foreach (var parameter in parameters) body.Append(parameter.Raw ? $"<tem:{parameter.Name}>{parameter.Value}</tem:{parameter.Name}>" : SoapElement(parameter.Name, parameter.Value));
        var operationElement = body.Length == 0 ? $"<tem:{operation}/>" : $"<tem:{operation}>{body}</tem:{operation}>";
        return $"""<soapenv:Envelope xmlns:soapenv="{EnvelopeNamespace}" xmlns:tem="{ServiceNamespace}" xmlns:i="{InstanceNamespace}" xmlns:arr="{ArrayNamespace}"><soapenv:Header><wsse:Security soapenv:mustUnderstand="1" xmlns:wsse="{SecurityNamespace}" xmlns:wsu="{UtilityNamespace}"><wsu:Timestamp wsu:Id="TS-{Guid.NewGuid():N}"><wsu:Created>{SoapTime(created)}</wsu:Created><wsu:Expires>{SoapTime(created + TimestampLifetime)}</wsu:Expires></wsu:Timestamp><wsse:UsernameToken wsu:Id="UsernameToken-{Guid.NewGuid():N}"><wsse:Username>{SecurityElement.Escape(account.Username)}</wsse:Username><wsse:Password Type="{PasswordTextType}">{SecurityElement.Escape(account.Password)}</wsse:Password></wsse:UsernameToken></wsse:Security></soapenv:Header><soapenv:Body>{operationElement}</soapenv:Body></soapenv:Envelope>""";
    }

    internal static string SoapElement(string name, string? value) =>
        value is null ? $"""<tem:{name} i:nil="true"/>""" : $"<tem:{name}>{SecurityElement.Escape(value)}</tem:{name}>";

    internal static string SoapTime(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    internal static HttpRequestMessage BuildSoapRequest(PttAvmRequestContext account, Uri address, string operation, DateTimeOffset now, IReadOnlyList<SoapParameter> parameters)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Content = new StringContent(SoapEnvelope(operation, account, now, parameters), Encoding.UTF8, "text/xml")
        };
        request.Headers.TryAddWithoutValidation("SOAPAction", $"\"{SoapActionPrefix}{operation}\"");
        request.Options.Set(PttAvmRateLimitHandler.AccountKeyOption, PttAvmRateLimitHandler.AccountKey(account.Username));
        request.Options.Set(PttAvmRateLimitHandler.OperationKey, operation);
        return request;
    }

    // Returns the <{operation}Result> element (it may carry i:nil="true") when PTT AVM answered without a fault.
    internal async Task<AdapterResult<XElement>> SendSoapAsync(PttAvmRequestContext account, string operation, IReadOnlyList<SoapParameter> parameters, CancellationToken cancellationToken)
    {
        using var request = BuildSoapRequest(account, settings.SoapBaseAddress, operation, timeProvider.GetUtcNow(), parameters);
        // The request timeout starts when the quota token is taken; the wait for it has its own, longer cap.
        using var exchange = await Transport.SendAsync(clients, request, RequestTimeout, cancellationToken);
        if (exchange.Error is { } transportError)
        {
            // PTT AVM resets the TLS handshake now and then (live: 75 times in 3 days); the request is retried. Such a
            // transient reset is logged on one line with its cause, any other failure keeps its full stack trace.
            if (exchange.Exception is { } exception)
            {
                if (IsTransientConnectionReset(exception))
                    logger.LogWarning("PTT AVM SOAP isteği başarısız (bağlantı karşı taraftan kesildi). ConnectionId: {ConnectionId}, Operation: {Operation}, Error: {Error}", account.Connection.Id, operation, TransientResetSummary(exception));
                else
                    logger.LogWarning(exception, "PTT AVM SOAP isteği başarısız. ConnectionId: {ConnectionId}, Operation: {Operation}", account.Connection.Id, operation);
            }
            return AdapterResult<XElement>.Failure(transportError);
        }
        var response = exchange.Response!;
        var body = exchange.Body;
        if (LocalCircuitResponse.Refusal(response, "PTTAVM", "PttAVM") is { } localCircuit)
            return AdapterResult<XElement>.Failure(localCircuit, new RateLimitMetadata(null, null, localCircuit.RetryAfter));
        var retryAfter = RetryAfterHeader.Delay(response.Headers.RetryAfter, timeProvider.GetUtcNow());
        var parsed = SoapResponse(response.StatusCode, body, operation, retryAfter);
        if (parsed.Error is { } error)
        {
            // The outline of the answer (never its values, never the request) tells a gateway page from a SOAP fault.
            logger.LogWarning("PTT AVM SOAP isteği reddedildi. ConnectionId: {ConnectionId}, Operation: {Operation}, Status: {Status}, Code: {Code}, Message: {Message}, Body: {BodyShape} ({ContentType}, {BodyLength} bayt)",
                account.Connection.Id, operation, (int)response.StatusCode, error.Code, error.SafeMessage, BodyShape(body), response.Content.Headers.ContentType?.MediaType ?? "içerik tipi yok", body.Length);
            return AdapterResult<XElement>.Failure(error, error.RetryAfter is null ? null : new RateLimitMetadata(null, null, error.RetryAfter));
        }
        return AdapterResult<XElement>.Success(parsed.Result!);
    }

    // The PTT AVM send step (MarketplaceTransport: quota-aware timeout, transport errors PTTAVM_*).
    internal static readonly MarketplaceTransport Transport = new(ClientName, "PTTAVM", "PttAVM", PttAvmRateLimitHandler.QuotaAcquiredKey);

    // A connection the peer reset or closed (during the TLS handshake or later): a SocketException ConnectionReset /
    // ConnectionAborted, or an IOException without one, somewhere under the HttpRequestException.
    internal static bool IsTransientConnectionReset(HttpRequestException exception)
    {
        for (Exception? inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is System.Net.Sockets.SocketException socket)
                return socket.SocketErrorCode is System.Net.Sockets.SocketError.ConnectionReset or System.Net.Sockets.SocketError.ConnectionAborted;
            if (inner is IOException && inner.InnerException is null) return true;
        }
        return false;
    }

    // The messages of the exception chain, without stack traces.
    internal static string TransientResetSummary(Exception exception)
    {
        var parts = new List<string>();
        for (Exception? current = exception; current is not null && parts.Count < 4; current = current.InnerException)
            parts.Add($"{current.GetType().Name}: {current.Message}");
        return string.Join(" -> ", parts);
    }

    internal static (XElement? Result, AdapterError? Error) SoapResponse(HttpStatusCode status, string body, string operation, TimeSpan? retryAfter = null)
    {
        // A page from the security gateway in front of the service never reached it; this comes and goes.
        if (LooksLikeHtml(body))
            return (null, new(AdapterErrorClass.RateLimit, "PTTAVM_GATEWAY_BLOCKED",
                "PttAVM'nin güvenlik geçidi isteği engelledi (servis yerine HTML sayfa döndü). Geçici olabilir; 15 dakika sonra yeniden denenir.", (int)status, TimeSpan.FromMinutes(15), null));
        if (status == HttpStatusCode.TooManyRequests)
            return (null, new(AdapterErrorClass.RateLimit, "PTTAVM_RATE_LIMITED", "PttAVM istek sınırına ulaşıldı; işlem biraz sonra yeniden denenecek.", 429, retryAfter ?? MarketplaceErrorRules.RateLimitedWait, null));
        XDocument? document = null;
        try { if (!string.IsNullOrWhiteSpace(body)) document = XDocument.Parse(body); }
        catch (XmlException) { }
        // WCF answers a fault with HTTP 500; the fault decides, not the status.
        if (document?.Descendants().FirstOrDefault(x => x.Name.LocalName == "Fault" && x.Name.NamespaceName == EnvelopeNamespace) is { } fault)
            return (null, FaultError(fault, (int)status, operation));
        // Past the fault, an HTTP error status reads through the shared status table (MarketplaceErrorRules.FromStatus).
        // PTT AVM has no class of its own for 404 and 409: both are a plain refusal (NotFound and Conflict null). Its HTML
        // gateway page and its 429 are answered above, before the fault, so the table's own checks never see them.
        if ((int)status >= 400)
            return (null, MarketplaceErrorRules.FromStatus("PTTAVM", "PttAVM", status, body, retryAfter, new(
                CredentialsRejected: PttAvmErrorAdvice.CredentialsRejected,
                RateLimited: "PttAVM istek sınırına ulaşıldı; işlem biraz sonra yeniden denenecek.",
                NotFound: null,
                RemoteTimeout: "PttAVM isteği kendi tarafında zaman aşımına uğrattı; işlem yeniden denenecek.",
                Conflict: null,
                RemoteError: "PttAVM servisi geçici olarak hata veriyor; işlem yeniden denenecek.",
                RequestRejected: "PttAVM isteği reddetti.")));
        if (document is null)
            return (null, new(AdapterErrorClass.ContractViolation, "PTTAVM_SOAP_INVALID", "PttAVM geçerli bir SOAP yanıtı vermedi.", (int)status, null, null));
        var response = document.Descendants().FirstOrDefault(x => x.Name == XName.Get(operation + "Response", ServiceNamespace));
        var result = response?.Elements().FirstOrDefault(x => x.Name == XName.Get(operation + "Result", ServiceNamespace));
        if (response is null)
            return (null, new(AdapterErrorClass.ContractViolation, "PTTAVM_SOAP_CONTRACT_INVALID", $"PttAVM {operation} yanıtı beklenen yapıda değil (yanıt öğeleri: {ElementShape(document.Root)}).", (int)status, null, null));
        // The result element is optional (minOccurs=0); an absent one reads as nil.
        return (result ?? new XElement(XName.Get(operation + "Result", ServiceNamespace), new XAttribute(XName.Get("nil", InstanceNamespace), "true")), null);
    }

    // WCF security faults: a wrong user name or password, an expired Timestamp and a malformed request all come
    // back as "An error occurred when verifying security for the message" (code InvalidSecurity or
    // FailedAuthentication). Our envelopes always send i:nil for nulls, so here it means the credentials.
    // The operations that only read; SaveInvoince, UpdateProductsStockPrice, UpdateProductsV3 and AktifYap write.
    internal static bool IsReadOperation(string operation) => operation is "SiparisKontrolListesiV2" or "StokKontrolListesi" or "GetProductsWithVariants"
        or "GetProductsTrackingResult" or "BarkodKontrol" or "GetCategoryTree" or "GetMainCategories" or "KullaniciTedarikciBilgisiGetir" or "KargoBilgiListesi";

    // A fault text that names no cause: none at all, PTT AVM's "Bilinmeyen bir hata oluştu" or WCF's internal-error sentence.
    internal static bool IsUnexplainedFault(string? reason) =>
        string.IsNullOrWhiteSpace(reason)
        || reason.Contains("Bilinmeyen", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("unknown error", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("internal error", StringComparison.OrdinalIgnoreCase);

    internal static AdapterError FaultError(XElement fault, int? status, string? operation = null)
    {
        // SOAP 1.1 carries faultcode/faultstring; a SOAP 1.2 style Code/Value and Reason/Text are read too.
        var codes = string.Join(" ", fault.Descendants().Where(x => x.Name.LocalName is "faultcode" or "Value").Select(x => x.Value.Trim()));
        var reason = fault.Descendants().FirstOrDefault(x => x.Name.LocalName is "faultstring" or "Text")?.Value.Trim();
        if (IsSecurityFault(codes, reason))
            return new(AdapterErrorClass.Authentication, "PTTAVM_CREDENTIALS_REJECTED", PttAvmErrorAdvice.CredentialsRejected, status, null, null);
        if (PttAvmProductPayloadRules.IsRepeatRequestRefusal(reason)) return PttAvmProductPayloadRules.RepeatRequestError(status);
        var message = Clip(reason);
        // A read PTT AVM answers with a fault that names no cause ("Bilinmeyen bir hata oluştu.", 31 Oct 2026: five order
        // and return reads ended blocked on their first attempt) is the service's own trouble: it is tried again.
        if (operation is not null && IsReadOperation(operation) && IsUnexplainedFault(reason))
            return new(AdapterErrorClass.Remote5xx, "PTTAVM_REMOTE_FAULT",
                message is null ? "PttAVM okuma isteğine nedeni belirtilmeyen bir hata döndü; yeniden denenecek." : $"PttAVM okuma isteğine nedeni belirtilmeyen bir hata döndü ({message}); yeniden denenecek.",
                status, TimeSpan.FromSeconds(60), null);
        // B-3: the same fault on a write (SaveInvoince, UpdateProductsStockPrice, UpdateProductsV3, AktifYap) names no refusal, and
        // whether the write took effect is not known: it is an uncertain result, never a definite rejection. An invoice
        // is then settled by reading the order's IsInvoice back (InvoiceDeliveryFailurePolicy: Remote5xx is Unknown).
        if (operation is not null && IsUnexplainedFault(reason))
            return new(AdapterErrorClass.Remote5xx, "PTTAVM_REMOTE_FAULT",
                message is null ? "PttAVM yazma isteğine nedeni belirtilmeyen bir hata döndü; sonuç belirsiz." : $"PttAVM yazma isteğine nedeni belirtilmeyen bir hata döndü ({message}); sonuç belirsiz.",
                status, TimeSpan.FromSeconds(60), null);
        return new(AdapterErrorClass.Validation, "PTTAVM_REQUEST_REJECTED",
            message is null ? "PttAVM isteği reddetti (SOAP hatası)." : $"PttAVM isteği reddetti: {PttAvmErrorAdvice.WithAdvice(message)}", status, null, null);
    }

    internal static bool IsSecurityFault(string codes, string? reason) =>
        codes.Contains("InvalidSecurity", StringComparison.OrdinalIgnoreCase)
        || codes.Contains("FailedAuthentication", StringComparison.OrdinalIgnoreCase)
        || codes.Contains("SecurityTokenUnavailable", StringComparison.OrdinalIgnoreCase)
        || (reason?.Contains("verifying security", StringComparison.OrdinalIgnoreCase) ?? false)
        || (reason?.Contains("authenticat", StringComparison.OrdinalIgnoreCase) ?? false);

    internal static bool IsNil(XElement element) =>
        string.Equals(element.Attribute(XName.Get("nil", InstanceNamespace))?.Value, "true", StringComparison.OrdinalIgnoreCase);

    // A data-contract child (namespace ePttAVMService) of a result element; null when absent, nil or empty.
    internal static string? ContractValue(XElement? element, string name)
    {
        var child = element?.Elements().FirstOrDefault(x => x.Name.LocalName == name);
        if (child is null || IsNil(child)) return null;
        var value = child.Value.Trim();
        return value.Length == 0 ? null : value;
    }

    internal static IEnumerable<XElement> ContractItems(XElement result, string itemName) =>
        IsNil(result) ? [] : result.Elements().Where(x => x.Name.LocalName == itemName);

    internal static bool LooksLikeHtml(string body)
    {
        var trimmed = body.AsSpan().TrimStart();
        return trimmed.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    // Element names of an answer that did not have the expected shape (never the values).
    internal static string ElementShape(XElement? root)
    {
        if (root is null) return "boş";
        var names = root.Descendants().Select(x => x.Name.LocalName).Distinct().Take(12).ToList();
        return names.Count == 0 ? root.Name.LocalName : string.Join(", ", names);
    }

    internal static string BodyShape(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "boş";
        if (LooksLikeHtml(body)) return "HTML";
        try { return ElementShape(XDocument.Parse(body).Root); }
        catch (XmlException) { return "XML değil"; }
    }

    private static string? Clip(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 300 ? text : text[..300];
    }
}
