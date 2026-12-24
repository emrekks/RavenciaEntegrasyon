namespace MarketplaceHub.Application;

// The panel's own refusal of a request value, its message written for the person who sees it. An ArgumentException without a
// parameter name is not that: the framework throws them too (a repeated dictionary key), in English and naming the value.
public sealed class RequestArgumentException(string message, string? parameter = null) : ArgumentException(message, parameter);

// An ArgumentException that reaches an endpoint becomes a 400. Only the panel's own request checks (RequestArgumentException, and
// the ones known by the parameter they name: page size, cursor, product tag filter, shipment status filter, variant code query)
// are shown as they are; any other message comes from deeper code, is not meant for the user and may describe internals, so a
// plain message is shown instead and the endpoint logs the exception (IsRequestCheck false).
public static class RequestArgumentError
{
    public static bool IsRequestCheck(ArgumentException exception) => exception is RequestArgumentException
        || (exception.GetType() == typeof(ArgumentException) && exception.ParamName is "cursor" or "after" or "limit" or "tags" or "tagMatch" or "status" or "codes" or "ids");

    public static (string Code, string Message) From(ArgumentException exception)
    {
        var cursor = exception.ParamName is "cursor" or "after"
            || exception.Message.Contains("cursor", StringComparison.OrdinalIgnoreCase);
        var message = IsRequestCheck(exception) ? exception.Message.Split(" (Parameter", 2)[0] : "İstek geçersiz; değerleri kontrol edip yeniden deneyin.";
        return (cursor ? "INVALID_CURSOR" : "INVALID_REQUEST", message);
    }
}
