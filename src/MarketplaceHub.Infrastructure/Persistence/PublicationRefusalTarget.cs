using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a publication refusal is about: the store category's field and, for a value, the panel value. The composers say it beside
// the code and the sentence (ServiceError.FieldErrors, which every relay keeps), so the publish windows show one gap once and open it
// on its own field (live 22 Dec 2026: "Kol Tipi: Standart Kol" was also listed as a required field called "Değer Eşlemesi" and opened
// on Cinsiyet, because the refusal carried neither the field nor its name). What a refusal already says of itself stays.
internal static class PublicationRefusalTarget
{
    /// <summary>The refusal, about this field of the store's category (and this panel value of it).</summary>
    public static ServiceResult<T> On<T>(this ServiceResult<T> refusal, ReferenceItem field, Guid? localValueId = null, string? value = null) =>
        refusal.On(field.ExternalId, field.Name, localValueId, value);

    /// <summary>The refusal, about several fields: every id and name, in one order; each is a gap of its own (PublicationGapCatalog.AllOf).</summary>
    public static ServiceResult<T> On<T>(this ServiceResult<T> refusal, IReadOnlyList<ReferenceItem> fields) => refusal.Error is not { } error ? refusal
        : ServiceResult<T>.Fail(error.Code, error.Message, error.Status, new Dictionary<string, string[]>
        {
            [PublicationRefusalFields.ExternalAttribute] = [.. fields.Select(field => field.ExternalId)],
            [PublicationRefusalFields.AttributeName] = [.. fields.Select(field => field.Name)]
        });

    /// <summary>The refusal, about several panel values, each on its field: a gap a value.</summary>
    public static ServiceResult<T> On<T>(this ServiceResult<T> refusal, IReadOnlyList<PublicationLeftOutValue> values) => refusal.Error is not { } error ? refusal
        : ServiceResult<T>.Fail(error.Code, error.Message, error.Status, new Dictionary<string, string[]>
        {
            [PublicationRefusalFields.ExternalAttribute] = [.. values.Select(value => value.FieldId)],
            [PublicationRefusalFields.AttributeName] = [.. values.Select(value => value.Attribute)],
            [PublicationRefusalFields.LocalValue] = [.. values.Select(value => value.LocalValueId?.ToString() ?? "")],
            [PublicationRefusalFields.ValueName] = [.. values.Select(value => value.Value)]
        });

    // fieldId null: the option or attribute has no field on the store yet; the name is the panel's then.
    public static ServiceResult<T> On<T>(this ServiceResult<T> refusal, string? fieldId, string? name, Guid? localValueId = null, string? value = null)
    {
        if (refusal.Error is not { } error) return refusal;
        var fields = error.FieldErrors is null ? new Dictionary<string, string[]>() : new Dictionary<string, string[]>(error.FieldErrors);
        void Say(string key, string? text)
        {
            if (!string.IsNullOrWhiteSpace(text)) fields.TryAdd(key, [text.Trim()]);
        }
        Say(PublicationRefusalFields.ExternalAttribute, fieldId);
        Say(PublicationRefusalFields.AttributeName, name);
        Say(PublicationRefusalFields.LocalValue, localValueId?.ToString());
        Say(PublicationRefusalFields.ValueName, value);
        return ServiceResult<T>.Fail(error.Code, error.Message, error.Status, fields);
    }
}
