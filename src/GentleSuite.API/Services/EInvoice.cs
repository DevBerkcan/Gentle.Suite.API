using GentleSuite.Domain.Entities;
using GentleSuite.Domain.Enums;
using s2industries.ZUGFeRD;
using DomainInvoiceType = GentleSuite.Domain.Enums.InvoiceType;
using ZInvoiceType = s2industries.ZUGFeRD.InvoiceType;
using ZProfile = s2industries.ZUGFeRD.Profile;

namespace GentleSuite.Infrastructure.Services;

/// <summary>
/// Strukturierte E-Rechnung (§ 14 UStG ab 2025/2027) nach EN 16931, CII-Syntax (ZUGFeRD 2.3 / Factur-X 1.07).
/// <list type="bullet">
/// <item><see cref="Format.ZugferdEn16931"/>: wird als factur-x.xml in jede finale Rechnungs-PDF eingebettet (PDF/A-3).</item>
/// <item><see cref="Format.XRechnung"/>: reine XML-Datei (XRechnung 3.0), z. B. für Behörden mit Leitweg-ID.</item>
/// </list>
/// Stornorechnungen werden als Rechnungskorrektur (384) mit Bezug auf die Ursprungsrechnung abgebildet; Beträge bleiben
/// negativ wie auf der PDF. Negative Einzelpreise (Rabatt-/Stornozeilen) werden als negative Menge mit positivem Preis
/// übertragen, weil EN 16931 keine negativen Preise erlaubt (BR-27).
/// </summary>
public static class EInvoice
{
    public enum Format { ZugferdEn16931, XRechnung }

    /// <summary>Erzeugt die XML. <paramref name="inv"/> braucht Customer (mit Contacts, Locations) und Lines;
    /// bei Storno optional CancellationOfInvoice.</summary>
    public static byte[] ToXml(Invoice inv, CompanySettings co, Format format)
    {
        var desc = Build(inv, co);
        using var ms = new MemoryStream();
        desc.Save(ms, ZUGFeRDVersion.Version23, format == Format.XRechnung ? ZProfile.XRechnung : ZProfile.Comfort);
        return ms.ToArray();
    }

    /// <summary>Hinweise auf fehlende Stammdaten, die eine gültige E-Rechnung verhindern (für Monitoring/Einstellungen).</summary>
    public static List<string> MissingCompanyData(CompanySettings co)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(co.Street) || string.IsNullOrWhiteSpace(co.ZipCode) || string.IsNullOrWhiteSpace(co.City)) missing.Add("Firmenanschrift");
        if (string.IsNullOrWhiteSpace(co.Email)) missing.Add("Firmen-E-Mail");
        if (string.IsNullOrWhiteSpace(co.Phone)) missing.Add("Firmen-Telefon");
        if (string.IsNullOrWhiteSpace(co.VatId) && string.IsNullOrWhiteSpace(co.TaxId)) missing.Add("USt-IdNr. oder Steuernummer");
        if (string.IsNullOrWhiteSpace(co.Iban)) missing.Add("IBAN");
        return missing;
    }

    internal static InvoiceDescriptor Build(Invoice inv, CompanySettings co)
    {
        var isCorrection = inv.Type == DomainInvoiceType.Cancellation;
        var invoiceDate = BerlinTime.LocalDate(inv.InvoiceDate);

        var desc = InvoiceDescriptor.CreateInvoice(inv.InvoiceNumber, invoiceDate, CurrencyCodes.EUR);
        desc.Type = isCorrection ? ZInvoiceType.Correction : ZInvoiceType.Invoice;
        desc.BusinessProcess = "urn:fdc:peppol.eu:2017:poacc:billing:01:1.0"; // BT-23, Pflicht in XRechnung (PEPPOL-EN16931-R001)
        if (isCorrection && inv.CancellationOfInvoice is { } orig)
            desc.AddInvoiceReferencedDocument(orig.InvoiceNumber, BerlinTime.LocalDate(orig.InvoiceDate));

        // BT-10 Käuferreferenz: Pflicht in XRechnung. Leitweg-ID, falls hinterlegt, sonst unsere Kundennummer.
        desc.ReferenceOrderNo = inv.Customer.EInvoiceBuyerReference ?? inv.Customer.CustomerNumber ?? inv.InvoiceNumber;

        if (!string.IsNullOrWhiteSpace(inv.Subject)) desc.AddNote(inv.Subject!);
        if (inv.TaxMode == TaxMode.SmallBusiness) desc.AddNote("Gemäß § 19 UStG wird keine Umsatzsteuer berechnet.");
        if (inv.TaxMode == TaxMode.ReverseCharge) desc.AddNote("Steuerschuldnerschaft des Leistungsempfängers (Reverse Charge).");

        // === Verkäufer (BG-4) inkl. Kontakt (BR-DE-2/5/6/7) und elektronischer Adresse (BT-34) ===
        desc.SetSeller(
            name: co.LegalName ?? co.CompanyName,
            postcode: co.ZipCode ?? "",
            city: co.City ?? "",
            street: co.Street ?? "",
            country: Country(co.Country),
            id: null);
        desc.SetSellerContact(
            name: co.ManagingDirector ?? co.LegalName ?? co.CompanyName,
            emailAddress: co.Email ?? "",
            phoneno: co.Phone ?? "");
        if (!string.IsNullOrWhiteSpace(co.Email)) desc.SetSellerElectronicAddress(co.Email!.Trim(), ElectronicAddressSchemeIdentifiers.EM);
        var sellerVatId = inv.SellerVatId ?? co.VatId;
        var sellerTaxId = inv.SellerTaxId ?? co.TaxId;
        if (!string.IsNullOrWhiteSpace(sellerVatId)) desc.AddSellerTaxRegistration(sellerVatId!.Replace(" ", ""), TaxRegistrationSchemeID.VA);
        if (!string.IsNullOrWhiteSpace(sellerTaxId)) desc.AddSellerTaxRegistration(sellerTaxId!.Trim(), TaxRegistrationSchemeID.FC);

        // === Käufer (BG-7) inkl. elektronischer Adresse (BT-49) ===
        var c = inv.Customer;
        var loc = c.Locations.FirstOrDefault(l => l.IsPrimary) ?? c.Locations.FirstOrDefault();
        var contact = c.Contacts.FirstOrDefault(x => x.IsPrimary) ?? c.Contacts.FirstOrDefault();
        desc.SetBuyer(
            name: c.CompanyName,
            postcode: loc?.ZipCode ?? "",
            city: loc?.City ?? "",
            street: loc?.Street ?? "",
            country: Country(loc?.Country),
            id: c.CustomerNumber);
        if (contact != null)
            desc.SetBuyerContact(name: contact.FullName.Trim(), emailAddress: contact.Email, phoneno: contact.Phone);
        if (!string.IsNullOrWhiteSpace(contact?.Email)) desc.SetBuyerElectronicAddress(contact!.Email.Trim(), ElectronicAddressSchemeIdentifiers.EM);
        var buyerVatId = inv.BuyerVatId ?? c.VatId;
        if (!string.IsNullOrWhiteSpace(buyerVatId)) desc.AddBuyerTaxRegistration(buyerVatId!.Replace(" ", ""), TaxRegistrationSchemeID.VA);

        // === Leistungszeitraum (BG-14) bzw. Leistungsdatum (BT-72) ===
        if (inv.BillingPeriodStart is { } ps && inv.BillingPeriodEnd is { } pe && pe > ps)
        {
            desc.BillingPeriodStart = BerlinTime.LocalDate(ps);
            desc.BillingPeriodEnd = BerlinTime.LocalDate(pe).AddDays(-1); // Periodenende ist exklusiv gespeichert
        }
        else desc.ActualDeliveryDate = invoiceDate;

        // === Zahlung (BG-16/BT-20) ===
        if (!string.IsNullOrWhiteSpace(co.Iban))
        {
            desc.SetPaymentMeans(PaymentMeansTypeCodes.SEPACreditTransfer, information: "Überweisung");
            desc.AddCreditorFinancialAccount(co.Iban!.Replace(" ", ""), string.IsNullOrWhiteSpace(co.Bic) ? null : co.Bic!.Replace(" ", ""), bankName: co.BankName);
        }
        desc.PaymentReference = inv.InvoiceNumber;
        var dueDate = BerlinTime.LocalDate(inv.DueDate);
        var terms = string.IsNullOrWhiteSpace(inv.PaymentTerms) ? $"Zahlbar bis {dueDate:dd.MM.yyyy} ohne Abzug." : inv.PaymentTerms!.Replace("#", "");
        desc.AddTradePaymentTerms(terms, dueDate < invoiceDate ? invoiceDate : dueDate);

        // === Positionen ===
        var (category, exemptionCode, exemptionText) = TaxCategory(inv.TaxMode);
        var lineNo = 0;
        decimal lineTotal = 0;
        var groups = new Dictionary<(TaxCategoryCodes Cat, decimal Pct), decimal>();
        foreach (var line in inv.Lines.OrderBy(l => l.SortOrder))
        {
            var pct = category == TaxCategoryCodes.S ? line.VatPercent : 0m;
            var cat = category == TaxCategoryCodes.S && pct == 0m ? TaxCategoryCodes.Z : category;
            var net = Invoice.Cent(line.NetTotal);
            var negativePrice = line.UnitPrice < 0;
            var qty = negativePrice ? -line.Quantity : line.Quantity;
            var price = Math.Abs(line.UnitPrice);
            var item = desc.AddTradeLineItem(
                lineID: (++lineNo).ToString(),
                name: string.IsNullOrWhiteSpace(line.Title) ? "Leistung" : line.Title,
                netUnitPrice: price,
                description: string.IsNullOrWhiteSpace(line.Description) ? null : line.Description,
                unitCode: MapUnit(line.Unit),
                billedQuantity: qty,
                lineTotalAmount: net,
                taxType: TaxTypes.VAT,
                categoryCode: cat,
                taxPercent: pct);
            if (line.DiscountPercent != 0)
            {
                // BG-27 Positionsnachlass: BT-131 = Menge × Preis − Nachlass
                var basis = Invoice.Cent(line.GrossLineAmount);
                item.AddSpecifiedTradeAllowance(CurrencyCodes.EUR, basis, basis - net, line.DiscountPercent, "Rabatt", AllowanceReasonCodes.Discount);
            }
            lineTotal += net;
            groups[(cat, pct)] = groups.GetValueOrDefault((cat, pct)) + net;
        }

        // === Steueraufschlüsselung (BG-23) und Summen (BG-22) ===
        decimal taxTotal = 0;
        foreach (var ((cat, pct), basis) in groups)
        {
            var tax = Math.Round(basis * pct / 100m, 2, MidpointRounding.AwayFromZero);
            taxTotal += tax;
            if (cat == TaxCategoryCodes.Z)
                desc.AddApplicableTradeTax(basis, 0m, 0m, TaxTypes.VAT, TaxCategoryCodes.Z);
            else
                desc.AddApplicableTradeTax(basis, pct, tax, TaxTypes.VAT, cat,
                    exemptionReasonCode: exemptionCode, exemptionReason: exemptionText);
        }
        var grand = lineTotal + taxTotal;
        desc.SetTotals(
            lineTotalAmount: lineTotal,
            taxBasisAmount: lineTotal,
            taxTotalAmount: taxTotal,
            grandTotalAmount: grand,
            duePayableAmount: grand);
        return desc;
    }

    private static (TaxCategoryCodes Cat, TaxExemptionReasonCodes? Code, string? Text) TaxCategory(TaxMode mode) => mode switch
    {
        TaxMode.SmallBusiness => (TaxCategoryCodes.E, null, "Kleinunternehmer gemäß § 19 UStG"),
        TaxMode.ReverseCharge => (TaxCategoryCodes.AE, TaxExemptionReasonCodes.VATEX_EU_AE, "Steuerschuldnerschaft des Leistungsempfängers"),
        _ => (TaxCategoryCodes.S, null, null),
    };

    internal static QuantityCodes MapUnit(string? unit) => (unit ?? "").Trim().ToUpperInvariant() switch
    {
        "H" or "STD" or "STD." or "HUR" or "STUNDE" or "STUNDEN" => QuantityCodes.HUR,
        "D" or "DAY" or "TAG" or "TAGE" or "PT" or "PERSONENTAG" or "PERSONENTAGE" => QuantityCodes.DAY,
        "MON" or "MONAT" or "MONATE" => QuantityCodes.MON,
        "JAHR" or "JAHRE" or "ANN" => QuantityCodes.ANN,
        "PAUSCHALE" or "PAUSCHAL" or "PSCH" or "LS" => QuantityCodes.LS,
        _ => QuantityCodes.H87, // Stück
    };

    private static CountryCodes Country(string? country) => (country ?? "").Trim().ToUpperInvariant() switch
    {
        "" or "DE" or "DEUTSCHLAND" or "GERMANY" => CountryCodes.DE,
        "AT" or "ÖSTERREICH" or "OESTERREICH" or "AUSTRIA" => CountryCodes.AT,
        "CH" or "SCHWEIZ" or "SWITZERLAND" => CountryCodes.CH,
        "NL" or "NIEDERLANDE" or "NETHERLANDS" => CountryCodes.NL,
        "BE" or "BELGIEN" or "BELGIUM" => CountryCodes.BE,
        "FR" or "FRANKREICH" or "FRANCE" => CountryCodes.FR,
        "LU" or "LUXEMBURG" or "LUXEMBOURG" => CountryCodes.LU,
        "IT" or "ITALIEN" or "ITALY" => CountryCodes.IT,
        "ES" or "SPANIEN" or "SPAIN" => CountryCodes.ES,
        "PL" or "POLEN" or "POLAND" => CountryCodes.PL,
        "DK" or "DÄNEMARK" or "DENMARK" => CountryCodes.DK,
        "TR" or "TÜRKEI" or "TUERKEI" or "TURKEY" => CountryCodes.TR,
        "GB" or "UK" or "GROSSBRITANNIEN" or "VEREINIGTES KÖNIGREICH" => CountryCodes.GB,
        "US" or "USA" => CountryCodes.US,
        _ => CountryCodes.DE,
    };
}
