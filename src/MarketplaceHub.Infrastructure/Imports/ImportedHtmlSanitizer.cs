using AngleSharp.Dom;
using Ganss.Xss;

namespace MarketplaceHub.Infrastructure.Imports;

/// <summary>
/// Sanitizes HTML that enters the catalog through spreadsheet/file imports.
/// Keep this allowlist aligned with the browser rich-text renderer.
/// </summary>
public static class ImportedHtmlSanitizer
{
    private static readonly string[] AllowedTags =
    [
        "a", "b", "blockquote", "br", "code", "div", "em", "h1", "h2", "h3", "h4", "h5", "h6",
        "i", "img", "li", "ol", "p", "pre", "s", "strong", "u", "ul"
    ];

    private static readonly string[] AllowedAttributes =
    [
        "alt", "height", "href", "rel", "src", "target", "title", "width"
    ];

    public static string Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var sanitizer = new HtmlSanitizer
        {
            AllowDataAttributes = false,
            AllowCssCustomProperties = false,
            KeepChildNodes = true
        };
        sanitizer.AllowedTags.Clear();
        sanitizer.AllowedAttributes.Clear();
        sanitizer.AllowedCssProperties.Clear();
        sanitizer.AllowedAtRules.Clear();
        sanitizer.AllowedClasses.Clear();
        sanitizer.AllowedSchemes.Clear();

        foreach (var tag in AllowedTags) sanitizer.AllowedTags.Add(tag);
        foreach (var attribute in AllowedAttributes) sanitizer.AllowedAttributes.Add(attribute);
        foreach (var scheme in new[] { "http", "https", "mailto", "tel" }) sanitizer.AllowedSchemes.Add(scheme);

        // A table is not kept, only its text: its cells stay apart ("Göğüs 96", not "Göğüs96") and each row keeps its own line.
        sanitizer.RemovingTag += (_, removing) => SeparateTableText(removing.Tag);

        return sanitizer.Sanitize(value);
    }

    // Called before the element is replaced by its children.
    private static void SeparateTableText(IElement element)
    {
        if (element.Owner is not { } document) return;
        switch (element.LocalName)
        {
            case "td" or "th" when element.NextElementSibling?.LocalName is "td" or "th":
                element.AppendChild(document.CreateTextNode(" "));
                break;
            case "tr" or "caption" when AfterRow(element)?.LocalName is "tr" or "thead" or "tbody" or "tfoot":
                element.AppendChild(document.CreateElement("br"));
                break;
            case "table":
                if (IsText(element.PreviousSibling)) element.InsertBefore(document.CreateElement("br"), element.FirstChild);
                if (IsText(element.NextSibling)) element.AppendChild(document.CreateElement("br"));
                break;
        }
    }

    // What follows a row: the next one of its section, else the table's next section.
    private static IElement? AfterRow(IElement row) => row.NextElementSibling
        ?? (row.ParentElement is { LocalName: "thead" or "tbody" or "tfoot" } section ? section.NextElementSibling : null);

    private static bool IsText(INode? node) => node is IText text && !string.IsNullOrWhiteSpace(text.Data);
}
