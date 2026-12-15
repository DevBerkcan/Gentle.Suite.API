using GentleSuite.Application.DTOs;
using GentleSuite.Application.Interfaces;
using GentleSuite.Domain.Entities;
using GentleSuite.Domain.Enums;
using GentleSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace GentleSuite.Infrastructure.Services;

public class VatServiceImpl : IVatService
{
    private readonly AppDbContext _db;
    public VatServiceImpl(AppDbContext db) { _db = db; }

    public async Task<VatReportDto> GetVatReportAsync(int year, int month, CancellationToken ct)
    {
        // Monatsgrenzen nach Berliner Zeit (wie Belegdatum und Nummernkreise), nicht UTC.
        var from = BerlinTime.Midnight(new DateTime(year, month, 1));
        var to = BerlinTime.Midnight(new DateTime(year, month, 1).AddMonths(1));
        var co = await _db.CompanySettings.AsNoTracking().FirstOrDefaultAsync(ct);
        var smallBusiness = co?.DefaultTaxMode == TaxMode.SmallBusiness;

        // Rechnungen und Stornos des Zeitraums. Stornozeilen tragen bereits das umgekehrte Vorzeichen des stornierten
        // Belegs → wie gespeichert addieren; ein positives Storno ist das Storno eines Stornos.
        var invoices = await _db.Invoices.AsNoTracking().Include(i => i.Lines)
            .Where(i => i.IsFinalized && i.InvoiceDate >= from && i.InvoiceDate < to)
            .OrderBy(i => i.InvoiceDate).ThenBy(i => i.InvoiceNumber)
            .ToListAsync(ct);

        var invoiceLines = new List<VatReportLineDto>();
        decimal outputVat19 = 0, outputVat7 = 0, netBase19 = 0, netBase7 = 0, noVatRevenue = 0, reverseChargeNet = 0;
        var vatDocuments = new List<string>();

        foreach (var inv in invoices)
        {
            var prefix = inv.Type == InvoiceType.Cancellation ? "[Storno] " : "";
            // Steuer nur, wenn die Rechnung sie auch ausweist: Kleinunternehmer- und Reverse-Charge-Rechnungen enthalten keine USt,
            // egal welcher Satz an der Position steht.
            var withVat = inv.TaxMode == TaxMode.Standard;
            foreach (var line in inv.Lines)
            {
                var net = Invoice.Cent(line.NetTotal);
                var pct = withVat ? line.VatPercent : 0;
                invoiceLines.Add(new VatReportLineDto(inv.InvoiceNumber, inv.InvoiceDate, prefix + line.Title, net, withVat ? Invoice.Cent(line.VatAmount) : 0, pct));
            }
            if (inv.TaxMode == TaxMode.ReverseCharge) { reverseChargeNet += inv.NetTotal; continue; }
            if (!withVat) { noVatRevenue += inv.NetTotal; continue; }
            var docHasVat = false;
            foreach (var g in Invoice.VatByRate(inv.Lines))
            {
                if (g.Pct == 19) { netBase19 += g.Net; outputVat19 += g.Vat; docHasVat |= g.Vat != 0; }
                else if (g.Pct == 7) { netBase7 += g.Net; outputVat7 += g.Vat; docHasVat |= g.Vat != 0; }
                else noVatRevenue += g.Net;
            }
            if (docHasVat && inv.InvoiceNumber != null) vatDocuments.Add(inv.InvoiceNumber);
        }

        // Gebuchte Ausgaben (Vorsteuer). Kleinunternehmer dürfen keine Vorsteuer abziehen (§ 19 Abs. 1 UStG).
        var expenses = await _db.Expenses.AsNoTracking()
            .Where(e => e.Status == ExpenseStatus.Booked && e.ExpenseDate >= from && e.ExpenseDate < to)
            .OrderBy(e => e.ExpenseDate)
            .ToListAsync(ct);
        var expenseLines = expenses.Select(e => new VatReportLineDto(e.ExpenseNumber ?? "", e.ExpenseDate, e.Description ?? e.Supplier ?? "", e.NetAmount, e.VatAmount, e.VatPercent)).ToList();
        var inputVat = smallBusiness ? 0 : expenses.Sum(e => e.VatAmount);

        var totalOutputVat = outputVat19 + outputVat7;
        // Kleinunternehmer: ausgewiesene USt wird nach § 14c UStG geschuldet (KZ 69), nicht als Umsatz zu 19 %/7 % (KZ 81/86).
        var unjustifiedVat = smallBusiness ? totalOutputVat : 0;
        var payableTax = totalOutputVat - inputVat;

        var kz = new List<VatKennzahlDto>();
        if (smallBusiness)
        {
            if (unjustifiedVat != 0)
            {
                kz.Add(new("69", "In Rechnungen unrichtig oder unberechtigt ausgewiesene Steuerbeträge (§ 14c UStG)", unjustifiedVat));
                kz.Add(new("83", "Verbleibende Umsatzsteuer-Vorauszahlung", payableTax));
            }
        }
        else
        {
            kz.Add(new("81", "Steuerpflichtige Umsätze 19 % – Bemessungsgrundlage (volle Euro)", Math.Truncate(netBase19)));
            kz.Add(new("86", "Steuerpflichtige Umsätze 7 % – Bemessungsgrundlage (volle Euro)", Math.Truncate(netBase7)));
            if (reverseChargeNet != 0) kz.Add(new("46", "Sonstige Leistungen an Unternehmer im übrigen EU-Gebiet (§ 13b, ohne USt) – volle Euro", Math.Truncate(reverseChargeNet)));
            kz.Add(new("66", "Vorsteuerbeträge aus Rechnungen von anderen Unternehmern", inputVat));
            kz.Add(new("83", payableTax >= 0 ? "Verbleibende Umsatzsteuer-Vorauszahlung" : "Verbleibender Überschuss (mit Minuszeichen)", payableTax));
        }

        return new VatReportDto(year, month, outputVat19, outputVat7, totalOutputVat, inputVat, payableTax, netBase19, netBase7, invoiceLines, expenseLines,
            smallBusiness, noVatRevenue, unjustifiedVat, vatDocuments, reverseChargeNet, kz,
            smallBusiness ? expenses.Sum(e => e.VatAmount) : 0);
    }

    public async Task<VatPeriodDto> SubmitVatPeriodAsync(int year, int month, CancellationToken ct)
    {
        var report = await GetVatReportAsync(year, month, ct);

        var period = await _db.VatPeriods.FirstOrDefaultAsync(v => v.Year == year && v.Month == month, ct);
        if (period == null)
        {
            period = new VatPeriod { Year = year, Month = month };
            _db.VatPeriods.Add(period);
        }

        period.OutputVat = report.TotalOutputVat;
        period.InputVat = report.InputVat;
        period.PayableTax = report.PayableTax;
        period.IsSubmitted = true;
        period.SubmittedAt = DateTimeOffset.UtcNow;
        period.IsFinalized = true;
        period.FinalizedAt = DateTimeOffset.UtcNow;
        period.RetentionUntil = DateTimeOffset.UtcNow.AddYears(10);

        // GoBD hash
        var hashInput = $"{year}|{month}|{period.OutputVat:F2}|{period.InputVat:F2}|{period.PayableTax:F2}|{period.SubmittedAt:O}";
        using var sha = SHA256.Create();
        period.DocumentHash = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(hashInput)));

        await _db.SaveChangesAsync(ct);

        return new VatPeriodDto(period.Id, period.Year, period.Month, period.IsQuarterly, period.OutputVat, period.InputVat, period.PayableTax, period.IsSubmitted);
    }

    public async Task<byte[]> ExportDatevAsync(DatevExportRequest req, CancellationToken ct)
    {
        var from = BerlinTime.Midnight(new DateTime(req.Year, req.Month, 1));
        var to = BerlinTime.Midnight(new DateTime(req.Year, req.Month, 1).AddMonths(1));
        var co = await _db.CompanySettings.AsNoTracking().FirstOrDefaultAsync(ct);
        var mode = co?.DefaultTaxMode ?? TaxMode.Standard;
        var bookings = new List<DatevExport.Booking>();

        if (req.IncludeInvoices)
        {
            var invoices = await _db.Invoices.AsNoTracking().Include(i => i.Lines).Include(i => i.Customer)
                .Where(i => i.IsFinalized && i.InvoiceDate >= from && i.InvoiceDate < to)
                .OrderBy(i => i.InvoiceDate).ThenBy(i => i.InvoiceNumber)
                .ToListAsync(ct);
            bookings.AddRange(invoices.SelectMany(i => DatevExport.InvoiceBookings(i, mode)));
        }

        if (req.IncludeExpenses)
        {
            var expenses = await _db.Expenses.AsNoTracking().Include(e => e.Category)
                .Where(e => e.Status == ExpenseStatus.Booked && e.ExpenseDate >= from && e.ExpenseDate < to)
                .OrderBy(e => e.ExpenseDate)
                .ToListAsync(ct);
            bookings.AddRange(expenses.Select(e => DatevExport.ExpenseBooking(e, mode)));
        }

        if (req.IncludeJournal)
        {
            // Nur manuelle Buchungssätze — automatisch zu Rechnungen/Ausgaben erzeugte wären sonst doppelt.
            var entries = await _db.JournalEntries.AsNoTracking().Include(j => j.Lines)
                .Where(j => j.Status == JournalEntryStatus.Posted && j.InvoiceId == null && j.ExpenseId == null && j.BookingDate >= from && j.BookingDate < to)
                .OrderBy(j => j.BookingDate)
                .ToListAsync(ct);
            foreach (var je in entries) bookings.AddRange(DatevExport.JournalBookings(je, out _));
        }

        return DatevExport.Write(bookings, co, req.Year, req.Month, DateTime.UtcNow);
    }

    public async Task<byte[]> GenerateElsterXmlAsync(int year, int month, CancellationToken ct)
    {
        var report = await GetVatReportAsync(year, month, ct);
        var co = await _db.CompanySettings.FirstOrDefaultAsync(ct);
        var inv = new System.Globalization.CultureInfo("de-DE");

        string Fmt(decimal v) => v.ToString("F2", inv);

        var xml = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XComment("GentleSuite – ELSTER UStVA Ausfüllhilfe. Diese Datei ist KEIN offizielles ELSTER-Dokument, sondern eine Ausfüllhilfe für das ELSTER Online Portal (www.elster.de)."),
            new XElement("UStVA_Ausfuellhilfe",
                new XAttribute("Jahr", year),
                new XAttribute("Zeitraum", month.ToString("00")),
                new XAttribute("Erstellt", DateTime.Now.ToString("dd.MM.yyyy")),
                new XElement("Steuerpflichtiger",
                    new XElement("Name", co?.LegalName ?? co?.CompanyName ?? ""),
                    new XElement("Steuernummer", co?.TaxId ?? ""),
                    new XElement("UStIdNr", co?.VatId ?? "")
                ),
                report.SmallBusiness && (report.Kennzahlen?.Count ?? 0) == 0
                    ? new XComment("Kleinunternehmer (§ 19 UStG): in diesem Zeitraum keine USt ausgewiesen – keine Voranmeldung erforderlich.")
                    : null,
                new XElement("Kennzahlen",
                    (report.Kennzahlen ?? new()).Select(k => new XElement("Kz" + k.Kz, new XAttribute("Bezeichnung", k.Label), Fmt(k.Value))))
            )
        );

        using var ms = new MemoryStream();
        xml.Save(ms);
        return ms.ToArray();
    }
}
