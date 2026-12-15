using GentleSuite.Application.DTOs;
using GentleSuite.Application.Interfaces;
using GentleSuite.Domain.Enums;
using GentleSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace GentleSuite.Infrastructure.Services;

/// <summary>Zahlungs-Monitoring (docs/mollie-api-contract.md §3): letzter Abrechnungs-/Abgleichslauf und eine
/// Liste konkreter Probleme, damit ausbleibende Einzüge nicht erst beim Kunden auffallen.</summary>
public class PaymentMonitoringService : IPaymentMonitoringService
{
    private readonly AppDbContext _db;
    public PaymentMonitoringService(AppDbContext db) { _db = db; }

    private static readonly string[] InFlight = { "open", "pending", "authorized" };
    private static readonly string[] Failed = { "failed", "expired", "canceled" };

    public async Task<PaymentMonitoringDto> GetPaymentMonitoringAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var today = BerlinTime.Today;
        var issues = new List<PaymentIssueDto>();

        var lastBilling = await _db.JobRunLogs.AsNoTracking().Where(j => j.JobName == "subscription-billing").OrderByDescending(j => j.StartedAt).FirstOrDefaultAsync(ct);
        var lastBillingSuccess = await _db.JobRunLogs.AsNoTracking().Where(j => j.JobName == "subscription-billing" && j.FinishedAt != null).OrderByDescending(j => j.StartedAt).FirstOrDefaultAsync(ct);
        var lastReconcile = await _db.JobRunLogs.AsNoTracking().Where(j => j.JobName == "mandate-reconcile").OrderByDescending(j => j.StartedAt).FirstOrDefaultAsync(ct);

        if (lastBillingSuccess == null)
            issues.Add(new("warning", "billing-job-stale", "Noch kein Abrechnungslauf protokolliert", "Der tägliche Abrechnungslauf (06:00) hat seit dem Update noch nicht stattgefunden.", null, null, null, null));
        else if (now - lastBillingSuccess.StartedAt > TimeSpan.FromHours(30))
            issues.Add(new("critical", "billing-job-stale", $"Abrechnungslauf seit {(int)(now - lastBillingSuccess.StartedAt).TotalHours} h nicht gelaufen",
                "Hangfire-Job 'subscription-billing' prüfen (Server/App-Pool gestoppt?).", null, null, null, lastBillingSuccess.StartedAt));
        if (lastBilling != null && (!lastBilling.Succeeded || lastBilling.Failures > 0) && lastBilling.FinishedAt != null)
            issues.Add(new("critical", "billing-job-failed", $"Letzter Abrechnungslauf mit {lastBilling.Failures} Fehler(n)", Truncate(lastBilling.Error), null, null, null, lastBilling.StartedAt));
        else if (lastBilling != null && lastBilling.FinishedAt == null && now - lastBilling.StartedAt > TimeSpan.FromHours(2))
            issues.Add(new("critical", "billing-job-failed", "Abrechnungslauf wurde nicht beendet", "Der Lauf ist abgebrochen (Absturz/Neustart während des Laufs).", null, null, null, lastBilling.StartedAt));

        var invoices = await _db.Invoices.AsNoTracking()
            .Where(i => i.SubscriptionId != null && i.Status != InvoiceStatus.Paid && i.Status != InvoiceStatus.Cancelled && i.Status != InvoiceStatus.Draft &&
                        (i.PaymentCollectionStatus != null || i.ChargedBackAt != null))
            .Select(i => new { i.Id, i.InvoiceNumber, i.SubscriptionId, CustomerName = i.Customer.CompanyName, i.Status, i.PaymentCollectionStatus, i.PaymentCollectionDueDate, i.CollectionAttemptCount, i.ChargedBackAt, i.ChargebackAmount, i.GrossTotal,
                MandateStatus = _db.CustomerSubscriptions.IgnoreQueryFilters().Where(s => s.Id == i.SubscriptionId).Select(s => s.MollieMandateStatus).FirstOrDefault() })
            .ToListAsync(ct);
        foreach (var i in invoices)
        {
            if (i.ChargedBackAt != null)
                issues.Add(new("critical", "chargeback", $"Rücklastschrift {i.InvoiceNumber}", $"{i.ChargebackAmount ?? i.GrossTotal:N2} € zurückgebucht — Kunde kontaktieren.", i.CustomerName, i.SubscriptionId, i.Id, i.ChargedBackAt));
            else if (i.PaymentCollectionStatus == "scheduled" && i.PaymentCollectionDueDate < today &&
                     !string.Equals(i.MandateStatus, "valid", StringComparison.OrdinalIgnoreCase))
                issues.Add(new("critical", "collection-no-mandate", $"Einzug {i.InvoiceNumber} wartet auf neue Zahlungsart",
                    "Das Mollie-Mandat ist ungültig oder wurde widerrufen (z. B. Karte von der Bank abgelehnt). Dem Kunden den Einrichtungslink senden – danach wird automatisch eingezogen.",
                    i.CustomerName, i.SubscriptionId, i.Id, i.PaymentCollectionDueDate));
            else if (i.PaymentCollectionStatus == "scheduled" && i.PaymentCollectionDueDate < today)
                issues.Add(new("critical", "collection-overdue", $"Einzug {i.InvoiceNumber} überfällig", $"Geplant für {i.PaymentCollectionDueDate:dd.MM.yyyy}, aber noch nicht gestartet.", i.CustomerName, i.SubscriptionId, i.Id, i.PaymentCollectionDueDate));
            else if (i.PaymentCollectionStatus != null && InFlight.Contains(i.PaymentCollectionStatus) && i.PaymentCollectionDueDate != null && AddBusinessDays(i.PaymentCollectionDueDate.Value, 5) < now)
                issues.Add(new("warning", "collection-stuck", $"Einzug {i.InvoiceNumber} hängt", $"Status '{i.PaymentCollectionStatus}' seit mehr als 5 Werktagen.", i.CustomerName, i.SubscriptionId, i.Id, i.PaymentCollectionDueDate));
            else if (i.PaymentCollectionStatus != null && Failed.Contains(i.PaymentCollectionStatus))
                issues.Add(new("critical", "collection-failed", $"Einzug {i.InvoiceNumber} endgültig fehlgeschlagen", $"{i.CollectionAttemptCount} Versuche — manuell nachverfolgen.", i.CustomerName, i.SubscriptionId, i.Id, i.PaymentCollectionDueDate));
            else if (i.PaymentCollectionStatus == "scheduled" && i.CollectionAttemptCount > 0)
                issues.Add(new("warning", "collection-failed", $"Einzug {i.InvoiceNumber} fehlgeschlagen, erneuter Versuch geplant", $"Versuch {i.CollectionAttemptCount + 1} am {i.PaymentCollectionDueDate:dd.MM.yyyy}.", i.CustomerName, i.SubscriptionId, i.Id, i.PaymentCollectionDueDate));
        }

        var subs = await _db.CustomerSubscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(s => !s.IsDeleted && !s.Customer.IsDeleted &&
                        s.Status != SubscriptionStatus.Cancelled && s.Status != SubscriptionStatus.Expired && s.Status != SubscriptionStatus.Completed)
            .Include(s => s.Customer).Include(s => s.Plan)
            .ToListAsync(ct);
        foreach (var s in subs)
        {
            // Zahlungsart Überweisung braucht kein Mandat → keine Mandats-Warnungen.
            var mandateValid = SubscriptionPayment.IsPaymentReady(s);
            var title = s.InstallmentSourceTitle ?? s.Plan?.Name ?? "Abo";
            if (!mandateValid && s.Status != SubscriptionStatus.Paused && now - s.CreatedAt > TimeSpan.FromDays(3))
                issues.Add(new("warning", "mandate-missing", $"Mandat fehlt: {title}", s.MollieMandateStatus == "pending" ? "Mandat wird von Mollie/Bank noch geprüft." : "Kunde hat die Zahlungsart noch nicht eingerichtet.", s.Customer.CompanyName, s.Id, null, s.CreatedAt));            if (!mandateValid && !string.IsNullOrWhiteSpace(s.LastSetupError) && s.LastSetupAttemptAt != null && now - s.LastSetupAttemptAt.Value < TimeSpan.FromDays(14))
            {
                var method = s.LastSetupAttemptMethod == "card" ? "Karte" : s.LastSetupAttemptMethod == "iban" ? "IBAN" : s.LastSetupAttemptMethod ?? "unbekannt";
                issues.Add(new("warning", "mandate-setup-failed", $"Einrichtung fehlgeschlagen: {title}",
                    Truncate($"Letzter Versuch per {method} ({s.SetupAttemptCount ?? 1}×): {s.LastSetupError}"), s.Customer.CompanyName, s.Id, null, s.LastSetupAttemptAt));
            }
            if (!mandateValid && string.Equals(s.MandateEmailStatus, "failed", StringComparison.OrdinalIgnoreCase))
                issues.Add(new("warning", "mandate-email-failed", $"Mandats-E-Mail fehlgeschlagen: {title}", s.MandateEmailLastError, s.Customer.CompanyName, s.Id, null, s.MandateEmailSentAt ?? s.UpdatedAt));
            if (mandateValid && s.Status != SubscriptionStatus.Paused && (s.BillingAuthorizedAt == null || s.Status == SubscriptionStatus.PendingConfirmation))
                issues.Add(new("warning", "authorization-missing", $"Abrechnung nicht freigegeben: {title}", "Mandat ist gültig, aber die Abrechnung wurde nie freigegeben (\"Rechnung jetzt senden\" bzw. Rechnung zum Angebot erstellen).", s.Customer.CompanyName, s.Id, null, s.CreatedAt));
        }

        var limit = await SmallBusinessLimit.ComputeAsync(_db, ct);
        if (limit.Applies && limit.Level is "warning" or "critical" && limit.Title != null)
            issues.Add(new(limit.Level, "small-business-limit", limit.Title, limit.Message, null, null, null, now));

        var embedErrors = await _db.JobRunLogs.AsNoTracking().Where(j => j.JobName == "einvoice-embed" && !j.Succeeded && j.StartedAt > now.AddDays(-7)).ToListAsync(ct);
        if (embedErrors.Count > 0)
        {
            var numbers = string.Join(", ", embedErrors.Select(e => e.Reference).Where(r => r != null).Distinct().Take(8));
            issues.Add(new("warning", "einvoice-embed-failed", $"E-Rechnung bei {embedErrors.Select(e => e.Reference).Distinct().Count()} Rechnung(en) nicht eingebettet",
                $"Für diese Rechnungen wurde die PDF ohne eingebettete E-Rechnung erzeugt (in 7 Tagen): {numbers}. PDF erneut erzeugen bzw. neu senden, sobald behoben. Letzter Fehler: {Truncate(embedErrors.OrderByDescending(e => e.StartedAt).First().Error)}",
                null, null, null, embedErrors.Min(e => e.StartedAt)));
        }

        var webhookErrors = await _db.JobRunLogs.AsNoTracking().Where(j => j.JobName == "mollie-webhook" && !j.Succeeded && j.StartedAt > now.AddHours(-24)).ToListAsync(ct);
        if (webhookErrors.Count > 0)
            issues.Add(new("warning", "webhook-errors", $"{webhookErrors.Count} Mollie-Webhook-Fehler in 24 h", Truncate(webhookErrors.OrderByDescending(e => e.StartedAt).First().Error), null, null, null, webhookErrors.Min(e => e.StartedAt)));

        // Mail delivery: invoices, setup links and reminders all depend on SMTP. A broken password once went unnoticed
        // for two weeks, so a failing newest mail is critical; isolated failures in the last 72 h are a warning.
        var recentMails = await _db.EmailLogs.AsNoTracking()
            .Where(e => e.CreatedAt > now.AddHours(-72))
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => new { e.CreatedAt, e.Status, e.To, e.Subject, e.Error })
            .ToListAsync(ct);
        var failedMails = recentMails.Where(e => e.Status == EmailStatus.Failed).ToList();
        if (failedMails.Count > 0)
        {
            var latestFailure = failedMails[0];
            var recipients = string.Join(", ", failedMails.Select(e => e.To).Distinct().Take(5));
            if (recentMails[0].Status == EmailStatus.Failed)
            {
                var lastSuccess = recentMails.FirstOrDefault(e => e.Status == EmailStatus.Sent)?.CreatedAt;
                var since = failedMails.Where(e => lastSuccess == null || e.CreatedAt > lastSuccess).Min(e => e.CreatedAt);
                issues.Add(new("critical", "mail-delivery-failed", "Mailversand gestört – die letzte E-Mail ist fehlgeschlagen",
                    Truncate($"{latestFailure.Error} · betroffen: {recipients}"), null, null, null, since));
            }
            else
                issues.Add(new("warning", "mail-delivery-failed", $"{failedMails.Count} E-Mail(s) in 72 h fehlgeschlagen",
                    Truncate($"Zuletzt: „{latestFailure.Subject}“ an {latestFailure.To} – {latestFailure.Error}"), null, null, null, failedMails.Min(e => e.CreatedAt)));
        }

        var order = new Dictionary<string, int> { ["critical"] = 0, ["warning"] = 1, ["info"] = 2 };
        issues = issues.OrderBy(i => order[i.Severity]).ThenBy(i => i.Since ?? now).ToList();

        return new PaymentMonitoringDto(
            lastBilling == null ? null : new BillingRunDto(lastBilling.StartedAt, lastBilling.FinishedAt, lastBilling.Succeeded, lastBilling.InvoicesCreated, lastBilling.CollectionsStarted, lastBilling.Failures, lastBilling.Error),
            lastReconcile == null ? null : new MandateReconcileRunDto(lastReconcile.StartedAt, lastReconcile.FinishedAt, lastReconcile.Succeeded, lastReconcile.Updated, lastReconcile.Error),
            issues,
            new PaymentIssueCountsDto(issues.Count(i => i.Severity == "critical"), issues.Count(i => i.Severity == "warning"), issues.Count(i => i.Severity == "info")));
    }

    private static DateTimeOffset AddBusinessDays(DateTimeOffset date, int days)
    {
        while (days > 0)
        {
            date = date.AddDays(1);
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) days--;
        }
        return date;
    }

    private static string? Truncate(string? text) => text == null ? null : text.Length > 500 ? text[..500] + " …" : text;
}
