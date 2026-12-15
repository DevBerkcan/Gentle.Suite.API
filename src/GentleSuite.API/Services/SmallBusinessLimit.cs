using GentleSuite.Domain.Enums;
using GentleSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace GentleSuite.Infrastructure.Services;

public record SmallBusinessLimitDto(bool Applies, int Year, decimal PreviousYearRevenue, decimal CurrentYearRevenue,
    decimal PreviousYearLimit, decimal CurrentYearLimit, string Level, string? Title, string? Message);

/// <summary>
/// Kleinunternehmerregelung (§ 19 UStG, Fassung ab 2025): Gesamtumsatz Vorjahr ≤ 25.000 € und laufendes Jahr ≤ 100.000 €.
/// Wird die 100.000-€-Grenze im laufenden Jahr überschritten, entfällt § 19 sofort (ab dem Umsatz, der sie überschreitet);
/// über 25.000 € im laufenden Jahr bedeutet Regelbesteuerung ab dem 1.1. des Folgejahres.
/// Umsatz = finalisierte Gentlesuite-Rechnungen nach Rechnungsdatum (Stornos mindern) — Umsätze außerhalb von Gentlesuite fehlen.
/// </summary>
public static class SmallBusinessLimit
{
    public const decimal PreviousYearLimit = 25_000m;
    public const decimal CurrentYearLimit = 100_000m;
    public const decimal CurrentYearWarnAt = 80_000m;
    public const decimal ApproachingPreviousLimitAt = 20_000m;

    public static async Task<SmallBusinessLimitDto> ComputeAsync(AppDbContext db, CancellationToken ct)
    {
        var co = await db.CompanySettings.AsNoTracking().FirstOrDefaultAsync(ct);
        var year = FiscalYear.Current;
        var applies = co?.DefaultTaxMode == TaxMode.SmallBusiness;
        var prev = await RevenueAsync(db, year - 1, ct);
        var cur = await RevenueAsync(db, year, ct);
        var (level, title, message) = applies ? Assess(year, prev, cur) : ("ok", null, null);
        return new SmallBusinessLimitDto(applies, year, prev, cur, PreviousYearLimit, CurrentYearLimit, level, title, message);
    }

    public static (string Level, string? Title, string? Message) Assess(int year, decimal prev, decimal cur)
    {
        if (cur > CurrentYearLimit)
            return ("critical", $"Kleinunternehmergrenze {year} überschritten",
                $"Umsatz {year}: {cur:N0} € (> 100.000 €). Die Kleinunternehmerregelung gilt ab dem Umsatz, der die Grenze überschritten hat, nicht mehr — sofort mit dem Steuerberater klären und den Steuermodus umstellen.");
        if (prev > PreviousYearLimit)
            return ("critical", $"Kleinunternehmerregelung gilt {year} nicht mehr",
                $"Umsatz {year - 1}: {prev:N0} € (> 25.000 €). Für {year} ist Regelbesteuerung Pflicht — Einstellungen → Steuermodus umstellen und mit dem Steuerberater abstimmen.");
        if (cur >= CurrentYearWarnAt)
            return ("warning", "Kleinunternehmer: 100.000-€-Grenze in Sicht",
                $"Umsatz {year}: {cur:N0} €. Ab 100.000 € entfällt die Kleinunternehmerregelung sofort — vor der nächsten großen Rechnung mit dem Steuerberater sprechen.");
        if (cur > PreviousYearLimit)
            return ("warning", $"Ab 1.1.{year + 1} keine Kleinunternehmerregelung",
                $"Umsatz {year}: {cur:N0} € (> 25.000 €). Ab dem 1.1.{year + 1} muss Umsatzsteuer berechnet werden — Steuermodus zum Jahreswechsel umstellen, Preise und laufende Abos prüfen.");
        if (cur >= ApproachingPreviousLimitAt)
            return ("info", "Kleinunternehmer: 25.000-€-Grenze nähert sich",
                $"Umsatz {year}: {cur:N0} € von 25.000 €. Wird die Grenze überschritten, gilt ab dem 1.1.{year + 1} die Regelbesteuerung.");
        return ("ok", null, null);
    }

    private static async Task<decimal> RevenueAsync(AppDbContext db, int year, CancellationToken ct)
    {
        var (from, to) = FiscalYear.Range(year);
        return await db.Invoices.AsNoTracking()
            .Where(i => i.IsFinalized && i.InvoiceDate >= from && i.InvoiceDate < to)
            .SumAsync(i => (decimal?)i.GrossTotal, ct) ?? 0m;
    }
}
