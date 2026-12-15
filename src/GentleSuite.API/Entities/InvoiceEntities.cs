using GentleSuite.Domain.Enums;

namespace GentleSuite.Domain.Entities;

/// <summary>
/// GoBD-konforme Rechnung nach §14 UStG
/// - Fortlaufende, nicht änderbare Rechnungsnummer
/// - Hash-Chain für Revisionssicherheit
/// - Nach Finalisierung: nur Storno möglich
/// </summary>
public class Invoice : GobdEntity
{
    /// <summary>§14b Abs. 1 S. 1 UStG n.F. (Viertes Bürokratieentlastungsgesetz, ab 1.1.2025): 8 statt vormals 10 Jahre.</summary>
    public const int RetentionYears = 8;

    // === Pflichtangaben §14 UStG ===
    public string InvoiceNumber { get; set; } = string.Empty;  // Fortlaufend, unveränderbar
    public InvoiceType Type { get; set; } = InvoiceType.Standard;
    public Guid CustomerId { get; set; }
    public Customer Customer { get; set; } = null!;
    public Guid? QuoteId { get; set; }
    public Quote? Quote { get; set; }
    public Guid? SubscriptionId { get; set; }
    public CustomerSubscription? Subscription { get; set; }
    public DateTimeOffset? BillingPeriodStart { get; set; } // fuer wiederkehrende Rechnungen
    public DateTimeOffset? BillingPeriodEnd { get; set; }   // fuer wiederkehrende Rechnungen
    public Guid? CancellationOfInvoiceId { get; set; }  // For Storno-Rechnung
    public Invoice? CancellationOfInvoice { get; set; }

    public InvoiceStatus Status { get; set; } = InvoiceStatus.Draft;
    public TaxMode TaxMode { get; set; } = TaxMode.Standard;

    // === Dates ===
    public DateTimeOffset InvoiceDate { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset DueDate { get; set; }
    public DateTimeOffset? PaidAt { get; set; }

    // === Tax (§14 UStG) ===
    public string? SellerTaxId { get; set; }      // Our Steuernummer
    public string? SellerVatId { get; set; }       // Our USt-IdNr.
    public string? BuyerVatId { get; set; }        // Customer USt-IdNr (for reverse charge)

    // === Amounts ===
    public decimal NetTotal { get; set; }           // Netto
    public decimal VatAmount { get; set; }          // MwSt Betrag
    public decimal GrossTotal { get; set; }         // Brutto
    public decimal VatRate { get; set; } = 19m;

    // === Text ===
    public string? Subject { get; set; }
    public string? IntroText { get; set; }
    public string? OutroText { get; set; }
    public string? Notes { get; set; }
    public string? PaymentTerms { get; set; }

    // === Reminder ===
    public bool ReminderStop { get; set; }       // Mahnstopp auf Rechnungsebene
    public ReminderLevel? LastReminderLevel { get; set; }
    public DateTimeOffset? LastReminderSentAt { get; set; }

    // === SmallBusiness / Reverse Charge ===
    public string? SmallBusinessNote { get; set; }  // "Gemäß § 19 UStG wird keine Umsatzsteuer berechnet."
    public string? ReverseChargeNote { get; set; }  // "Steuerschuldnerschaft des Leistungsempfängers."

    // === External system integration (e.g. GentleBook subscription payments) ===
    // Idempotency key for invoices created by an external payment event — prevents
    // duplicate invoices when the calling system retries the same payment notification.
    public string? ExternalPaymentReference { get; set; }
    public string? PaymentCollectionStatus { get; set; }
    public DateTimeOffset? PaymentCollectionDueDate { get; set; }
    // Counts terminal Mollie failures (failed/expired/canceled) for this invoice's recurring
    // collection. Once MaxCollectionAttempts is reached, the invoice stops being retried
    // automatically and is escalated to InvoiceStatus.Overdue for manual follow-up.
    public int CollectionAttemptCount { get; set; }
    // Mollie meldet Rücklastschriften nicht als eigenen Status, sondern über amountChargedBack einer "paid"-Zahlung.
    public DateTimeOffset? ChargedBackAt { get; set; }
    public decimal? ChargebackAmount { get; set; }

    public List<InvoiceLine> Lines { get; set; } = new();
    public List<InvoicePayment> Payments { get; set; } = new();

    /// <summary>Summen auf volle Cent: Positionen netto gerundet, Umsatzsteuer je Steuersatz aus der gerundeten
    /// Netto-Summe (wie in der E-Rechnung, EN 16931 BR-CO-14) — PDF, Datenbank und XML zeigen denselben Betrag.</summary>
    public void RecalculateTotals()
    {
        NetTotal = Lines.Sum(l => Cent(l.NetTotal));
        if (TaxMode == TaxMode.SmallBusiness || TaxMode == TaxMode.ReverseCharge)
        {
            VatAmount = 0;
            GrossTotal = NetTotal;
        }
        else
        {
            VatAmount = VatByRate(Lines).Sum(g => g.Vat);
            GrossTotal = NetTotal + VatAmount;
        }
    }

    public static decimal Cent(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    /// <summary>Steueraufschlüsselung je Satz: Netto = Summe der auf Cent gerundeten Positionen, Steuer = gerundet daraus.</summary>
    public static List<(decimal Pct, decimal Net, decimal Vat)> VatByRate(IEnumerable<InvoiceLine> lines) => lines
        .GroupBy(l => l.VatPercent)
        .Select(g => { var net = g.Sum(l => Cent(l.NetTotal)); return ((decimal)g.Key, net, Cent(net * g.Key / 100m)); })
        .OrderByDescending(g => g.Item1)
        .ToList();
}

public class InvoiceLine : BaseEntity
{
    public Guid InvoiceId { get; set; }
    public Invoice Invoice { get; set; } = null!;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Unit { get; set; } = "Stk.";
    public decimal Quantity { get; set; } = 1;
    public decimal UnitPrice { get; set; }      // Netto-Einzelpreis
    public int VatPercent { get; set; } = 19;   // 19, 7, or 0
    public int SortOrder { get; set; }
    public int LineType { get; set; }
    public decimal DiscountPercent { get; set; } = 0;

    /// <summary>Menge × Preis vor Rabatt.</summary>
    public decimal GrossLineAmount => Quantity * UnitPrice;
    /// <summary>Positionsnetto nach Positionsrabatt (DiscountPercent).</summary>
    public decimal NetTotal => DiscountPercent == 0 ? GrossLineAmount : GrossLineAmount * (1 - DiscountPercent / 100m);
    public decimal VatAmount => NetTotal * (VatPercent / 100m);
    public decimal GrossTotal => NetTotal + VatAmount;
}

/// <summary>Payment tracking for partial/full payments</summary>
public class InvoicePayment : BaseEntity
{
    public Guid InvoiceId { get; set; }
    public Invoice Invoice { get; set; } = null!;
    public decimal Amount { get; set; }
    public DateTimeOffset PaymentDate { get; set; }
    public string? PaymentMethod { get; set; }  // Überweisung, PayPal, Bar, etc.
    public string? Reference { get; set; }       // Transaktions-ID
    public string? Note { get; set; }
    public Guid? BankTransactionId { get; set; }
}

/// <summary>Separate VAT summary for multi-rate invoices</summary>
public class InvoiceVatSummary
{
    public int VatPercent { get; set; }
    public decimal NetAmount { get; set; }
    public decimal VatAmount { get; set; }
    public decimal GrossAmount { get; set; }
}

/// <summary>One row per Mollie payment that ended in failed/expired/canceled for an invoice — makes the
/// CollectionAttemptCount increment idempotent when Mollie delivers the same webhook more than once.</summary>
public class InvoicePaymentAttempt : BaseEntity
{
    public Guid InvoiceId { get; set; }
    public Invoice Invoice { get; set; } = null!;
    public string MolliePaymentId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? FailureReason { get; set; }
}

/// <summary>Protocol of background runs (billing, mandate reconcile) and webhook errors for the payment monitoring.</summary>
public class JobRunLog : BaseEntity
{
    public string JobName { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public bool Succeeded { get; set; }
    public int InvoicesCreated { get; set; }
    public int CollectionsStarted { get; set; }
    public int Failures { get; set; }
    public int Updated { get; set; }
    public string? Reference { get; set; }
    public string? Error { get; set; }
}
