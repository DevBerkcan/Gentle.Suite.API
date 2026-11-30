using GentleSuite.Domain.Entities;
using GentleSuite.Domain.Enums;
using GentleSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace GentleSuite.Infrastructure.Services;

/// <summary>Zahlungsart einer Serienrechnung: Mollie-Einzug (braucht ein gültiges Mandat) oder Überweisung durch
/// den Kunden (Rechnung wird nur erstellt und versendet, kein Mandat, kein Einzug).</summary>
public static class SubscriptionPayment
{
    public static bool IsTransfer(CustomerSubscription s) => s.PaymentMethod == SubscriptionPaymentMethod.Transfer;

    /// <summary>Darf abgerechnet/aktiviert werden: bei Überweisung immer, bei Mollie erst mit gültigem Mandat.</summary>
    public static bool IsPaymentReady(CustomerSubscription s) =>
        IsTransfer(s) || string.Equals(s.MollieMandateStatus, "valid", StringComparison.OrdinalIgnoreCase);

    /// <summary>Setzt die Zahlungsart. Ein noch ausstehendes Abo mit B2B-Bestätigung wartet bei Überweisung auf
    /// kein Mandat mehr und wird daher aktiv (die Abrechnung startet trotzdem erst mit der Freigabe).</summary>
    public static void Apply(CustomerSubscription s, SubscriptionPaymentMethod method)
    {
        s.PaymentMethod = method;
        if (method == SubscriptionPaymentMethod.Transfer && s.Status == SubscriptionStatus.PendingConfirmation && s.BusinessCustomerConfirmed)
        {
            s.Status = SubscriptionStatus.Active;
            s.ConfirmedAt ??= DateTimeOffset.UtcNow;
        }
    }

    public static bool IsEnded(CustomerSubscription s) => s.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Expired;

    /// <summary>Stoppt noch nicht gestartete Mollie-Einzüge ("scheduled") eines Abos — z. B. bei Kündigung oder Wechsel auf
    /// Überweisung. Die Rechnung selbst bleibt unverändert offen (Storno/Überweisung entscheidet das Team); bereits bei der
    /// Bank liegende Einzüge (open/pending/authorized) lassen sich nicht mehr zurückholen und laufen zu Ende.
    /// Speichert nicht — der Aufrufer ruft SaveChanges. Gibt die betroffenen Rechnungsnummern zurück.</summary>
    public static async Task<List<string>> StopScheduledCollectionsAsync(AppDbContext db, Guid subscriptionId, CancellationToken ct)
    {
        var scheduled = await db.Invoices.Where(i => i.SubscriptionId == subscriptionId && i.PaymentCollectionStatus == "scheduled" &&
            i.Status != InvoiceStatus.Paid && i.Status != InvoiceStatus.Cancelled).ToListAsync(ct);
        foreach (var inv in scheduled)
        {
            inv.PaymentCollectionStatus = null;
            inv.PaymentCollectionDueDate = null;
        }
        return scheduled.Select(i => i.InvoiceNumber).ToList();
    }

    /// <summary>Text für die Zahlungsbedingungen einer Überweisungs-Rechnung.</summary>
    public static string TransferTerms(decimal grossTotal, DateTimeOffset dueDate, string invoiceNumber) =>
        $"Bitte überweisen Sie den Rechnungsbetrag von {grossTotal.ToString("N2", System.Globalization.CultureInfo.GetCultureInfo("de-DE"))} € bis zum {dueDate:dd.MM.yyyy} " +
        $"unter Angabe der Rechnungsnummer {invoiceNumber} auf das unten genannte Konto.";
}
