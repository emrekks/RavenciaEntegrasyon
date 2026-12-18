using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Imports;

// The validity days the seller picks for a tariff (Geçerlilik Başlangıcı / Bitişi): Istanbul calendar days, both
// included, read with the file's own clock. Trendyol's week runs from 08:00 to 07:59 ("15 Aralık 08.00-22 Aralık 07.59"):
// the picked From starts at the file's start time and the picked To ends at the file's last minute, so picking the
// file's own days keeps its span (15–22 Aralık is 15 Aralık 08:00 – 22 Aralık 07:59, seven days, not eight). A file
// whose period runs midnight to midnight gives whole days. Every bound is [start, end), kept as UTC instants (Npgsql's
// timestamptz takes offset 0 only). The file's own period text is kept as it is: the Excel of the seller's picks matches
// the file's rows by it and writes it back to Trendyol.
public static class CommissionTariffValidity
{
    public const int MaximumDays = 366;
    private const string Code = "COMMISSION_TARIFF_PERIOD_INVALID";
    private static readonly string[] Months = ["Ocak", "Şubat", "Mart", "Nisan", "Mayıs", "Haziran", "Temmuz", "Ağustos", "Eylül", "Ekim", "Kasım", "Aralık"];

    public static ServiceError? Invalid(DateOnly from, DateOnly to)
    {
        if (from.Year < 2000 || to.Year > 2100) return new(Code, "Geçerlilik tarihleri geçersiz.", 400);
        if (from > to) return new(Code, "Geçerlilik başlangıcı, geçerlilik bitişinden sonra olamaz.", 400);
        if (to.DayNumber - from.DayNumber + 1 > MaximumDays) return new(Code, $"Geçerlilik aralığı en fazla {MaximumDays} gün olabilir.", 400);
        return null;
    }

    // From 00:00 Istanbul to the midnight after To, as UTC instants.
    public static (DateTimeOffset Start, DateTimeOffset End) Bounds(DateOnly from, DateOnly to) => (Midnight(from), Midnight(to.AddDays(1)));

    // From at the clock time `clockStart` starts at, To up to and including the clock minute before `clockEnd` (the file's
    // exclusive end): 15 Aralık and 22 Aralık with a file of 08:00 – 07:59 are 15 Aralık 08:00 to 22 Aralık 08:00.
    public static (DateTimeOffset Start, DateTimeOffset End) Bounds(DateOnly from, DateOnly to, DateTimeOffset clockStart, DateTimeOffset clockEnd)
    {
        var startTime = TimeOnly.FromTimeSpan(clockStart.ToOffset(CommissionTariffFileParser.TurkeyOffset).TimeOfDay);
        var lastMinute = TimeOnly.FromTimeSpan(clockEnd.AddMinutes(-1).ToOffset(CommissionTariffFileParser.TurkeyOffset).TimeOfDay);
        return (Local(from, startTime), Local(to, lastMinute).AddMinutes(1));
    }

    // The file's own bounds of a stored period, read again from its period text as the upload read it (the year nearest
    // to the upload); null when the text does not read.
    public static (DateTimeOffset Start, DateTimeOffset End)? FileBounds(CommissionTariff tariff) =>
        CommissionTariffFileParser.TryParsePeriod(tariff.PeriodText, tariff.UploadedAt, out var start, out var end) ? (start, end) : null;

    // A file's own first start and last end (its periods the earliest first), the clock its picked days take: saving the
    // days the fields open on puts a period stored on whole days back on the file's hours. Null when a text does not read.
    public static (DateTimeOffset Start, DateTimeOffset End)? FileClock(IReadOnlyList<CommissionTariff> periods) =>
        periods.Count > 0 && FileBounds(periods[0]) is { } first && FileBounds(periods[^1]) is { } last ? (first.Start, last.End) : null;

    // The Istanbul days a stored period touches: the day of its start and the day of its last moment.
    public static (DateOnly From, DateOnly To) Days(DateTimeOffset start, DateTimeOffset end) =>
        (DateOnly.FromDateTime(start.ToOffset(CommissionTariffFileParser.TurkeyOffset).DateTime), DateOnly.FromDateTime(end.AddTicks(-1).ToOffset(CommissionTariffFileParser.TurkeyOffset).DateTime));

    // "29 Ekim – 5 Kasım 2026"; "29 Aralık 2026 – 2 Ocak 2027" across a year; "5 Kasım 2026" for one day.
    public static string Text(DateOnly from, DateOnly to)
    {
        var end = $"{to.Day} {Months[to.Month - 1]} {to.Year}";
        if (from == to) return end;
        return from.Year == to.Year ? $"{from.Day} {Months[from.Month - 1]} – {end}" : $"{from.Day} {Months[from.Month - 1]} {from.Year} – {end}";
    }

    public static string Text(DateTimeOffset start, DateTimeOffset end)
    {
        var (from, to) = Days(start, end);
        return Text(from, to);
    }

    // A stored period with its first and last minute: "15 Aralık 08:00 – 22 Aralık 2026 07:59".
    public static string MomentText(DateTimeOffset start, DateTimeOffset end)
    {
        var last = end.AddMinutes(-1).ToOffset(CommissionTariffFileParser.TurkeyOffset);
        return $"{Moment(start)} – {last.Day} {Months[last.Month - 1]} {last.Year} {last:HH:mm}";
    }

    // A file's periods (the earliest first) with the picked days as their outer bounds: the first period starts on From
    // at the file's start time, the last ends on To at the file's last minute, the boundaries between the periods stay
    // where the file put them and must stay inside. `clock`: the file's own first start and last end (the stored
    // periods' own when not given, as on upload where they are the file's).
    public static ServiceResult<IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)>> Outer(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> periods, DateOnly from, DateOnly to,
        (DateTimeOffset Start, DateTimeOffset End)? clock = null)
    {
        if (Invalid(from, to) is { } invalid) return ServiceResult<IReadOnlyList<(DateTimeOffset, DateTimeOffset)>>.Fail(invalid.Code, invalid.Message, invalid.Status);
        if (periods.Count == 0) return ServiceResult<IReadOnlyList<(DateTimeOffset, DateTimeOffset)>>.Fail(Code, "Tarifenin dönemi yok.", 400);
        var (clockStart, clockEnd) = clock ?? (periods[0].Start, periods[^1].End);
        var (start, end) = Bounds(from, to, clockStart, clockEnd);
        if (end <= start) return Empty<IReadOnlyList<(DateTimeOffset, DateTimeOffset)>>(clockStart, clockEnd);
        if (periods.Count > 1 && (start >= periods[0].End || end <= periods[^1].Start))
            return ServiceResult<IReadOnlyList<(DateTimeOffset, DateTimeOffset)>>.Fail(Code,
                $"Dosyada {periods.Count} dönem var; seçilen günler ilk dönemin bitişini ({Moment(periods[0].End)}) ve son dönemin başlangıcını ({Moment(periods[^1].Start)}) kapsamalıdır.", 400);
        var result = periods.ToList();
        result[0] = (start, result[0].End);
        result[^1] = (result[^1].Start, end);
        return ServiceResult<IReadOnlyList<(DateTimeOffset, DateTimeOffset)>>.Ok(result);
    }

    // One period of a file moved to the picked days with its own clock (its file start and end); it may not overlap the
    // file's other periods.
    public static ServiceResult<(DateTimeOffset Start, DateTimeOffset End)> Single(DateOnly from, DateOnly to, IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> siblings,
        (DateTimeOffset Start, DateTimeOffset End)? clock = null)
    {
        if (Invalid(from, to) is { } invalid) return ServiceResult<(DateTimeOffset, DateTimeOffset)>.Fail(invalid.Code, invalid.Message, invalid.Status);
        var (start, end) = clock is { } own ? Bounds(from, to, own.Start, own.End) : Bounds(from, to);
        if (end <= start) return Empty<(DateTimeOffset, DateTimeOffset)>(clock!.Value.Start, clock.Value.End);
        foreach (var sibling in siblings)
            if (start < sibling.End && sibling.Start < end)
                return ServiceResult<(DateTimeOffset, DateTimeOffset)>.Fail(Code, $"Seçilen günler dosyanın diğer dönemiyle ({MomentText(sibling.Start, sibling.End)}) çakışıyor.", 400);
        return ServiceResult<(DateTimeOffset, DateTimeOffset)>.Ok((start, end));
    }

    // One day picked for a file of 08:00 – 07:59 leaves no time: its last minute is before its first.
    private static ServiceResult<T> Empty<T>(DateTimeOffset clockStart, DateTimeOffset clockEnd)
    {
        var first = clockStart.ToOffset(CommissionTariffFileParser.TurkeyOffset);
        var last = clockEnd.AddMinutes(-1).ToOffset(CommissionTariffFileParser.TurkeyOffset);
        return ServiceResult<T>.Fail(Code, $"Seçilen günlerde dönem kalmıyor (dosyanın saatleri: başlangıç {first:HH:mm}, bitiş {last:HH:mm}); bitiş için daha sonraki bir gün seçin.", 400);
    }

    private static string Moment(DateTimeOffset value)
    {
        var local = value.ToOffset(CommissionTariffFileParser.TurkeyOffset);
        return $"{local.Day} {Months[local.Month - 1]} {local:HH:mm}";
    }

    private static DateTimeOffset Midnight(DateOnly day) => Local(day, TimeOnly.MinValue);

    private static DateTimeOffset Local(DateOnly day, TimeOnly time) => new DateTimeOffset(day.ToDateTime(time), CommissionTariffFileParser.TurkeyOffset).ToUniversalTime();
}
