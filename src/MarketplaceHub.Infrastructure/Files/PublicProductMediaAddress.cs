namespace MarketplaceHub.Infrastructure.Files;

// The file types the public picture address (/api/v1/public/product-media/{id}/content) also answers under a typed name
// (.../content.jpg, .../content.png): Hepsiburada gets that name (live 13 Dec 2026: it refused the bare address of an
// uploaded size chart, "3. görsel için verilen linkte geçerli bir görsel yer almalıdır"), every other marketplace keeps
// the bare one. The public endpoint serves only these two types, so a typed address never names anything else.
// Since the same day Hepsiburada gets .../content-1800.jpg instead (MarketplaceJpegName): a JPEG or PNG served as a
// plain sRGB JPEG, long edge at most 1800 px, without metadata (ProductMediaRenditions.RenderMarketplaceJpeg); it refused
// a 2400x3600 JPEG with an ICC profile that it had fetched whole. The typed addresses stay served (stored job payloads).
public static class PublicProductMediaAddress
{
    public static readonly IReadOnlyList<(string Extension, string MimeType)> Types = [("jpg", "image/jpeg"), ("png", "image/png")];
    public const string MarketplaceJpegName = "content-1800.jpg";

    // "jpg" for image/jpeg, "png" for image/png (any case), null for every other type.
    public static string? Extension(string? mimeType)
    {
        foreach (var (extension, type) in Types)
            if (string.Equals(type, mimeType?.Trim(), StringComparison.OrdinalIgnoreCase)) return extension;
        return null;
    }
}
