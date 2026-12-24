using System.Globalization;
using System.Net;
using System.Xml.Linq;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.N11;

// Customer product questions: SOAP ProductService (https://api.n11.com/ws/ProductService.wsdl)
// GetProductQuestionList (n11 allows one call per minute), GetProductQuestionDetail and
// SaveProductAnswer. n11 has only product questions and two states: OPEN and CLOSED (answered).
public sealed partial class N11HttpClient : IQuestionPort
{
    private const string ProductService = "ws/productService/";

    public async Task<AdapterResult<MarketplaceQuestionPage>> ListQuestionsAsync(AdapterContext context, QuestionPollRequest request, CancellationToken cancellationToken)
    {
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<MarketplaceQuestionPage>();
        var listed = await SendSoapAsync(account, ProductService, "GetProductQuestionList", QuestionListBody(request, timeProvider.GetUtcNow()), cancellationToken, requireResult: false, rateBucket: "questions-list");
        if (!listed.IsSuccess) return AdapterResult<MarketplaceQuestionPage>.Failure(listed.Error!, listed.RateLimit);

        // The list carries no dates or customer; the detail call fills them per question.
        var items = new List<RemoteMarketplaceQuestion>();
        foreach (var summary in listed.Value!.Descendants().Where(x => x.Name.LocalName == "productQuestion"))
        {
            var id = Child(summary, "id");
            if (id is null) continue;
            var detail = await SendSoapAsync(account, ProductService, "GetProductQuestionDetail", SoapElement("productQuestionId", id), cancellationToken, requireResult: false);
            if (!detail.IsSuccess) return AdapterResult<MarketplaceQuestionPage>.Failure(detail.Error!, detail.RateLimit);
            var question = N11QuestionMapper.Question(id, summary, detail.Value!.Descendants().FirstOrDefault(x => x.Name.LocalName == "productQuestion"), N11QuestionMapper.N11Status(request.Status));
            if (question is not null) items.Add(question);
        }
        return AdapterResult<MarketplaceQuestionPage>.Success(N11QuestionMapper.Page(listed.Value, items, request.Page));
    }

    internal static string QuestionListBody(QuestionPollRequest request, DateTimeOffset now)
    {
        var status = N11QuestionMapper.N11Status(request.Status);
        return "<productQuestionSearch>" + SoapElement("buyerEmail", "") + SoapElement("subject", "")
            + (status is null ? "" : SoapElement("status", status)) + SoapElement("questionDate", "")
            + SoapElement("startDate", TurkeyDate(request.StartDate ?? now.AddDays(-14))) + SoapElement("endDate", TurkeyDate(request.EndDate ?? now))
            + "</productQuestionSearch><pagingData>" + SoapElement("currentPage", Math.Max(0, request.Page).ToString(CultureInfo.InvariantCulture))
            + SoapElement("pageSize", Math.Clamp(request.Size, 1, 100).ToString(CultureInfo.InvariantCulture)) + "</pagingData>";
    }

    public async Task<AdapterResult<RemoteMarketplaceQuestion>> GetQuestionAsync(AdapterContext context, string questionId, string kind, CancellationToken cancellationToken)
    {
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<RemoteMarketplaceQuestion>();
        var detail = await SendSoapAsync(account, ProductService, "GetProductQuestionDetail", SoapElement("productQuestionId", questionId), cancellationToken, requireResult: false);
        if (!detail.IsSuccess) return AdapterResult<RemoteMarketplaceQuestion>.Failure(detail.Error!, detail.RateLimit);
        var question = N11QuestionMapper.Question(questionId, null, detail.Value!.Descendants().FirstOrDefault(x => x.Name.LocalName == "productQuestion"));
        return question is null
            ? Failure<RemoteMarketplaceQuestion>(AdapterErrorClass.NotFound, "N11_QUESTION_NOT_FOUND", "N11 soruyu bulamadı.", HttpStatusCode.NotFound)
            : AdapterResult<RemoteMarketplaceQuestion>.Success(question);
    }

    // n11 accepts one answer per question; the save result is the only confirmation.
    // C37: SaveProductAnswer takes at most 2,048 characters; a longer answer is refused here, before any call.
    internal const int MaxAnswerLength = 2048;

    public async Task<AdapterResult<RemoteQuestionAnswerResult>> AnswerQuestionAsync(AdapterContext context, string questionId, string kind, string answer, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(answer) || answer.Trim().Length > MaxAnswerLength)
            return Failure<RemoteQuestionAnswerResult>(AdapterErrorClass.Validation, "N11_ANSWER_LENGTH_INVALID", $"N11 cevabı boş olamaz ve en fazla {MaxAnswerLength} karakter olabilir.", HttpStatusCode.UnprocessableEntity);
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<RemoteQuestionAnswerResult>();
        if (WriteBlocked<RemoteQuestionAnswerResult>(account, "soru cevabı") is { } blocked) return blocked;
        var saved = await SendSoapAsync(account, ProductService, "SaveProductAnswer", SoapElement("productQuestionId", questionId) + SoapElement("answer", answer.Trim()), cancellationToken);
        return saved.IsSuccess
            ? AdapterResult<RemoteQuestionAnswerResult>.Success(new(true, false, null))
            : AdapterResult<RemoteQuestionAnswerResult>.Failure(saved.Error!, saved.RateLimit);
    }

    // n11's question service offers no report: ProductService has GetProductQuestionList, GetProductQuestionDetail and
    // SaveProductAnswer only (https://api.n11.com/ws/ProductService.wsdl), and the REST documentation
    // (https://developer.n11.com/) has no question endpoints.
    internal static readonly QuestionReportCapability QuestionReportSupport = QuestionReportCapability.Unsupported(
        "N11",
        "N11 soru servisinde soru bildirme işlemi yok; yalnızca listeleme, detay ve cevaplama var. Bildirmeyi N11 Mağaza Paneli'nden yapın.",
        "https://api.n11.com/ws/ProductService.wsdl");

    public QuestionReportCapability ReportCapability(string platformCode) => QuestionReportSupport;

    public Task<AdapterResult<RemoteQuestionReportResult>> ReportQuestionAsync(AdapterContext context, string questionId, string kind, RemoteQuestionReport report, CancellationToken cancellationToken) =>
        Task.FromResult(Failure<RemoteQuestionReportResult>(AdapterErrorClass.NotSupported, "QUESTION_REPORT_UNSUPPORTED", QuestionReportSupport.UnsupportedReason!, HttpStatusCode.UnprocessableEntity));
}

public static class N11QuestionMapper
{
    // Received is every question n11 listed, also one left out for having no id.
    internal static MarketplaceQuestionPage Page(XElement listed, IReadOnlyList<RemoteMarketplaceQuestion> items, int page)
    {
        var paging = listed.Elements().FirstOrDefault(x => x.Name.LocalName == "pagingData");
        var pageCount = int.TryParse(N11HttpClient.Child(paging, "pageCount"), NumberStyles.None, CultureInfo.InvariantCulture, out var pages) ? pages : 0;
        var total = long.TryParse(N11HttpClient.Child(paging, "totalCount"), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : items.Count;
        return new(items, page, pageCount, total, listed.Descendants().Count(x => x.Name.LocalName == "productQuestion"));
    }

    // Panel states → n11 search states; other panel states have no n11 counterpart.
    public static string? N11Status(string? panelStatus) => panelStatus?.Trim().ToUpperInvariant() switch
    {
        "WAITING_FOR_ANSWER" => "OPEN",
        "ANSWERED" => "CLOSED",
        _ => null
    };

    // listedStatus is the n11 state the list was asked for (OPEN or CLOSED): a question that list returned is in that
    // state by n11's own answer. D5: without it and without a status or an answer, the question stays unknown.
    public static RemoteMarketplaceQuestion? Question(string id, XElement? summary, XElement? detail, string? listedStatus = null)
    {
        string? Value(string name) => N11HttpClient.Child(detail, name) ?? N11HttpClient.Child(summary, name);
        var text = Value("question");
        if (text is null) return null;
        var subject = Value("questionSubject");
        var answer = Value("answer");
        var asked = N11ReturnMapper.Date(N11HttpClient.Child(detail, "questionDate"));
        var answered = N11ReturnMapper.Date(N11HttpClient.Child(detail, "answeredDate"));
        var status = (Value("status") ?? listedStatus)?.Trim().ToUpperInvariant();
        var panelStatus = answer is not null || status is "CLOSED" or "ANSWERED" ? "ANSWERED"
            : status is "OPEN" ? "WAITING_FOR_ANSWER"
            : string.IsNullOrEmpty(status) ? "UNKNOWN" : status;
        var image = (detail ?? summary)?.Descendants().FirstOrDefault(x => x.Name.LocalName == "image")?.Value.Trim();
        IReadOnlyList<RemoteQuestionConversation> conversations = answer is null
            ? []
            : [new RemoteQuestionConversation("Merchant", answer, answered ?? asked)];
        return new RemoteMarketplaceQuestion(
            id,
            "PRODUCT",
            panelStatus,
            text,
            Value("productTitle"),
            string.IsNullOrWhiteSpace(image) ? null : image,
            null, null, null,
            N11HttpClient.Child(detail, "fullName"),
            null,
            asked,
            null,
            answered ?? asked,
            conversations,
            ProductExternalId: Value("productId"),
            Subject: subject ?? "");
    }
}
