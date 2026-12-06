using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// QA-007: message texts leave the goldens as "<message:KEY>" tokens (GoldenMessages); their texts are GoldenMessageTexts.
public sealed partial class GoldenMessagesTests
{
    private static readonly Dictionary<string, string> Catalogue = new(StringComparer.Ordinal)
    {
        ["PRICE_INVENTORY_PUSH_IN_FLIGHT"] = "Önceki gönderim sürüyor.",
        ["ORDER_PACKAGE_INVALID#1"] = "Paket 1 alınmadı.",
        ["ORDER_PACKAGE_INVALID#2"] = "Paket 2 alınmadı.",
        ["job-alert:x"] = "Fiyat Onayınızı Bekliyor",
        ["job-alert:x#2"] = "2 teklifin fiyatı bekliyor.",
    };

    [Fact]
    public void ATextBesideItsCodeBecomesItsToken()
    {
        var node = JsonNode.Parse("""
            {"Runs":[{"Result":{"ErrorCode":"PRICE_INVENTORY_PUSH_IN_FLIGHT","ErrorSummary":"Önceki gönderim sürüyor.","Kind":"Succeeded"}}],
             "Rows":[{"LastErrorCode":"PRICE_INVENTORY_PUSH_IN_FLIGHT","LastErrorSummary":"Önceki gönderim sürüyor.","Title":"Ürün"},
                     {"Code":"ORDER_PACKAGE_INVALID","Identity":"2","Message":"Paket 2 alınmadı."}]}
            """);

        Assert.Empty(GoldenMessages.Tokenize(node, Catalogue));

        Assert.Equal("""{"Runs":[{"Result":{"ErrorCode":"PRICE_INVENTORY_PUSH_IN_FLIGHT","ErrorSummary":"<message:PRICE_INVENTORY_PUSH_IN_FLIGHT>","Kind":"Succeeded"}}],"Rows":[{"LastErrorCode":"PRICE_INVENTORY_PUSH_IN_FLIGHT","LastErrorSummary":"<message:PRICE_INVENTORY_PUSH_IN_FLIGHT>","Title":"Ürün"},{"Code":"ORDER_PACKAGE_INVALID","Identity":"2","Message":"<message:ORDER_PACKAGE_INVALID#2>"}]}""",
            node!.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Fact]
    public void ANoticeTokenizesItsColumnsAndItsPayloadWithoutTouchingTheRestOfThePayload()
    {
        const string payload = "{\"id\":\"job-alert:x\",\"message\":\"2 teklifin fiyat\\u0131 bekliyor.\",\"kind\":\"warning\",\"title\":\"Fiyat Onay\\u0131n\\u0131z\\u0131 Bekliyor\",\"operation\":\"Stok ve Fiyat Kontrol\\u00FC\"}";
        var node = new JsonObject { ["ClientKey"] = "job-alert:x", ["Title"] = "Fiyat Onayınızı Bekliyor", ["Message"] = "2 teklifin fiyatı bekliyor.", ["Payload"] = payload, ["ActionLabel"] = "Bağlantıya Git" };

        Assert.Empty(GoldenMessages.Tokenize(node, Catalogue));

        Assert.Equal("<message:job-alert:x>", (string)node["Title"]!);
        Assert.Equal("<message:job-alert:x#2>", (string)node["Message"]!);
        Assert.Equal("Bağlantıya Git", (string)node["ActionLabel"]!);
        Assert.Equal("{\"id\":\"job-alert:x\",\"message\":\"<message:job-alert:x#2>\",\"kind\":\"warning\",\"title\":\"<message:job-alert:x>\",\"operation\":\"Stok ve Fiyat Kontrol\\u00FC\"}", (string)node["Payload"]!);
    }

    [Fact]
    public void AnUncataloguedCodeAScriptedErrorAndANullKeepTheirValue()
    {
        var node = JsonNode.Parse("""[{"ErrorCode":"REMOTE_5XX","ErrorSummary":"golden: REMOTE_5XX"},{"ErrorCode":"TRENDYOL_X","ErrorMessage":"Ürün bulunamadı"},{"ErrorCode":null,"ErrorSummary":"metin"},{"ErrorCode":"PRICE_INVENTORY_PUSH_IN_FLIGHT","ErrorSummary":null},{"Code":"PRICE_INVENTORY_PUSH_IN_FLIGHT","Title":"Önceki gönderim sürüyor."}]""");
        var before = node!.ToJsonString();

        Assert.Empty(GoldenMessages.Tokenize(node, Catalogue));

        Assert.Equal(before, node.ToJsonString());
    }

    [Fact]
    public void ARewordedOrNewTextOfACataloguedCodeFailsWithWhatToChange()
    {
        var node = JsonNode.Parse("""{"Code":"ORDER_PACKAGE_INVALID","Summary":"Paket 3 alınmadı."}""");

        var problem = Assert.Single(GoldenMessages.Tokenize(node, Catalogue));

        Assert.Contains("Summary of Code \"ORDER_PACKAGE_INVALID\"", problem, StringComparison.Ordinal);
        Assert.Contains("\"Paket 3 alınmadı.\"", problem, StringComparison.Ordinal);
        Assert.Contains("ORDER_PACKAGE_INVALID#1, ORDER_PACKAGE_INVALID#2", problem, StringComparison.Ordinal);
        Assert.Contains("ORDER_PACKAGE_INVALID#3", problem, StringComparison.Ordinal);
        Assert.Equal("Paket 3 alınmadı.", (string)node!["Summary"]!);
    }

    [Fact]
    public void KeysOfACodeAreTheCodeAndItsNumberedVariantsOnly()
    {
        var catalogue = new Dictionary<string, string>(StringComparer.Ordinal) { ["A"] = "", ["A#1"] = "", ["A#x"] = "", ["AB"] = "", ["AB#2"] = "", ["A#"] = "" };
        Assert.Equal(["A", "A#1"], GoldenMessages.KeysOf("A", catalogue).Order(StringComparer.Ordinal));
    }

    // The catalogue and the checked-in goldens agree: every entry is used by a golden, every token has an entry, and no
    // message field of a golden still carries a catalogued text in plain words (a code the rules do not pair would keep
    // it there). Texts outside these fields stay by design: a job variant's Reason and a listing check's RunSummary carry
    // no code beside them, and a marketplace's own words ("Ürün bulunamadı") are data.
    [Fact]
    public void TheCatalogueAndTheGoldensAgree()
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var goldens = Directory.GetFiles(fixtures, "*.golden.json", SearchOption.AllDirectories);
        Assert.NotEmpty(goldens);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var plain = new List<string>();
        var texts = GoldenMessageTexts.Texts.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var file in goldens)
        {
            var content = File.ReadAllText(file);
            foreach (Match match in TokenPattern().Matches(content)) used.Add(match.Groups["key"].Value);
            plain.AddRange(MessageFields(JsonNode.Parse(content)).Where(texts.Contains).Select(text => $"{Path.GetRelativePath(fixtures, file)}: {text}"));
        }
        Assert.Equal([], [.. GoldenMessageTexts.Texts.Keys.Except(used).Order(StringComparer.Ordinal)]);
        Assert.Equal([], [.. used.Except(GoldenMessageTexts.Texts.Keys).Order(StringComparer.Ordinal)]);
        Assert.Equal([], plain);
    }

    private static readonly HashSet<string> MessageFieldNames = new(StringComparer.Ordinal)
    {
        "ErrorSummary", "ErrorMessage", "LastErrorSummary", "Summary", "Message", "Title", "message", "title"
    };

    // The values of the message fields, also inside a text that is itself JSON (a notice's Payload).
    private static IEnumerable<string> MessageFields(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, child) in obj)
                {
                    if (child is JsonValue value && value.TryGetValue<string>(out var text))
                    {
                        if (MessageFieldNames.Contains(name)) yield return text;
                        if (text.TrimStart().StartsWith('{'))
                        {
                            JsonNode? nested = null;
                            try { nested = JsonNode.Parse(text); }
                            catch (JsonException) { }
                            foreach (var inner in MessageFields(nested)) yield return inner;
                        }
                    }
                    else
                        foreach (var inner in MessageFields(child)) yield return inner;
                }
                break;
            case JsonArray array:
                foreach (var inner in array.SelectMany(MessageFields)) yield return inner;
                break;
        }
    }

    // A key may hold '>' itself (a notice key's "<held-set>"): the token ends where its string does.
    [GeneratedRegex("<message:(?<key>[^\"\\\\]+?)>(?=\\\\?\")")]
    private static partial Regex TokenPattern();
}
