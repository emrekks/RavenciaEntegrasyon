using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;

namespace MarketplaceHub.Api.Security;

// SEC-009 (audit 6 Dec 2026): READONLY reads the panel, not the buyers. Every role that works with orders (OWNER,
// ADMINISTRATOR, OPERATIONS, ACCOUNTING) gets the answers unchanged; READONLY gets them with the buyer's name cut to
// initials and the address, phone, e-mail and tax or identity number masked. Only the answer is masked: nothing is changed
// or deleted in storage (the owner keeps customer data without a time limit, 6 Dec 2026). The place names of an address
// (city, district, country) stay, so a READONLY user still sees where an order goes.
public static class PersonalDataVisibility
{
    public const string Masked = "***";

    // Place names stay readable ("Kadıköy", not "Kad\u0131k\u00F6y"), as the snapshot was stored.
    private static readonly JsonSerializerOptions JsonOutput = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Address keys whose values are place names, not a person's data (compared lower case, without "_" and "-").
    private static readonly HashSet<string> PlaceKeys = new(StringComparer.Ordinal)
    {
        "city", "cityname", "cityid", "citycode", "province", "provincename", "state", "statecode", "statename",
        "district", "districtname", "districtid", "county", "countyname", "town", "townname", "townid",
        "country", "countryname", "countrycode", "countryisocode", "shippingcity", "shippingtown", "shippingdistrict",
        "shippingcountrycode", "addresstype", "deliveryaddresstype"
    };

    public static bool CanSee(string? role) => RoleAuthorizationMiddleware.CanSeePersonalData(role);

    /// <summary>"Ahmet Yılmaz" → "A*** Y***"; an empty name or the "—" placeholder stays as it is.</summary>
    public static string MaskName(string name) => MaskOptionalName(name) ?? name;

    public static string? MaskOptionalName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == "—") return name;
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(' ', parts.Select(part => $"{part[0]}{Masked}"));
    }

    /// <summary>Only the last two digits stay ("***67"); fewer than four digits: nothing stays.</summary>
    public static string? MaskPhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return phone;
        var digits = new string(phone.Where(char.IsDigit).ToArray());
        return digits.Length >= 4 ? Masked + digits[^2..] : Masked;
    }

    /// <summary>"ahmet@example.com" → "a***@***".</summary>
    public static string? MaskEmail(string? email) =>
        string.IsNullOrWhiteSpace(email) ? email : $"{email.Trim()[0]}{Masked}@{Masked}";

    /// <summary>A tax or identity number (already shown as ***1234 in the list) keeps no digit.</summary>
    public static string? MaskIdentity(string? number) => string.IsNullOrWhiteSpace(number) ? number : Masked;

    private static string? MaskText(string? value) => string.IsNullOrWhiteSpace(value) ? value : Masked;

    public static OrderAddressView? MaskAddress(OrderAddressView? address) => address is null ? null : address with
    {
        FullName = MaskOptionalName(address.FullName),
        FullAddress = MaskText(address.FullAddress),
        Address1 = MaskText(address.Address1),
        Address2 = MaskText(address.Address2),
        Neighborhood = MaskText(address.Neighborhood),
        PostalCode = MaskText(address.PostalCode)
    };

    /// <summary>
    /// A marketplace's address snapshot keeps its shape (the screens read it by key): place names and true/false/null stay,
    /// every other text or number becomes "***". Text that is not JSON is masked whole.
    /// </summary>
    public static string MaskAddressJson(string json) => MaskOptionalAddressJson(json) ?? json;

    public static string? MaskOptionalAddressJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return json;
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { return Masked; }
        return root is null ? json : MaskNode(root, null)?.ToJsonString(JsonOutput) ?? "null";
    }

    private static JsonNode? MaskNode(JsonNode node, string? key)
    {
        switch (node)
        {
            case JsonObject obj:
                var maskedObject = new JsonObject();
                foreach (var (name, child) in obj) maskedObject[name] = child is null ? null : MaskNode(child, name);
                return maskedObject;
            case JsonArray array:
                var maskedArray = new JsonArray();
                foreach (var child in array) maskedArray.Add(child is null ? null : MaskNode(child, key));
                return maskedArray;
            default:
                var kind = node.GetValueKind();
                if (kind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null) return node.DeepClone();
                if (key is not null && PlaceKeys.Contains(key.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant()))
                    return node.DeepClone();
                return kind == JsonValueKind.String && string.IsNullOrWhiteSpace(node.GetValue<string>()) ? node.DeepClone() : JsonValue.Create(Masked);
        }
    }

    public static OrderListView Mask(OrderListView item) => item with
    {
        CustomerName = MaskName(item.CustomerName),
        CustomerTaxOrIdentityNumber = MaskIdentity(item.CustomerTaxOrIdentityNumber),
        ShipmentAddress = MaskAddress(item.ShipmentAddress)
    };

    public static OrderDetailView Mask(OrderDetailView order) => order with
    {
        CustomerName = MaskName(order.CustomerName),
        CustomerEmail = MaskEmail(order.CustomerEmail),
        CustomerTaxOrIdentityNumber = MaskIdentity(order.CustomerTaxOrIdentityNumber),
        CustomerPhone = MaskPhone(order.CustomerPhone),
        ShipmentAddressJson = MaskAddressJson(order.ShipmentAddressJson),
        InvoiceAddressJson = MaskAddressJson(order.InvoiceAddressJson),
        ShipmentAddress = MaskAddress(order.ShipmentAddress)
    };

    public static PageResult<OrderListView> ForRole(PageResult<OrderListView> page, string? role) =>
        CanSee(role) ? page : page with { Items = page.Items.Select(Mask).ToList() };

    public static ServiceResult<OrderDetailView> ForRole(ServiceResult<OrderDetailView> result, string? role) =>
        CanSee(role) || result.Value is null ? result : result with { Value = Mask(result.Value) };

    public static PageResult<ReturnListView> ForRole(PageResult<ReturnListView> page, string? role) =>
        CanSee(role) ? page : page with { Items = page.Items.Select(item => item with { CustomerName = MaskName(item.CustomerName) }).ToList() };

    // A return line's MarketplaceNote is Trendyol's free-text claim item "note" (TrendyolJsonMapper.Returns; its author is
    // not documented): it may name the buyer, so READONLY gets "***" where one was written.
    public static ServiceResult<ReturnDetailView> ForRole(ServiceResult<ReturnDetailView> result, string? role) =>
        CanSee(role) || result.Value is null ? result : result with
        {
            Value = result.Value with
            {
                CustomerName = MaskName(result.Value.CustomerName),
                Lines = result.Value.Lines?.Select(line => line with { MarketplaceNote = MaskText(line.MarketplaceNote) }).ToList()
            }
        };

    // Who wrote a question message: the marketplaces send a role ("Customer", "Merchant"; Hepsiburada "from" is
    // Müşteri/Satıcı), which stays; anything else might be a person's name and is cut to initials. The message texts stay:
    // they are the question itself, as QuestionText, which READONLY reads.
    private static readonly string[] AuthorRoles = ["customer", "müşteri", "musteri", "merchant", "seller", "satıcı", "satici", "supplier", "admin", "system", "trendyol", "hepsiburada", "n11", "pazarama", "pttavm"];

    internal static string MaskAuthor(string author) =>
        AuthorRoles.Any(word => author.Contains(word, StringComparison.OrdinalIgnoreCase)) ? author : MaskName(author);

    public static MarketplaceQuestionView? ForRole(MarketplaceQuestionView? question, string? role) =>
        CanSee(role) || question is null ? question : question with
        {
            CustomerName = MaskOptionalName(question.CustomerName),
            Conversations = question.Conversations.Select(message => message with { Author = MaskAuthor(message.Author) }).ToList()
        };

    public static InvoiceWorkspacePageView ForRole(InvoiceWorkspacePageView page, string? role) =>
        CanSee(role)
            ? page
            : page with
            {
                Items = page.Items.Select(item => item with
                {
                    CustomerName = MaskName(item.CustomerName),
                    ShipmentAddressJson = MaskOptionalAddressJson(item.ShipmentAddressJson),
                    InvoiceAddressJson = MaskOptionalAddressJson(item.InvoiceAddressJson),
                    Recipient = MaskRecipient(item.Recipient)
                }).ToList()
            };

    // "Fatura Alıcısı": the names to initials, the number and the street and postal code masked; the buyer kind, the tax
    // office, the place names, the document type and the lookup stay (they say nothing of the person).
    public static InvoiceRecipientSummaryView? MaskRecipient(InvoiceRecipientSummaryView? recipient) => recipient is null ? null : recipient with
    {
        FirstName = MaskOptionalName(recipient.FirstName),
        Surname = MaskOptionalName(recipient.Surname),
        CompanyTitle = MaskOptionalName(recipient.CompanyTitle),
        IdentityNumber = MaskIdentity(recipient.IdentityNumber),
        AddressLine = MaskText(recipient.AddressLine),
        PostalCode = MaskText(recipient.PostalCode),
        TaxpayerTitle = MaskOptionalName(recipient.TaxpayerTitle)
    };

    public static IReadOnlyList<MarketplaceQuestionView>? ForRole(IReadOnlyList<MarketplaceQuestionView>? questions, string? role) =>
        CanSee(role) || questions is null ? questions : questions.Select(question => ForRole(question, role)!).ToList();

    public static MarketplaceQuestionListPage ForRole(MarketplaceQuestionListPage page, string? role) =>
        CanSee(role) ? page : page with { Items = ForRole(page.Items, role)! };

    public static ServiceResult<JobDetailView> ForRole(ServiceResult<JobDetailView> result, string? role)
    {
        if (CanSee(role) || result.Value is null) return result;
        static JobOrderContextView? MaskOrder(JobOrderContextView? order) => order is null ? null : order with { CustomerName = MaskOptionalName(order.CustomerName) };
        var detail = result.Value;
        return result with { Value = detail with { Order = MaskOrder(detail.Order), RelatedOrders = detail.RelatedOrders?.Select(order => MaskOrder(order)!).ToList() } };
    }
}
