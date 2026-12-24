using AngleSharp.Html.Parser;
using MarketplaceHub.Infrastructure.Imports;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// QA-010 (audit 6 Dec 2026): the security net around ImportedHtmlSanitizer, written before the HtmlSanitizer major
// upgrade and kept after it. Every hostile input must come out as markup a browser parses into allowlisted elements and
// attributes only, with no active URL; the output is parsed again the way a browser would (mutation XSS shows only on
// the second parse). The benign product-description markup keeps its exact output, so a library change in what it keeps
// shows here.
public sealed class ImportedHtmlSanitizerHostileInputTests
{
    private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "b", "blockquote", "br", "code", "div", "em", "h1", "h2", "h3", "h4", "h5", "h6",
        "i", "img", "li", "ol", "p", "pre", "s", "strong", "u", "ul"
    };

    private static readonly HashSet<string> AllowedAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "alt", "height", "href", "rel", "src", "target", "title", "width"
    };

    public static TheoryData<string> HostileInputs => new()
    {
        "<script>alert(1)</script>",
        "<SCRIPT SRC=https://evil.example/x.js></SCRIPT>",
        "<p onclick=\"alert(1)\" onmouseover='alert(1)'>x</p>",
        "<img src=x onerror=alert(1)>",
        "<img src=\"x\" OnError=\"alert(1)\">",
        "<a href=\"javascript:alert(1)\">x</a>",
        "<a href=\"JaVaScRiPt:alert(1)\">x</a>",
        "<a href=\" javascript:alert(1)\">x</a>",
        "<a href=\"java\tscript:alert(1)\">x</a>",
        "<a href=\"&#x6A;avascript:alert(1)\">x</a>",
        "<a href=\"&#106;&#97;&#118;&#97;&#115;&#99;&#114;&#105;&#112;&#116;&#58;alert(1)\">x</a>",
        "<a href=\"vbscript:msgbox(1)\">x</a>",
        "<a href=\"data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==\">x</a>",
        "<img src=\"javascript:alert(1)\">",
        "<img src=\"data:image/svg+xml;base64,PHN2Zz48c2NyaXB0PmFsZXJ0KDEpPC9zY3JpcHQ+PC9zdmc+\">",
        "<img srcset=\"javascript:alert(1) 1x, https://evil.example/a.png 2x\" src=\"/a.png\">",
        "<p style=\"width: expression(alert(1))\">x</p>",
        "<p style=\"background:url(javascript:alert(1))\">x</p>",
        "<div style=\"background-image: image-set('javascript:alert(1)' 1x)\">x</div>",
        "<style>body{background:url(javascript:alert(1))}</style><p>x</p>",
        "<svg><script>alert(1)</script></svg>",
        "<svg onload=alert(1)><circle r=10></circle></svg>",
        "<svg><a xlink:href=\"javascript:alert(1)\"><text>x</text></a></svg>",
        "<math><mtext><table><mglyph><style><img src=x onerror=alert(1)></style></mglyph></table></mtext></math>",
        "<math href=\"javascript:alert(1)\">x</math>",
        "<iframe src=\"https://evil.example\"></iframe>",
        "<iframe srcdoc=\"<script>alert(1)</script>\"></iframe>",
        "<object data=\"https://evil.example/x.swf\"></object>",
        "<embed src=\"https://evil.example/x.swf\">",
        "<form action=\"https://evil.example\"><input name=\"q\"><button formaction=\"javascript:alert(1)\">x</button></form>",
        "<meta http-equiv=\"refresh\" content=\"0;url=javascript:alert(1)\">",
        "<base href=\"https://evil.example/\"><a href=\"/item\">x</a>",
        "<link rel=\"stylesheet\" href=\"https://evil.example/x.css\">",
        "<noscript><p title=\"</noscript><img src=x onerror=alert(1)>\">x</p></noscript>",
        "<p title=\"</p><img src=x onerror=alert(1)>\">x</p>",
        "<img src=x onerror=alert(1)",
        "<p><a href=\"https://example.test\" onclick=\"alert(1)\">unclosed",
        "<<script>script>alert(1)<</script>/script>",
        "<!--<img src=x onerror=alert(1)>-->",
        "<![CDATA[<img src=x onerror=alert(1)>]]>",
        "<textarea><img src=x onerror=alert(1)></textarea>",
        "<template><img src=x onerror=alert(1)></template>",
        "<details open ontoggle=alert(1)>x</details>",
        "<video><source onerror=alert(1)></video>",
        "<a href=\"https://example.test\" style=\"position:fixed;inset:0\" data-x=\"1\" class=\"evil\" id=\"x\" name=\"x\">x</a>",
        "<img src=\"/a.png\" name=\"cookie\" id=\"body\">",
        "<div contenteditable=\"true\" tabindex=\"1\" autofocus onfocus=\"alert(1)\">x</div>",
    };

    [Theory]
    [MemberData(nameof(HostileInputs))]
    public void HostileMarkupComesOutInert(string input)
    {
        var sanitized = ImportedHtmlSanitizer.Sanitize(input);

        AssertInert(sanitized);
        // The browser parses the stored text again: what it builds must be inert too, and sanitizing again changes nothing
        // that matters (no element or attribute comes back).
        AssertInert(ImportedHtmlSanitizer.Sanitize(sanitized));
    }

    // The markup product descriptions carry (the rich-text editor's allowlist): kept exactly.
    public static TheoryData<string, string> BenignInputs => new()
    {
        { "<p>Ürün açıklaması</p>", "<p>Ürün açıklaması</p>" },
        { "<p><strong>Kalın</strong> <b>kalın</b> <em>eğik</em> <i>eğik</i> <u>altı çizili</u> <s>üstü çizili</s></p>", "<p><strong>Kalın</strong> <b>kalın</b> <em>eğik</em> <i>eğik</i> <u>altı çizili</u> <s>üstü çizili</s></p>" },
        { "<h2>Başlık</h2><h3>Alt başlık</h3>", "<h2>Başlık</h2><h3>Alt başlık</h3>" },
        { "<ul><li>Pamuk %100</li><li>30 derecede yıkayın</li></ul>", "<ul><li>Pamuk %100</li><li>30 derecede yıkayın</li></ul>" },
        { "<ol><li>Bir</li><li>İki</li></ol>", "<ol><li>Bir</li><li>İki</li></ol>" },
        { "<blockquote>Alıntı</blockquote><pre><code>kod</code></pre>", "<blockquote>Alıntı</blockquote><pre><code>kod</code></pre>" },
        { "<div>Satır<br>İkinci satır</div>", "<div>Satır<br>İkinci satır</div>" },
        { "<a href=\"https://example.test/item?x=1&amp;y=2\" target=\"_blank\" rel=\"noopener noreferrer\" title=\"Ürün\">Ürün</a>", "<a href=\"https://example.test/item?x=1&amp;y=2\" target=\"_blank\" rel=\"noopener noreferrer\" title=\"Ürün\">Ürün</a>" },
        { "<a href=\"mailto:destek@example.test\">E-posta</a> <a href=\"tel:+905550000000\">Telefon</a>", "<a href=\"mailto:destek@example.test\">E-posta</a> <a href=\"tel:+905550000000\">Telefon</a>" },
        { "<img src=\"https://cdn.example.test/a.jpg\" alt=\"Ürün\" width=\"600\" height=\"400\">", "<img src=\"https://cdn.example.test/a.jpg\" alt=\"Ürün\" width=\"600\" height=\"400\">" },
        { "<img src=\"/images/item.jpg\" alt=\"Ürün\">", "<img src=\"/images/item.jpg\" alt=\"Ürün\">" },
        { "Düz metin &amp; işaret < 5 > 3", "Düz metin &amp; işaret &lt; 5 &gt; 3" },
        { "<p>Beden: <span style=\"color:red\">M</span></p>", "<p>Beden: M</p>" },
        { "<table><tr><td>Göğüs</td><td>96</td></tr></table>", "Göğüs 96" },
        { "<table><thead><tr><th>Beden</th><th>Göğüs</th></tr></thead><tbody><tr><td>S</td><td>90</td></tr><tr><td>M</td><td>96</td></tr></tbody></table>", "Beden Göğüs<br>S 90<br>M 96" },
        { "Ölçüler<table><caption>Tablo</caption><tr><td><b>Bel</b></td><td></td><td>70</td></tr></table>Yıkama", "Ölçüler<br>Tablo<br><b>Bel</b>  70<br>Yıkama" },
        { "<p>Ölçüler</p><table><tr><td>Bel</td></tr></table><p>Yıkama</p>", "<p>Ölçüler</p>Bel<p>Yıkama</p>" },
    };

    [Theory]
    [MemberData(nameof(BenignInputs))]
    public void BenignDescriptionMarkupIsKeptExactly(string input, string expected) =>
        Assert.Equal(expected, ImportedHtmlSanitizer.Sanitize(input));

    private static void AssertInert(string html)
    {
        var document = new HtmlParser().ParseDocument("<!doctype html><html><head></head><body>" + html + "</body></html>");
        Assert.Empty(document.Head!.Children);
        foreach (var element in document.Body!.QuerySelectorAll("*"))
        {
            Assert.True(AllowedTags.Contains(element.LocalName), $"element <{element.LocalName}> survived: {html}");
            foreach (var attribute in element.Attributes)
            {
                Assert.True(AllowedAttributes.Contains(attribute.LocalName), $"attribute {attribute.LocalName} on <{element.LocalName}> survived: {html}");
                if (attribute.LocalName is "href" or "src")
                    Assert.True(SafeUrl(attribute.Value), $"unsafe {attribute.LocalName}=\"{attribute.Value}\" survived: {html}");
            }
        }
    }

    // An absolute URL with an allowed scheme, or a relative one (no scheme before the first '/', '?' or '#').
    private static bool SafeUrl(string value)
    {
        var trimmed = new string(value.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c)).ToArray());
        var colon = trimmed.IndexOf(':', StringComparison.Ordinal);
        var stop = trimmed.IndexOfAny(['/', '?', '#']);
        if (colon < 0 || (stop >= 0 && stop < colon)) return true;
        var scheme = trimmed[..colon].ToLowerInvariant();
        return scheme is "http" or "https" or "mailto" or "tel";
    }
}
