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

        // Finalized invoices in period
        var invoices = await _db.Invoices.Include(i => i.Lines)
            .Where(i => i.IsFinalized && i.InvoiceDate >= from && i.InvoiceDate < to && i.Type != InvoiceType.Cancellation)
            .ToListAsync(ct);

        // Cancellation invoices reduce output
        var cancellations = await _db.Invoices.Include(i => i.Lines)
            .Where(i => i.IsFinalized && i.InvoiceDate >= from && i.InvoiceDate < to && i.Type == InvoiceType.Cancellation)
            .ToListAsync(ct);

        var invoiceLines = new List<VatReportLineDto>();
        decimal outputVat19 = 0, outputVat7 = 0, netBase19 = 0, netBase7 = 0;

        foreach (var inv in invoices)
        {
            foreach (var line in inv.Lines)
            {
                if (line.VatPercent == 19) { outputVat19 += line.VatAmount; netBase19 += line.NetTotal; }
                else if (line.VatPercent == 7) { outputVat7 += line.VatAmount; netBase7 += line.NetTotal; }
                invoiceLines.Add(new VatReportLineDto(inv.InvoiceNumber, inv.InvoiceDate, line.Title, line.NetTotal, line.VatAmount, line.VatPercent));
            }
        }

        // Subtract cancellations
        foreach (var inv in cancellations)
        {
            // Stornozeilen tragen bereits das umgekehrte Vorzeichen des stornierten Belegs (UnitPrice = -Original) → so
            // wie gespeichert addieren. Früher wurden sie nochmals abgezogen (doppelt negiert). Ein positives Storno ist
            // das Storno eines Stornos und hebt dieses wieder auf.
            foreach (var line in inv.Lines)
            {
                var net = line.NetTotal; var vat = line.VatAmount;
                if (line.VatPercent == 19) { outputVat19 += vat; netBase19 += net; }
                else if (line.VatPercent == 7) { outputVat7 += vat; netBase7 += net; }
                invoiceLines.Add(new VatReportLineDto(inv.InvoiceNumber, inv.InvoiceDate, $"[Storno] {line.Title}", net, vat, line.VatPercent));
            }
        }

        // Booked expenses in period (Vorsteuer)
        var expenses = await _db.Expenses
            .Where(e => e.Status == ExpenseStatus.Booked && e.ExpenseDate >= from && e.ExpenseDate < to)
            .ToListAsync(ct);

        decimal inputVat = 0;
        var expenseLines = new List<VatReportLineDto>();
        foreach (var exp in expenses)
        {
            inputVat += exp.VatAmount;
            expenseLines.Add(new VatReportLineDto(exp.ExpenseNumber ?? "", exp.ExpenseDate, exp.Description ?? exp.Supplier ?? "", exp.NetAmount, exp.VatAmount, exp.VatPercent));
        }

        var totalOutputVat = outputVat19 + outputVat7;
        var payableTax = totalOutputVat - inputVat;

        return new VatReportDto(year, month, outputVat19, outputVat7, totalOutputVat, inputVat, payableTax, netBase19, netBase7, invoiceLines, expenseLines);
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
                new XElement("Kennzahlen",
                    new XComment("KZ 81 + 83: Steuerpflichtige Umsätze 19%"),
                    new XElement("Kz81", new XAttribute("Bezeichnung", "Lieferungen/Leistungen 19% – Nettobetrag"), Fmt(report.NetBase19)),
                    new XElement("Kz83", new XAttribute("Bezeichnung", "Umsatzsteuer 19%"), Fmt(report.OutputVat19)),
                    new XComment("KZ 86 + 85: Steuerpflichtige Umsätze 7%"),
                    new XElement("Kz86", new XAttribute("Bezeichnung", "Lieferungen/Leistungen 7% – Nettobetrag"), Fmt(report.NetBase7)),
                    new XElement("Kz85", new XAttribute("Bezeichnung", "Umsatzsteuer 7%"), Fmt(report.OutputVat7)),
                    new XComment("KZ 66: Vorsteuer aus Eingangsrechnungen"),
                    new XElement("Kz66", new XAttribute("Bezeichnung", "Abziehbare Vorsteuerbeträge"), Fmt(report.InputVat)),
                    new XComment("KZ 69 oder KZ 67: Zahllast / Erstattung"),
                    new XElement("Kz69", new XAttribute("Bezeichnung", "Verbleibende USt-Zahllast (wenn positiv)"), Fmt(Math.Max(0, report.PayableTax))),
                    new XElement("Kz67", new XAttribute("Bezeichnung", "Erstattungsbetrag (wenn Überschuss)"), Fmt(Math.Max(0, -report.PayableTax)))
                )
            )
        );

        using var ms = new MemoryStream();
        xml.Save(ms);
        return ms.ToArray();
    }
}
