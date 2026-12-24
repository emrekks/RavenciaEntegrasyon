using System.Text.Json;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

internal static partial class HepsiburadaJsonMapper
{
    public static string ProductImportTrackingId(JsonElement root)
    {
        var data = Unwrap(root);
        var trackingId = First(Text(root, "trackingId", "traceId"), Text(data, "trackingId", "traceId"));
        return !string.IsNullOrWhiteSpace(trackingId) ? trackingId : throw new JsonException("Hepsiburada ürün aktarım yanıtında trackingId yok.");
    }

    public static string InventoryUploadId(JsonElement root)
    {
        var data = Unwrap(root);
        var uploadId = First(Text(root, "inventoryUploadId", "uploadId", "id"), Text(data, "inventoryUploadId", "uploadId", "id"));
        return !string.IsNullOrWhiteSpace(uploadId) ? uploadId : throw new JsonException("Hepsiburada listing yanıtında inventoryUploadId yok.");
    }

    // prefix: the operation id's kind; the shipping-info upload is read back the same way (LISTING_SHIPPING:).
    public static RemoteOperationStatus InventoryUploadStatus(JsonElement root, string uploadId, string prefix = "LISTING_INVENTORY:")
    {
        var data = Unwrap(root);
        var rawStatus = First(Text(root, "status", "uploadStatus", "inventoryStatus"), Text(data, "status", "uploadStatus", "inventoryStatus"));
        if (string.IsNullOrWhiteSpace(rawStatus)) throw new JsonException("Hepsiburada listing yükleme durumu eksik.");
        var normalized = rawStatus.Trim().Replace(' ', '_').Replace('-', '_').ToUpperInvariant();
        var status = normalized switch
        {
            // C4: the listing API answers Ready (queued), InProgress and Done (applied; per-SKU errors[] below).
            "PROCESSING" or "IN_PROGRESS" or "INPROGRESS" or "READY" or "PENDING" or "QUEUED" => "IN_PROGRESS",
            "DONE" or "COMPLETED" or "COMPLETE" or "SUCCESS" or "SUCCEEDED" or "FAILED" or "PARTIAL_SUCCESS" or "COMPLETED_WITH_ERRORS" => "COMPLETED",
            _ => throw new JsonException("Hepsiburada listing yükleme durumu tanınmıyor.")
        };
        if (status == "IN_PROGRESS") return new($"{prefix}{uploadId}", status, []);

        var errorItems = Find(data, "errors", "validationErrors", "errorList");
        if (errorItems.ValueKind == JsonValueKind.Undefined) errorItems = Find(root, "errors", "validationErrors", "errorList");
        if (errorItems.ValueKind is not (JsonValueKind.Array or JsonValueKind.Undefined or JsonValueKind.Null))
            throw new JsonException("Hepsiburada listing hata listesi beklenen türde değil.");
        var lines = new List<RemoteOperationLine>();
        if (errorItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in errorItems.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new JsonException("Hepsiburada listing hata satırı nesne değil.");
                var merchantSku = Text(item, "merchantSku", "MerchantSku", "sellerSku", "SellerSku");
                var hbSku = Text(item, "hepsiburadaSku", "HepsiburadaSku", "hbSku", "HBSKU");
                var externalKey = First(merchantSku, hbSku);
                if (string.IsNullOrWhiteSpace(externalKey))
                    throw new JsonException("Hepsiburada listing hata satırında merchantSku veya hbSku yok.");
                var errorCode = Text(item, "errorCode", "code", "message");
                var nestedErrors = Find(item, "errors", "messages");
                if (nestedErrors.ValueKind == JsonValueKind.Array)
                {
                    var firstNested = nestedErrors.EnumerateArray().Select(entry => entry.ValueKind == JsonValueKind.Object
                        ? Text(entry, "string", "message", "error", "code")
                        : entry.ValueKind == JsonValueKind.String ? entry.GetString() : null).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
                    errorCode ??= firstNested;
                }
                if (string.IsNullOrWhiteSpace(errorCode)) errorCode = "REMOTE_VALIDATION_FAILED";
                lines.Add(new(externalKey.Trim(), false, hbSku, errorCode, false, "REJECTED"));
            }
        }
        if (lines.GroupBy(line => line.ExternalKey, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new JsonException("Hepsiburada listing sonuçlarında yinelenen SKU var.");
        // Done lists the refused SKUs alone, so a SKU it leaves out was applied. A failed upload says nothing of the SKUs
        // it leaves out: without any it is refused whole, with some those it leaves out stay unconfirmed. An error state
        // that names no SKU is refused whole as well.
        if (lines.Count == 0 && normalized is "FAILED" or "PARTIAL_SUCCESS" or "COMPLETED_WITH_ERRORS") return new($"{prefix}{uploadId}", "REJECTED", []);
        return new($"{prefix}{uploadId}", status, lines, UnlistedLinesUnconfirmed: normalized == "FAILED");
    }

    public static RemoteOperationStatus ProductImportStatus(JsonElement root, string trackingId)
    {
        var data = Unwrap(root);
        // The documented answer carries importStatus on every line of data, not at the top (live 27 Oct 2026): a line
        // still PROCESSING keeps the whole file in progress; otherwise the lines' common state stands.
        var importStatus = First(Text(root, "importStatus"), data.ValueKind == JsonValueKind.Object ? Text(data, "importStatus", "status") : null)
            ?? LineImportStatus(data.ValueKind == JsonValueKind.Array ? data : Find(data, "items", "products", "productStatuses", "productList", "results"));
        if (string.IsNullOrWhiteSpace(importStatus)) throw new JsonException("Hepsiburada ürün aktarım durumu eksik.");
        var normalizedStatus = importStatus.Trim().ToUpperInvariant();
        var status = normalizedStatus switch
        {
            "PROCESSING" or "IN_PROGRESS" or "PENDING" => "IN_PROGRESS",
            "SUCCESS" or "COMPLETED" or "DONE" or "FAILED" or "PARTIAL_SUCCESS" => "COMPLETED",
            _ => throw new JsonException("Hepsiburada ürün aktarım durumu tanınmıyor.")
        };

        var items = Find(data, "items", "products", "productStatuses", "productList", "results");
        if (items.ValueKind == JsonValueKind.Undefined) items = data.ValueKind == JsonValueKind.Array ? data : Find(root, "items", "products", "productStatuses", "productList", "results");
        var lines = new List<RemoteOperationLine>();
        if (items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var merchantSku = Text(item, "merchantSku", "MerchantSku", "sellerSku", "SellerSku");
                var productStatus = Text(item, "productStatus", "status", "Status");
                if (string.IsNullOrWhiteSpace(merchantSku)) throw new JsonException("Hepsiburada ürün aktarım satırında merchantSku yok.");
                if (string.IsNullOrWhiteSpace(productStatus))
                {
                    // A line without a product status is read by its own importStatus (ImportStatusDTO: PROCESSING, SUCCESS,
                    // FAILED; offline doc hepsiburada-api-son.md :612, :2084): still PROCESSING has no answer yet (waits),
                    // FAILED is the line's import refused, with importMessages/validationResults as the reason (live 1 Dec
                    // 2026: two RYP003T colour sends). SUCCESS or no importStatus without a product status is undocumented:
                    // unknown, as before.
                    var lineImport = Text(item, "importStatus")?.Trim().ToUpperInvariant();
                    if (lineImport is "PROCESSING" or "IN_PROGRESS" or "PENDING")
                    {
                        lines.Add(new(merchantSku.Trim(), false, Text(item, "hbSku", "HBSku"), null, true, "PROCESSING"));
                        continue;
                    }
                    if (lineImport == "FAILED")
                    {
                        var reasons = ProductImportReasons(item);
                        lines.Add(new(merchantSku.Trim(), false, Text(item, "hbSku", "HBSku"), reasons.FirstOrDefault() ?? "PRODUCT_IMPORT_FAILED", false, "IMPORT_FAILED", reasons.Count > 0 ? reasons : null));
                        continue;
                    }
                    throw new JsonException($"Hepsiburada ürün aktarım satırında productStatus yok (importStatus: {(string.IsNullOrWhiteSpace(lineImport) ? "yok" : lineImport)}).");
                }
                var normalizedProductStatus = NormalizeProductStatus(productStatus);
                var succeeded = normalizedProductStatus is "SUCCESS" or "ACCEPTED" or "APPROVED" or "APPROVAL_PENDING" or "WAITING_APPROVAL" or "IN_REVIEW" or "PRODUCT_CREATED"
                    or "WAITING" or "INCELENECEK" or "GOREV_ACILMIS" or "KATALOG_SURECINDE" or "MATCHED" or "ESLESEN" or "PRE_MATCHED" or "MATCHED_WITH_STAGED" or "ON_KATALOG_ESLESEN" or "CREATED" or "SATISA_HAZIR" or "SALE_READY";
                var rejected = normalizedProductStatus is "MISSING_INFO" or "URUN_BILGILERI_EKSIK" or "REJECTED" or "FAILED" or "INVALID";
                // A status the panel does not know is no answer for that line (asked again, then the approval check follows it);
                // the file's other lines keep theirs.
                if (!succeeded && !rejected) { lines.Add(new(merchantSku.Trim(), false, Text(item, "hbSku", "HBSku"), null, true, normalizedProductStatus)); continue; }
                var errorCode = succeeded ? null : ProductImportErrorCode(item);
                lines.Add(new(merchantSku.Trim(), succeeded, Text(item, "hbSku", "HBSku"), errorCode, false, normalizedProductStatus, HepsiburadaWaitingLine.Reasons(item, productStatus, normalizedProductStatus), ApprovedUpdateFields(item)));
            }
        }
        else if (items.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new JsonException("Hepsiburada ürün aktarım satır listesi beklenen türde değil.");

        if (status == "COMPLETED" && lines.Count > 0 && lines.GroupBy(x => x.ExternalKey, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new JsonException("Hepsiburada ürün aktarım yanıtında merchantSku yineleniyor.");
        return new(trackingId, status, lines);
    }

    // Hepsiburada's product update (ticket-api) result, GET /ticket-api/api/integrator/status/{trackingId}: a page whose
    // data[] are groups {merchantId, items[]}, each item {hbSku, message, productStatus COMPLETED | UNCOMPLETED,
    // updateResults[] {fieldName, fieldResult APPROVED | REJECTED | IN_PROGRESS | PARTIAL_APPROVED, rejectReason,
    // attributes[]}} (offline doc hepsiburada-api-son.md :2912 getTicketProductsStatusByTrackingId, schemas
    // PageResponseIntegratorImportStatusDto / IntegratorImportStatusDto / IntegratorImportStatusItemDto :3148-3300). The
    // item names its product by hbSku only; the job matches it to the variant through the HB code link. It is not the
    // product import answer (flat ImportStatusDTO lines with merchantSku), which this endpoint was read with until 1 Dec
    // 2026 (live: all 7 RYP003T update jobs, "satır alanları: merchantId,items").
    // Per item: a REJECTED field refuses the variant's update (its rejectReason the reason, approved fields still named);
    // a field IN_PROGRESS or the item UNCOMPLETED is the update in Hepsiburada's review (accepted for the job, followed
    // by the approval check); COMPLETED with every field APPROVED or PARTIAL_APPROVED is applied. Anything else
    // (no hbSku, another productStatus, COMPLETED without field results, an unknown fieldResult) is undocumented and
    // read as a contract error (manual review), never guessed. No group yet (an empty data list) is no answer yet.
    public static RemoteOperationStatus ProductUpdateStatus(JsonElement root, string trackingId)
    {
        var data = root.ValueKind == JsonValueKind.Object ? Find(root, "data") : default;
        if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Hepsiburada ürün güncelleme durumunda data listesi yok.");
        if (data.GetArrayLength() == 0) return new(trackingId, "IN_PROGRESS", []);
        var lines = new List<RemoteOperationLine>();
        foreach (var group in data.EnumerateArray())
        {
            var items = group.ValueKind == JsonValueKind.Object ? Find(group, "items") : default;
            if (items.ValueKind != JsonValueKind.Array) throw new JsonException("Hepsiburada ürün güncelleme grubunda items listesi yok.");
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new JsonException("Hepsiburada ürün güncelleme satırı nesne değil.");
                var hbSku = Text(item, "hbSku", "HbSku", "hepsiburadaSku");
                if (string.IsNullOrWhiteSpace(hbSku)) throw new JsonException("Hepsiburada ürün güncelleme satırında hbSku yok.");
                var productStatus = Text(item, "productStatus")?.Trim().ToUpperInvariant();
                if (productStatus is not ("COMPLETED" or "UNCOMPLETED"))
                    throw new JsonException($"Hepsiburada ürün güncelleme satırında tanınmayan productStatus: {(string.IsNullOrWhiteSpace(productStatus) ? "yok" : productStatus)}.");
                var results = Find(item, "updateResults");
                var fields = results.ValueKind == JsonValueKind.Array
                    ? results.EnumerateArray().Where(IsInformativeEntry).SelectMany(UpdateFieldResults).ToList()
                    : [];
                if (fields.FirstOrDefault(field => field.Result is not ("APPROVED" or "REJECTED" or "IN_PROGRESS" or "PARTIAL_APPROVED")) is { Element.ValueKind: JsonValueKind.Object } unknown)
                    throw new JsonException($"Hepsiburada ürün güncelleme satırında tanınmayan alan sonucu var ({UpdateResultShape(unknown.Element)}).");
                var reasons = fields.Where(field => field.Result == "REJECTED")
                    .SelectMany(field => new[] { string.IsNullOrWhiteSpace(field.Reason) ? null : $"{field.Field}: {field.Reason.Trim()}" }.Concat(AttributeRejections(field.Element)))
                    .Where(reason => !string.IsNullOrWhiteSpace(reason)).Select(reason => reason!).Distinct(StringComparer.Ordinal).ToList();
                var approved = ApprovedUpdateFields(item);
                if (fields.Any(field => field.Result == "REJECTED"))
                {
                    if (reasons.Count == 0 && Text(item, "message") is { } message && !string.IsNullOrWhiteSpace(message)) reasons.Add(message.Trim());
                    // A refused field Hepsiburada gave no reason for is still named, so the owner sees which field it was.
                    if (reasons.Count == 0) reasons.AddRange(fields.Where(field => field.Result == "REJECTED").Select(field => $"{field.Field ?? "ALAN"}: Hepsiburada reddetti, gerekçe yazmadı").Distinct(StringComparer.Ordinal));
                    lines.Add(new(hbSku.Trim(), false, hbSku.Trim(), reasons.FirstOrDefault() ?? "HEPSIBURADA_UPDATE_REJECTED", false, "UPDATE_REJECTED", reasons.Count > 0 ? reasons : null, approved,
                        UpdateResultCodes(productStatus, fields.Select(field => (field.Field, field.Result)))));
                    continue;
                }
                if (productStatus == "UNCOMPLETED" || fields.Any(field => field.Result == "IN_PROGRESS"))
                {
                    lines.Add(new(hbSku.Trim(), true, hbSku.Trim(), null, false, "UPDATE_IN_REVIEW", ApprovedFields: approved));
                    continue;
                }
                if (fields.Count == 0) throw new JsonException("Hepsiburada ürün güncelleme satırı COMPLETED ama alan sonucu yok.");
                // PARTIAL_APPROVED is not documented further: such a field is taken as partly applied, so the line is not a
                // full approval (only APPROVED fields count as known values, ApprovedUpdateFields).
                lines.Add(new(hbSku.Trim(), true, hbSku.Trim(), null, false, fields.Any(field => field.Result == "PARTIAL_APPROVED") ? "UPDATE_PARTIALLY_APPROVED" : "UPDATE_APPROVED", ApprovedFields: approved));
            }
        }
        if (lines.GroupBy(line => line.ExternalKey, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new JsonException("Hepsiburada ürün güncelleme durumunda hbSku yineleniyor.");
        return new(trackingId, "COMPLETED", lines);
    }

    // One updateResults entry read per field. An entry with its own fieldResult is that field. An entry without one (live
    // 1 Dec 2026: Lacivert and Taş Rengi, every value met documented, one entry carrying none) is read by its attributes[],
    // each a field result of its own (IntegratorUpdateResultAttributeDto: fieldResult, rejectReason, displayName): no
    // result is made up for the entry. An entry with neither stays unknown (its keys go into the error).
    private static IEnumerable<(string? Field, string? Result, string? Reason, JsonElement Element)> UpdateFieldResults(JsonElement entry)
    {
        var field = Text(entry, "fieldName")?.Trim().ToUpperInvariant();
        var result = Text(entry, "fieldResult")?.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(result)) { yield return (field, result, FieldRejectReason(entry), entry); yield break; }
        var attributes = Find(entry, "attributes");
        var read = attributes.ValueKind == JsonValueKind.Array
            ? attributes.EnumerateArray().Where(attribute => attribute.ValueKind == JsonValueKind.Object && !string.IsNullOrWhiteSpace(Text(attribute, "fieldResult"))).ToList()
            : [];
        if (read.Count == 0) { yield return (field, result, FieldRejectReason(entry), entry); yield break; }
        foreach (var attribute in read)
            yield return ($"{field ?? "ATTRIBUTE"} {Text(attribute, "displayName") ?? Text(attribute, "attributeId") ?? ""}".Trim(), Text(attribute, "fieldResult")!.Trim().ToUpperInvariant(), FieldRejectReason(attribute), attribute);
    }

    // A refused line's raw answer as codes (13 Dec 2026: three SLR007 picture updates were answered MEDIA REJECTED at the
    // first poll, yet the pictures went up on Hepsiburada; the docs do not say which statuses are final): the product
    // status and each field's result, "productStatus=COMPLETED; MEDIA=REJECTED, NAME=APPROVED". Field and attribute names
    // only (letters, digits, underscores), never a value or a reason text.
    internal static string UpdateResultCodes(string productStatus, IEnumerable<(string? Field, string? Result)> fields)
    {
        static string Code(string? value, string fallback) => FieldCode(value) is { Length: > 0 } text ? text : fallback;
        // Every refused field is named, first; the others follow up to twelve entries in all, so a cut never hides a refusal.
        var coded = fields.Select(field => $"{Code(field.Field, "ALAN")}={Code(field.Result, "YOK")}").Distinct(StringComparer.Ordinal).ToList();
        var refused = coded.Where(part => part.EndsWith("=REJECTED", StringComparison.Ordinal)).ToList();
        var parts = refused.Concat(coded.Except(refused).Take(Math.Max(0, 12 - refused.Count))).ToList();
        return $"productStatus={Code(productStatus, "YOK")}{(parts.Count > 0 ? "; " + string.Join(", ", parts) : "")}";
    }

    // A field name or result as a code: upper case, letters and digits, anything else an underscore; at most 40 characters.
    internal static string FieldCode(string? value) =>
        new string((value ?? "").Trim().ToUpperInvariant().Take(40).Select(character => char.IsLetterOrDigit(character) ? character : '_').ToArray()).Trim('_');

    // The field names a line's codes (UpdateResultCodes) name with the result asked for ("REJECTED").
    internal static IReadOnlyList<string> FieldsWithResult(string? codes, string result)
    {
        var at = codes?.IndexOf("; ", StringComparison.Ordinal) ?? -1;
        return at < 0 ? [] : [.. codes![(at + 2)..].Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(part => part.Split('='))
            .Where(pair => pair.Length == 2 && pair[1] == result).Select(pair => pair[0]).Distinct(StringComparer.Ordinal)];
    }

    // An updateResults entry that says something: a JSON null or an object without any key (live 1 Dec 2026, 19:09 UTC:
    // Lacivert and Taş Rengi, one "{}" beside real APPROVED/REJECTED entries) carries nothing and is set aside; the schema
    // (IntegratorUpdateResultsDto) documents no such entry. An entry with keys but no readable result stays an error.
    private static bool IsInformativeEntry(JsonElement entry) => entry.ValueKind == JsonValueKind.Object && entry.EnumerateObject().Any();

    internal static int EmptyUpdateEntries(JsonElement item)
    {
        var results = Find(item, "updateResults");
        return results.ValueKind == JsonValueKind.Array ? results.EnumerateArray().Count(entry => !IsInformativeEntry(entry)) : 0;
    }

    // Hepsiburada's reason for a refused field (or attribute): rejectReason, else a message, else the first rejectReasons
    // text; null when it gave none.
    private static string? FieldRejectReason(JsonElement entry)
    {
        if (Text(entry, "rejectReason", "message") is { } reason && !string.IsNullOrWhiteSpace(reason)) return reason.Trim();
        var list = Find(entry, "rejectReasons", "rejectReasonsMessages");
        return list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray()
                .Select(value => value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Object
                    ? Text(value, "message", "reason") : null)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim()
            : null;
    }

    // An unreadable updateResults entry for the job's error: its keys (an empty one marked) and its raw field and result.
    private static string UpdateResultShape(JsonElement entry)
    {
        static string Safe(string? value) => new((value ?? "").Trim().Take(40).Select(character => char.IsLetterOrDigit(character) || character is '_' or '-' or ' ' ? character : '?').ToArray());
        var keys = string.Join(",", entry.EnumerateObject().Take(12).Select(property => Safe(property.Name)
            + (property.Value.ValueKind is JsonValueKind.Null || property.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(property.Value.GetString()) ? "(boş)" : "")));
        var name = Safe(Text(entry, "fieldName"));
        var raw = Safe(Text(entry, "fieldResult"));
        return $"alan kayıt anahtarları: {keys}; fieldName={(name.Length > 0 ? name : "yok")}; fieldResult={(raw.Length > 0 ? raw : "yok")}";
    }

    private static IEnumerable<string?> AttributeRejections(JsonElement result)
    {
        var attributes = Find(result, "attributes");
        if (attributes.ValueKind != JsonValueKind.Array) yield break;
        foreach (var attribute in attributes.EnumerateArray().Where(attribute => attribute.ValueKind == JsonValueKind.Object))
            if (string.Equals(Text(attribute, "fieldResult")?.Trim(), "REJECTED", StringComparison.OrdinalIgnoreCase) && Text(attribute, "rejectReason") is { } reason && !string.IsNullOrWhiteSpace(reason))
                yield return $"{Text(attribute, "displayName") ?? Text(attribute, "attributeId") ?? "ATTRIBUTE"}: {reason.Trim()}";
    }

    // What an unreadable update answer looks like: the groups' and the first item's field names and the status values met
    // (product data only), so a mismatch is told apart without the answer itself.
    public static string ProductUpdateStatusShape(JsonElement root)
    {
        static string Safe(string? value) => new((value ?? "").Trim().Take(40).Select(character => char.IsLetterOrDigit(character) || character is '_' or '-' or ' ' ? character : '?').ToArray());
        var parts = new List<string> { root.ValueKind == JsonValueKind.Object ? "alanlar: " + string.Join(",", root.EnumerateObject().Select(property => Safe(property.Name)).Take(12)) : "kök: " + root.ValueKind };
        var data = root.ValueKind == JsonValueKind.Object ? Find(root, "data") : default;
        if (data.ValueKind != JsonValueKind.Array) return string.Join("; ", parts);
        parts.Add($"grup: {data.GetArrayLength()}");
        var items = data.EnumerateArray().Where(group => group.ValueKind == JsonValueKind.Object).Select(group => Find(group, "items"))
            .Where(list => list.ValueKind == JsonValueKind.Array).SelectMany(list => list.EnumerateArray())
            .Where(item => item.ValueKind == JsonValueKind.Object).ToList();
        parts.Add($"ürün satırı: {items.Count}");
        if (items.Sum(EmptyUpdateEntries) is > 0 and var empty) parts.Add($"boş kayıt: {empty}");
        var statuses = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in items.Take(20))
        {
            if (Text(item, "productStatus") is { } status) statuses.Add("ürün=" + Safe(status));
            var results = Find(item, "updateResults");
            if (results.ValueKind == JsonValueKind.Array)
                foreach (var result in results.EnumerateArray().Where(result => result.ValueKind == JsonValueKind.Object))
                    if (Text(result, "fieldResult") is { } fieldResult) statuses.Add("alan=" + Safe(fieldResult));
        }
        if (statuses.Count > 0) parts.Add("durumlar: " + string.Join(",", statuses.Take(8)));
        if (data.GetArrayLength() > 0 && data[0].ValueKind == JsonValueKind.Object)
            parts.Add("grup alanları: " + string.Join(",", data[0].EnumerateObject().Take(10).Select(property => Safe(property.Name))));
        if (items.Count > 0)
            parts.Add("satır alanları: " + string.Join(",", items[0].EnumerateObject().Take(15).Select(property =>
                Safe(property.Name) + (property.Value.ValueKind is JsonValueKind.Null || (property.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(property.Value.GetString())) ? "(boş)" : ""))));
        return string.Join("; ", parts);
    }

    // The fields a product update status line says were approved one by one (offline doc, IntegratorUpdateResultsDto:
    // updateResults[] { fieldName NAME | DESCRIPTION | DESI | …, fieldResult APPROVED | REJECTED | IN_PROGRESS |
    // PARTIAL_APPROVED }). Only APPROVED counts; null when the line carries no updateResults (a create's status, or an
    // answer that names none): nothing is then known to be applied.
    internal static IReadOnlyList<string>? ApprovedUpdateFields(JsonElement item)
    {
        var results = Find(item, "updateResults", "UpdateResults");
        if (results.ValueKind != JsonValueKind.Array) return null;
        return [.. results.EnumerateArray()
            .Where(result => result.ValueKind == JsonValueKind.Object && string.Equals(Text(result, "fieldResult", "FieldResult")?.Trim(), "APPROVED", StringComparison.OrdinalIgnoreCase))
            .Select(result => Text(result, "fieldName", "FieldName")?.Trim().ToUpperInvariant())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.Ordinal)];
    }

    // What an unrecognised import status answer looks like, for the job's error text: its top-level field names, the
    // line count and the status values met (import and product statuses only, product data, no customer data). The
    // answer is not logged anywhere else, so without this a mismatch (live 27 Oct 2026) could not be told apart.
    private static string? LineImportStatus(JsonElement items)
    {
        if (items.ValueKind != JsonValueKind.Array) return null;
        var statuses = items.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.Object ? Text(item, "importStatus") : null)
            .Where(status => !string.IsNullOrWhiteSpace(status))
            .Select(status => status!.Trim().ToUpperInvariant())
            .ToList();
        if (statuses.Count == 0) return null;
        return statuses.FirstOrDefault(status => status is "PROCESSING" or "IN_PROGRESS" or "PENDING") ?? statuses[0];
    }

    public static string ProductImportStatusShape(JsonElement root)
    {
        static string Safe(string? value) => new((value ?? "").Trim().Take(40).Select(character => char.IsLetterOrDigit(character) || character is '_' or '-' or ' ' ? character : '?').ToArray());
        var parts = new List<string>();
        if (root.ValueKind == JsonValueKind.Object)
            parts.Add("alanlar: " + string.Join(",", root.EnumerateObject().Select(property => Safe(property.Name)).Take(12)));
        else parts.Add("kök: " + root.ValueKind);
        var data = Unwrap(root);
        var items = data.ValueKind == JsonValueKind.Array ? data : Find(data, "items", "products", "productStatuses", "productList", "results");
        if (items.ValueKind == JsonValueKind.Array) parts.Add($"satır: {items.GetArrayLength()}");
        // The status values come before the field list: the job keeps 512 characters, and live 1 Dec 2026 the field list
        // used them up before the lines' importStatus could be read. Lines' own importStatus counts too.
        var statuses = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var source in new[] { root, data })
            if (source.ValueKind == JsonValueKind.Object && Text(source, "importStatus", "status") is { } value) statuses.Add("aktarım=" + Safe(value));
        if (items.ValueKind == JsonValueKind.Array)
            foreach (var item in items.EnumerateArray().Take(20).Where(item => item.ValueKind == JsonValueKind.Object))
            {
                if (Text(item, "importStatus") is { } lineImport) statuses.Add("aktarım=" + Safe(lineImport));
                if (Text(item, "productStatus", "status", "Status") is { } value) statuses.Add("ürün=" + Safe(value));
            }
        if (statuses.Count > 0) parts.Add("durumlar: " + string.Join(",", statuses.Take(6)));
        // The first line's field names, a null or empty one marked, so a line that lacks merchantSku or productStatus
        // shows what it carries instead (live 27 Oct 2026: three lines, neither field found).
        if (items.ValueKind == JsonValueKind.Array && items.GetArrayLength() > 0 && items[0].ValueKind == JsonValueKind.Object)
            parts.Add("satır alanları: " + string.Join(",", items[0].EnumerateObject().Take(20).Select(property =>
                Safe(property.Name) + (property.Value.ValueKind is JsonValueKind.Null || (property.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(property.Value.GetString())) ? "(boş)" : ""))));
        return string.Join("; ", parts);
    }

    public static int? ProductImportTotalCount(JsonElement root)
    {
        var data = Unwrap(root);
        return Integer(root, "totalElements", "totalCount", "total") ?? Integer(data, "totalElements", "totalCount", "total");
    }

    // Why a line's import failed, as Hepsiburada wrote it: importMessages[].message (ERROR first), then
    // validationResults[] ("attributeName: message") and taskDetails[].reason (offline doc :606-615).
    internal static IReadOnlyList<string> ProductImportReasons(JsonElement item)
    {
        var reasons = new List<string>();
        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !reasons.Contains(value.Trim(), StringComparer.Ordinal)) reasons.Add(value.Trim());
        }
        var messages = Find(item, "importMessages");
        if (messages.ValueKind == JsonValueKind.Array)
        {
            var entries = messages.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.Object).ToList();
            foreach (var entry in entries.Where(entry => string.Equals(Text(entry, "severity")?.Trim(), "ERROR", StringComparison.OrdinalIgnoreCase))) Add(Text(entry, "message"));
            foreach (var entry in entries) Add(Text(entry, "message"));
        }
        var validations = Find(item, "validationResults");
        if (validations.ValueKind == JsonValueKind.Array)
            foreach (var entry in validations.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.Object))
            {
                var attribute = Text(entry, "attributeName");
                var message = Text(entry, "message");
                Add(string.IsNullOrWhiteSpace(attribute) ? message : string.IsNullOrWhiteSpace(message) ? attribute : $"{attribute}: {message}");
            }
        var tasks = Find(item, "taskDetails");
        if (tasks.ValueKind == JsonValueKind.Array)
            foreach (var entry in tasks.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.Object)) Add(Text(entry, "reason"));
        return reasons;
    }

    private static string ProductImportErrorCode(JsonElement item)
    {
        var errors = Find(item, "validationResults", "errors", "errorMessages", "messages");
        if (errors.ValueKind == JsonValueKind.Array)
        {
            foreach (var error in errors.EnumerateArray())
            {
                var code = Text(error, "code", "errorCode", "field", "message");
                if (!string.IsNullOrWhiteSpace(code)) return code;
            }
        }
        return Text(item, "errorCode", "rejectionCode") ?? "REMOTE_VALIDATION_FAILED";
    }

    private static string NormalizeProductStatus(string value)
    {
        var normalized = value.Trim().ToUpperInvariant()
            .Replace('İ', 'I').Replace('ı', 'I').Replace('Ş', 'S').Replace('ş', 'S')
            .Replace('Ğ', 'G').Replace('ğ', 'G').Replace('Ü', 'U').Replace('ü', 'U')
            .Replace('Ö', 'O').Replace('ö', 'O').Replace('Ç', 'C').Replace('ç', 'C');
        return string.Join('_', normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
