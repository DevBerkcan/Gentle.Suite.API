using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GentleSuite.Domain.Entities;
using GentleSuite.Domain.Enums;

namespace GentleSuite.Infrastructure.Services;

/// <summary>
/// DATEV-Buchungsstapel (EXTF, Version 700, Kategorie 21, Formatversion 13), Kontenrahmen SKR03.
/// Erlöse: Konto 1400 (Forderungen) an Erlöskonto, je Rechnung und Steuersatz eine Buchung (Bruttobetrag):
///   Kleinunternehmer (§ 19 UStG) → 8195 ohne Steuer; Reverse Charge (§ 13b) → 8337;
///   Regelbesteuerung → 8400 (19 %) / 8300 (7 %) als Automatikkonten (DATEV rechnet die USt heraus), 0 % → 8200
///   (als Kleinunternehmer 8195).
/// Ausgaben: Aufwandskonto an 1600 (Verbindlichkeiten), brutto; bei Regelbesteuerung mit BU-Schlüssel 9 (19 % VSt)
/// bzw. 8 (7 % VSt), als Kleinunternehmer ohne Vorsteuer (kein Vorsteuerabzug).
/// Negative Beträge (Storno, Gutschrift) werden als positive Beträge mit Haben-Kennzeichen ausgegeben.
/// </summary>
public static class DatevExport
{
    public const string Receivables = "1400";
    public const string Payables = "1600";
    public const string RevenueSmallBusiness = "8195";
    public const string RevenueReverseCharge = "8337";
    public const string Revenue19 = "8400";
    public const string Revenue7 = "8300";
    public const string RevenueTaxFree = "8200";
    public const string DefaultExpenseAccount = "4900";

    public record Booking(decimal Amount, string Account, string ContraAccount, string? TaxKey, DateTime Date, string Document, string Text);

    /// <param name="companyMode">Steuermodus des Unternehmens: Als Kleinunternehmer gehen auch ältere Rechnungen, die als
    /// "Regelbesteuerung 0 %" gespeichert sind, auf 8195 — sie sind Umsätze ohne Umsatzsteuer nach § 19.</param>
    public static string RevenueAccount(TaxMode mode, int vatPercent, TaxMode companyMode = TaxMode.Standard) => mode switch
    {
        TaxMode.SmallBusiness => RevenueSmallBusiness,
        TaxMode.ReverseCharge => RevenueReverseCharge,
        _ => vatPercent switch { 19 => Revenue19, 7 => Revenue7, _ => companyMode == TaxMode.SmallBusiness ? RevenueSmallBusiness : RevenueTaxFree }
    };

    /// <summary>Erlösbuchungen einer finalisierten Rechnung (Summen wie gespeichert, bei Regelbesteuerung je Steuersatz).</summary>
    public static IEnumerable<Booking> InvoiceBookings(Invoice inv, TaxMode companyMode = TaxMode.Standard)
    {
        var date = BerlinTime.LocalDate(inv.InvoiceDate);
        var text = $"{(inv.Type == InvoiceType.Cancellation ? "Storno " : "")}{inv.Customer?.CompanyName ?? inv.Subject ?? ""}".Trim();
        if (inv.TaxMode is TaxMode.SmallBusiness or TaxMode.ReverseCharge || inv.Lines.Count == 0)
        {
            if (inv.GrossTotal != 0)
                yield return new Booking(inv.GrossTotal, Receivables, RevenueAccount(inv.TaxMode, 0), null, date, inv.InvoiceNumber ?? "", text);
            yield break;
        }
        foreach (var g in Invoice.VatByRate(inv.Lines))
        {
            var gross = g.Net + g.Vat;
            if (gross != 0)
                yield return new Booking(gross, Receivables, RevenueAccount(TaxMode.Standard, (int)g.Pct, companyMode), null, date, inv.InvoiceNumber ?? "", text);
        }
    }

    public static Booking ExpenseBooking(Expense exp, TaxMode companyMode)
    {
        string? key = companyMode == TaxMode.SmallBusiness ? null : exp.VatPercent switch { 19 => "9", 7 => "8", _ => null };
        var account = string.IsNullOrWhiteSpace(exp.Category?.AccountNumber) ? DefaultExpenseAccount : exp.Category!.AccountNumber!;
        return new Booking(exp.GrossAmount, account, Payables, key, BerlinTime.LocalDate(exp.ExpenseDate), exp.ExpenseNumber ?? "",
            exp.Supplier ?? exp.Description ?? "");
    }

    /// <summary>Manuelle Buchungssätze: eine Soll- oder eine Haben-Zeile gegen beliebig viele Gegenzeilen. Andere werden übersprungen.</summary>
    public static IEnumerable<Booking> JournalBookings(JournalEntry je, out bool skipped)
    {
        skipped = false;
        var debit = je.Lines.Where(l => l.IsDebit && l.Amount != 0).ToList();
        var credit = je.Lines.Where(l => !l.IsDebit && l.Amount != 0).ToList();
        var date = BerlinTime.LocalDate(je.BookingDate);
        var doc = je.Reference ?? je.EntryNumber;
        var list = new List<Booking>();
        if (debit.Count == 1) list.AddRange(credit.Select(c => new Booking(c.Amount, debit[0].AccountNumber, c.AccountNumber, null, date, doc, je.Description ?? c.Note ?? "")));
        else if (credit.Count == 1) list.AddRange(debit.Select(d => new Booking(d.Amount, d.AccountNumber, credit[0].AccountNumber, null, date, doc, je.Description ?? d.Note ?? "")));
        else skipped = debit.Count + credit.Count > 0;
        return list;
    }

    public static byte[] Write(IEnumerable<Booking> bookings, CompanySettings? co, int year, int month, DateTime createdUtc)
    {
        var first = new DateTime(year, month, 1);
        var last = first.AddMonths(1).AddDays(-1);
        var sb = new StringBuilder();
        string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
        // Kopfzeile (31 Felder): Kennzeichen, Version, Kategorie, Name, Formatversion, erzeugt am, importiert, Herkunft,
        // exportiert von, importiert von, Berater, Mandant, WJ-Beginn, Sachkontenlänge, Datum von, Datum bis, Bezeichnung,
        // Diktatkürzel, Buchungstyp (1 = Fibu), Rechnungslegungszweck, Festschreibung, WKZ, res., Derivat, res., res., SKR,
        // Branchenlösung, res., res., Anwendungsinformation
        var header = new[]
        {
            Q("EXTF"), "700", "21", Q("Buchungsstapel"), "13", createdUtc.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture), "",
            Q("GS"), Q("Gentlesuite"), Q(""), Digits(co?.DatevConsultantNumber), Digits(co?.DatevClientNumber),
            $"{year}0101", "4", first.ToString("yyyyMMdd"), last.ToString("yyyyMMdd"), Q($"Gentlesuite {month:D2}/{year}"),
            Q(""), "1", "0", "0", Q("EUR"), "", Q(""), "", "", Q("03"), "", "", Q(""), Q("")
        };
        sb.Append(string.Join(";", header)).Append("\r\n");
        sb.Append("Umsatz (ohne Soll/Haben-Kz);Soll/Haben-Kennzeichen;WKZ Umsatz;Kurs;Basis-Umsatz;WKZ Basis-Umsatz;Konto;" +
                  "Gegenkonto (ohne BU-Schlüssel);BU-Schlüssel;Belegdatum;Belegfeld 1;Belegfeld 2;Skonto;Buchungstext\r\n");
        foreach (var b in bookings.Where(b => b.Amount != 0))
        {
            var amount = Math.Abs(b.Amount).ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ',');
            var flag = b.Amount < 0 ? "H" : "S";
            sb.Append(string.Join(";", amount, Q(flag), Q("EUR"), "", "", Q(""), b.Account, b.ContraAccount, Q(b.TaxKey ?? ""),
                b.Date.ToString("ddMM"), Q(Document(b.Document)), Q(""), "", Q(Truncate(b.Text, 60)))).Append("\r\n");
        }
        return Encoding.GetEncoding(1252).GetBytes(sb.ToString());
    }

    private static string Digits(string? s) => new string((s ?? "").Where(char.IsDigit).ToArray());
    /// <summary>Belegfeld 1: max. 36 Zeichen, erlaubt sind a-z A-Z 0-9 $ & % * + - /.</summary>
    public static string Document(string s) { var d = Regex.Replace(s ?? "", @"[^a-zA-Z0-9$&%*+\-/]", ""); return d.Length > 36 ? d[..36] : d; }
    private static string Truncate(string s, int max) { s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim(); return s.Length > max ? s[..max] : s; }
}
