using System.Text.Json;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Settings;

public static class SettingsEndpoints
{
    private const string ShippingLabelKey = "shipping-label";
    private const string ShippingLabelTemplatesKey = "shipping-label-templates";
    private const string AppearanceKey = "appearance";
    private const string ResendReminderKey = "orders-resend-reminder";
    private const string PlatformUpdateChoiceKey = "platform-update-choice";
    private const int MaximumResendReminder = 100_000;
    private const int MaximumJsonCharacters = 262_144;
    private const int MaximumAppearanceColorThemes = 24;
    private const string DefaultAppearanceColorThemeId = "default-dark";
    private const string DefaultAppearanceColorThemeName = "Ravencia — Grafit";
    private static readonly HashSet<string> AppearanceFontFamilies = new(StringComparer.OrdinalIgnoreCase) { "inter", "system", "segoe", "arial" };
    private static readonly HashSet<string> AppearanceFontSizes = new(StringComparer.OrdinalIgnoreCase) { "xs", "sm", "md", "lg", "xl", "xxl" };
    // Sizes saved before the scale was re-centred on the working view ("small" was the default) keep their look.
    private static readonly IReadOnlyDictionary<string, string> FormerAppearanceFontSizes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["compact"] = "sm",
        ["small"] = "md",
        ["normal"] = "lg",
        ["large"] = "xl",
        ["extra-large"] = "xxl",
        ["huge"] = "xxl"
    };

    private static string? CurrentFontSize(string? fontSize) =>
        fontSize is not null && FormerAppearanceFontSizes.TryGetValue(fontSize, out var current) ? current : fontSize;
    private static readonly HashSet<string> AppearanceThemeModes = new(StringComparer.OrdinalIgnoreCase) { "dark" };
    private static readonly IReadOnlyDictionary<string, string> DefaultDarkAppearanceColors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["bg"] = "#101014",
        ["sidebar"] = "#18181f",
        ["surface"] = "#18181f",
        ["surfaceRaised"] = "#202028",
        ["surfaceSoft"] = "#272730",
        ["border"] = "#303039",
        ["borderStrong"] = "#41414d",
        ["ink"] = "#f4f4f7",
        ["muted"] = "#aaaab9",
        ["subtle"] = "#858595",
        ["primary"] = "#8b5cf6",
        ["primaryHover"] = "#7c3aed",
        ["primarySoft"] = "#302443",
        ["accent"] = "#4adea0",
        ["accentSoft"] = "#1c332c",
        ["warning"] = "#f6c16b",
        ["warningSoft"] = "#382f22",
        ["danger"] = "#fb858b",
        ["dangerSoft"] = "#3c252b",
        ["info"] = "#83b4ff"
    };
    // Soft light palette: no pure white, a slightly tinted grey ground so large light areas do not glare.
    private static readonly IReadOnlyDictionary<string, string> DefaultLightAppearanceColors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["bg"] = "#d4d9e2",
        ["sidebar"] = "#dde1e8",
        ["surface"] = "#e5e8ee",
        ["surfaceRaised"] = "#ebeef3",
        ["surfaceSoft"] = "#d9dde6",
        ["border"] = "#bfc6d3",
        ["borderStrong"] = "#96a0b4",
        ["ink"] = "#1b2232",
        ["muted"] = "#4b566c",
        ["subtle"] = "#69758d",
        ["primary"] = "#5b44d2",
        ["primaryHover"] = "#4b36bb",
        ["primarySoft"] = "#d8d2f4",
        ["accent"] = "#0f7864",
        ["accentSoft"] = "#cde4db",
        ["warning"] = "#8a560d",
        ["warningSoft"] = "#eadab5",
        ["danger"] = "#a2344f",
        ["dangerSoft"] = "#eacdd5",
        ["info"] = "#2f5aa8"
    };
    private static readonly string[] AppearanceColorTokens = ["bg", "sidebar", "surface", "surfaceRaised", "surfaceSoft", "border", "borderStrong",
        "ink", "muted", "subtle", "primary", "primaryHover", "primarySoft", "accent", "accentSoft", "warning", "warningSoft", "danger", "dangerSoft",
        "info"];

    public static IEndpointRouteBuilder MapSettingsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/settings").WithGates(ApiGate.SignedIn, ApiGate.Elevated)
            .WithWriteIdempotency(WriteRepeat.Repeatable, "replaces the stored settings document; If-Match refuses a stale repeat");
        api.MapGet("/shipping-label", GetShippingLabelSettingsAsync).Produces<VersionedSettingsView>();
        api.MapPut("/shipping-label", SaveShippingLabelSettingsAsync).Produces<VersionedSettingsView>().IfMatch(required: false);
        api.MapGet("/shipping-label-templates", GetShippingLabelTemplatesAsync).Produces<VersionedSettingsView>();
        api.MapPut("/shipping-label-templates", SaveShippingLabelTemplatesAsync).Produces<VersionedSettingsView>().IfMatch(required: false);
        api.MapGet("/appearance", GetAppearanceSettingsAsync).Produces<VersionedSettingsView>();
        api.MapPut("/appearance", SaveAppearanceSettingsAsync).Produces<VersionedSettingsView>().IfMatch(required: false);
        api.MapGet("/resend-reminder", GetResendReminderAsync).Produces<ResendReminderView>();
        api.MapPut("/resend-reminder", SaveResendReminderAsync).Produces<ResendReminderView>().IfMatch(required: false);
        api.MapGet("/platform-update", GetPlatformUpdateChoiceAsync).Produces<VersionedSettingsView>();
        api.MapPut("/platform-update", SavePlatformUpdateChoiceAsync).RequireGate(ApiGate.Operations).Produces<VersionedSettingsView>().IfMatch(required: false);
        return endpoints;
    }

    // Ürün düzenleme › Platformlarda Güncelle: the fields and stores Hızlı Güncelle sends, per tenant (every device sends
    // the same choice). Read by every signed-in role; written by the roles that send product updates (Operations up).
    private static async Task<IResult> GetPlatformUpdateChoiceAsync(HttpContext http, AppDbContext db)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var setting = await db.TenantSettings.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.Key == PlatformUpdateChoiceKey, http.RequestAborted);
        // A stored value that no longer passes the checks reads as none saved, never as a half choice.
        var settings = ParseObject(setting?.ValueJson) is { } stored && PlatformUpdateChoiceSchema.TryNormalize(stored, out var normalized, out _) ? normalized : null;
        return Versioned(http, setting?.Version ?? 0, new { settings, version = setting?.Version ?? 0 });
    }

    private static async Task<IResult> SavePlatformUpdateChoiceAsync(JsonElement settings, HttpContext http, AppDbContext db, TimeProvider timeProvider)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (settings.GetRawText().Length > PlatformUpdateChoiceSchema.MaximumJsonCharacters) return Problem(http, new("PLATFORM_UPDATE_CHOICE_TOO_LARGE", "Hızlı Güncelle ayarı çok büyük.", 413));
        if (!PlatformUpdateChoiceSchema.TryNormalize(settings, out var normalized, out var error)) return Problem(http, new("PLATFORM_UPDATE_CHOICE_INVALID", error, 400));

        var valueJson = normalized.ToJsonString();
        var setting = await db.TenantSettings.SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.Key == PlatformUpdateChoiceKey, http.RequestAborted);
        if (Precondition(http, setting) is { } precondition) return precondition;
        if (setting is null)
        {
            setting = new TenantSetting { TenantId = tenant.TenantId, Key = PlatformUpdateChoiceKey, ValueJson = valueJson, UpdatedAt = timeProvider.GetUtcNow(), Version = 1 };
            db.TenantSettings.Add(setting);
        }
        else
        {
            setting.ValueJson = valueJson;
            setting.UpdatedAt = timeProvider.GetUtcNow();
            setting.BumpVersion();
        }

        if (await SaveAsync(http, db) is { } conflict) return conflict;
        return Versioned(http, setting.Version, new { settings = normalized, version = setting.Version });
    }

    private static async Task<IResult> GetShippingLabelSettingsAsync(HttpContext http, AppDbContext db)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var setting = await db.TenantSettings.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.Key == ShippingLabelKey, http.RequestAborted);
        var settings = ParseObject(setting?.ValueJson);
        return Versioned(http, setting?.Version ?? 0, new { settings, version = setting?.Version ?? 0 });
    }

    private static async Task<IResult> SaveShippingLabelSettingsAsync(JsonElement settings, HttpContext http, AppDbContext db, TimeProvider timeProvider)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (settings.ValueKind != JsonValueKind.Object) return Problem(http, new("SHIPPING_LABEL_SETTINGS_INVALID", "Kargo etiketi ayarları JSON nesnesi olmalıdır.", 400));
        if (settings.GetRawText().Length > MaximumJsonCharacters) return Problem(http, new("SHIPPING_LABEL_SETTINGS_TOO_LARGE", "Kargo etiketi ayarları çok büyük.", 413));
        var valueJson = ShippingLabelSettingsSchema.Normalize(settings).ToJsonString();

        var setting = await db.TenantSettings.SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.Key == ShippingLabelKey, http.RequestAborted);
        if (Precondition(http, setting) is { } precondition) return precondition;
        if (setting is null)
        {
            setting = new TenantSetting { TenantId = tenant.TenantId, Key = ShippingLabelKey, ValueJson = valueJson, UpdatedAt = timeProvider.GetUtcNow(), Version = 1 };
            db.TenantSettings.Add(setting);
        }
        else
        {
            setting.ValueJson = valueJson;
            setting.UpdatedAt = timeProvider.GetUtcNow();
            setting.BumpVersion();
        }

        if (await SaveAsync(http, db) is { } conflict) return conflict;
        return Versioned(http, setting.Version, new { settings = ParseObject(valueJson), version = setting.Version });
    }

    // Kargo etiketi şablonları: one list per tenant, so every device of the account shows the same templates (owner,
    // 26 Nov 2026). Read like the label settings; a stored list is written only over the version read (If-Match).
    private static async Task<IResult> GetShippingLabelTemplatesAsync(HttpContext http, AppDbContext db)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var setting = await db.TenantSettings.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.Key == ShippingLabelTemplatesKey, http.RequestAborted);
        // A stored value that no longer passes the checks reads as none saved; the next save replaces it.
        var settings = ParseObject(setting?.ValueJson) is { } stored && ShippingLabelTemplatesSchema.TryNormalize(stored, out var normalized, out _) ? normalized : null;
        return Versioned(http, setting?.Version ?? 0, new { settings, version = setting?.Version ?? 0 });
    }

    private static async Task<IResult> SaveShippingLabelTemplatesAsync(JsonElement settings, HttpContext http, AppDbContext db, TimeProvider timeProvider)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (settings.GetRawText().Length > ShippingLabelTemplatesSchema.MaximumJsonCharacters) return Problem(http, new("SHIPPING_LABEL_TEMPLATES_TOO_LARGE", "Etiket şablonları çok büyük.", 413));
        if (!ShippingLabelTemplatesSchema.TryNormalize(settings, out var normalized, out var error)) return Problem(http, new("SHIPPING_LABEL_TEMPLATES_INVALID", error, 400));

        var valueJson = normalized.ToJsonString();
        var setting = await db.TenantSettings.SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.Key == ShippingLabelTemplatesKey, http.RequestAborted);
        if (Precondition(http, setting) is { } precondition) return precondition;
        if (setting is null)
        {
            setting = new TenantSetting { TenantId = tenant.TenantId, Key = ShippingLabelTemplatesKey, ValueJson = valueJson, UpdatedAt = timeProvider.GetUtcNow(), Version = 1 };
            db.TenantSettings.Add(setting);
        }
        else
        {
            setting.ValueJson = valueJson;
            setting.UpdatedAt = timeProvider.GetUtcNow();
            setting.BumpVersion();
        }

        if (await SaveAsync(http, db) is { } conflict) return conflict;
        return Versioned(http, setting.Version, new { settings = normalized, version = setting.Version });
    }

    private static async Task<IResult> GetAppearanceSettingsAsync(HttpContext http, AppDbContext db)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var setting = await db.TenantSettings.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.Key == AppearanceKey, http.RequestAborted);
        var settings = NormalizeAppearance(ParseObject(setting?.ValueJson));
        return Versioned(http, setting?.Version ?? 0, new { settings, version = setting?.Version ?? 0 });
    }

    private static async Task<IResult> SaveAppearanceSettingsAsync(JsonElement settings, HttpContext http, AppDbContext db, TimeProvider timeProvider)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (settings.ValueKind != JsonValueKind.Object) return Problem(http, new("APPEARANCE_SETTINGS_INVALID", "Görünüm ayarları JSON nesnesi olmalıdır.", 400));
        if (!TryNormalizeAppearance(settings, out var normalized)) return Problem(http, new("APPEARANCE_SETTINGS_INVALID", "Geçerli bir font tipi, yazı boyutu ve tema seçin.", 400));

        var valueJson = JsonSerializer.Serialize(normalized);
        var setting = await db.TenantSettings.SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.Key == AppearanceKey, http.RequestAborted);
        if (Precondition(http, setting) is { } precondition) return precondition;
        if (setting is null)
        {
            setting = new TenantSetting { TenantId = tenant.TenantId, Key = AppearanceKey, ValueJson = valueJson, UpdatedAt = timeProvider.GetUtcNow(), Version = 1 };
            db.TenantSettings.Add(setting);
        }
        else
        {
            setting.ValueJson = valueJson;
            setting.UpdatedAt = timeProvider.GetUtcNow();
            setting.BumpVersion();
        }

        if (await SaveAsync(http, db) is { } conflict) return conflict;
        return Versioned(http, setting.Version, new { settings = normalized, version = setting.Version });
    }

    // Siparişler > Yeniden Gönderim: the number the owner typed as a reminder before 23 Nov 2026 (Trendyol never returns
    // resend packages); now only read ("Eski Hatırlatma: N") and cleared.
    private static async Task<IResult> GetResendReminderAsync(HttpContext http, AppDbContext db)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var setting = await db.TenantSettings.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.Key == ResendReminderKey, http.RequestAborted);
        return Versioned(http, setting?.Version ?? 0, new { count = ReadResendReminder(setting?.ValueJson), version = setting?.Version ?? 0 });
    }

    private static async Task<IResult> SaveResendReminderAsync(JsonElement body, HttpContext http, AppDbContext db, TimeProvider timeProvider)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("count", out var countElement) || countElement.ValueKind != JsonValueKind.Number
            || !countElement.TryGetInt32(out var count) || count < 0 || count > MaximumResendReminder)
            return Problem(http, new("RESEND_REMINDER_INVALID", $"Yeniden gönderim sayısı 0 ile {MaximumResendReminder} arasında bir tam sayı olmalıdır.", 400));

        var valueJson = JsonSerializer.Serialize(new { count });
        var setting = await db.TenantSettings.SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.Key == ResendReminderKey, http.RequestAborted);
        if (Precondition(http, setting) is { } precondition) return precondition;
        // Owner, 23 Nov 2026: the gear keeps records (Platform + Sipariş No, /manual-resends) instead of a number. A count
        // saved before stays as "Eski Hatırlatma: N" until the owner clears it; it is never raised again.
        if (count > ReadResendReminder(setting?.ValueJson))
            return Problem(http, new("RESEND_REMINDER_RECORDS_ONLY", "Yeniden gönderimler artık Platform ve Sipariş No ile kayıt olarak eklenir; eski hatırlatma yalnız temizlenebilir.", 409));
        if (setting is null)
        {
            setting = new TenantSetting { TenantId = tenant.TenantId, Key = ResendReminderKey, ValueJson = valueJson, UpdatedAt = timeProvider.GetUtcNow(), Version = 1 };
            db.TenantSettings.Add(setting);
        }
        else
        {
            setting.ValueJson = valueJson;
            setting.UpdatedAt = timeProvider.GetUtcNow();
            setting.BumpVersion();
        }

        if (await SaveAsync(http, db) is { } conflict) return conflict;
        return Versioned(http, setting.Version, new { count, version = setting.Version });
    }

    private static int ReadResendReminder(string? valueJson) =>
        ParseObject(valueJson) is { } value && value.TryGetProperty("count", out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var count) && count > 0
            ? Math.Min(count, MaximumResendReminder)
            : 0;

    private static object NormalizeAppearance(JsonElement? value)
    {
        var fontFamily = value is { ValueKind: JsonValueKind.Object } ? ReadString(value.Value, "fontFamily") : null;
        var fontSize = CurrentFontSize(value is { ValueKind: JsonValueKind.Object } ? ReadString(value.Value, "fontSize") : null);
        var themeMode = value is { ValueKind: JsonValueKind.Object } ? ReadString(value.Value, "themeMode") : null;
        var colors = NormalizeAppearanceColors(value);
        var colorThemes = NormalizeAppearanceColorThemes(value);
        return new
        {
            fontFamily = AppearanceFontFamilies.Contains(fontFamily ?? string.Empty) ? fontFamily!.ToLowerInvariant() : "inter",
            fontSize = AppearanceFontSizes.Contains(fontSize ?? string.Empty) ? fontSize!.ToLowerInvariant() : "md",
            themeMode = "dark",
            colors,
            colorThemes
        };
    }

    private static bool TryNormalizeAppearance(JsonElement value, out object normalized)
    {
        var fontFamily = ReadString(value, "fontFamily");
        var fontSize = CurrentFontSize(ReadString(value, "fontSize"));
        var themeMode = ReadString(value, "themeMode") ?? "dark";
        if (fontFamily is null || fontSize is null || !AppearanceFontFamilies.Contains(fontFamily) || !AppearanceFontSizes.Contains(fontSize) || !AppearanceThemeModes.Contains(themeMode))
        {
            normalized = new { };
            return false;
        }

        if (!TryNormalizeAppearanceColors(value, out var colors))
        {
            normalized = new { };
            return false;
        }

        normalized = new { fontFamily = fontFamily.ToLowerInvariant(), fontSize = fontSize.ToLowerInvariant(), themeMode = "dark", colors, colorThemes = NormalizeAppearanceColorThemes(value) };
        return true;
    }

    private static List<object> NormalizeAppearanceColorThemes(JsonElement? value)
    {
        var themes = new List<object>
        {
            new { id = DefaultAppearanceColorThemeId, name = DefaultAppearanceColorThemeName, builtIn = true, palette = DefaultDarkAppearanceColors }
        };
        if (value is not { ValueKind: JsonValueKind.Object } || !value.Value.TryGetProperty("colorThemes", out var themesElement) || themesElement.ValueKind != JsonValueKind.Array)
        {
            return themes;
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DefaultAppearanceColorThemeId };
        foreach (var item in themesElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = ReadString(item, "id");
            var name = ReadString(item, "name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;
            id = id.Trim();
            name = name.Trim();
            if (id.Length > 80 || name.Length > 60 || !ids.Add(id)) continue;

            var palette = item.TryGetProperty("palette", out var paletteElement) && paletteElement.ValueKind == JsonValueKind.Object
                ? NormalizeAppearancePaletteObject(paletteElement, DefaultDarkAppearanceColors)
                : DefaultDarkAppearanceColors.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            themes.Add(new { id, name, builtIn = false, palette });
            if (themes.Count >= MaximumAppearanceColorThemes) break;
        }

        return themes;
    }

    private static object NormalizeAppearanceColors(JsonElement? value)
    {
        var colors = value is { ValueKind: JsonValueKind.Object } && value.Value.TryGetProperty("colors", out var property) && property.ValueKind == JsonValueKind.Object ? property : (JsonElement?)null;
        var dark = NormalizeAppearancePalette(colors, "dark", DefaultDarkAppearanceColors);
        var light = NormalizeAppearancePalette(colors, "light", DefaultLightAppearanceColors);
        return new { dark, light };
    }

    private static Dictionary<string, string> NormalizeAppearancePalette(JsonElement? colors, string theme, IReadOnlyDictionary<string, string> defaults)
    {
        var palette = colors is { ValueKind: JsonValueKind.Object } && colors.Value.TryGetProperty(theme, out var property) && property.ValueKind == JsonValueKind.Object ? property : (JsonElement?)null;
        return NormalizeAppearancePaletteObject(palette, defaults);
    }

    private static Dictionary<string, string> NormalizeAppearancePaletteObject(JsonElement? palette, IReadOnlyDictionary<string, string> defaults)
    {
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in AppearanceColorTokens)
        {
            var candidate = palette is { ValueKind: JsonValueKind.Object } ? ReadString(palette.Value, token) : null;
            normalized[token] = candidate is not null && IsHexColor(candidate) ? candidate.ToLowerInvariant() : defaults[token];
        }
        return normalized;
    }

    private static bool TryNormalizeAppearanceColors(JsonElement value, out object colors)
    {
        if (!value.TryGetProperty("colors", out var colorsElement))
        {
            colors = NormalizeAppearanceColors(null);
            return true;
        }

        if (colorsElement.ValueKind != JsonValueKind.Object
            || !TryNormalizeAppearancePalette(colorsElement, "dark", DefaultDarkAppearanceColors, out var dark)
            || !TryNormalizeAppearancePalette(colorsElement, "light", DefaultLightAppearanceColors, out var light))
        {
            colors = new { };
            return false;
        }

        colors = new { dark, light };
        return true;
    }

    private static bool TryNormalizeAppearancePalette(JsonElement colors, string theme, IReadOnlyDictionary<string, string> defaults, out Dictionary<string, string> normalized)
    {
        normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        var palette = colors.TryGetProperty(theme, out var property) && property.ValueKind == JsonValueKind.Object ? property : (JsonElement?)null;
        foreach (var token in AppearanceColorTokens)
        {
            var candidate = palette is { ValueKind: JsonValueKind.Object } ? ReadString(palette.Value, token) : null;
            if (candidate is not null && !IsHexColor(candidate)) return false;
            normalized[token] = candidate?.ToLowerInvariant() ?? defaults[token];
        }
        return true;
    }

    private static bool IsHexColor(string value)
    {
        return value.Length == 7 && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);
    }

    private static string? ReadString(JsonElement value, string propertyName)
    {
        return value.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()?.Trim()
            : null;
    }

    private static JsonElement? ParseObject(string? valueJson)
    {
        if (string.IsNullOrWhiteSpace(valueJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(valueJson);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }


    // Settings answer with the strong ETag "v{version}". A save that sends If-Match is refused with 412
    // when the setting changed meanwhile (or does not exist yet). D9: a save without it writes only the first
    // version; a stored setting needs If-Match (428), so a page that read an older version cannot write over it.
    internal static IResult? Precondition(HttpContext http, TenantSetting? setting)
    {
        var value = http.Request.Headers.IfMatch.ToString();
        if (string.IsNullOrWhiteSpace(value)) return setting is { Version: > 0 } ? PreconditionRequired(http) : null;
        if (value.Length < 4 || !value.StartsWith("\"v", StringComparison.Ordinal) || !value.EndsWith('"') || !long.TryParse(value[2..^1], out var expected) || expected <= 0)
            return Problem(http, new("INVALID_ETAG", "If-Match güçlü ETag biçiminde olmalıdır: \"v{version}\".", 400));
        return setting is not null && setting.Version == expected
            ? null
            : Problem(http, new("PRECONDITION_FAILED", "Ayarlar başka bir oturumda değişti; sayfayı yenileyip yeniden deneyin.", 412));
    }

    internal static IResult PreconditionRequired(HttpContext http) =>
        Problem(http, new("PRECONDITION_REQUIRED", "Ayarlar kayıtlı sürümü belirtilmeden değiştirilemez (If-Match gerekli); sayfayı yenileyip yeniden kaydedin.", 428));

    // Two first saves of the same setting at once both insert (the second hits the primary key), and two
    // updates of one version both pass the If-Match check (the second hits the version token): the loser is
    // answered like a stale If-Match instead of a 500.
    private static async Task<IResult?> SaveAsync(HttpContext http, AppDbContext db)
    {
        try
        {
            await db.SaveChangesAsync(http.RequestAborted);
            return null;
        }
        catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException || IsUniqueViolation(exception))
        {
            // The refused row must not be saved again with the idempotency record.
            foreach (var entry in db.ChangeTracker.Entries<TenantSetting>().ToList()) entry.State = EntityState.Detached;
            return Problem(http, new("PRECONDITION_FAILED", "Ayarlar başka bir oturumda değişti; sayfayı yenileyip yeniden deneyin.", 412));
        }
    }

    internal static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation }) return true;
        return false;
    }

    private static IResult Versioned(HttpContext http, long version, object body)
    {
        if (version > 0) http.Response.Headers.ETag = $"\"v{version}\"";
        return Results.Ok(body);
    }
}
