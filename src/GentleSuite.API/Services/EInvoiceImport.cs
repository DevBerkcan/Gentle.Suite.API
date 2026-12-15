using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using s2industries.ZUGFeRD;

namespace GentleSuite.Infrastructure.Services;

public record EInvoicePartyDto(string? Name, string? Street, string? Postcode, string? City, string? Country, string? VatId, string? TaxNumber, string? Email, string? ContactName, string? Phone);
public record EInvoiceLineDto(string? Name, string? Description, decimal Quantity, string? Unit, decimal UnitPrice, decimal NetAmount, decimal VatPercent);
public record EInvoiceTaxDto(string? Category, decimal Percent, decimal Basis, decimal Tax, string? ExemptionReason);
public record EInvoiceViewDto(
    string Format, string? InvoiceNumber, string TypeCode, string TypeLabel, DateTime? InvoiceDate, DateTime? DueDate,
    string? BuyerReference, DateTime? PeriodStart, DateTime? PeriodEnd,
    EInvoicePartyDto Seller, EInvoicePartyDto Buyer, List<EInvoiceLineDto> Lines, List<EInvoiceTaxDto> Taxes,
    decimal NetTotal, decimal TaxTotal, decimal GrossTotal, decimal DuePayable, string Currency,
    string? PaymentTerms, string? Iban, string? Bic, string? PaymentReference, List<string> Notes);

/// <summary>
/// Eingehende E-Rechnungen lesen (Empfangspflicht seit 1.1.2025): XRechnung/ZUGFeRD/Factur-X als XML (CII oder UBL) oder
/// als PDF mit eingebetteter XML. Liefert eine lesbare Sicht; das Original bleibt unverändert als Beleg gespeichert (GoBD).
/// </summary>
public static class EInvoiceImport
{
    /// <summary>XML aus der Datei: direkt (XML) oder aus einem eingebetteten Anhang einer PDF. null = keine E-Rechnung gefunden.</summary>
    public static byte[]? ExtractXml(byte[] file)
    {
        if (file.Length < 20) return null;
        if (LooksLikeInvoiceXml(file)) return file;
        if (!(file[0] == '%' && file[1] == 'P' && file[2] == 'D' && file[3] == 'F')) return null;
        return ExtractFromPdf(file);
    }

    public static EInvoiceViewDto Parse(byte[] xml)
    {
        var text = Encoding.UTF8.GetString(xml);
        InvoiceDescriptor d;
        using (var ms = new MemoryStream(xml)) d = InvoiceDescriptor.Load(ms);

        var isUbl = text.Contains("urn:oasis:names:specification:ubl:schema:xsd:", StringComparison.Ordinal);
        var guideline = Regex.Match(text, @"(?:GuidelineSpecifiedDocumentContextParameter>\s*<ram:ID>|CustomizationID>)\s*([^<\s]+)").Groups[1].Value;
        var format = DescribeFormat(guideline, isUbl);

        var typeCode = d.Type switch { InvoiceType.CreditNote => "381", InvoiceType.Correction => "384", InvoiceType.Invoice => "380", _ => ((int?)d.Type)?.ToString() ?? "380" };
        var typeLabel = typeCode switch { "381" => "Gutschrift", "384" => "Rechnungskorrektur", "389" => "Eigenrechnung", "326" => "Teilrechnung", "875" or "876" or "877" => "Teil-/Schlussrechnung (Bau)", _ => "Rechnung" };

        var lines = d.TradeLineItems
            .Select(l => new EInvoiceLineDto(l.Name, l.Description, l.BilledQuantity, l.UnitCode?.ToString(), l.NetUnitPrice ?? 0m,
                l.LineTotalAmount ?? Math.Round(l.BilledQuantity * (l.NetUnitPrice ?? 0m), 2), l.TaxPercent))
            .ToList();
        var taxes = d.Taxes.Select(t => new EInvoiceTaxDto(t.CategoryCode?.ToString(), t.Percent, t.BasisAmount, t.TaxAmount, t.ExemptionReason)).ToList();

        var net = d.TaxBasisAmount ?? d.LineTotalAmount ?? taxes.Sum(t => t.Basis);
        var tax = d.TaxTotalAmount ?? taxes.Sum(t => t.Tax);
        var gross = d.GrandTotalAmount ?? net + tax;
        var terms = d.GetTradePaymentTerms();
        var bank = d.CreditorBankAccounts.FirstOrDefault();

        return new EInvoiceViewDto(
            format, d.InvoiceNo, typeCode, typeLabel, d.InvoiceDate, terms.Select(t => t.DueDate).FirstOrDefault(x => x != null),
            d.ReferenceOrderNo, d.BillingPeriodStart, d.BillingPeriodEnd,
            Party(d.Seller, d.SellerContact, d.SellerTaxRegistration, d.SellerElectronicAddress),
            Party(d.Buyer, d.BuyerContact, d.BuyerTaxRegistration, d.BuyerElectronicAddress),
            lines, taxes, net, tax, gross, d.DuePayableAmount ?? gross, d.Currency.ToString(),
            string.Join(" ", terms.Select(t => t.Description).Where(s => !string.IsNullOrWhiteSpace(s))).Trim() is { Length: > 0 } s ? s : null,
            bank?.IBAN, bank?.BIC, d.PaymentReference,
            d.Notes.Select(n => n.Content).Where(c => !string.IsNullOrWhiteSpace(c)).ToList());
    }

    private static EInvoicePartyDto Party(s2industries.ZUGFeRD.Party? p, Contact? c, List<TaxRegistration>? regs, ElectronicAddress? ea) => new(
        p?.Name, p?.Street, p?.Postcode, p?.City, p?.Country?.ToString(),
        regs?.FirstOrDefault(r => r.SchemeID == TaxRegistrationSchemeID.VA)?.No,
        regs?.FirstOrDefault(r => r.SchemeID == TaxRegistrationSchemeID.FC)?.No,
        c?.EmailAddress ?? ea?.Address, c?.Name, c?.PhoneNo);

    private static string DescribeFormat(string guideline, bool ubl)
    {
        var syntax = ubl ? "UBL" : "CII";
        var g = guideline.ToLowerInvariant();
        if (g.Contains("xrechnung")) { var v = Regex.Match(g, @"xrechnung_(\d+\.\d+)").Groups[1].Value; return $"XRechnung {(v.Length > 0 ? v + " " : "")}({syntax})"; }
        if (g.Contains("peppol")) return $"Peppol BIS ({syntax})";
        if (g.Contains("extended")) return "ZUGFeRD/Factur-X Extended";
        if (g.Contains("en16931")) return ubl ? "EN 16931 (UBL)" : "ZUGFeRD/Factur-X EN 16931";
        if (g.Contains("basicwl")) return "ZUGFeRD/Factur-X Basic WL";
        if (g.Contains("basic")) return "ZUGFeRD/Factur-X Basic";
        if (g.Contains("minimum")) return "ZUGFeRD/Factur-X Minimum";
        if (g.Contains("zugferd") || g.Contains("ferd")) return "ZUGFeRD 1.0";
        return $"E-Rechnung ({syntax})";
    }

    private static bool LooksLikeInvoiceXml(byte[] b)
    {
        var head = Encoding.UTF8.GetString(b, 0, Math.Min(b.Length, 8192)).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (!head.StartsWith('<')) return false;
        // Wurzelelement bestimmen (XML-Deklaration, Kommentare, Processing Instructions überspringen) — die XMP-Metadaten
        // einer Factur-X-PDF enthalten ebenfalls "CrossIndustryDocument", sind aber keine Rechnung.
        var root = Regex.Match(head, @"^(?:\s*(?:<\?[\s\S]*?\?>|<!--[\s\S]*?-->|<!DOCTYPE[^>]*>))*\s*<(?:[\w.-]+:)?([\w.-]+)[\s/>]");
        if (!root.Success) return false;
        return root.Groups[1].Value switch
        {
            "CrossIndustryInvoice" or "CrossIndustryDocument" => true,
            "Invoice" or "CreditNote" => head.Contains("urn:oasis:names:specification:ubl:schema:xsd:", StringComparison.Ordinal),
            _ => false
        };
    }

    /// <summary>Sucht in der PDF alle Streams (eingebettete Dateien sind immer eigene Stream-Objekte, auch bei Objekt-Streams),
    /// entpackt Flate-kodierte und nimmt den ersten, der eine Rechnungs-XML ist. Verschlüsselte PDFs werden nicht unterstützt.</summary>
    private static byte[]? ExtractFromPdf(byte[] pdf)
    {
        var latin = Encoding.Latin1.GetString(pdf);
        var idx = 0;
        while ((idx = latin.IndexOf("stream", idx, StringComparison.Ordinal)) >= 0)
        {
            var kw = idx;
            idx += 6;
            if (kw >= 3 && latin.AsSpan(kw - 3, 3).SequenceEqual("end")) continue;
            var start = idx;
            if (start < latin.Length && latin[start] == '\r') start++;
            if (start < latin.Length && latin[start] == '\n') start++;
            else if (start == idx) continue; // "stream" ohne Zeilenende → kein Stream-Schlüsselwort
            var end = latin.IndexOf("endstream", start, StringComparison.Ordinal);
            if (end < 0) break;
            var dictStart = latin.LastIndexOf("<<", kw, Math.Min(kw, 4000), StringComparison.Ordinal);
            var dict = dictStart >= 0 ? latin[dictStart..kw] : "";
            var len = end - start;
            while (len > 0 && (pdf[start + len - 1] == '\n' || pdf[start + len - 1] == '\r')) len--;
            idx = end + 9;
            if (len <= 0 || len > 20_000_000) continue;
            byte[] data = pdf.AsSpan(start, len).ToArray();
            if (dict.Contains("/FlateDecode"))
            {
                try { using var zs = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress); using var outMs = new MemoryStream(); zs.CopyTo(outMs); data = outMs.ToArray(); }
                catch { continue; }
            }
            else if (dict.Contains("/Filter")) continue;
            if (LooksLikeInvoiceXml(data)) return data;
        }
        return null;
    }
}
