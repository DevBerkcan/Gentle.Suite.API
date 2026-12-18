using AutoMapper;
using GentleSuite.Application.DTOs;
using GentleSuite.Application.Interfaces;
using GentleSuite.Domain.Entities;
using GentleSuite.Domain.Enums;
using GentleSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using System.IO.Compression;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GentleSuite.Infrastructure.Services;

// === CurrentUser ===
public class CurrentUserService : ICurrentUserService
{
    private readonly IHttpContextAccessor _http;
    public CurrentUserService(IHttpContextAccessor http) { _http = http; }
    public string? UserId => _http.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier);
    public string? UserName => _http.HttpContext?.User.FindFirstValue(ClaimTypes.Name);
    public string? Email => _http.HttpContext?.User.FindFirstValue(ClaimTypes.Email);
    public bool IsAuthenticated => _http.HttpContext?.User.Identity?.IsAuthenticated ?? false;
    public bool IsInRole(string role) => _http.HttpContext?.User.IsInRole(role) ?? false;
}

// === Customer ===
public class CustomerServiceImpl : ICustomerService
{
    private readonly AppDbContext _db; private readonly IMapper _m; private readonly IOnboardingService _ob; private readonly IEmailService _em; private readonly IActivityLogService _act; private readonly INumberSequenceService _seq; private readonly string _frontendBaseUrl; private readonly NoteSecretProtector _sec;
    public CustomerServiceImpl(AppDbContext db, IMapper m, IOnboardingService ob, IEmailService em, IActivityLogService act, INumberSequenceService seq, Microsoft.Extensions.Configuration.IConfiguration config, NoteSecretProtector sec) { _sec = sec; _db = db; _m = m; _ob = ob; _em = em; _act = act; _seq = seq; _frontendBaseUrl = config["FrontendBaseUrl"] ?? "http://localhost:3000"; }

    public async Task<PagedResult<CustomerListDto>> GetCustomersAsync(PaginationParams p, CustomerStatus? status, Guid? serviceId, CancellationToken ct)
    {
        var q = _db.Customers.Include(c => c.Contacts).Include(c => c.Locations).Include(c => c.Projects).Include(c => c.DesiredServices).Include(c => c.Invoices).ThenInclude(i => i.Payments).AsQueryable();
        if (status.HasValue) q = q.Where(c => c.Status == status.Value);
        if (serviceId.HasValue) q = q.Where(c => c.DesiredServices.Any(s => s.Id == serviceId.Value));
        if (!string.IsNullOrWhiteSpace(p.Search)) q = q.Where(c => c.CompanyName.ToLower().Contains(p.Search.ToLower()) || (c.CustomerNumber != null && c.CustomerNumber.ToLower().Contains(p.Search.ToLower())));
        var sortBy = p.SortBy?.ToLower();
        q = sortBy switch { "name" => p.SortDesc ? q.OrderByDescending(c => c.CompanyName) : q.OrderBy(c => c.CompanyName), _ => q.OrderByDescending(c => c.CreatedAt) };
        var total = await q.CountAsync(ct);
        var items = await q.Skip((p.Page-1)*p.PageSize).Take(p.PageSize).ToListAsync(ct);
        var dtos = items.Select(c => {
            var primary = c.Contacts.FirstOrDefault(x => x.IsPrimary) ?? c.Contacts.FirstOrDefault();
            var loc = c.Locations.FirstOrDefault(x => x.IsPrimary) ?? c.Locations.FirstOrDefault();
            var revenue = c.Invoices.SelectMany(i => i.Payments).Sum(pay => pay.Amount);
            return new CustomerListDto(c.Id, c.CompanyName, c.CustomerNumber, c.Industry, c.Status, primary != null ? $"{primary.FirstName} {primary.LastName}" : null, primary?.Email, c.Projects.Count, c.CreatedAt, loc?.Street, loc?.City, revenue);
        }).ToList();
        return new PagedResult<CustomerListDto>(dtos, total, p.Page, p.PageSize);
    }

    public async Task<CustomerDetailDto?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        var c = await _db.Customers.Include(x => x.Contacts).Include(x => x.Locations).Include(x => x.DesiredServices).FirstOrDefaultAsync(x => x.Id == id, ct);
        return c == null ? null : _m.Map<CustomerDetailDto>(c);
    }

    public async Task<CustomerDetailDto> CreateAsync(CreateCustomerRequest req, CancellationToken ct, bool sendWelcomeEmail = true, bool checkDuplicates = true)
    {
        var duplicate = checkDuplicates ? await CheckDuplicateAsync(new DuplicateCheckRequest(req.CompanyName, req.PrimaryContact.Email, req.PrimaryContact.Phone), ct) : new DuplicateCheckResultDto(false, new());
        if (duplicate.HasDuplicate) throw new ArgumentException($"Dubletten erkannt ({string.Join(", ", duplicate.Matches.Select(m => m.MatchType).Distinct())}).");

        var year = FiscalYear.Current;
        var number = await _seq.NextNumberAsync("Customer", year, "KD", 5, ct);
        var cust = new Customer { CompanyName = req.CompanyName, Industry = req.Industry, Website = req.Website, TaxId = req.TaxId, VatId = req.VatId, Status = CustomerStatus.Lead, CustomerNumber = number, DataSource = req.DataSource, DataSourceNote = req.DataSourceNote };
        cust.Contacts.Add(new Contact { FirstName = req.PrimaryContact.FirstName, LastName = req.PrimaryContact.LastName, Email = req.PrimaryContact.Email, Phone = req.PrimaryContact.Phone, Position = req.PrimaryContact.Position, IsPrimary = true });
        if (req.PrimaryLocation != null) cust.Locations.Add(new Location { Label = req.PrimaryLocation.Label, Street = req.PrimaryLocation.Street, City = req.PrimaryLocation.City, ZipCode = req.PrimaryLocation.ZipCode, Country = req.PrimaryLocation.Country, IsPrimary = true });
        if (req.DesiredServiceIds?.Any() == true) foreach (var sid in req.DesiredServiceIds) cust.DesiredServices.Add(new CustomerService { ServiceCatalogItemId = sid });
        _db.Customers.Add(cust); await _db.SaveChangesAsync(ct);
        await _act.LogAsync(cust.Id, "Customer", cust.Id, "Created", $"Kunde '{cust.CompanyName}' angelegt", ct: ct);
        if (sendWelcomeEmail) try {
            var co = await _db.CompanySettings.FirstOrDefaultAsync(ct);
            await _em.SendTemplatedEmailAsync(req.PrimaryContact.Email, "welcome", new() {
                ["CustomerName"] = cust.CompanyName, ["ContactName"] = req.PrimaryContact.FirstName,
                ["CompanyName"] = co?.CompanyName ?? "GentleSuite", ["CompanyEmail"] = co?.Email ?? "", ["CompanyPhone"] = co?.Phone ?? ""
            }, cust.Id, ct: ct);
        } catch { }
        return (await GetByIdAsync(cust.Id, ct))!;
    }

    public async Task<CustomerDetailDto> UpdateAsync(Guid id, UpdateCustomerRequest req, CancellationToken ct)
    {
        var c = await _db.Customers.Include(x => x.Contacts).Include(x => x.Locations).Include(x => x.DesiredServices).FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        var primary = c.Contacts.FirstOrDefault(x => x.IsPrimary) ?? c.Contacts.FirstOrDefault();
        var duplicate = await CheckDuplicateAsync(new DuplicateCheckRequest(req.CompanyName, primary?.Email, primary?.Phone, id), ct);
        if (duplicate.HasDuplicate) throw new ArgumentException($"Dubletten erkannt ({string.Join(", ", duplicate.Matches.Select(m => m.MatchType).Distinct())}).");
        c.CompanyName = req.CompanyName; c.Industry = req.Industry; c.Website = req.Website; c.TaxId = req.TaxId; c.VatId = req.VatId; c.Status = req.Status;
        if (req.EInvoiceBuyerReference != null) c.EInvoiceBuyerReference = string.IsNullOrWhiteSpace(req.EInvoiceBuyerReference) ? null : req.EInvoiceBuyerReference.Trim();
        await _db.SaveChangesAsync(ct); return (await GetByIdAsync(id, ct))!;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct) { var c = await _db.Customers.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); c.IsDeleted = true; c.DeletedAt = DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); }
    public async Task<CustomerDetailDto> MarkPrivacyNoticeSentAsync(Guid id, UpdatePrivacyNoticeRequest req, CancellationToken ct)
    {
        var c = await _db.Customers.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        c.PrivacyNoticeSentAt = DateTimeOffset.UtcNow; c.PrivacyNoticeVersion = req.Version;
        await _db.SaveChangesAsync(ct);
        await _act.LogAsync(c.Id, "Customer", c.Id, "PrivacyNoticeSent", $"Datenschutzhinweis (Version {req.Version}) als bereitgestellt vermerkt", ct: ct);
        return (await GetByIdAsync(id, ct))!;
    }
    public async Task<ContactDto> AddContactAsync(Guid cid, CreateContactRequest req, CancellationToken ct) { var co = new Contact { CustomerId = cid, FirstName = req.FirstName, LastName = req.LastName, Email = req.Email, Phone = req.Phone, Position = req.Position, IsPrimary = req.IsPrimary }; _db.Contacts.Add(co); await _db.SaveChangesAsync(ct); return _m.Map<ContactDto>(co); }
    public async Task<ContactDto> UpdateContactAsync(Guid cid, Guid contactId, UpdateContactRequest req, CancellationToken ct) { var c = await _db.Contacts.FirstOrDefaultAsync(x => x.Id == contactId && x.CustomerId == cid, ct) ?? throw new KeyNotFoundException(); c.FirstName = req.FirstName; c.LastName = req.LastName; c.Email = req.Email; c.Phone = req.Phone; c.Position = req.Position; c.IsPrimary = req.IsPrimary; await _db.SaveChangesAsync(ct); return _m.Map<ContactDto>(c); }
    public async Task DeleteContactAsync(Guid cid, Guid contactId, CancellationToken ct) { var c = await _db.Contacts.FirstOrDefaultAsync(x => x.Id == contactId && x.CustomerId == cid, ct) ?? throw new KeyNotFoundException(); _db.Contacts.Remove(c); await _db.SaveChangesAsync(ct); }
    public async Task<LocationDto> AddLocationAsync(Guid cid, CreateLocationRequest req, CancellationToken ct) { var lo = new Location { CustomerId = cid, Label = req.Label, Street = req.Street, City = req.City, ZipCode = req.ZipCode, Country = req.Country, IsPrimary = req.IsPrimary }; _db.Locations.Add(lo); await _db.SaveChangesAsync(ct); return _m.Map<LocationDto>(lo); }
    public async Task<LocationDto> UpdateLocationAsync(Guid cid, Guid locId, UpdateLocationRequest req, CancellationToken ct) { var l = await _db.Locations.FirstOrDefaultAsync(x => x.Id == locId && x.CustomerId == cid, ct) ?? throw new KeyNotFoundException(); l.Label = req.Label; l.Street = req.Street; l.City = req.City; l.ZipCode = req.ZipCode; l.Country = req.Country; l.IsPrimary = req.IsPrimary; await _db.SaveChangesAsync(ct); return _m.Map<LocationDto>(l); }
    public async Task DeleteLocationAsync(Guid cid, Guid locId, CancellationToken ct) { var l = await _db.Locations.FirstOrDefaultAsync(x => x.Id == locId && x.CustomerId == cid, ct) ?? throw new KeyNotFoundException(); _db.Locations.Remove(l); await _db.SaveChangesAsync(ct); }

    public async Task<DuplicateCheckResultDto> CheckDuplicateAsync(DuplicateCheckRequest req, CancellationToken ct)
    {
        var company = Normalize(req.CompanyName);
        var email = Normalize(req.Email);
        var phone = NormalizePhone(req.Phone);

        var customers = await _db.Customers
            .Include(c => c.Contacts)
            .Where(c => !req.ExcludeCustomerId.HasValue || c.Id != req.ExcludeCustomerId.Value)
            .ToListAsync(ct);

        var matches = new List<DuplicateHitDto>();
        foreach (var c in customers)
        {
            var primary = c.Contacts.FirstOrDefault(x => x.IsPrimary) ?? c.Contacts.FirstOrDefault();
            var companyMatch = !string.IsNullOrEmpty(company) && Normalize(c.CompanyName) == company;
            var emailMatch = !string.IsNullOrEmpty(email) && c.Contacts.Any(x => Normalize(x.Email) == email);
            var phoneMatch = !string.IsNullOrEmpty(phone) && c.Contacts.Any(x => NormalizePhone(x.Phone) == phone);

            if (companyMatch) matches.Add(new DuplicateHitDto(c.Id, c.CompanyName, primary?.FullName, primary?.Email, primary?.Phone, "CompanyName"));
            if (emailMatch) matches.Add(new DuplicateHitDto(c.Id, c.CompanyName, primary?.FullName, primary?.Email, primary?.Phone, "Email"));
            if (phoneMatch) matches.Add(new DuplicateHitDto(c.Id, c.CompanyName, primary?.FullName, primary?.Email, primary?.Phone, "Phone"));
        }

        return new DuplicateCheckResultDto(matches.Count > 0, matches);
    }

    public async Task<GdprExportDto> ExportGdprAsync(Guid customerId, CancellationToken ct)
    {
        var c = await _db.Customers
            .Include(x => x.Contacts)
            .Include(x => x.Locations)
            .Include(x => x.Notes)
            .FirstOrDefaultAsync(x => x.Id == customerId, ct) ?? throw new KeyNotFoundException();

        return new GdprExportDto(
            c.Id,
            c.CompanyName,
            c.CustomerNumber,
            c.Industry,
            c.Website,
            c.TaxId,
            c.VatId,
            _m.Map<List<ContactDto>>(c.Contacts),
            _m.Map<List<LocationDto>>(c.Locations),
            c.Notes.OrderByDescending(n => n.CreatedAt).Select(n => _m.Map<CustomerNoteDto>(n) with { Content = _sec.Unprotect(n.Content) }).ToList(),
            DateTimeOffset.UtcNow
        );
    }

    public async Task EraseGdprAsync(Guid customerId, GdprEraseRequest req, CancellationToken ct)
    {
        var c = await _db.Customers
            .Include(x => x.Contacts)
            .Include(x => x.Locations)
            .Include(x => x.Notes)
            .Include(x => x.Invoices)
            .FirstOrDefaultAsync(x => x.Id == customerId, ct) ?? throw new KeyNotFoundException();

        // GoBD: a finalized invoice must remain unchanged for its full retention period, and
        // Invoice.CustomerName is read live from Customer.CompanyName (no snapshot) — so redacting
        // the company name would silently corrupt an already-issued, hash-chained document.
        var heldInvoice = c.Invoices.FirstOrDefault(i => i.IsFinalized && (i.RetentionUntil == null || i.RetentionUntil > DateTimeOffset.UtcNow));
        if (heldInvoice != null)
            throw new InvalidOperationException($"Vollständige Löschung derzeit nicht möglich: Rechnung {heldInvoice.InvoiceNumber} unterliegt noch der gesetzlichen Aufbewahrungspflicht" + (heldInvoice.RetentionUntil.HasValue ? $" bis {heldInvoice.RetentionUntil:dd.MM.yyyy}" : "") + ". Kontaktdaten und Notizen können unabhängig davon bereinigt werden (siehe unten), Firmenname/Firmendaten bleiben bis zum Fristablauf erhalten, da sie auf der Rechnung ausgewiesen sind.");

        // No retention-relevant invoice exists — safe to redact the full company-level record too.
        c.CompanyName = $"Geloeschter Kunde {c.CustomerNumber ?? c.Id.ToString()[..8]}";
        c.Industry = null;
        c.Website = null;
        c.TaxId = null;
        c.VatId = null;
        c.Status = CustomerStatus.Inactive;
        c.ReminderStop = true;

        var emailLogs = await _db.EmailLogs.Where(e => e.CustomerId == customerId).ToListAsync(ct);
        foreach (var log in emailLogs)
        {
            log.To = $"deleted+{log.Id:N}@example.invalid";
            log.Cc = null;
            log.Subject = "[GDPR entfernt]";
            log.Body = "[Inhalt entfernt]";
        }

        foreach (var contact in c.Contacts)
        {
            contact.FirstName = "GDPR";
            contact.LastName = "Deleted";
            contact.Email = $"deleted+{contact.Id:N}@example.invalid";
            contact.Phone = null;
            contact.Position = null;
            contact.IsPrimary = false;
        }

        foreach (var loc in c.Locations)
        {
            loc.Label = "Geloescht";
            loc.Street = "Geloescht";
            loc.City = "Geloescht";
            loc.ZipCode = "00000";
            loc.Country = "DE";
            loc.IsPrimary = false;
        }

        foreach (var note in c.Notes)
        {
            note.Title = "[GDPR entfernt]";
            note.Content = "[Inhalt entfernt]";
            note.IsPinned = false;
        }

        await _db.SaveChangesAsync(ct);
        await _act.LogAsync(c.Id, "Customer", c.Id, "GdprErased", $"DSGVO-Loeschung ausgefuehrt. Grund: {req.Reason}", ct: ct);
    }

    public async Task<CustomerDetailDto> CreateQuickAsync(CreateCustomerQuickRequest req, CancellationToken ct)
    {
        var token = Guid.NewGuid();
        var companyName = !string.IsNullOrWhiteSpace(req.CompanyName) ? req.CompanyName : req.Email;
        var year = FiscalYear.Current;
        var number = await _seq.NextNumberAsync("Customer", year, "KD", 5, ct);
        var cust = new Customer { CompanyName = companyName, Status = CustomerStatus.Lead, CustomerNumber = number, OnboardingToken = token };
        cust.Contacts.Add(new Contact { FirstName = "Unbekannt", LastName = "", Email = req.Email, IsPrimary = true });
        _db.Customers.Add(cust);
        await _db.SaveChangesAsync(ct);
        await _act.LogAsync(cust.Id, "Customer", cust.Id, "Created", $"Kunde per Schnellerfassung angelegt: {req.Email}", ct: ct);
        var intakeUrl = $"{_frontendBaseUrl}/intake/{token}";
        try { await _em.SendTemplatedEmailAsync(req.Email, "customer-intake", new() { ["IntakeUrl"] = intakeUrl, ["CompanyName"] = companyName }, cust.Id, ct: ct); } catch { }
        return (await GetByIdAsync(cust.Id, ct))!;
    }

    public async Task<CustomerIntakeInfoDto?> GetIntakeInfoAsync(Guid token, CancellationToken ct)
    {
        var cust = await _db.Customers.IgnoreQueryFilters().Include(c => c.Contacts).FirstOrDefaultAsync(c => c.OnboardingToken == token, ct);
        if (cust == null) return null;
        var email = cust.Contacts.FirstOrDefault(c => c.IsPrimary)?.Email ?? cust.Contacts.FirstOrDefault()?.Email ?? "";
        return new CustomerIntakeInfoDto(cust.CompanyName, email, cust.OnboardingIntakeDone);
    }

    public async Task CompleteIntakeAsync(Guid token, CustomerIntakeSubmitRequest req, CancellationToken ct)
    {
        var cust = await _db.Customers.IgnoreQueryFilters().Include(c => c.Contacts).Include(c => c.Locations).FirstOrDefaultAsync(c => c.OnboardingToken == token, ct) ?? throw new KeyNotFoundException("Ungültiger Intake-Link.");
        if (cust.OnboardingIntakeDone) throw new InvalidOperationException("Dieses Formular wurde bereits ausgefüllt.");
        cust.CompanyName = req.CompanyName;
        var contact = cust.Contacts.FirstOrDefault(c => c.IsPrimary) ?? cust.Contacts.FirstOrDefault();
        if (contact != null) { contact.FirstName = req.FirstName; contact.LastName = req.LastName; if (!string.IsNullOrWhiteSpace(req.Phone)) contact.Phone = req.Phone; }
        if (!string.IsNullOrWhiteSpace(req.Street) && !string.IsNullOrWhiteSpace(req.City))
            cust.Locations.Add(new Location { Label = "Hauptadresse", Street = req.Street ?? "", City = req.City ?? "", ZipCode = req.ZipCode ?? "", Country = req.Country ?? "Deutschland", IsPrimary = true });
        cust.OnboardingIntakeDone = true;
        await _db.SaveChangesAsync(ct);
        await _act.LogAsync(cust.Id, "Customer", cust.Id, "IntakeCompleted", $"Kunde hat Erstinformations-Formular ausgefüllt", ct: ct);
    }

    public async Task ResendIntakeAsync(Guid customerId, CancellationToken ct)
    {
        var cust = await _db.Customers.Include(c => c.Contacts).FirstOrDefaultAsync(c => c.Id == customerId, ct) ?? throw new KeyNotFoundException("Kunde nicht gefunden.");
        if (cust.OnboardingIntakeDone) throw new InvalidOperationException("Intake bereits abgeschlossen.");
        if (cust.OnboardingToken == null)
        {
            cust.OnboardingToken = Guid.NewGuid();
            await _db.SaveChangesAsync(ct);
        }
        var email = cust.Contacts.FirstOrDefault(c => c.IsPrimary)?.Email ?? cust.Contacts.FirstOrDefault()?.Email ?? throw new InvalidOperationException("Keine E-Mail-Adresse vorhanden.");
        var intakeUrl = $"{_frontendBaseUrl}/intake/{cust.OnboardingToken}";
        await _em.SendTemplatedEmailAsync(email, "customer-intake", new() { ["IntakeUrl"] = intakeUrl, ["CompanyName"] = cust.CompanyName }, cust.Id, ct: ct);
        await _act.LogAsync(cust.Id, "Customer", cust.Id, "IntakeResent", $"Intake-E-Mail erneut gesendet an {email}", ct: ct);
    }

    private static string Normalize(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();
    private static string NormalizePhone(string? value) => new string((value ?? string.Empty).Where(char.IsDigit).ToArray());
}

// === CustomerNote ===
public class CustomerNoteServiceImpl : ICustomerNoteService
{
    private readonly AppDbContext _db; private readonly IMapper _m; private readonly NoteSecretProtector _sec;
    public CustomerNoteServiceImpl(AppDbContext db, IMapper m, NoteSecretProtector sec) { _db = db; _m = m; _sec = sec; }
    // Zugangsdaten liegen verschlüsselt in der DB; nach außen geht immer Klartext (nur für angemeldete Nutzer).
    private CustomerNoteDto ToDto(CustomerNote n) => _m.Map<CustomerNoteDto>(n) with { Content = _sec.Unprotect(n.Content) };
    public async Task<List<CustomerNoteDto>> GetNotesAsync(Guid cid, CancellationToken ct) => (await _db.CustomerNotes.Where(n => n.CustomerId == cid).OrderByDescending(n => n.IsPinned).ThenByDescending(n => n.CreatedAt).ToListAsync(ct)).Select(ToDto).ToList();
    public async Task<CustomerNoteDto> CreateAsync(Guid cid, CreateNoteRequest req, CancellationToken ct) { var n = new CustomerNote { CustomerId = cid, Title = req.Title, Content = _sec.ForStorage(req.Type, req.Content), Type = req.Type, IsPinned = req.IsPinned }; _db.CustomerNotes.Add(n); await _db.SaveChangesAsync(ct); return ToDto(n); }
    public async Task<CustomerNoteDto> UpdateAsync(Guid cid, Guid nid, UpdateNoteRequest req, CancellationToken ct) { var n = await _db.CustomerNotes.FirstOrDefaultAsync(x => x.Id == nid && x.CustomerId == cid, ct) ?? throw new KeyNotFoundException(); n.Title = req.Title; n.Content = _sec.ForStorage(req.Type, req.Content); n.Type = req.Type; n.IsPinned = req.IsPinned; await _db.SaveChangesAsync(ct); return ToDto(n); }
    public async Task DeleteAsync(Guid cid, Guid nid, CancellationToken ct) { var n = await _db.CustomerNotes.FirstOrDefaultAsync(x => x.Id == nid && x.CustomerId == cid, ct) ?? throw new KeyNotFoundException(); n.IsDeleted = true; await _db.SaveChangesAsync(ct); }
}

// === Onboarding ===
public class OnboardingServiceImpl : IOnboardingService
{
    private readonly AppDbContext _db; private readonly IMapper _m;
    public OnboardingServiceImpl(AppDbContext db, IMapper m) { _db = db; _m = m; }
    public async Task<List<OnboardingWorkflowDto>> GetByCustomerAsync(Guid cid, CancellationToken ct)
    {
        var wfs = await _db.OnboardingWorkflows.Include(w => w.Template).Include(w => w.Steps.OrderBy(s => s.SortOrder)).ThenInclude(s => s.Tasks.OrderBy(t => t.SortOrder)).Where(w => w.CustomerId == cid).ToListAsync(ct);
        return _m.Map<List<OnboardingWorkflowDto>>(wfs);
    }
    public async Task<List<OnboardingWorkflowDto>> GetByProjectAsync(Guid pid, CancellationToken ct)
    {
        var wfs = await _db.OnboardingWorkflows
            .Include(w => w.Template)
            .Include(w => w.Steps.OrderBy(s => s.SortOrder))
            .ThenInclude(s => s.Tasks.OrderBy(t => t.SortOrder))
            .Where(w => w.ProjectId == pid)
            .ToListAsync(ct);
        return _m.Map<List<OnboardingWorkflowDto>>(wfs);
    }
    public async Task<List<OnboardingTemplateListDto>> GetTemplatesAsync(CancellationToken ct)
    {
        var templates = await _db.OnboardingWorkflowTemplates.Include(t => t.Steps).ToListAsync(ct);
        return templates.Select(t => new OnboardingTemplateListDto(t.Id, t.Name, t.IsDefault, t.Steps.Count)).ToList();
    }
    public async Task<OnboardingWorkflowDto> StartWorkflowAsync(Guid cid, Guid? tid = null, Guid? pid = null, CancellationToken ct = default)
    {
        var tmpl = tid.HasValue ? await _db.OnboardingWorkflowTemplates.Include(t => t.Steps.OrderBy(s => s.SortOrder)).ThenInclude(s => s.TaskTemplates.OrderBy(tt => tt.SortOrder)).FirstOrDefaultAsync(t => t.Id == tid, ct)
            : await _db.OnboardingWorkflowTemplates.Include(t => t.Steps.OrderBy(s => s.SortOrder)).ThenInclude(s => s.TaskTemplates.OrderBy(tt => tt.SortOrder)).FirstOrDefaultAsync(t => t.IsDefault, ct);
        if (tmpl == null) throw new InvalidOperationException("No template found");
        var wf = new OnboardingWorkflow { CustomerId = cid, ProjectId = pid, TemplateId = tmpl.Id, Status = OnboardingStatus.InProgress, StartedAt = DateTimeOffset.UtcNow };
        var date = DateTimeOffset.UtcNow;
        foreach (var st in tmpl.Steps.OrderBy(s => s.SortOrder))
        {
            var step = new OnboardingStep { Title = st.Title, Description = st.Description, SortOrder = st.SortOrder, DueDate = date.AddDays(st.DefaultDurationDays) };
            foreach (var tt in st.TaskTemplates.OrderBy(t => t.SortOrder)) step.Tasks.Add(new TaskItem { Title = tt.Title, Description = tt.Description, SortOrder = tt.SortOrder, DueDate = step.DueDate });
            wf.Steps.Add(step); date = date.AddDays(st.DefaultDurationDays);
        }
        _db.OnboardingWorkflows.Add(wf); await _db.SaveChangesAsync(ct);
        return _m.Map<OnboardingWorkflowDto>(wf);
    }
    public async Task UpdateStepStatusAsync(Guid sid, UpdateStepStatusRequest req, CancellationToken ct) { var s = await _db.OnboardingSteps.FindAsync(new object[] { sid }, ct) ?? throw new KeyNotFoundException(); s.Status = req.Status; if (req.Status == OnboardingStepStatus.Completed) s.CompletedAt = DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); }
    public async Task UpdateTaskStatusAsync(Guid tid, UpdateTaskStatusRequest req, CancellationToken ct) { var t = await _db.TaskItems.FindAsync(new object[] { tid }, ct) ?? throw new KeyNotFoundException(); t.Status = req.Status; if (req.Status == TaskItemStatus.Done) t.CompletedAt = DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); }

    public async Task<OnboardingTemplateDetailDto> GetTemplateByIdAsync(Guid id, CancellationToken ct)
    {
        var t = await _db.OnboardingWorkflowTemplates.Include(x => x.Steps.OrderBy(s => s.SortOrder)).ThenInclude(s => s.TaskTemplates.OrderBy(tt => tt.SortOrder)).FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        return new OnboardingTemplateDetailDto(t.Id, t.Name, t.IsDefault, t.Steps.Select(s => new OnboardingStepTemplateDto(s.Id, s.Title, s.Description, s.SortOrder, s.DefaultDurationDays, s.TaskTemplates.Select(tt => new OnboardingTaskTemplateDto(tt.Id, tt.Title, tt.Description, tt.SortOrder)).ToList())).ToList());
    }
    public async Task<OnboardingTemplateDetailDto> CreateTemplateAsync(CreateOnboardingTemplateRequest req, CancellationToken ct)
    {
        if (req.IsDefault) { var existing = await _db.OnboardingWorkflowTemplates.Where(t => t.IsDefault).ToListAsync(ct); foreach (var e in existing) e.IsDefault = false; }
        var tmpl = new OnboardingWorkflowTemplate { Name = req.Name, IsDefault = req.IsDefault };
        foreach (var s in req.Steps) { var step = new OnboardingStepTemplate { Title = s.Title, Description = s.Description, SortOrder = s.SortOrder, DefaultDurationDays = s.DefaultDurationDays }; if (s.Tasks != null) foreach (var t in s.Tasks) step.TaskTemplates.Add(new TaskItemTemplate { Title = t.Title, Description = t.Description, SortOrder = t.SortOrder }); tmpl.Steps.Add(step); }
        _db.OnboardingWorkflowTemplates.Add(tmpl); await _db.SaveChangesAsync(ct); return await GetTemplateByIdAsync(tmpl.Id, ct);
    }
    public async Task<OnboardingTemplateDetailDto> UpdateTemplateAsync(Guid id, CreateOnboardingTemplateRequest req, CancellationToken ct)
    {
        var tmpl = await _db.OnboardingWorkflowTemplates.Include(t => t.Steps).ThenInclude(s => s.TaskTemplates).FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new KeyNotFoundException();
        if (req.IsDefault && !tmpl.IsDefault) { var existing = await _db.OnboardingWorkflowTemplates.Where(t => t.IsDefault && t.Id != id).ToListAsync(ct); foreach (var e in existing) e.IsDefault = false; }
        tmpl.Name = req.Name; tmpl.IsDefault = req.IsDefault;
        foreach (var s in tmpl.Steps) _db.Set<TaskItemTemplate>().RemoveRange(s.TaskTemplates);
        _db.Set<OnboardingStepTemplate>().RemoveRange(tmpl.Steps); tmpl.Steps.Clear();
        foreach (var s in req.Steps) { var step = new OnboardingStepTemplate { Title = s.Title, Description = s.Description, SortOrder = s.SortOrder, DefaultDurationDays = s.DefaultDurationDays }; if (s.Tasks != null) foreach (var t in s.Tasks) step.TaskTemplates.Add(new TaskItemTemplate { Title = t.Title, Description = t.Description, SortOrder = t.SortOrder }); tmpl.Steps.Add(step); }
        await _db.SaveChangesAsync(ct); return await GetTemplateByIdAsync(id, ct);
    }
    public async Task DeleteTemplateAsync(Guid id, CancellationToken ct)
    {
        var tmpl = await _db.OnboardingWorkflowTemplates.Include(t => t.Steps).ThenInclude(s => s.TaskTemplates).FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new KeyNotFoundException();
        foreach (var s in tmpl.Steps) _db.Set<TaskItemTemplate>().RemoveRange(s.TaskTemplates);
        _db.Set<OnboardingStepTemplate>().RemoveRange(tmpl.Steps);
        _db.OnboardingWorkflowTemplates.Remove(tmpl); await _db.SaveChangesAsync(ct);
    }
}

// === Project ===
public class ProjectServiceImpl : IProjectService
{
    private readonly AppDbContext _db; private readonly IMapper _m; private readonly ICurrentUserService _cu; private readonly IOnboardingService _ob;
    public ProjectServiceImpl(AppDbContext db, IMapper m, ICurrentUserService cu, IOnboardingService ob) { _db = db; _m = m; _cu = cu; _ob = ob; }
    public async Task<PagedResult<ProjectListDto>> GetProjectsAsync(PaginationParams p, ProjectStatus? status, Guid? cid, CancellationToken ct)
    {
        var q = _db.Projects.Include(x => x.Customer).AsQueryable();
        if (status.HasValue) q = q.Where(x => x.Status == status.Value);
        if (cid.HasValue) q = q.Where(x => x.CustomerId == cid.Value);
        var total = await q.CountAsync(ct); var items = await q.OrderByDescending(x => x.CreatedAt).Skip((p.Page-1)*p.PageSize).Take(p.PageSize).ToListAsync(ct);
        return new PagedResult<ProjectListDto>(_m.Map<List<ProjectListDto>>(items), total, p.Page, p.PageSize);
    }
    public async Task<ProjectDetailDto?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        var p = await _db.Projects.Include(x => x.Milestones).Include(x => x.Comments.OrderByDescending(c => c.CreatedAt)).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (p == null) return null;
        var dto = _m.Map<ProjectDetailDto>(p);
        dto.TotalLoggedHours = await _db.TimeEntries.Where(t => t.ProjectId == id).SumAsync(t => t.Hours, ct);
        return dto;
    }
    public async Task<ProjectDetailDto> CreateAsync(CreateProjectRequest req, CancellationToken ct)
    {
        if (!await _db.Customers.AnyAsync(c => c.Id == req.CustomerId, ct)) throw new ArgumentException("Kunde wurde nicht gefunden.");
        if (req.OnboardingTemplateId == Guid.Empty) throw new ArgumentException("Onboarding-Template ist erforderlich.");
        if (!await _db.OnboardingWorkflowTemplates.AnyAsync(t => t.Id == req.OnboardingTemplateId, ct)) throw new ArgumentException("Onboarding-Template wurde nicht gefunden.");
        ValidateProjectDates(req.StartDate, req.DueDate);
        if (string.IsNullOrWhiteSpace(req.Name)) throw new ArgumentException("Projektname ist erforderlich.");
        var p = new Project { CustomerId = req.CustomerId, Name = req.Name, Description = req.Description, StartDate = req.StartDate, DueDate = req.DueDate, ManagerId = req.ManagerId, BudgetHours = req.BudgetHours };
        _db.Projects.Add(p);
        await _db.SaveChangesAsync(ct);
        await _ob.StartWorkflowAsync(req.CustomerId, req.OnboardingTemplateId, p.Id, ct);
        return (await GetByIdAsync(p.Id, ct))!;
    }
    public async Task<ProjectDetailDto> UpdateAsync(Guid id, UpdateProjectRequest req, CancellationToken ct) { var p = await _db.Projects.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); if (string.IsNullOrWhiteSpace(req.Name)) throw new ArgumentException("Projektname ist erforderlich."); ValidateProjectDates(req.StartDate, req.DueDate); p.Name = req.Name; p.Description = req.Description; p.Status = req.Status; p.StartDate = req.StartDate; p.DueDate = req.DueDate; p.BudgetHours = req.BudgetHours; await _db.SaveChangesAsync(ct); return (await GetByIdAsync(id, ct))!; }
    public async Task DeleteAsync(Guid id, CancellationToken ct) { var p = await _db.Projects.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); p.IsDeleted = true; p.DeletedAt = DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); }

    public async Task<MilestoneDto> AddMilestoneAsync(Guid projectId, CreateMilestoneRequest req, CancellationToken ct)
    {
        var p = await _db.Projects.FindAsync(new object[] { projectId }, ct) ?? throw new KeyNotFoundException();
        var m = new Milestone { ProjectId = projectId, Title = req.Title, SortOrder = req.SortOrder, DueDate = req.DueDate, IsCompleted = req.IsCompleted };
        _db.Set<Milestone>().Add(m); await _db.SaveChangesAsync(ct);
        return _m.Map<MilestoneDto>(m);
    }
    public async Task<MilestoneDto> UpdateMilestoneAsync(Guid milestoneId, CreateMilestoneRequest req, CancellationToken ct)
    {
        var m = await _db.Set<Milestone>().FindAsync(new object[] { milestoneId }, ct) ?? throw new KeyNotFoundException();
        m.Title = req.Title; m.SortOrder = req.SortOrder; m.DueDate = req.DueDate; m.IsCompleted = req.IsCompleted;
        await _db.SaveChangesAsync(ct); return _m.Map<MilestoneDto>(m);
    }
    public async Task DeleteMilestoneAsync(Guid milestoneId, CancellationToken ct)
    {
        var m = await _db.Set<Milestone>().FindAsync(new object[] { milestoneId }, ct) ?? throw new KeyNotFoundException();
        _db.Set<Milestone>().Remove(m); await _db.SaveChangesAsync(ct);
    }
    public async Task<ProjectCommentDto> AddCommentAsync(Guid projectId, CreateProjectCommentRequest req, CancellationToken ct)
    {
        var p = await _db.Projects.FindAsync(new object[] { projectId }, ct) ?? throw new KeyNotFoundException();
        var c = new ProjectComment { ProjectId = projectId, Content = req.Content, AuthorId = _cu.UserId, AuthorName = _cu.UserName };
        _db.Set<ProjectComment>().Add(c); await _db.SaveChangesAsync(ct);
        return _m.Map<ProjectCommentDto>(c);
    }
    public async Task<List<ProjectBoardTaskDto>> GetBoardTasksAsync(Guid projectId, CancellationToken ct)
    {
        await EnsureBoardAccessAsync(projectId, ct);
        if (!await _db.Projects.AnyAsync(x => x.Id == projectId, ct)) throw new KeyNotFoundException();
        var items = await _db.ProjectBoardTasks
            .Where(x => x.ProjectId == projectId)
            .OrderBy(x => x.Status)
            .ThenBy(x => x.SortOrder)
            .ThenBy(x => x.CreatedAt)
            .ToListAsync(ct);
        return _m.Map<List<ProjectBoardTaskDto>>(items);
    }
    public async Task<ProjectBoardTaskDto> CreateBoardTaskAsync(Guid projectId, CreateProjectBoardTaskRequest req, CancellationToken ct)
    {
        await EnsureBoardAccessAsync(projectId, ct);
        if (!await _db.Projects.AnyAsync(x => x.Id == projectId, ct)) throw new KeyNotFoundException();
        if (string.IsNullOrWhiteSpace(req.Title)) throw new ArgumentException("Task-Titel ist erforderlich.");
        var nextSortOrder = await _db.ProjectBoardTasks
            .Where(x => x.ProjectId == projectId && x.Status == req.Status)
            .Select(x => (int?)x.SortOrder)
            .MaxAsync(ct) ?? -1;
        var entity = new ProjectBoardTask
        {
            ProjectId = projectId,
            Title = req.Title.Trim(),
            Description = req.Description,
            Status = req.Status,
            SortOrder = nextSortOrder + 1,
            AssigneeName = req.AssigneeName,
            DueDate = req.DueDate,
            CreatedBy = _cu.UserName
        };
        _db.ProjectBoardTasks.Add(entity);
        await _db.SaveChangesAsync(ct);
        return _m.Map<ProjectBoardTaskDto>(entity);
    }
    public async Task<ProjectBoardTaskDto> UpdateBoardTaskAsync(Guid projectId, Guid taskId, UpdateProjectBoardTaskRequest req, CancellationToken ct)
    {
        await EnsureBoardAccessAsync(projectId, ct);
        var entity = await _db.ProjectBoardTasks.FirstOrDefaultAsync(x => x.Id == taskId && x.ProjectId == projectId, ct) ?? throw new KeyNotFoundException();
        if (string.IsNullOrWhiteSpace(req.Title)) throw new ArgumentException("Task-Titel ist erforderlich.");
        entity.Title = req.Title.Trim();
        entity.Description = req.Description;
        entity.AssigneeName = req.AssigneeName;
        entity.DueDate = req.DueDate;
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        entity.UpdatedBy = _cu.UserName;
        await _db.SaveChangesAsync(ct);
        return _m.Map<ProjectBoardTaskDto>(entity);
    }
    public async Task<ProjectBoardTaskDto> MoveBoardTaskAsync(Guid projectId, Guid taskId, MoveProjectBoardTaskRequest req, CancellationToken ct)
    {
        await EnsureBoardAccessAsync(projectId, ct);
        var entity = await _db.ProjectBoardTasks.FirstOrDefaultAsync(x => x.Id == taskId && x.ProjectId == projectId, ct) ?? throw new KeyNotFoundException();
        var previousStatus = entity.Status;

        var target = await _db.ProjectBoardTasks
            .Where(x => x.ProjectId == projectId && x.Status == req.Status && x.Id != taskId)
            .OrderBy(x => x.SortOrder)
            .ToListAsync(ct);

        var clamped = Math.Clamp(req.SortOrder, 0, target.Count);
        target.Insert(clamped, entity);
        for (var i = 0; i < target.Count; i++)
        {
            target[i].Status = req.Status;
            target[i].SortOrder = i;
            target[i].UpdatedAt = DateTimeOffset.UtcNow;
            target[i].UpdatedBy = _cu.UserName;
        }

        if (previousStatus != req.Status)
        {
            var old = await _db.ProjectBoardTasks
                .Where(x => x.ProjectId == projectId && x.Status == previousStatus && x.Id != taskId)
                .OrderBy(x => x.SortOrder)
                .ToListAsync(ct);
            for (var i = 0; i < old.Count; i++)
            {
                old[i].SortOrder = i;
                old[i].UpdatedAt = DateTimeOffset.UtcNow;
                old[i].UpdatedBy = _cu.UserName;
            }
        }

        await _db.SaveChangesAsync(ct);
        return _m.Map<ProjectBoardTaskDto>(entity);
    }
    public async Task DeleteBoardTaskAsync(Guid projectId, Guid taskId, CancellationToken ct)
    {
        await EnsureBoardAccessAsync(projectId, ct);
        var entity = await _db.ProjectBoardTasks.FirstOrDefaultAsync(x => x.Id == taskId && x.ProjectId == projectId, ct) ?? throw new KeyNotFoundException();
        var status = entity.Status;
        _db.ProjectBoardTasks.Remove(entity);
        await _db.SaveChangesAsync(ct);

        var items = await _db.ProjectBoardTasks
            .Where(x => x.ProjectId == projectId && x.Status == status)
            .OrderBy(x => x.SortOrder)
            .ToListAsync(ct);
        for (var i = 0; i < items.Count; i++) items[i].SortOrder = i;
        await _db.SaveChangesAsync(ct);
    }
    public async Task<List<TeamMemberDto>> GetMembersAsync(Guid projectId, CancellationToken ct)
    {
        await EnsureBoardAccessAsync(projectId, ct);
        if (!await _db.Projects.AnyAsync(x => x.Id == projectId, ct)) throw new KeyNotFoundException();
        var members = await _db.ProjectTeamMembers
            .Include(x => x.TeamMember)
            .Where(x => x.ProjectId == projectId)
            .OrderBy(x => x.TeamMember.FirstName)
            .ThenBy(x => x.TeamMember.LastName)
            .Select(x => x.TeamMember)
            .ToListAsync(ct);
        return members.Select(ToTeamMemberDto).ToList();
    }
    public async Task AddMemberAsync(Guid projectId, Guid teamMemberId, CancellationToken ct)
    {
        if (!await _db.Projects.AnyAsync(x => x.Id == projectId, ct)) throw new KeyNotFoundException("Projekt nicht gefunden.");
        if (!await _db.TeamMembers.AnyAsync(x => x.Id == teamMemberId && x.IsActive, ct)) throw new KeyNotFoundException("Teammitglied nicht gefunden.");
        if (await _db.ProjectTeamMembers.AnyAsync(x => x.ProjectId == projectId && x.TeamMemberId == teamMemberId, ct)) return;
        _db.ProjectTeamMembers.Add(new ProjectTeamMember { ProjectId = projectId, TeamMemberId = teamMemberId });
        await _db.SaveChangesAsync(ct);
    }
    public async Task RemoveMemberAsync(Guid projectId, Guid teamMemberId, CancellationToken ct)
    {
        var rel = await _db.ProjectTeamMembers.FirstOrDefaultAsync(x => x.ProjectId == projectId && x.TeamMemberId == teamMemberId, ct);
        if (rel == null) return;
        _db.ProjectTeamMembers.Remove(rel);
        await _db.SaveChangesAsync(ct);
    }

    private static void ValidateProjectDates(DateTimeOffset? startDate, DateTimeOffset? dueDate)
    {
        if (startDate.HasValue && dueDate.HasValue && dueDate.Value < startDate.Value) throw new ArgumentException("Projekt-Enddatum darf nicht vor dem Startdatum liegen.");
    }
    private async Task EnsureBoardAccessAsync(Guid projectId, CancellationToken ct)
    {
        var project = await _db.Projects.AsNoTracking().FirstOrDefaultAsync(x => x.Id == projectId, ct) ?? throw new KeyNotFoundException();
        if (_cu.IsInRole(Roles.Admin) || _cu.UserId == project.ManagerId) return;
        if (string.IsNullOrEmpty(_cu.UserId)) throw new UnauthorizedAccessException("Nicht angemeldet.");

        var hasMembers = await _db.ProjectTeamMembers.AnyAsync(x => x.ProjectId == projectId, ct);
        if (!hasMembers) return; // Legacy default: all authenticated users can access when no restriction is set.

        var allowed = await _db.ProjectTeamMembers
            .Include(x => x.TeamMember)
            .AnyAsync(x => x.ProjectId == projectId && x.TeamMember.AppUserId == _cu.UserId && x.TeamMember.IsActive, ct);
        if (!allowed) throw new UnauthorizedAccessException("Kein Zugriff auf dieses Projekt-Board.");
    }
    private static TeamMemberDto ToTeamMemberDto(TeamMember m) => new(m.Id, m.FirstName, m.LastName, m.FullName, m.Email, m.Phone, m.JobTitle, m.IsActive, m.AppUserId);
}

// === Subscription ===
public class SubscriptionServiceImpl : ISubscriptionService
{
    private readonly AppDbContext _db; private readonly IMapper _m; private readonly IInvoiceService _invoiceSvc; private readonly IMolliePaymentService _mollie; private readonly ILogger<SubscriptionServiceImpl> _logger; private readonly IConfiguration _configuration; private readonly IActivityLogService _activity; private readonly ICurrentUserService _cu;
    public SubscriptionServiceImpl(AppDbContext db, IMapper m, IInvoiceService invoiceSvc, IMolliePaymentService mollie, ILogger<SubscriptionServiceImpl> logger, IConfiguration configuration, IActivityLogService activity, ICurrentUserService cu) { _db = db; _m = m; _invoiceSvc = invoiceSvc; _mollie = mollie; _logger = logger; _configuration = configuration; _activity = activity; _cu = cu; }
    private int PreNotificationDays => Math.Max(1, _configuration.GetValue<int?>("Mollie:PreNotificationDays") ?? 14);
    /// <summary>Subscriptions incl. plan + customer, ignoring the soft-delete filter on the plan (a deleted plan
    /// must not make a subscription invisible) while still hiding deleted subscriptions/customers.</summary>
    private IQueryable<CustomerSubscription> SubscriptionsQuery() => _db.CustomerSubscriptions.IgnoreQueryFilters()
        .Where(s => !s.IsDeleted && !s.Customer.IsDeleted).Include(s => s.Plan).Include(s => s.Customer);
    public async Task<List<SubscriptionPlanDto>> GetPlansAsync(CancellationToken ct) => _m.Map<List<SubscriptionPlanDto>>(await _db.SubscriptionPlans.Include(p => p.IncludedServices).Include(p => p.WorkScopeRule).Include(p => p.SupportPolicy).ToListAsync(ct));
    public async Task<SubscriptionPlanDto> CreatePlanAsync(CreatePlanRequest req, CancellationToken ct) { var plan = new SubscriptionPlan { Name = req.Name, Description = req.Description, MonthlyPrice = req.MonthlyPrice, BillingCycle = req.BillingCycle, Category = req.Category, IsActive = true }; _db.SubscriptionPlans.Add(plan); await _db.SaveChangesAsync(ct); return _m.Map<SubscriptionPlanDto>(plan); }
    public async Task<SubscriptionPlanDto> UpdatePlanAsync(Guid id, UpdatePlanRequest req, CancellationToken ct) { var plan = await _db.SubscriptionPlans.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); plan.Name = req.Name; plan.Description = req.Description; plan.MonthlyPrice = req.MonthlyPrice; plan.BillingCycle = req.BillingCycle; plan.Category = req.Category; plan.IsActive = req.IsActive; await _db.SaveChangesAsync(ct); return _m.Map<SubscriptionPlanDto>(plan); }
    public async Task DeletePlanAsync(Guid id, CancellationToken ct)
    {
        var plan = await _db.SubscriptionPlans.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        // Ein gelöschter Tarif würde laufende Abos aus Abrechnung/Übersicht verschwinden lassen (Soft-Delete-Filter
        // auf der Pflicht-Navigation) — daher nur löschbar, solange kein nicht beendetes Abo darauf verweist.
        var inUse = await _db.CustomerSubscriptions.IgnoreQueryFilters().CountAsync(s => s.PlanId == id && !s.IsDeleted &&
            s.Status != SubscriptionStatus.Cancelled && s.Status != SubscriptionStatus.Expired && s.Status != SubscriptionStatus.Completed, ct);
        if (inUse > 0)
            throw new InvalidOperationException($"Der Tarif wird noch von {inUse} laufenden oder ausstehenden Abonnement(s) verwendet und kann nicht gelöscht werden. Bitte stattdessen deaktivieren.");
        plan.IsDeleted = true; plan.DeletedAt = DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct);
    }
    /// <summary>Sum of NetTotal across all Paid invoices per subscription — actual money received, not just invoiced.</summary>
    private async Task<Dictionary<Guid, decimal>> GetPaidAmountsAsync(IEnumerable<Guid> subscriptionIds, CancellationToken ct)
    {
        var ids = subscriptionIds.ToList();
        if (ids.Count == 0) return new Dictionary<Guid, decimal>();
        return await _db.Invoices
            .Where(i => i.SubscriptionId != null && ids.Contains(i.SubscriptionId.Value) && i.Status == InvoiceStatus.Paid)
            .GroupBy(i => i.SubscriptionId!.Value)
            .Select(g => new { SubscriptionId = g.Key, Sum = g.Sum(x => x.NetTotal) })
            .ToDictionaryAsync(x => x.SubscriptionId, x => x.Sum, ct);
    }

    public async Task<List<CustomerSubscriptionDto>> GetAllAsync(CancellationToken ct)
        => await EnrichAsync(await SubscriptionsQuery().OrderByDescending(s => s.CreatedAt).ToListAsync(ct), ct);

    public async Task<CustomerSubscriptionDto> GetByIdAsync(Guid sid, CancellationToken ct)
    {
        var sub = await SubscriptionsQuery().FirstOrDefaultAsync(s => s.Id == sid, ct) ?? throw new KeyNotFoundException();
        return (await EnrichAsync(new List<CustomerSubscription> { sub }, ct))[0];
    }

    public async Task<List<CustomerSubscriptionDto>> GetCustomerSubscriptionsAsync(Guid cid, CancellationToken ct)
        => await EnrichAsync(await SubscriptionsQuery().Where(s => s.CustomerId == cid).OrderByDescending(s => s.CreatedAt).ToListAsync(ct), ct);

    /// <summary>Adds the computed contract fields (docs/mollie-api-contract.md §2): next collection (real pending
    /// invoice or forecast), mandate method/last 4, stable setup link and invoice/payment totals.</summary>
    private async Task<List<CustomerSubscriptionDto>> EnrichAsync(List<CustomerSubscription> subs, CancellationToken ct)
    {
        // Setup-Link lazily erzeugen, damit der Admin ihn jederzeit kopieren kann (nur neue Spalte, keine Fachdaten).
        var missingToken = subs.Where(s => s.MandateSetupToken == null && s.Status is not (SubscriptionStatus.Cancelled or SubscriptionStatus.Expired or SubscriptionStatus.Completed)).ToList();
        foreach (var s in missingToken) s.MandateSetupToken = IbanTools.NewToken();
        if (missingToken.Count > 0) await _db.SaveChangesAsync(ct);

        var ids = subs.Select(s => s.Id).ToList();
        var paid = await GetPaidAmountsAsync(ids, ct);
        var open = await NextCollection.LoadOpenCollectionsAsync(_db, ids, ct);
        var stats = ids.Count == 0 ? new() : await _db.Invoices
            .Where(i => i.SubscriptionId != null && ids.Contains(i.SubscriptionId.Value) &&
                        i.Status != InvoiceStatus.Draft && i.Status != InvoiceStatus.Cancelled &&
                        i.Type != InvoiceType.Cancellation && i.Type != InvoiceType.CreditNote)
            .GroupBy(i => i.SubscriptionId!.Value)
            .Select(g => new { Id = g.Key, Total = g.Count(), Paid = g.Count(i => i.Status == InvoiceStatus.Paid), Outstanding = g.Where(i => i.Status != InvoiceStatus.Paid).Sum(i => i.GrossTotal) })
            .ToDictionaryAsync(x => x.Id, ct);
        var taxMode = (await _db.CompanySettings.AsNoTracking().FirstOrDefaultAsync(ct))?.DefaultTaxMode ?? TaxMode.Standard;
        var frontend = (_configuration["FrontendBaseUrl"] ?? "https://gentlesuite.vercel.app").TrimEnd('/');
        var today = BerlinTime.Today;

        return subs.Select(s =>
        {
            var next = NextCollection.Compute(s, open.GetValueOrDefault(s.Id), taxMode, PreNotificationDays, today);
            var st = stats.GetValueOrDefault(s.Id);
            return _m.Map<CustomerSubscriptionDto>(s) with
            {
                PaidAmount = paid.GetValueOrDefault(s.Id),
                BillingStage = DashboardAmounts.Stage(s),
                NextCollectionDate = next.Date,
                NextCollectionAmount = next.Amount,
                NextCollectionInvoiceNumber = next.InvoiceNumber,
                NextCollectionIsForecast = next.IsForecast,
                NextCollectionBlockedReason = next.BlockedReason,
                MandateMethod = s.MollieMandateMethod,
                MandateAccountLast4 = s.MandateAccountLast4,
                MandateSetupUrl = s.MandateSetupToken == null ? null : $"{frontend}/payment/setup/{s.MandateSetupToken}",
                InvoicesPaid = st?.Paid ?? 0,
                InvoicesTotal = st?.Total ?? 0,
                OutstandingAmount = Math.Round(st?.Outstanding ?? 0m, 2),
                LastSetupAttemptAt = s.LastSetupAttemptAt,
                LastSetupAttemptMethod = s.LastSetupAttemptMethod,
                LastSetupError = s.LastSetupError,
                SetupAttemptCount = s.SetupAttemptCount,
                ExternalContractReference = s.ExternalContractReference,
                ExternalContractConfirmedAt = s.ExternalContractConfirmedAt,
                ExternalContractConfirmedBy = s.ExternalContractConfirmedBy
            };
        }).ToList();
    }

    /// <summary>Read-only forward view of upcoming collections across all subscriptions (Serienrechnung +
    /// Ratenzahlung) for the cross-customer billing calendar: already issued invoices with their real
    /// collection day (PaymentCollectionDueDate) and gross amount, then forecasts for billing-ready plans
    /// using the same anchor/rounding/VAT/pre-notification rules as SubscriptionBillingJob.</summary>
    public async Task<BillingCalendarDto> GetBillingCalendarAsync(int days, CancellationToken ct)
    {
        var subs = await SubscriptionsQuery()
            .Where(s => s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.PendingConfirmation || s.Status == SubscriptionStatus.Paused || s.Status == SubscriptionStatus.Completed)
            .AsNoTracking()
            .ToListAsync(ct);

        var today = BerlinTime.Today;
        var horizon = today.AddDays(days + 1);
        var taxMode = (await _db.CompanySettings.AsNoTracking().FirstOrDefaultAsync(ct))?.DefaultTaxMode ?? TaxMode.Standard;
        var ids = subs.Select(s => s.Id).ToList();
        var openInvoices = ids.Count == 0 ? new() : await _db.Invoices.AsNoTracking()
            .Where(i => i.SubscriptionId != null && ids.Contains(i.SubscriptionId.Value) &&
                        i.Status != InvoiceStatus.Paid && i.Status != InvoiceStatus.Cancelled &&
                        i.PaymentCollectionStatus != null && NextCollection.OpenStatuses.Contains(i.PaymentCollectionStatus) &&
                        i.PaymentCollectionDueDate != null && i.PaymentCollectionDueDate < horizon)
            .Select(i => new { SubscriptionId = i.SubscriptionId!.Value, i.InvoiceNumber, i.GrossTotal, Date = i.PaymentCollectionDueDate!.Value })
            .ToListAsync(ct);
        var occurrences = new List<BillingOccurrenceDto>();

        foreach (var s in subs)
        {
            var title = s.IsInstallmentPlan ? (s.InstallmentSourceTitle ?? s.Plan.Name) : s.Plan.Name;
            var customerName = s.Customer.CompanyName;
            var count = s.ContractDurationMonths ?? 1;
            var issued = openInvoices.Where(i => i.SubscriptionId == s.Id).ToList();
            foreach (var inv in issued)
                occurrences.Add(new BillingOccurrenceDto(s.Id, customerName, title, s.IsInstallmentPlan, inv.Date, Math.Round(inv.GrossTotal, 2), s.IsInstallmentPlan && s.InstallmentsCompleted >= count, inv.InvoiceNumber, false));

            if (DashboardAmounts.Stage(s) != "ready") continue;
            var step = BillingMath.CycleMonths(s.ContractBillingCycle);
            // Gleiche Regel wie der Job: Termin in der Vergangenheit → Neustart ab heute; ein noch offener Einzug
            // verschiebt die nächste Rechnung, daher beginnt die Prognose frühestens nach dem offenen Einzug.
            // Einzugstermin je Periode über CollectionSchedule (inkl. festem Abbuchungstag), identisch zum Job.
            var backlog = CollectionSchedule.IsBacklog(s.NextBillingDate, s.CollectionDayOfMonth, s.BillingAnchorDate != null, today);
            var periodStart = backlog ? today : s.NextBillingDate;
            var anchor = backlog ? today : (s.BillingAnchorDate ?? periodStart);
            var index = s.InstallmentsCompleted;
            var minDate = issued.Count > 0 ? issued.Max(i => i.Date).AddDays(1) : DateTimeOffset.MinValue;
            for (var guard = 0; guard < 400; guard++)
            {
                if (s.IsInstallmentPlan && index >= count) break;
                var date = CollectionSchedule.DueDate(periodStart, s.CollectionDayOfMonth, today, PreNotificationDays);
                if (date < minDate) date = minDate;
                if (date >= horizon) break;
                decimal net;
                if (s.IsInstallmentPlan)
                {
                    var total = s.TotalInstallmentAmount ?? 0m;
                    net = BillingMath.InstallmentNet(total, count, s.AgreedMonthlyPrice ?? BillingMath.InstallmentAmount(total, count), index);
                }
                else net = (s.AgreedMonthlyPrice ?? s.Plan.MonthlyPrice) * step;
                occurrences.Add(new BillingOccurrenceDto(s.Id, customerName, title, s.IsInstallmentPlan, date, BillingMath.Gross(net, taxMode), s.IsInstallmentPlan && index >= count - 1, null, true));
                index++;
                periodStart = BillingMath.NextPeriodStart(anchor, periodStart, step);
            }
        }

        occurrences = occurrences.OrderBy(o => o.Date).ToList();
        var in30 = today.AddDays(31);
        var in90 = today.AddDays(91);
        return new BillingCalendarDto(
            occurrences,
            occurrences.Where(o => o.Date < in30).Sum(o => o.Amount),
            occurrences.Where(o => o.Date < in90).Sum(o => o.Amount));
    }
    /// <summary>Admin: fester Abbuchungstag (1–28) bzw. null = Standard (Einzug zum Periodenbeginn). Ändert nur die Spalte
    /// CollectionDayOfMonth — Anker, NextBillingDate und bereits erstellte Rechnungen (inkl. deren Einzugstermin) bleiben
    /// unverändert; der Tag gilt für alle danach erstellten Rechnungen (CollectionSchedule im SubscriptionBillingJob).</summary>
    public async Task<CustomerSubscriptionDto> SetExternalContractAsync(Guid sid, SetExternalContractRequest req, CancellationToken ct)
    {
        var reference = string.IsNullOrWhiteSpace(req.Reference) ? null : req.Reference.Trim();
        if (reference is { Length: < 5 or > 300 })
            throw new ArgumentException("Bitte den Vertrag genauer bezeichnen (5–300 Zeichen), z. B. „Agenturvertrag vom 17.02.2026“.");
        var s = await SubscriptionsQuery().FirstOrDefaultAsync(x => x.Id == sid, ct)
            ?? throw new KeyNotFoundException("Abonnement wurde nicht gefunden.");
        if (s.ExternalContractReference == reference) return await GetByIdAsync(sid, ct);

        s.ExternalContractReference = reference;
        s.ExternalContractConfirmedAt = reference == null ? null : DateTimeOffset.UtcNow;
        s.ExternalContractConfirmedBy = reference == null ? null : _cu.UserName;
        await _db.SaveChangesAsync(ct);

        var title = s.IsInstallmentPlan ? (s.InstallmentSourceTitle ?? s.Plan.Name) : s.Plan.Name;
        await _activity.LogAsync(s.CustomerId, "Subscription", s.Id, reference == null ? "ExternalContractRemoved" : "ExternalContractConfirmed",
            reference == null
                ? $"Externer Vertragsnachweis für „{title}“ entfernt"
                : $"Vertrag für „{title}“ liegt extern vor: {reference} (bestätigt von {_cu.UserName ?? "Admin"})", ct: ct);
        return await GetByIdAsync(sid, ct);
    }

    /// <summary>Zahlungsart umstellen: Mollie-Einzug ↔ nur Rechnungsversand (Kunde überweist). Beim Wechsel auf Überweisung
    /// werden noch nicht gestartete Einzüge ("scheduled") dieses Abos gestoppt — die Rechnung bleibt offen und wird überwiesen.
    /// Bereits laufende Einzüge (open/pending/authorized) liegen schon bei der Bank und laufen regulär zu Ende.</summary>
    public async Task<CustomerSubscriptionDto> SetPaymentMethodAsync(Guid sid, SetPaymentMethodRequest req, CancellationToken ct)
    {
        var s = await SubscriptionsQuery().FirstOrDefaultAsync(x => x.Id == sid, ct)
            ?? throw new KeyNotFoundException("Abonnement wurde nicht gefunden.");
        if (s.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Expired or SubscriptionStatus.Completed)
            throw new InvalidOperationException("Für ein beendetes Abo kann die Zahlungsart nicht mehr geändert werden.");
        if (s.PaymentMethod == req.PaymentMethod) return await GetByIdAsync(sid, ct);

        SubscriptionPayment.Apply(s, req.PaymentMethod);
        var stopped = req.PaymentMethod == SubscriptionPaymentMethod.Transfer
            ? await SubscriptionPayment.StopScheduledCollectionsAsync(_db, sid, ct)
            : new List<string>();
        await _db.SaveChangesAsync(ct);

        var title = s.IsInstallmentPlan ? (s.InstallmentSourceTitle ?? s.Plan.Name) : s.Plan.Name;
        var label = req.PaymentMethod == SubscriptionPaymentMethod.Transfer ? "nur Rechnungsversand (Kunde überweist)" : "Mollie-Einzug";
        await _activity.LogAsync(s.CustomerId, "Subscription", s.Id, "PaymentMethodChanged",
            $"Zahlungsart für „{title}“ auf {label} umgestellt" + (stopped.Count > 0 ? $"; geplanter Einzug gestoppt für {string.Join(", ", stopped)}" : "") + ".", ct: ct);
        return await GetByIdAsync(sid, ct);
    }

    public async Task<CustomerSubscriptionDto> SetCollectionDayAsync(Guid sid, SetCollectionDayRequest req, CancellationToken ct)
    {
        if (req.Day != null && !CollectionSchedule.IsValidDay(req.Day))
            throw new ArgumentException($"Der Abbuchungstag muss zwischen {CollectionSchedule.MinDay} und {CollectionSchedule.MaxDay} liegen.");
        var s = await SubscriptionsQuery().FirstOrDefaultAsync(x => x.Id == sid, ct)
            ?? throw new KeyNotFoundException("Abonnement wurde nicht gefunden.");

        var oldDay = s.CollectionDayOfMonth;
        if (oldDay != req.Day)
        {
            s.CollectionDayOfMonth = req.Day;
            await _db.SaveChangesAsync(ct);

            static string Text(int? day) => day == null ? "Standard (Periodenbeginn)" : $"am {day}.";
            var title = s.IsInstallmentPlan ? (s.InstallmentSourceTitle ?? s.Plan.Name) : s.Plan.Name;
            _logger.LogInformation("Collection day of subscription {SubId} changed from {OldDay} to {NewDay}", s.Id, oldDay?.ToString() ?? "standard", req.Day?.ToString() ?? "standard");
            await _activity.LogAsync(s.CustomerId, "Subscription", s.Id, "CollectionDayChanged",
                $"Abbuchungstag für {(s.IsInstallmentPlan ? "Ratenzahlung" : "Serienrechnung")} „{title}“ von {Text(oldDay)} auf {Text(req.Day)} geändert. " +
                "Gilt für alle künftigen Rechnungen; bereits erstellte Rechnungen behalten ihren Termin.", ct: ct);
        }
        return await GetByIdAsync(sid, ct);
    }

    public async Task<List<EligibleSubscriptionQuoteDto>> GetEligibleQuotesAsync(Guid customerId, CancellationToken ct) => await _db.Quotes
        .AsNoTracking()
        .Include(q => q.Lines)
        .Where(q => q.CustomerId == customerId && q.IsCurrentVersion &&
            (q.Status == QuoteStatus.Accepted || q.Status == QuoteStatus.Ordered) &&
            q.SignatureStatus == SignatureStatus.Signed && q.SignedAt != null && q.B2bAuthorityConfirmed &&
            q.Lines.Any(l => l.LineType == QuoteLineType.RecurringMonthly) &&
            !_db.CustomerSubscriptions.Any(s => s.ContractQuoteId == q.Id && s.QuoteLineId == null))
        .OrderByDescending(q => q.SignedAt)
        .Select(q => new EligibleSubscriptionQuoteDto(
            q.Id, q.QuoteNumber, q.Version, q.Subject,
            q.Lines.Where(l => l.LineType == QuoteLineType.RecurringMonthly)
                .Sum(l => l.Quantity * l.UnitPrice * (1 - l.DiscountPercent / 100m)),
            q.SignedAt!.Value, q.SignedByName, q.SignedByEmail))
        .ToListAsync(ct);

    private async Task<CustomerSubscription> BuildSubscriptionAsync(Guid customerId, Guid planId, Quote? quote, Guid? quoteLineId, decimal agreedMonthlyPrice, int? contractDurationMonths, DateTimeOffset? startDate, CancellationToken ct)
    {
        var customerExists = await _db.Customers.AnyAsync(c => c.Id == customerId, ct);
        if (!customerExists) throw new ArgumentException("Der Kunde wurde nicht gefunden.");
        var plan = await _db.SubscriptionPlans.FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new ArgumentException("Der Tarif wurde nicht gefunden.");
        if (!plan.IsActive) throw new InvalidOperationException("Der gewählte Tarif ist nicht aktiv.");
        if (plan.BillingCycle != BillingCycle.Monthly)
            throw new InvalidOperationException("Dieser rechtssichere Ablauf ist derzeit ausschließlich für monatliche B2B-Serienrechnungen freigegeben.");

        if (quote != null)
        {
            if (quote.CustomerId != customerId)
                throw new InvalidOperationException("Das Vertragsangebot gehört nicht zum ausgewählten Kunden.");
            if (!quote.IsCurrentVersion || quote.Status is not (QuoteStatus.Accepted or QuoteStatus.Ordered) ||
                quote.SignatureStatus != SignatureStatus.Signed || quote.SignedAt == null || !quote.B2bAuthorityConfirmed)
                throw new InvalidOperationException("Für die Serienrechnung ist ein aktuell angenommenes B2B-Angebot mit Unterschrift und Vertretungsbestätigung erforderlich.");
        }

        if (agreedMonthlyPrice <= 0)
            throw new InvalidOperationException(quote != null ? "Das Vertragsangebot enthält keinen monatlichen Leistungsbetrag." : "Der gewählte Tarif hat keinen positiven monatlichen Preis.");

        var alreadyExists = quoteLineId.HasValue
            ? await _db.CustomerSubscriptions.AnyAsync(s => s.QuoteLineId == quoteLineId.Value, ct)
            : quote != null && await _db.CustomerSubscriptions.AnyAsync(s => s.ContractQuoteId == quote.Id && s.QuoteLineId == null, ct);
        if (alreadyExists)
            throw new InvalidOperationException("Für dieses Vertragsangebot wurde bereits eine Serienrechnung angelegt.");

        var duplicate = await _db.CustomerSubscriptions.AnyAsync(s => s.CustomerId == customerId && s.PlanId == planId &&
            (s.Status == SubscriptionStatus.PendingConfirmation || s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.Paused), ct);
        if (duplicate)
            throw new InvalidOperationException("Für diesen Kunden und Tarif besteht bereits eine laufende oder ausstehende Serienrechnung.");

        var start = startDate ?? DateTimeOffset.UtcNow;
        var subscription = new CustomerSubscription
        {
            CustomerId = customerId,
            PlanId = planId,
            Status = SubscriptionStatus.PendingConfirmation,
            StartDate = start,
            NextBillingDate = start.AddMonths(1),
            ContractDurationMonths = contractDurationMonths,
            ContractQuoteId = quote?.Id,
            QuoteLineId = quoteLineId,
            ContractReference = quote?.QuoteNumber,
            ContractVersion = quote?.Version,
            ContractAcceptedAt = quote?.SignedAt,
            ContractAcceptedByName = quote?.SignedByName,
            ContractAcceptedByEmail = quote?.SignedByEmail,
            ContractAcceptedIpAddress = quote?.SignedIpAddress,
            AgreedMonthlyPrice = agreedMonthlyPrice,
            ContractBillingCycle = BillingCycle.Monthly,
            BusinessCustomerConfirmed = true,
            BusinessCustomerConfirmedAt = DateTimeOffset.UtcNow,
            // Freigabe-Regel: Normalerweise gibt erst die ausgestellte Rechnung zum Angebot (ConvertToInvoiceAsync →
            // AuthorizeSubscriptionBillingAsync) die Abrechnung frei. Enthält das Angebot aber keine einmaligen
            // Positionen, kann es diese Rechnung nie geben ("Die Serienrechnung startet automatisch") — und ohne
            // Angebot ist die bewusste Admin-Anlage mit B2B-Bestätigung selbst die Freigabe (analog Ratenplan
            // "manual"). Gleiches gilt, wenn die Einmal-Positionen per Ratenplan (statt Einmalrechnung) bezahlt
            // werden. Sonst blieb das Abo trotz gültigem Mandat für immer unabgerechnet.
            BillingAuthorizedAt = quote == null || !quote.Lines.Any(l => l.LineType == QuoteLineType.OneTime) ||
                quote.ChosenInstallmentMonths is > 0 || quote.ChosenPaymentPlanOptionKey is "monthly12" or "monthly24" or "hybrid"
                ? DateTimeOffset.UtcNow : null
        };
        _db.CustomerSubscriptions.Add(subscription);
        await _db.SaveChangesAsync(ct);
        return subscription;
    }

    public async Task<CustomerSubscriptionDto> CreateAsync(CreateSubscriptionRequest req, CancellationToken ct)
    {
        if (!req.BusinessCustomerConfirmed)
            throw new InvalidOperationException("Bitte bestätigen Sie, dass der Vertrag ausschließlich mit einem Unternehmer (B2B) geschlossen wurde.");

        Quote? quote = null;
        decimal agreedMonthlyPrice;
        if (req.ContractQuoteId.HasValue)
        {
            quote = await _db.Quotes.Include(q => q.Lines).FirstOrDefaultAsync(q => q.Id == req.ContractQuoteId.Value, ct)
                ?? throw new ArgumentException("Das ausgewählte Vertragsangebot wurde nicht gefunden.");
            agreedMonthlyPrice = quote.Lines
                .Where(l => l.LineType == QuoteLineType.RecurringMonthly)
                .Sum(l => l.Total);
        }
        else
        {
            // Kein Angebot als Vertragsgrundlage angegeben — der Monatspreis kommt dann vom gewählten Tarif,
            // die Serienrechnung läuft ohne Vertragsnachweis (siehe "Legacy: kein Vertragsnachweis" in der Übersicht).
            var plan = await _db.SubscriptionPlans.FirstOrDefaultAsync(p => p.Id == req.PlanId, ct)
                ?? throw new ArgumentException("Der Tarif wurde nicht gefunden.");
            agreedMonthlyPrice = plan.MonthlyPrice;
        }

        var subscription = await BuildSubscriptionAsync(req.CustomerId, req.PlanId, quote, null, agreedMonthlyPrice, req.ContractDurationMonths, req.StartDate, ct);
        return await GetByIdAsync(subscription.Id, ct);
    }

    public async Task<CustomerSubscriptionDto> CreateFromSignedQuoteLineAsync(Guid customerId, Guid quoteId, Guid quoteLineId, CancellationToken ct)
    {
        var quote = await _db.Quotes.Include(q => q.Lines).FirstOrDefaultAsync(q => q.Id == quoteId, ct)
            ?? throw new ArgumentException("Das ausgewählte Vertragsangebot wurde nicht gefunden.");
        var line = quote.Lines.FirstOrDefault(l => l.Id == quoteLineId)
            ?? throw new ArgumentException("Die Angebotsposition wurde nicht gefunden.");
        if (line.SubscriptionPlanId == null || line.LineType != QuoteLineType.RecurringMonthly)
            throw new InvalidOperationException("Diese Angebotsposition ist keiner Serienrechnung zugeordnet.");

        var subscription = await BuildSubscriptionAsync(customerId, line.SubscriptionPlanId.Value, quote, quoteLineId, line.Total, null, null, ct);
        return await GetByIdAsync(subscription.Id, ct);
    }
    public async Task UpdateStatusAsync(Guid sid, UpdateSubscriptionStatusRequest req, CancellationToken ct) { var s = await _db.CustomerSubscriptions.FindAsync(new object[] { sid }, ct) ?? throw new KeyNotFoundException(); if (req.Status == SubscriptionStatus.Active && (!SubscriptionPayment.IsPaymentReady(s) || !s.BusinessCustomerConfirmed)) throw new InvalidOperationException("Das Abonnement kann erst mit bestätigter B2B-Vertragsgrundlage und gültigem Mollie-Mandat (oder Zahlungsart Überweisung) aktiviert werden."); s.Status = req.Status; if (req.Status == SubscriptionStatus.Paused) s.PausedAt = DateTimeOffset.UtcNow; if (req.Status == SubscriptionStatus.Cancelled) { s.CancelledAt = DateTimeOffset.UtcNow; s.CancellationReason = req.Reason; s.EndDate = DateTimeOffset.UtcNow; }
        // Gekündigt: bereits erstellte, aber noch nicht gestartete Einzüge dürfen nicht mehr abgebucht werden.
        var stopped = req.Status == SubscriptionStatus.Cancelled ? await SubscriptionPayment.StopScheduledCollectionsAsync(_db, sid, ct) : new List<string>();
        await _db.SaveChangesAsync(ct);
        if (stopped.Count > 0)
            await _activity.LogAsync(s.CustomerId, "Subscription", s.Id, "CollectionStoppedOnCancel",
                $"Abo gekündigt – geplanter Mollie-Einzug gestoppt für {string.Join(", ", stopped)}. Die Rechnung(en) bleiben offen: stornieren oder zur Überweisung nachverfolgen.", ct: ct); }
    public async Task ConfirmAsync(Guid sid, CancellationToken ct) { var s = await _db.CustomerSubscriptions.FindAsync(new object[] { sid }, ct) ?? throw new KeyNotFoundException(); if (!SubscriptionPayment.IsPaymentReady(s) || !s.BusinessCustomerConfirmed) throw new InvalidOperationException("Das Abonnement kann erst mit bestätigter B2B-Vertragsgrundlage und gültigem Mollie-Mandat (oder Zahlungsart Überweisung) aktiviert werden."); s.Status = SubscriptionStatus.Active; s.ConfirmedAt = DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); }
    public async Task<List<SubscriptionInvoiceDto>> GetInvoicesAsync(Guid sid, CancellationToken ct)
    {
        var rows = await _db.Invoices.AsNoTracking().Where(i => i.SubscriptionId == sid).OrderByDescending(i => i.InvoiceDate)
            .Select(i => new
            {
                i.Id, i.InvoiceNumber, i.InvoiceDate, i.BillingPeriodStart, i.BillingPeriodEnd, i.GrossTotal, i.Status, i.PaymentCollectionStatus, i.PaymentCollectionDueDate,
                i.CollectionAttemptCount, i.PaidAt, i.ChargedBackAt,
                LastFailure = _db.InvoicePaymentAttempts.Where(a => a.InvoiceId == i.Id).OrderByDescending(a => a.CreatedAt).Select(a => a.FailureReason).FirstOrDefault()
            }).ToListAsync(ct);
        return rows.Select(i => new SubscriptionInvoiceDto(i.Id, i.InvoiceNumber, i.InvoiceDate, i.BillingPeriodStart, i.BillingPeriodEnd, i.GrossTotal, i.Status,
            i.PaymentCollectionStatus, i.PaymentCollectionDueDate, i.CollectionAttemptCount, i.PaidAt, i.ChargedBackAt != null, i.LastFailure)).ToList();
    }

    // === Ratenzahlung (installment plans) ===
    public async Task<CustomerSubscriptionDto> CreateInstallmentPlanFromQuoteAsync(Guid customerId, Guid quoteId, int months, CancellationToken ct)
    {
        if (months <= 0) throw new ArgumentException("Die Ratenanzahl muss größer als 0 sein.");

        var quote = await _db.Quotes.Include(q => q.Lines).FirstOrDefaultAsync(q => q.Id == quoteId, ct)
            ?? throw new ArgumentException("Das ausgewählte Vertragsangebot wurde nicht gefunden.");
        if (quote.CustomerId != customerId)
            throw new InvalidOperationException("Das Vertragsangebot gehört nicht zum ausgewählten Kunden.");
        if (!quote.IsCurrentVersion || quote.Status is not (QuoteStatus.Accepted or QuoteStatus.Ordered) ||
            quote.SignatureStatus != SignatureStatus.Signed || quote.SignedAt == null || !quote.B2bAuthorityConfirmed)
            throw new InvalidOperationException("Für eine Ratenzahlung ist ein aktuell angenommenes B2B-Angebot mit Unterschrift und Vertretungsbestätigung erforderlich.");

        var total = quote.SubtotalOneTime;
        if (total <= 0)
            throw new InvalidOperationException("Das Angebot enthält keine einmaligen Positionen, die in Raten aufgeteilt werden können.");

        var alreadyExists = await _db.CustomerSubscriptions.AnyAsync(s => s.ContractQuoteId == quote.Id && s.IsInstallmentPlan, ct);
        if (alreadyExists)
            throw new InvalidOperationException("Für dieses Angebot wurde bereits ein Ratenzahlungsplan angelegt.");

        var plan = await _db.SubscriptionPlans.FirstOrDefaultAsync(p => p.Name == "Ratenzahlung (Systemtarif)", ct)
            ?? throw new InvalidOperationException("Der Systemtarif für Ratenzahlungen wurde nicht gefunden.");

        var perInstallment = BillingMath.InstallmentAmount(total, months);
        var title = !string.IsNullOrWhiteSpace(quote.Subject)
            ? quote.Subject!
            : string.Join(", ", quote.Lines.Where(l => l.LineType == QuoteLineType.OneTime).Select(l => l.Title));

        var start = DateTimeOffset.UtcNow;
        var subscription = new CustomerSubscription
        {
            CustomerId = customerId,
            PlanId = plan.Id,
            Status = SubscriptionStatus.PendingConfirmation,
            StartDate = start,
            // Der unterschriebene B2B-Ratenvertrag ersetzt hier die einmalige Rechnung (die Raten SIND die
            // Abrechnung der Einmal-Positionen) — es gibt also keinen späteren Rechnungs-Schritt, der freigeben
            // könnte. Ohne diese Freigabe wurde der Plan nach gültigem Mandat nie abgerechnet.
            BillingAuthorizedAt = DateTimeOffset.UtcNow,
            // Unlike a normal subscription (where month 1 is bundled into ConvertToInvoiceAsync and
            // NextBillingDate already points at month 2), an installment plan has no separate first-invoice
            // step — the first invoice ever issued for it (via BillNowAsync/the daily job) IS installment 1,
            // so NextBillingDate must start at "now", not one month out.
            NextBillingDate = start,
            ContractDurationMonths = months,
            ContractQuoteId = quote.Id,
            QuoteLineId = null,
            ContractReference = quote.QuoteNumber,
            ContractVersion = quote.Version,
            ContractAcceptedAt = quote.SignedAt,
            ContractAcceptedByName = quote.SignedByName,
            ContractAcceptedByEmail = quote.SignedByEmail,
            ContractAcceptedIpAddress = quote.SignedIpAddress,
            AgreedMonthlyPrice = perInstallment,
            ContractBillingCycle = BillingCycle.Monthly,
            BusinessCustomerConfirmed = true,
            BusinessCustomerConfirmedAt = DateTimeOffset.UtcNow,
            IsInstallmentPlan = true,
            TotalInstallmentAmount = total,
            InstallmentSourceTitle = title
        };
        _db.CustomerSubscriptions.Add(subscription);
        await _db.SaveChangesAsync(ct);
        return await GetByIdAsync(subscription.Id, ct);
    }

    // === Preisangebot: Ratenzahlungsplan mit Aufschlag/Anzahlung (Hybrid/Monatlich 12/24) ===
    public async Task<CustomerSubscriptionDto> CreateSurchargedInstallmentPlanAsync(Guid customerId, Guid quoteId, int months, decimal financedAmount, decimal? informationalSurchargePercent, decimal? downPaymentPercent, Guid? downPaymentInvoiceId, string paymentPlanOptionKey, CancellationToken ct)
    {
        if (months <= 0) throw new ArgumentException("Die Ratenanzahl muss größer als 0 sein.");

        var quote = await _db.Quotes.Include(q => q.Lines).FirstOrDefaultAsync(q => q.Id == quoteId, ct)
            ?? throw new ArgumentException("Das ausgewählte Vertragsangebot wurde nicht gefunden.");
        if (quote.CustomerId != customerId)
            throw new InvalidOperationException("Das Vertragsangebot gehört nicht zum ausgewählten Kunden.");
        if (!quote.IsCurrentVersion || quote.Status is not (QuoteStatus.Accepted or QuoteStatus.Ordered) ||
            quote.SignatureStatus != SignatureStatus.Signed || quote.SignedAt == null || !quote.B2bAuthorityConfirmed)
            throw new InvalidOperationException("Für eine Ratenzahlung ist ein aktuell angenommenes B2B-Angebot mit Unterschrift und Vertretungsbestätigung erforderlich.");
        if (financedAmount <= 0)
            throw new InvalidOperationException("Der zu finanzierende Betrag muss größer als 0 sein.");

        var alreadyExists = await _db.CustomerSubscriptions.AnyAsync(s => s.ContractQuoteId == quote.Id && s.IsInstallmentPlan, ct);
        if (alreadyExists)
            throw new InvalidOperationException("Für dieses Angebot wurde bereits ein Ratenzahlungsplan angelegt.");

        var plan = await _db.SubscriptionPlans.FirstOrDefaultAsync(p => p.Name == "Ratenzahlung (Systemtarif)", ct)
            ?? throw new InvalidOperationException("Der Systemtarif für Ratenzahlungen wurde nicht gefunden.");

        var total = Math.Round(financedAmount, 2);
        // Gleiche Rundung wie im Preisangebot (PaymentPlanCalculator) — der Kunde zahlt exakt die angezeigte
        // Monatsrate, der Rundungsrest landet auf der letzten Rate.
        var perInstallment = BillingMath.InstallmentAmount(total, months);
        var title = !string.IsNullOrWhiteSpace(quote.Subject)
            ? quote.Subject!
            : string.Join(", ", quote.Lines.Where(l => l.LineType == QuoteLineType.OneTime).Select(l => l.Title));

        var start = DateTimeOffset.UtcNow;
        var subscription = new CustomerSubscription
        {
            CustomerId = customerId,
            PlanId = plan.Id,
            Status = SubscriptionStatus.PendingConfirmation,
            StartDate = start,
            NextBillingDate = start,
            ContractDurationMonths = months,
            ContractQuoteId = quote.Id,
            QuoteLineId = null,
            ContractReference = quote.QuoteNumber,
            ContractVersion = quote.Version,
            ContractAcceptedAt = quote.SignedAt,
            ContractAcceptedByName = quote.SignedByName,
            ContractAcceptedByEmail = quote.SignedByEmail,
            ContractAcceptedIpAddress = quote.SignedIpAddress,
            AgreedMonthlyPrice = perInstallment,
            ContractBillingCycle = BillingCycle.Monthly,
            BusinessCustomerConfirmed = true,
            BusinessCustomerConfirmedAt = DateTimeOffset.UtcNow,
            IsInstallmentPlan = true,
            TotalInstallmentAmount = total,
            InstallmentSourceTitle = title,
            InstallmentSurchargePercent = informationalSurchargePercent,
            DownPaymentPercent = downPaymentPercent,
            DownPaymentInvoiceId = downPaymentInvoiceId,
            // "Überführen" IST die bewusste Admin-Freigabe (Pendant zu AuthorizeSubscriptionBillingAsync bei
            // der Serienrechnung) — kein separater "Rechnung jetzt senden"-Klick mehr nötig.
            BillingAuthorizedAt = DateTimeOffset.UtcNow,
            PaymentPlanOptionKey = paymentPlanOptionKey
        };
        _db.CustomerSubscriptions.Add(subscription);
        await _db.SaveChangesAsync(ct);
        return await GetByIdAsync(subscription.Id, ct);
    }

    /// <summary>Manuell angelegter Ratenzahlungsplan ohne Angebot, für Zusagen die außerhalb des Systems
    /// (Telefon/persönlich) getroffen wurden. Verschickt wie "Preisangebot überführen" automatisch die
    /// Mollie-Mandats-E-Mail; die Anlage selbst ist die bewusste Admin-Freigabe.</summary>
    public async Task<CustomerSubscriptionDto> CreateManualInstallmentPlanAsync(CreateManualInstallmentPlanRequest req, CancellationToken ct)
    {
        if (!req.BusinessCustomerConfirmed)
            throw new InvalidOperationException("Die Bestätigung, dass der Kunde als Unternehmer handelt und die Ratenzahlung anderweitig vereinbart wurde, ist erforderlich.");
        if (req.TotalAmount <= 0)
            throw new InvalidOperationException("Der Gesamtbetrag muss größer als 0 sein.");
        if (req.MonthlyAmount <= 0)
            throw new InvalidOperationException("Die monatliche Rate muss größer als 0 sein.");
        if (req.DownPaymentAmount is < 0)
            throw new InvalidOperationException("Die Anzahlung darf nicht negativ sein.");
        if (req.DownPaymentAmount >= req.TotalAmount)
            throw new InvalidOperationException("Die Anzahlung muss kleiner als der Gesamtbetrag sein.");

        var customer = await _db.Customers.FindAsync(new object[] { req.CustomerId }, ct)
            ?? throw new ArgumentException("Der ausgewählte Kunde wurde nicht gefunden.");

        var plan = await _db.SubscriptionPlans.FirstOrDefaultAsync(p => p.Name == "Ratenzahlung (Systemtarif)", ct)
            ?? throw new InvalidOperationException("Der Systemtarif für Ratenzahlungen wurde nicht gefunden.");

        var downPayment = req.DownPaymentAmount.GetValueOrDefault(0);
        var financedAmount = Math.Round(req.TotalAmount - downPayment, 2);
        var months = (int)Math.Ceiling(financedAmount / req.MonthlyAmount);

        Guid? downPaymentInvoiceId = null;
        if (downPayment > 0)
        {
            var dpInvoice = await _invoiceSvc.CreateAsync(new CreateInvoiceRequest(
                req.CustomerId, null, $"Anzahlung – {req.Title}", null, null, null, TaxMode.Standard, 14,
                new List<CreateInvoiceLineRequest> { new("Anzahlung", $"Anzahlung zu {req.Title}", null, 1, downPayment, 19, 0, 0, 0) },
                InvoiceType.Standard), ct);
            downPaymentInvoiceId = dpInvoice.Id;
        }

        var start = DateTimeOffset.UtcNow;
        // Eine explizit gesetzte erste Rate hat Vorrang vor der "+1 Monat bei Anzahlung"-Automatik —
        // ohne Angabe bleibt das bisherige Verhalten (sofort fällig, bzw. +1 Monat bei Anzahlung) unverändert.
        var nextBillingDate = req.FirstInstallmentDate ?? (downPayment > 0 ? start.AddMonths(1) : start);
        var subscription = new CustomerSubscription
        {
            CustomerId = req.CustomerId,
            PlanId = plan.Id,
            Status = SubscriptionStatus.PendingConfirmation,
            StartDate = start,
            NextBillingDate = nextBillingDate,
            ContractDurationMonths = months,
            ContractQuoteId = null,
            QuoteLineId = null,
            AgreedMonthlyPrice = req.MonthlyAmount,
            ContractBillingCycle = BillingCycle.Monthly,
            BusinessCustomerConfirmed = true,
            BusinessCustomerConfirmedAt = DateTimeOffset.UtcNow,
            IsInstallmentPlan = true,
            TotalInstallmentAmount = financedAmount,
            InstallmentSourceTitle = req.Title,
            DownPaymentPercent = downPayment > 0 ? Math.Round(downPayment / req.TotalAmount * 100m, 2) : null,
            DownPaymentInvoiceId = downPaymentInvoiceId,
            // Das manuelle Anlegen selbst IST die Freigabe (Admin hat die Zahlungszusage bereits anderweitig erhalten).
            BillingAuthorizedAt = DateTimeOffset.UtcNow,
            PaymentPlanOptionKey = "manual"
        };
        _db.CustomerSubscriptions.Add(subscription);
        await _db.SaveChangesAsync(ct);

        try { await _mollie.SendMandateEmailAsync(subscription.Id, ct); }
        catch (Exception mex) { _logger.LogError(mex, "Mandate email failed for manual installment plan {SubscriptionId}", subscription.Id); }

        return await GetByIdAsync(subscription.Id, ct);
    }

}

// === Expense ===
public class ExpenseServiceImpl : IExpenseService
{
    private readonly AppDbContext _db; private readonly IMapper _m; private readonly IFileStorageService _fs;
    public ExpenseServiceImpl(AppDbContext db, IMapper m, IFileStorageService fs) { _db = db; _m = m; _fs = fs; }
    public async Task<PagedResult<ExpenseListDto>> GetExpensesAsync(PaginationParams p, Guid? catId, CancellationToken ct)
    {
        var q = _db.Expenses.Include(e => e.Category).AsQueryable();
        if (catId.HasValue) q = q.Where(e => e.ExpenseCategoryId == catId.Value);
        var total = await q.CountAsync(ct); var items = await q.OrderByDescending(e => e.ExpenseDate).Skip((p.Page-1)*p.PageSize).Take(p.PageSize).ToListAsync(ct);
        return new PagedResult<ExpenseListDto>(_m.Map<List<ExpenseListDto>>(items), total, p.Page, p.PageSize);
    }
    public async Task<ExpenseDetailDto?> GetByIdAsync(Guid id, CancellationToken ct) { var e = await _db.Expenses.Include(x => x.Category).Include(x => x.Account).FirstOrDefaultAsync(x => x.Id == id, ct); return e == null ? null : _m.Map<ExpenseDetailDto>(e); }
    public async Task<ExpenseDetailDto> CreateAsync(CreateExpenseRequest req, CancellationToken ct)
    {
        await ValidateExpenseRequestAsync(req.ExpenseCategoryId, req.NetAmount, req.VatPercent, ct);
        var count = await _db.Expenses.CountAsync(ct);
        var exp = new Expense { ExpenseNumber = $"AU-{FiscalYear.Current}-{(count+1):D4}", Supplier = req.Supplier, SupplierTaxId = req.SupplierTaxId, ExpenseCategoryId = req.ExpenseCategoryId, Description = req.Description, NetAmount = req.NetAmount, VatPercent = req.VatPercent, ExpenseDate = req.ExpenseDate ?? DateTimeOffset.UtcNow, RetentionUntil = DateTimeOffset.UtcNow.AddYears(10), IsRecurring = req.IsRecurring, RecurringInterval = req.RecurringInterval, RecurringNextDate = req.IsRecurring ? (req.RecurringNextDate ?? DateTimeOffset.UtcNow.AddMonths(1)) : null };
        exp.Recalculate(); _db.Expenses.Add(exp); await _db.SaveChangesAsync(ct); return (await GetByIdAsync(exp.Id, ct))!;
    }
    public async Task<ExpenseDetailDto> UpdateAsync(Guid id, UpdateExpenseRequest req, CancellationToken ct)
    {
        var e = await _db.Expenses.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        if (e.Status != ExpenseStatus.Draft) throw new InvalidOperationException("Nur Entwuerfe koennen bearbeitet werden.");
        await ValidateExpenseRequestAsync(req.ExpenseCategoryId, req.NetAmount, req.VatPercent, ct);
        e.Supplier = req.Supplier; e.SupplierTaxId = req.SupplierTaxId; e.ExpenseCategoryId = req.ExpenseCategoryId; e.Description = req.Description; e.NetAmount = req.NetAmount; e.VatPercent = req.VatPercent; if (req.ExpenseDate.HasValue) e.ExpenseDate = req.ExpenseDate.Value;
        e.IsRecurring = req.IsRecurring; e.RecurringInterval = req.RecurringInterval; e.RecurringNextDate = req.IsRecurring ? (req.RecurringNextDate ?? e.RecurringNextDate ?? DateTimeOffset.UtcNow.AddMonths(1)) : null;
        e.Recalculate(); await _db.SaveChangesAsync(ct); return (await GetByIdAsync(id, ct))!;
    }
    public async Task DeleteAsync(Guid id, CancellationToken ct) { var e = await _db.Expenses.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); if (e.IsFinalized) throw new InvalidOperationException("Gebuchte Ausgaben koennen nicht geloescht werden."); e.IsDeleted = true; e.DeletedAt = DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); }
    public async Task BookAsync(Guid id, CancellationToken ct) { var e = await _db.Expenses.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); e.Status = ExpenseStatus.Booked; e.IsFinalized = true; e.FinalizedAt = DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); }
    public async Task<List<ExpenseCategoryDto>> GetCategoriesAsync(CancellationToken ct) => _m.Map<List<ExpenseCategoryDto>>(await _db.ExpenseCategories.OrderBy(c => c.SortOrder).ToListAsync(ct));
    public async Task<ExpenseCategoryDto> CreateCategoryAsync(CreateExpenseCategoryRequest req, CancellationToken ct) { var c = new ExpenseCategory { Name = req.Name, AccountNumber = req.AccountNumber, SortOrder = req.SortOrder }; _db.ExpenseCategories.Add(c); await _db.SaveChangesAsync(ct); return _m.Map<ExpenseCategoryDto>(c); }
    public async Task<ExpenseCategoryDto> UpdateCategoryAsync(Guid id, UpdateExpenseCategoryRequest req, CancellationToken ct) { var c = await _db.ExpenseCategories.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); c.Name = req.Name; c.AccountNumber = req.AccountNumber; c.SortOrder = req.SortOrder; await _db.SaveChangesAsync(ct); return _m.Map<ExpenseCategoryDto>(c); }
    public async Task DeleteCategoryAsync(Guid id, CancellationToken ct) { var c = await _db.ExpenseCategories.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); _db.ExpenseCategories.Remove(c); await _db.SaveChangesAsync(ct); }
    /// <summary>Eingangs-E-Rechnung (XML oder PDF mit eingebetteter XML) → Ausgaben-Entwurf je Steuersatz, Original als Beleg.</summary>
    public async Task<EInvoiceImportResultDto> ImportEInvoiceAsync(byte[] file, string fileName, string? contentType, bool force, CancellationToken ct)
    {
        var xml = EInvoiceImport.ExtractXml(file)
            ?? throw new ArgumentException("In der Datei wurde keine E-Rechnung gefunden. Unterstützt: XRechnung/ZUGFeRD/Factur-X als XML oder als PDF mit eingebetteter XML.");
        EInvoiceViewDto view;
        try { view = EInvoiceImport.Parse(xml); }
        catch (Exception ex) { throw new ArgumentException($"Die E-Rechnung konnte nicht gelesen werden ({ex.Message})."); }

        if (view.TypeCode is "381")
            throw new ArgumentException($"Das ist eine Gutschrift ({view.InvoiceNumber}). Gutschriften bitte manuell erfassen; die Datei kann als Beleg angehängt werden.");
        var co = await _db.CompanySettings.AsNoTracking().FirstOrDefaultAsync(ct);
        static string Norm(string? s) => new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (co != null && ((Norm(co.VatId) is { Length: > 0 } v && v == Norm(view.Seller.VatId)) || (Norm(co.TaxId) is { Length: > 0 } t && t == Norm(view.Seller.TaxNumber))))
            throw new ArgumentException($"{view.InvoiceNumber} ist eine eigene Ausgangsrechnung (Verkäufer = {view.Seller.Name}), keine Eingangsrechnung.");

        var supplier = view.Seller.Name?.Trim();
        if (!force && !string.IsNullOrWhiteSpace(view.InvoiceNumber))
        {
            var dup = await _db.Expenses.AsNoTracking()
                .Where(e => e.SupplierInvoiceNumber == view.InvoiceNumber && e.Supplier == supplier)
                .Select(e => e.ExpenseNumber).FirstOrDefaultAsync(ct);
            if (dup != null) throw new InvalidOperationException($"Rechnung {view.InvoiceNumber} von {supplier} ist bereits als {dup} erfasst.");
        }

        await using var upload = new MemoryStream(file);
        var path = await _fs.UploadAsync(upload, fileName, contentType ?? "application/octet-stream", ct);

        var date = view.InvoiceDate is { } d ? BerlinTime.Midnight(d) : DateTimeOffset.UtcNow;
        var lineHint = view.Lines.Count switch { 0 => "", 1 => $" – {view.Lines[0].Name}", _ => $" – {view.Lines[0].Name} (+{view.Lines.Count - 1} weitere)" };
        var groups = view.Taxes.Count > 0
            ? view.Taxes.Select(t => (Percent: t.Percent, Net: t.Basis)).ToList()
            : new List<(decimal Percent, decimal Net)> { (view.NetTotal == 0 ? 0 : Math.Round(view.TaxTotal / view.NetTotal * 100m), view.NetTotal) };
        var warnings = new List<string>();
        var count = await _db.Expenses.CountAsync(ct);
        var created = new List<Expense>();
        foreach (var (percent, net) in groups)
        {
            var pct = (int)Math.Round(percent, MidpointRounding.AwayFromZero);
            if (pct != percent) warnings.Add($"Steuersatz {percent:0.##} % wurde auf {pct} % gerundet.");
            var exp = new Expense
            {
                ExpenseNumber = $"AU-{FiscalYear.Current}-{(++count):D4}",
                Supplier = supplier,
                SupplierTaxId = view.Seller.VatId ?? view.Seller.TaxNumber,
                Description = $"E-Rechnung {view.InvoiceNumber}{lineHint}" + (groups.Count > 1 ? $" · Anteil {pct} %" : ""),
                NetAmount = net,
                VatPercent = pct,
                ExpenseDate = date,
                ReceiptPath = path,
                RetentionUntil = DateTimeOffset.UtcNow.AddYears(10),
                SupplierInvoiceNumber = view.InvoiceNumber,
                EInvoiceFormat = view.Format,
            };
            exp.Recalculate();
            created.Add(exp);
            _db.Expenses.Add(exp);
        }
        var sumGross = created.Sum(e => e.GrossAmount);
        if (Math.Abs(sumGross - view.GrossTotal) > 0.01m)
            warnings.Add($"Bruttosumme der Ausgaben ({sumGross:N2} €) weicht von der Rechnung ({view.GrossTotal:N2} €) ab — bitte prüfen.");
        await _db.SaveChangesAsync(ct);

        var dtos = new List<ExpenseDetailDto>();
        foreach (var e in created) dtos.Add((await GetByIdAsync(e.Id, ct))!);
        return new EInvoiceImportResultDto(dtos, view, warnings.Count > 0 ? string.Join(" ", warnings) : null);
    }

    public async Task<EInvoiceViewDto?> GetEInvoiceViewAsync(Guid id, CancellationToken ct)
    {
        var e = await _db.Expenses.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        if (string.IsNullOrEmpty(e.ReceiptPath)) return null;
        await using var s = await _fs.DownloadAsync(e.ReceiptPath, ct);
        using var ms = new MemoryStream(); await s.CopyToAsync(ms, ct);
        var xml = EInvoiceImport.ExtractXml(ms.ToArray());
        if (xml == null) return null;
        try { return EInvoiceImport.Parse(xml); } catch { return null; }
    }

    public async Task UploadReceiptAsync(Guid id, Stream stream, string fileName, string contentType, CancellationToken ct) { var e = await _db.Expenses.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); var path = await _fs.UploadAsync(stream, fileName, contentType, ct); e.ReceiptPath = path; await _db.SaveChangesAsync(ct); }
    public async Task<(Stream Stream, string ContentType, string FileName)?> DownloadReceiptAsync(Guid id, CancellationToken ct) { var e = await _db.Expenses.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); if (string.IsNullOrEmpty(e.ReceiptPath)) return null; var stream = await _fs.DownloadAsync(e.ReceiptPath, ct);
        // Gespeichert wird unter einer Id – heruntergeladen wird "Beleg_2026-12-03_Lieferant.pdf"
        var name = DocFileName.Build(Path.GetExtension(e.ReceiptPath), "Beleg", BerlinTime.LocalDate(e.ExpenseDate).ToString("yyyy-MM-dd"), e.Supplier ?? e.Description);
        return (stream, DocFileName.ContentType(name), name); }

    private async Task ValidateExpenseRequestAsync(Guid? categoryId, decimal netAmount, int vatPercent, CancellationToken ct)
    {
        if (netAmount < 0) throw new ArgumentException("Nettobetrag darf nicht negativ sein.");
        if (vatPercent < 0 || vatPercent > 100) throw new ArgumentException("MwSt muss zwischen 0 und 100 liegen.");
        if (categoryId.HasValue && !await _db.ExpenseCategories.AnyAsync(c => c.Id == categoryId.Value, ct))
            throw new ArgumentException("Ausgabenkategorie wurde nicht gefunden.");
    }
}

// === Service Catalog ===
public class ServiceCatalogServiceImpl : IServiceCatalogService
{
    private readonly AppDbContext _db; private readonly IMapper _m;
    public ServiceCatalogServiceImpl(AppDbContext db, IMapper m) { _db = db; _m = m; }
    public async Task<List<ServiceCategoryDto>> GetCategoriesAsync(CancellationToken ct) => _m.Map<List<ServiceCategoryDto>>(await _db.ServiceCategories.Include(c => c.Items.OrderBy(i => i.SortOrder)).OrderBy(c => c.SortOrder).ToListAsync(ct));
    public async Task<ServiceCategoryDto> CreateCategoryAsync(CreateServiceCategoryRequest req, CancellationToken ct) { var c = new ServiceCategory { Name = req.Name, Description = req.Description, SortOrder = req.SortOrder }; _db.ServiceCategories.Add(c); await _db.SaveChangesAsync(ct); return _m.Map<ServiceCategoryDto>(c); }
    public async Task<ServiceCategoryDto> UpdateCategoryAsync(Guid id, UpdateServiceCategoryRequest req, CancellationToken ct) { var c = await _db.ServiceCategories.Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException(); c.Name = req.Name; c.Description = req.Description; c.SortOrder = req.SortOrder; await _db.SaveChangesAsync(ct); return _m.Map<ServiceCategoryDto>(c); }
    public async Task DeleteCategoryAsync(Guid id, CancellationToken ct) { var c = await _db.ServiceCategories.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); _db.ServiceCategories.Remove(c); await _db.SaveChangesAsync(ct); }
    public async Task<ServiceCatalogItemDto> CreateItemAsync(CreateServiceItemRequest req, CancellationToken ct) { var i = new ServiceCatalogItem { CategoryId = req.CategoryId, Name = req.Name, Description = req.Description, ShortCode = req.ShortCode, DefaultPrice = req.DefaultPrice, DefaultLineType = req.DefaultLineType, SortOrder = req.SortOrder }; _db.ServiceCatalogItems.Add(i); await _db.SaveChangesAsync(ct); return _m.Map<ServiceCatalogItemDto>(i); }
    public async Task<ServiceCatalogItemDto> UpdateItemAsync(Guid id, UpdateServiceItemRequest req, CancellationToken ct) { var i = await _db.ServiceCatalogItems.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); i.Name = req.Name; i.Description = req.Description; i.ShortCode = req.ShortCode; i.DefaultPrice = req.DefaultPrice; i.DefaultLineType = req.DefaultLineType; i.SortOrder = req.SortOrder; await _db.SaveChangesAsync(ct); return _m.Map<ServiceCatalogItemDto>(i); }
    public async Task DeleteItemAsync(Guid id, CancellationToken ct) { var i = await _db.ServiceCatalogItems.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); _db.ServiceCatalogItems.Remove(i); await _db.SaveChangesAsync(ct); }
}

// === Dashboard ===
public partial class DashboardServiceImpl : IDashboardService
{
    private readonly AppDbContext _db;
    public DashboardServiceImpl(AppDbContext db) { _db = db; }
    public async Task<DashboardKpis> GetKpisAsync(CancellationToken ct)
    {
        await QuoteLifecycle.ExpireAsync(_db, ct);
        return new(
        await _db.OnboardingWorkflows.CountAsync(w => w.Status == OnboardingStatus.InProgress, ct),
        await _db.TaskItems.CountAsync(t => t.Status != TaskItemStatus.Done && t.DueDate < DateTimeOffset.UtcNow, ct),
        await _db.Quotes.CountAsync(q => q.IsCurrentVersion && (q.Status == QuoteStatus.Sent || q.Status == QuoteStatus.Viewed), ct),
        await _db.Invoices.CountAsync(i => (i.Status == InvoiceStatus.Open || i.Status == InvoiceStatus.Sent) && i.DueDate < DateTimeOffset.UtcNow, ct),
        await _db.Customers.CountAsync(c => c.Status == CustomerStatus.Active, ct),
        await _db.CustomerSubscriptions.CountAsync(s => s.Status == SubscriptionStatus.Active && !s.IsInstallmentPlan, ct),
        await _db.CustomerSubscriptions.Where(s => s.Status == SubscriptionStatus.Active && !s.IsInstallmentPlan && s.AgreedMonthlyPrice > 0).SumAsync(s => s.AgreedMonthlyPrice ?? 0, ct));
    }

    public async Task<FinanceDashboardDto> GetFinanceDashboardAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow; var startMonth = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero); var startLastMonth = startMonth.AddMonths(-1);
        var revenueThisMonth = await _db.Invoices.Where(i => i.Status == InvoiceStatus.Paid && i.PaidAt >= startMonth).SumAsync(i => i.GrossTotal, ct);
        var revenueLastMonth = await _db.Invoices.Where(i => i.Status == InvoiceStatus.Paid && i.PaidAt >= startLastMonth && i.PaidAt < startMonth).SumAsync(i => i.GrossTotal, ct);
        var openReceivables = await _db.Invoices.Where(i => i.Status == InvoiceStatus.Sent || i.Status == InvoiceStatus.Final || i.Status == InvoiceStatus.Overdue).SumAsync(i => i.GrossTotal, ct);
        var overdueReceivables = await _db.Invoices.Where(i => i.Status == InvoiceStatus.Overdue).SumAsync(i => i.GrossTotal, ct);
        var overdueCount = await _db.Invoices.CountAsync(i => i.Status == InvoiceStatus.Overdue, ct);
        var expensesThisMonth = await _db.Expenses.Where(e => e.ExpenseDate >= startMonth).SumAsync(e => e.GrossAmount, ct);

        var chart = new List<MonthlyRevenueDto>();
        for (int i = 5; i >= 0; i--)
        {
            var ms = startMonth.AddMonths(-i); var me = ms.AddMonths(1);
            var rev = await _db.Invoices.Where(x => x.Status == InvoiceStatus.Paid && x.PaidAt >= ms && x.PaidAt < me).SumAsync(x => x.GrossTotal, ct);
            var exp = await _db.Expenses.Where(x => x.ExpenseDate >= ms && x.ExpenseDate < me).SumAsync(x => x.GrossAmount, ct);
            chart.Add(new MonthlyRevenueDto(ms.Year, ms.Month, rev, exp));
        }
        return new FinanceDashboardDto(revenueThisMonth, revenueLastMonth, openReceivables, overdueReceivables, overdueCount, expensesThisMonth, 0, revenueThisMonth * 0.3m, chart);
    }
}

// === Activity Log ===
public class ActivityLogServiceImpl : IActivityLogService
{
    private readonly AppDbContext _db; private readonly IMapper _m; private readonly ICurrentUserService _cu;
    public ActivityLogServiceImpl(AppDbContext db, IMapper m, ICurrentUserService cu) { _db = db; _m = m; _cu = cu; }
    public async Task<PagedResult<ActivityLogDto>> GetByCustomerAsync(Guid cid, PaginationParams p, CancellationToken ct)
    {
        var q = _db.ActivityLogs.Where(a => a.CustomerId == cid); var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(a => a.CreatedAt).Skip((p.Page-1)*p.PageSize).Take(p.PageSize).ToListAsync(ct);
        return new PagedResult<ActivityLogDto>(_m.Map<List<ActivityLogDto>>(items), total, p.Page, p.PageSize);
    }
    public async Task LogAsync(Guid? cid, string entityType, Guid eid, string action, string? desc, CancellationToken ct)
    { _db.ActivityLogs.Add(new ActivityLog { CustomerId = cid, EntityType = entityType, EntityId = eid, Action = action, Description = desc, UserId = _cu.UserId, UserName = _cu.UserName }); await _db.SaveChangesAsync(ct); }
}

// === Company Settings ===
public class CompanySettingsServiceImpl : ICompanySettingsService
{
    private readonly AppDbContext _db; private readonly IMapper _m;
    public CompanySettingsServiceImpl(AppDbContext db, IMapper m) { _db = db; _m = m; }
    public async Task<CompanySettingsDto> GetAsync(CancellationToken ct) { var s = await _db.CompanySettings.FirstOrDefaultAsync(ct) ?? new CompanySettings(); return _m.Map<CompanySettingsDto>(s); }
    private static string? DatevNumber(string raw, long min, long max, string label)
    {
        var v = raw.Trim();
        if (v.Length == 0) return null;
        if (!long.TryParse(v, out var n) || n < min || n > max || !v.All(char.IsDigit)) throw new ArgumentException($"DATEV-{label}: bitte eine Zahl zwischen {min} und {max} eingeben.");
        return n.ToString();
    }
    public async Task<CompanySettingsDto> UpdateAsync(UpdateCompanySettingsRequest req, CancellationToken ct)
    {
        var s = await _db.CompanySettings.FirstOrDefaultAsync(ct);
        if (s == null) { s = new CompanySettings(); _db.CompanySettings.Add(s); }
        s.CompanyName = req.CompanyName; s.LegalName = req.LegalName; s.Street = req.Street; s.ZipCode = req.ZipCode; s.City = req.City;
        s.Phone = req.Phone; s.Email = req.Email; s.Website = req.Website; s.TaxId = req.TaxId; s.VatId = req.VatId;
        s.BankName = req.BankName; s.Iban = req.Iban; s.Bic = req.Bic; s.RegisterCourt = req.RegisterCourt; s.RegisterNumber = req.RegisterNumber;
        s.ManagingDirector = req.ManagingDirector; s.DefaultTaxMode = req.DefaultTaxMode; s.AccountingMode = req.AccountingMode;
        s.InvoiceIntroTemplate = req.InvoiceIntroTemplate; s.InvoiceOutroTemplate = req.InvoiceOutroTemplate;
        s.QuoteIntroTemplate = req.QuoteIntroTemplate; s.QuoteOutroTemplate = req.QuoteOutroTemplate;
        s.InvoicePaymentTermDays = req.InvoicePaymentTermDays; s.QuoteValidityDays = req.QuoteValidityDays;
        // null = vom Client nicht gesendet → unverändert lassen; Leerstring = interne Kopie aus.
        if (req.InternalCopyEmail != null)
        {
            var copy = req.InternalCopyEmail.Trim();
            if (copy.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(copy, @"^[^@\s]+@[^@\s]+\.[^@\s]+$")) throw new ArgumentException("Interne Kopie: ungültige E-Mail-Adresse.");
            s.InternalCopyEmail = copy;
        }
        if (req.QuoteFollowUpDays is int d) s.QuoteFollowUpDays = Math.Clamp(d, 1, 60);
        // null = vom Client nicht gesendet → unverändert; Leerstring = Kapitel "Über uns" ausblenden.
        if (req.QuoteAboutText != null) s.QuoteAboutText = req.QuoteAboutText.Trim().Length > 0 ? req.QuoteAboutText.Trim()[..Math.Min(req.QuoteAboutText.Trim().Length, 4000)] : null;
        if (req.QuoteFollowUpEmailToCustomer is bool fe) s.QuoteFollowUpEmailToCustomer = fe;
        // null = nicht gesendet → unverändert; Leerstring = löschen. DATEV: Berater 1001–9999999, Mandant 1–99999.
        if (req.DatevConsultantNumber != null) s.DatevConsultantNumber = DatevNumber(req.DatevConsultantNumber, 1001, 9_999_999, "Beraternummer");
        if (req.DatevClientNumber != null) s.DatevClientNumber = DatevNumber(req.DatevClientNumber, 1, 99_999, "Mandantennummer");
        if (req.DefaultTaxMode == TaxMode.SmallBusiness)
        {
            var draftInvoices = await _db.Invoices.Include(i => i.Lines)
                .Where(i => !i.IsFinalized && i.Status == InvoiceStatus.Draft).ToListAsync(ct);
            foreach (var invoice in draftInvoices)
            {
                invoice.TaxMode = TaxMode.SmallBusiness;
                foreach (var line in invoice.Lines) line.VatPercent = 0;
                invoice.RecalculateTotals();
            }

            var draftQuotes = await _db.Quotes.Include(q => q.Lines)
                .Where(q => q.IsCurrentVersion && q.Status == QuoteStatus.Draft).ToListAsync(ct);
            foreach (var quote in draftQuotes)
            {
                quote.TaxMode = TaxMode.SmallBusiness;
                quote.TaxRate = 0;
                foreach (var line in quote.Lines) line.VatPercent = 0;
            }
        }
        await _db.SaveChangesAsync(ct); return _m.Map<CompanySettingsDto>(s);
    }
}

// === Legal Text + Email Log ===
public class LegalTextServiceImpl : ILegalTextService
{
    private readonly AppDbContext _db; private readonly IMapper _m; private readonly IFileStorageService _fs;
    public LegalTextServiceImpl(AppDbContext db, IMapper m, IFileStorageService fs) { _db = db; _m = m; _fs = fs; }
    public async Task<List<LegalTextBlockDto>> GetAllAsync(CancellationToken ct) => _m.Map<List<LegalTextBlockDto>>(await _db.LegalTextBlocks.Where(l => l.IsActive).OrderBy(l => l.SortOrder).ToListAsync(ct));
    public async Task<LegalTextBlockDto> CreateAsync(CreateLegalTextRequest req, CancellationToken ct) { var l = new LegalTextBlock { Key = req.Key, Title = req.Title, Content = req.Content, SortOrder = req.SortOrder, Type = req.Type, AutoAttachToQuotes = req.AutoAttachToQuotes, IsActive = true }; _db.LegalTextBlocks.Add(l); await _db.SaveChangesAsync(ct); return _m.Map<LegalTextBlockDto>(l); }
    public async Task<LegalTextBlockDto> UpdateAsync(Guid id, CreateLegalTextRequest req, CancellationToken ct) { var l = await _db.LegalTextBlocks.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); l.Key = req.Key; l.Title = req.Title; l.Content = req.Content; l.SortOrder = req.SortOrder; l.Type = req.Type; l.AutoAttachToQuotes = req.AutoAttachToQuotes; await _db.SaveChangesAsync(ct); return _m.Map<LegalTextBlockDto>(l); }
    public async Task DeleteAsync(Guid id, CancellationToken ct) { var l = await _db.LegalTextBlocks.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); _db.LegalTextBlocks.Remove(l); await _db.SaveChangesAsync(ct); }

    public async Task<LegalTextBlockDto> UploadAttachmentAsync(Guid id, Stream stream, string fileName, string contentType, CancellationToken ct)
    {
        var l = await _db.LegalTextBlocks.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        if (!string.IsNullOrEmpty(l.AttachmentPath)) { try { await _fs.DeleteAsync(l.AttachmentPath, ct); } catch { } }
        l.AttachmentPath = await _fs.UploadAsync(stream, fileName, contentType, ct);
        l.AttachmentFileName = fileName;
        l.AttachmentContentType = contentType;
        await _db.SaveChangesAsync(ct);
        return _m.Map<LegalTextBlockDto>(l);
    }

    public async Task<(Stream Stream, string FileName, string ContentType)> DownloadAttachmentAsync(Guid id, CancellationToken ct)
    {
        var l = await _db.LegalTextBlocks.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        if (string.IsNullOrEmpty(l.AttachmentPath)) throw new InvalidOperationException("Für dieses Dokument wurde keine Datei hochgeladen.");
        var stream = await _fs.DownloadAsync(l.AttachmentPath, ct);
        return (stream, l.AttachmentFileName ?? "dokument.pdf", l.AttachmentContentType ?? "application/octet-stream");
    }

    public async Task<LegalTextBlockDto> DeleteAttachmentAsync(Guid id, CancellationToken ct)
    {
        var l = await _db.LegalTextBlocks.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        if (!string.IsNullOrEmpty(l.AttachmentPath)) { try { await _fs.DeleteAsync(l.AttachmentPath, ct); } catch { } }
        l.AttachmentPath = null; l.AttachmentFileName = null; l.AttachmentContentType = null;
        await _db.SaveChangesAsync(ct);
        return _m.Map<LegalTextBlockDto>(l);
    }
}
public class PaymentTermServiceImpl : IPaymentTermService
{
    private readonly AppDbContext _db; private readonly IMapper _m;
    public PaymentTermServiceImpl(AppDbContext db, IMapper m) { _db = db; _m = m; }
    public async Task<List<PaymentTermOptionDto>> GetAllAsync(CancellationToken ct) => _m.Map<List<PaymentTermOptionDto>>(await _db.PaymentTermOptions.Where(l => l.IsActive).OrderBy(l => l.SortOrder).ToListAsync(ct));
    public async Task<PaymentTermOptionDto> CreateAsync(CreatePaymentTermOptionRequest req, CancellationToken ct) { var l = new PaymentTermOption { Key = req.Key, Title = req.Title, Content = req.Content, SortOrder = req.SortOrder, IsActive = true }; _db.PaymentTermOptions.Add(l); await _db.SaveChangesAsync(ct); return _m.Map<PaymentTermOptionDto>(l); }
    public async Task<PaymentTermOptionDto> UpdateAsync(Guid id, CreatePaymentTermOptionRequest req, CancellationToken ct) { var l = await _db.PaymentTermOptions.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); l.Key = req.Key; l.Title = req.Title; l.Content = req.Content; l.SortOrder = req.SortOrder; await _db.SaveChangesAsync(ct); return _m.Map<PaymentTermOptionDto>(l); }
    public async Task DeleteAsync(Guid id, CancellationToken ct) { var l = await _db.PaymentTermOptions.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); _db.PaymentTermOptions.Remove(l); await _db.SaveChangesAsync(ct); }
}
public class EmailLogServiceImpl : IEmailLogService { private readonly AppDbContext _db; private readonly IMapper _m; public EmailLogServiceImpl(AppDbContext db, IMapper m) { _db = db; _m = m; } public async Task<PagedResult<EmailLogDto>> GetLogsAsync(PaginationParams p, Guid? cid, CancellationToken ct) { var q = _db.EmailLogs.AsQueryable(); if (cid.HasValue) q = q.Where(e => e.CustomerId == cid.Value); var total = await q.CountAsync(ct); var items = await q.OrderByDescending(e => e.CreatedAt).Skip((p.Page-1)*p.PageSize).Take(p.PageSize).ToListAsync(ct); return new PagedResult<EmailLogDto>(_m.Map<List<EmailLogDto>>(items), total, p.Page, p.PageSize); } }

// === Contract Templates ===
public class ContractTemplateServiceImpl : IContractTemplateService
{
    private readonly AppDbContext _db;
    public ContractTemplateServiceImpl(AppDbContext db) { _db = db; }

    private static ContractTemplateDto ToDto(ContractTemplate t) => new(
        t.Id, t.Key, t.Name, t.IsActive, t.SortOrder,
        JsonSerializer.Deserialize<List<ContractSectionDto>>(t.SectionsJson) ?? new(),
        string.IsNullOrEmpty(t.DefaultBlockKeysJson) ? new() : JsonSerializer.Deserialize<List<string>>(t.DefaultBlockKeysJson));

    public async Task<List<ContractTemplateDto>> GetAllAsync(CancellationToken ct) =>
        (await _db.ContractTemplates.OrderBy(t => t.SortOrder).ToListAsync(ct)).Select(ToDto).ToList();

    public async Task<ContractTemplateDto> CreateAsync(CreateContractTemplateRequest req, CancellationToken ct)
    {
        var t = new ContractTemplate { Key = req.Key, Name = req.Name, SortOrder = req.SortOrder, IsActive = true, SectionsJson = JsonSerializer.Serialize(req.Sections), DefaultBlockKeysJson = req.DefaultBlockKeys != null ? JsonSerializer.Serialize(req.DefaultBlockKeys) : null };
        _db.ContractTemplates.Add(t);
        await _db.SaveChangesAsync(ct);
        return ToDto(t);
    }

    public async Task<ContractTemplateDto> UpdateAsync(Guid id, UpdateContractTemplateRequest req, CancellationToken ct)
    {
        var t = await _db.ContractTemplates.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        t.Name = req.Name; t.IsActive = req.IsActive; t.SortOrder = req.SortOrder; t.SectionsJson = JsonSerializer.Serialize(req.Sections);
        t.DefaultBlockKeysJson = req.DefaultBlockKeys != null ? JsonSerializer.Serialize(req.DefaultBlockKeys) : null;
        await _db.SaveChangesAsync(ct);
        return ToDto(t);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var t = await _db.ContractTemplates.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        _db.ContractTemplates.Remove(t);
        await _db.SaveChangesAsync(ct);
    }
}

// === Contract Clause Blocks (Leistungsbausteine) ===
public class ContractClauseBlockServiceImpl : IContractClauseBlockService
{
    private readonly AppDbContext _db;
    public ContractClauseBlockServiceImpl(AppDbContext db) { _db = db; }

    private static ContractClauseBlockDto ToDto(ContractClauseBlock b) => new(b.Id, b.Key, b.Category, b.Title, b.Content, b.IsActive, b.SortOrder, b.IsCreativeWork);

    public async Task<List<ContractClauseBlockDto>> GetAllAsync(CancellationToken ct) =>
        (await _db.ContractClauseBlocks.OrderBy(b => b.Category).ThenBy(b => b.SortOrder).ToListAsync(ct)).Select(ToDto).ToList();

    public async Task<ContractClauseBlockDto> CreateAsync(CreateContractClauseBlockRequest req, CancellationToken ct)
    {
        var b = new ContractClauseBlock { Key = req.Key, Category = req.Category, Title = req.Title, Content = req.Content, SortOrder = req.SortOrder, IsCreativeWork = req.IsCreativeWork, IsActive = true };
        _db.ContractClauseBlocks.Add(b);
        await _db.SaveChangesAsync(ct);
        return ToDto(b);
    }

    public async Task<ContractClauseBlockDto> UpdateAsync(Guid id, UpdateContractClauseBlockRequest req, CancellationToken ct)
    {
        var b = await _db.ContractClauseBlocks.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        b.Category = req.Category; b.Title = req.Title; b.Content = req.Content; b.IsActive = req.IsActive; b.SortOrder = req.SortOrder; b.IsCreativeWork = req.IsCreativeWork;
        await _db.SaveChangesAsync(ct);
        return ToDto(b);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var b = await _db.ContractClauseBlocks.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        _db.ContractClauseBlocks.Remove(b);
        await _db.SaveChangesAsync(ct);
    }
}

// === Agency Contracts ===
public class AgencyContractServiceImpl : IAgencyContractService
{
    private readonly AppDbContext _db;
    private readonly IEmailService _email;
    private readonly IActivityLogService _activity;
    private readonly INumberSequenceService _seq;
    private readonly ICurrentUserService _cu;
    private readonly IPdfService _pdf;
    private readonly IConfiguration _config;
    private readonly ILogger<AgencyContractServiceImpl> _logger;
    private string FrontendBaseUrl => _config["FrontendBaseUrl"] ?? "http://localhost:3000";

    public AgencyContractServiceImpl(AppDbContext db, IEmailService email, IActivityLogService activity, INumberSequenceService seq, ICurrentUserService cu, IPdfService pdf, IConfiguration config, ILogger<AgencyContractServiceImpl> logger)
    { _db = db; _email = email; _activity = activity; _seq = seq; _cu = cu; _pdf = pdf; _config = config; _logger = logger; }

    private IQueryable<AgencyContract> QueryWithIncludes() => _db.AgencyContracts
        .Include(c => c.Customer).ThenInclude(cu => cu.Contacts)
        .Include(c => c.Customer).ThenInclude(cu => cu.Locations)
        .Include(c => c.Quote)
        .Include(c => c.Subscription).ThenInclude(s => s!.Plan);

    private static AgencyContractDto ToDto(AgencyContract c) => new(
        c.Id, c.ContractNumber, c.CustomerId, c.Customer?.CompanyName,
        c.QuoteId, c.Quote?.QuoteNumber, c.SubscriptionId,
        c.Subscription == null ? null : (c.Subscription.IsInstallmentPlan ? c.Subscription.InstallmentSourceTitle : c.Subscription.Plan?.Name),
        c.ContractTemplateId, c.ContractTypeName, c.Status,
        JsonSerializer.Deserialize<List<ContractSectionDto>>(c.SectionsJson) ?? new(),
        c.TotalContractValue, c.RepSignedByName, c.RepSignedAt, c.SentAt,
        c.CustomerSignedByName, c.CustomerSignedByEmail, c.CustomerSignedAt, c.CustomerSignatureData, c.DeclineReason,
        c.CreatedAt, c.IsFinalized);

    private static string HashToken(string token)
    {
        using var sha = SHA256.Create();
        return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(token)));
    }

    public async Task<List<ContractTriageItemDto>> GetTriageBoardAsync(CancellationToken ct)
    {
        var items = new List<ContractTriageItemDto>();

        var quotes = await _db.Quotes.Include(q => q.Customer)
            .Where(q => q.IsCurrentVersion && q.Status == QuoteStatus.Accepted && q.SignatureStatus == SignatureStatus.Signed && q.RequiresAgencyContract)
            .ToListAsync(ct);
        var quoteIds = quotes.Select(q => q.Id).ToList();
        var quoteContracts = await _db.AgencyContracts.Where(c => c.QuoteId != null && quoteIds.Contains(c.QuoteId.Value)).ToListAsync(ct);
        foreach (var q in quotes)
        {
            var existing = quoteContracts.Where(c => c.QuoteId == q.Id).OrderByDescending(c => c.CreatedAt).FirstOrDefault();
            if (existing?.Status == AgencyContractStatus.FullyExecuted) continue;
            items.Add(new ContractTriageItemDto(q.Id, "quote", q.CustomerId, q.Customer.CompanyName, q.Subject ?? q.QuoteNumber, q.QuoteNumber, q.SignedAt ?? q.RespondedAt ?? q.CreatedAt, existing?.Id, existing?.Status));
        }

        var subs = await _db.CustomerSubscriptions.Include(s => s.Customer).Include(s => s.Plan)
            .Where(s => s.RequiresAgencyContract && s.ExternalContractReference == null && (s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.PendingConfirmation))
            .ToListAsync(ct);
        var subIds = subs.Select(s => s.Id).ToList();
        var subContracts = await _db.AgencyContracts.Where(c => c.SubscriptionId != null && subIds.Contains(c.SubscriptionId.Value)).ToListAsync(ct);
        foreach (var s in subs)
        {
            var existing = subContracts.Where(c => c.SubscriptionId == s.Id).OrderByDescending(c => c.CreatedAt).FirstOrDefault();
            if (existing?.Status == AgencyContractStatus.FullyExecuted) continue;
            var kind = s.IsInstallmentPlan ? "installment" : "subscription";
            var title = s.IsInstallmentPlan ? (s.InstallmentSourceTitle ?? s.Plan.Name) : s.Plan.Name;
            items.Add(new ContractTriageItemDto(s.Id, kind, s.CustomerId, s.Customer.CompanyName, title, s.ContractReference, s.StartDate, existing?.Id, existing?.Status));
        }

        return items.OrderBy(i => i.SinceDate).ToList();
    }

    public async Task<List<AgencyContractDto>> GetAllAsync(CancellationToken ct) =>
        (await QueryWithIncludes().OrderByDescending(c => c.CreatedAt).ToListAsync(ct)).Select(ToDto).ToList();

    public async Task<AgencyContractDto?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        var c = await QueryWithIncludes().FirstOrDefaultAsync(x => x.Id == id, ct);
        return c == null ? null : ToDto(c);
    }

    public async Task<AgencyContractDto?> GetByQuoteIdAsync(Guid quoteId, CancellationToken ct)
    {
        var c = await QueryWithIncludes().Where(x => x.QuoteId == quoteId).OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(ct);
        return c == null ? null : ToDto(c);
    }

    public async Task<AgencyContractDto?> GetBySubscriptionIdAsync(Guid subscriptionId, CancellationToken ct)
    {
        var c = await QueryWithIncludes().Where(x => x.SubscriptionId == subscriptionId).OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(ct);
        return c == null ? null : ToDto(c);
    }

    public async Task<AgencyContractDto> CreateAsync(CreateAgencyContractRequest req, CancellationToken ct)
    {
        if (req.QuoteId == null && req.SubscriptionId == null)
            throw new InvalidOperationException("Ein Vertrag muss entweder einem Angebot oder einer Serienrechnung/Ratenzahlung zugeordnet sein.");

        Guid customerId; decimal? totalValue;
        if (req.QuoteId != null)
        {
            var quote = await _db.Quotes.Include(q => q.Lines).FirstOrDefaultAsync(q => q.Id == req.QuoteId, ct) ?? throw new KeyNotFoundException("Angebot nicht gefunden.");
            customerId = quote.CustomerId;
            totalValue = quote.GrandTotal;
        }
        else
        {
            var sub = await _db.CustomerSubscriptions.Include(s => s.Plan).FirstOrDefaultAsync(s => s.Id == req.SubscriptionId, ct) ?? throw new KeyNotFoundException("Abonnement nicht gefunden.");
            customerId = sub.CustomerId;
            totalValue = sub.IsInstallmentPlan ? sub.TotalInstallmentAmount : (sub.AgreedMonthlyPrice ?? sub.Plan.MonthlyPrice);
        }

        var template = await _db.ContractTemplates.FindAsync(new object[] { req.ContractTemplateId }, ct) ?? throw new KeyNotFoundException("Vertragsvorlage nicht gefunden.");
        // An AV-Vertrag has no price of its own — showing the quote total as "Vertragswert" would be misleading.
        if (template.Key == LegalDocumentSeed.AvTemplateKey) totalValue = null;
        var contractNumber = await _seq.NextNumberAsync("AgencyContract", DateTime.UtcNow.Year, "AV", 4, ct, includeYear: false);

        var contract = new AgencyContract
        {
            ContractNumber = contractNumber,
            CustomerId = customerId,
            QuoteId = req.QuoteId,
            SubscriptionId = req.SubscriptionId,
            ContractTemplateId = template.Id,
            ContractTypeName = template.Name,
            Status = AgencyContractStatus.Draft,
            SectionsJson = template.SectionsJson,
            TotalContractValue = totalValue,
            RetentionUntil = DateTimeOffset.UtcNow.AddYears(10)
        };
        _db.AgencyContracts.Add(contract);
        await _db.SaveChangesAsync(ct);
        await _activity.LogAsync(customerId, "AgencyContract", contract.Id, "Created", $"Vertrag {contract.ContractNumber} ({template.Name}) angelegt", ct: ct);
        return (await GetByIdAsync(contract.Id, ct))!;
    }

    public async Task<AgencyContractDto> UpdateSectionsAsync(Guid id, UpdateAgencyContractSectionsRequest req, CancellationToken ct)
    {
        var c = await _db.AgencyContracts.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        if (c.Status != AgencyContractStatus.Draft) throw new InvalidOperationException("Nur Verträge im Entwurf können bearbeitet werden.");
        c.SectionsJson = JsonSerializer.Serialize(req.Sections);
        await _db.SaveChangesAsync(ct);
        return (await GetByIdAsync(id, ct))!;
    }

    public async Task<AgencyContractDto> SignAndSendAsync(Guid id, CancellationToken ct)
    {
        var c = await _db.AgencyContracts.Include(x => x.Customer).ThenInclude(cu => cu.Contacts).FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        if (c.Status != AgencyContractStatus.Draft) throw new InvalidOperationException("Dieser Vertrag wurde bereits versendet oder abgeschlossen.");
        // Vorlagen (z. B. AV-Vertrag) enthalten Platzhalter wie "[bitte ergänzen]" — die dürfen nie beim Kunden landen.
        var open = (JsonSerializer.Deserialize<List<ContractSectionDto>>(c.SectionsJson) ?? new()).Where(x => (x.Title + " " + x.Content).Contains("[bitte", StringComparison.OrdinalIgnoreCase)).Select(x => x.Title).ToList();
        if (open.Count > 0) throw new InvalidOperationException($"Bitte zuerst die Platzhalter „[bitte …]“ ersetzen oder streichen: {string.Join(", ", open)}");
        var contact = c.Customer.Contacts.FirstOrDefault(x => x.IsPrimary) ?? c.Customer.Contacts.FirstOrDefault();
        if (contact == null || string.IsNullOrWhiteSpace(contact.Email))
            throw new InvalidOperationException("Für diesen Kunden ist keine E-Mail-Adresse hinterlegt.");

        Guid.TryParse(_cu.UserId, out var repUserId);
        c.RepSignedByName = _cu.UserName ?? "Unbekannt";
        c.RepSignedByUserId = repUserId == Guid.Empty ? null : repUserId;
        c.RepSignedAt = DateTimeOffset.UtcNow;

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace("+", "").Replace("/", "").Replace("=", "");
        c.ApprovalToken = token;
        c.ApprovalTokenHash = HashToken(token);
        c.ApprovalTokenExpiry = DateTimeOffset.UtcNow.AddDays(30);

        var chosenKeys = string.IsNullOrEmpty(c.LegalTextBlocks) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(c.LegalTextBlocks) ?? new();
        var autoAttachKeys = await _db.LegalTextBlocks.Where(b => b.IsActive && b.AutoAttachToQuotes).Select(b => b.Key).ToListAsync(ct);
        var allKeys = chosenKeys.Union(autoAttachKeys).ToList();
        // The AV-Vertrag is a standalone data-protection agreement; the AGB already came with the quote.
        var isAv = c.ContractTemplateId != null && await _db.ContractTemplates.AnyAsync(t => t.Id == c.ContractTemplateId && t.Key == LegalDocumentSeed.AvTemplateKey, ct);
        var legalAttachments = new List<EmailAttachment>();
        if (allKeys.Count > 0 && !isAv)
        {
            var blocks = await _db.LegalTextBlocks.Where(b => allKeys.Contains(b.Key) && b.IsActive).OrderBy(b => b.SortOrder).ToListAsync(ct);
            // Frozen with type and "Stand"; the AGB are printed at the end of the contract PDF.
            c.LegalTextBlocksSnapshot = JsonSerializer.Serialize(blocks.Select(GentleSuite.Infrastructure.Pdf.LegalDocs.FromBlock).ToList());
        }

        c.Status = AgencyContractStatus.SentForSignature;
        c.SentAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        var signingUrl = $"{FrontendBaseUrl}/agency-contract/{token}";
        try
        {
            await _email.SendTemplatedEmailAsync(contact.Email, "agency-contract-signature", new Dictionary<string, object>
            {
                ["ContactName"] = contact.FirstName,
                ["ContractNumber"] = c.ContractNumber,
                ["ContractTypeName"] = c.ContractTypeName,
                ["SigningUrl"] = signingUrl
            }, c.CustomerId, attachments: legalAttachments.Count > 0 ? legalAttachments : null, ct: ct);
        }
        catch (Exception ex) { _logger.LogError(ex, "Agency contract signature email failed for {ContractId}", id); }

        await _activity.LogAsync(c.CustomerId, "AgencyContract", c.Id, "SentForSignature", $"Vertrag {c.ContractNumber} unterschrieben (intern) und an Kunden gesendet", ct: ct);
        return (await GetByIdAsync(id, ct))!;
    }

    public async Task<AgencyContractDto?> GetByApprovalTokenAsync(string token, CancellationToken ct)
    {
        var tokenHash = HashToken(token);
        var c = await QueryWithIncludes().FirstOrDefaultAsync(x => x.ApprovalTokenHash == tokenHash, ct);
        if (c == null || c.ApprovalTokenExpiry <= DateTimeOffset.UtcNow) return null;
        return ToDto(c);
    }

    public async Task ProcessApprovalAsync(string token, ProcessAgencyContractApprovalRequest req, string? ipAddress, CancellationToken ct)
    {
        var tokenHash = HashToken(token);
        var c = await _db.AgencyContracts.FirstOrDefaultAsync(x => x.ApprovalTokenHash == tokenHash, ct) ?? throw new KeyNotFoundException();
        if (c.ApprovalTokenExpiry <= DateTimeOffset.UtcNow) throw new InvalidOperationException("Der Link ist abgelaufen.");
        if (c.Status != AgencyContractStatus.SentForSignature) throw new InvalidOperationException("Über diesen Vertrag wurde bereits entschieden.");

        if (req.Accepted)
        {
            if (string.IsNullOrWhiteSpace(req.SignerName) || string.IsNullOrWhiteSpace(req.SignerEmail) || string.IsNullOrWhiteSpace(req.SignatureData))
                throw new InvalidOperationException("Name, E-Mail und Unterschrift sind erforderlich.");
            c.CustomerSignedByName = req.SignerName;
            c.CustomerSignedByEmail = req.SignerEmail;
            c.CustomerSignatureData = req.SignatureData;
            c.CustomerSignedAt = DateTimeOffset.UtcNow;
            c.CustomerSignedIpAddress = ipAddress;
            c.Status = AgencyContractStatus.FullyExecuted;
            c.IsFinalized = true;
            c.FinalizedAt = DateTimeOffset.UtcNow;

            var lastHash = await _db.AgencyContracts.Where(x => x.IsFinalized && x.Id != c.Id).OrderByDescending(x => x.FinalizedAt).Select(x => x.DocumentHash).FirstOrDefaultAsync(ct);
            var content = $"{c.ContractNumber}|{c.TotalContractValue}|{c.CustomerSignedAt:O}|{lastHash ?? "GENESIS"}";
            using var sha = SHA256.Create();
            c.DocumentHash = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(content)));
            c.PreviousDocumentHash = lastHash;

            await _activity.LogAsync(c.CustomerId, "AgencyContract", c.Id, "FullyExecuted", $"Vertrag {c.ContractNumber} beidseitig unterschrieben", ct: ct);
        }
        else
        {
            c.Status = AgencyContractStatus.Declined;
            c.DeclineReason = req.DeclineReason;
            await _activity.LogAsync(c.CustomerId, "AgencyContract", c.Id, "Declined", $"Vertrag {c.ContractNumber} abgelehnt: {req.DeclineReason}", ct: ct);
        }
        await _db.SaveChangesAsync(ct);
    }

    public async Task<byte[]> GeneratePdfAsync(Guid id, CancellationToken ct)
    {
        var c = await QueryWithIncludes().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        var co = await _db.CompanySettings.FirstOrDefaultAsync(ct) ?? new CompanySettings { CompanyName = "Gentle Group" };
        return await _pdf.GenerateAgencyContractPdfAsync(c, co, ct);
    }

    public async Task<byte[]> GeneratePdfByTokenAsync(string token, CancellationToken ct)
    {
        var tokenHash = HashToken(token);
        var c = await QueryWithIncludes().FirstOrDefaultAsync(x => x.ApprovalTokenHash == tokenHash, ct) ?? throw new KeyNotFoundException();
        var co = await _db.CompanySettings.FirstOrDefaultAsync(ct) ?? new CompanySettings { CompanyName = "Gentle Group" };
        return await _pdf.GenerateAgencyContractPdfAsync(c, co, ct);
    }

    public async Task<bool> IsQuoteContractSatisfiedAsync(Guid quoteId, CancellationToken ct)
    {
        var quote = await _db.Quotes.Where(q => q.Id == quoteId).Select(q => new { q.RequiresAgencyContract }).FirstOrDefaultAsync(ct);
        if (quote == null || !quote.RequiresAgencyContract) return true;
        return await _db.AgencyContracts.AnyAsync(c => c.QuoteId == quoteId && c.Status == AgencyContractStatus.FullyExecuted, ct);
    }

    public async Task<bool> IsSubscriptionContractSatisfiedAsync(Guid subscriptionId, CancellationToken ct)
    {
        var sub = await _db.CustomerSubscriptions.Where(s => s.Id == subscriptionId).Select(s => new { s.RequiresAgencyContract, s.ContractQuoteId, s.ExternalContractReference }).FirstOrDefaultAsync(ct);
        if (sub == null || !sub.RequiresAgencyContract || sub.ExternalContractReference != null) return true;
        var hasDirect = await _db.AgencyContracts.AnyAsync(c => c.SubscriptionId == subscriptionId && c.Status == AgencyContractStatus.FullyExecuted, ct);
        if (hasDirect) return true;
        if (sub.ContractQuoteId != null)
            return await _db.AgencyContracts.AnyAsync(c => c.QuoteId == sub.ContractQuoteId && c.Status == AgencyContractStatus.FullyExecuted, ct);
        return false;
    }

    /// <summary>Loads the customer + a suggested Vergütung amount/label from the originating Quote or Subscription —
    /// the single place both GetPartyPreviewAsync and CreateFromWizardAsync pull auto-derived party data from.</summary>
    private async Task<(Customer Customer, decimal SuggestedBetrag, string SuggestedLabel)> ResolvePartyDataAsync(Guid? quoteId, Guid? subscriptionId, CancellationToken ct)
    {
        if (quoteId != null)
        {
            var quote = await _db.Quotes.Include(q => q.Customer).ThenInclude(cu => cu.Contacts).Include(q => q.Customer).ThenInclude(cu => cu.Locations).Include(q => q.Lines)
                .FirstOrDefaultAsync(q => q.Id == quoteId, ct) ?? throw new KeyNotFoundException("Angebot nicht gefunden.");
            return (quote.Customer, quote.GrandTotal, "Angebotssumme");
        }
        if (subscriptionId != null)
        {
            var sub = await _db.CustomerSubscriptions.Include(s => s.Customer).ThenInclude(cu => cu.Contacts).Include(s => s.Customer).ThenInclude(cu => cu.Locations).Include(s => s.Plan)
                .FirstOrDefaultAsync(s => s.Id == subscriptionId, ct) ?? throw new KeyNotFoundException("Abonnement nicht gefunden.");
            var betrag = sub.IsInstallmentPlan ? (sub.TotalInstallmentAmount ?? 0) : (sub.AgreedMonthlyPrice ?? sub.Plan.MonthlyPrice);
            var label = sub.IsInstallmentPlan ? "Ratenzahlungssumme" : "Monatlicher Betrag";
            return (sub.Customer, betrag, label);
        }
        throw new InvalidOperationException("Ein Angebot oder Abonnement muss angegeben werden.");
    }

    public async Task<ContractPartyPreviewDto> GetPartyPreviewAsync(Guid? quoteId, Guid? subscriptionId, CancellationToken ct)
    {
        var co = await _db.CompanySettings.FirstOrDefaultAsync(ct) ?? new CompanySettings { CompanyName = "Gentle Group" };
        var (customer, betrag, label) = await ResolvePartyDataAsync(quoteId, subscriptionId, ct);
        var contact = customer.Contacts.FirstOrDefault(c => c.IsPrimary) ?? customer.Contacts.FirstOrDefault();
        var loc = customer.Locations.FirstOrDefault(l => l.IsPrimary) ?? customer.Locations.FirstOrDefault();
        var auftraggeberAdresse = loc != null ? $"{loc.Street}, {loc.ZipCode} {loc.City}" : "";
        return new ContractPartyPreviewDto(co.CompanyName, $"{co.Street}, {co.ZipCode} {co.City}", customer.CompanyName, auftraggeberAdresse, contact?.FullName, betrag, label);
    }

    private static string BuildVerguetungText(GenerateContractRequest req)
    {
        var betrag = $"Die Vergütung für die Leistungen des Anbieters beträgt {req.VerguetungBetrag:N2} €" + (string.IsNullOrWhiteSpace(req.VerguetungAnmerkung) ? "." : $" ({req.VerguetungAnmerkung}).");
        return $"{betrag}\n\nRechnungen sind, sofern nicht anders vereinbart, innerhalb von {req.ZahlungsfristTage} Tagen nach Erhalt ohne Abzug zahlbar.";
    }

    private static string BuildLaufzeitText(GenerateContractRequest req)
    {
        if (req.HatFesteLaufzeit)
            return $"Der Vertrag beginnt mit der Unterzeichnung und läuft über eine feste Laufzeit von {req.LaufzeitMonate} Monaten. Er kann von beiden Seiten mit einer Frist von {req.KuendigungsfristMonate} Monaten zum Ende der Laufzeit gekündigt werden. Erfolgt keine Kündigung, verlängert sich der Vertrag automatisch um die ursprüngliche Laufzeit.";
        return "Der Vertrag beginnt mit der Unterzeichnung und endet nach Erbringung der vereinbarten Leistungen, sofern nicht anders vereinbart.";
    }

    public async Task<AgencyContractDto> CreateFromWizardAsync(GenerateContractRequest req, CancellationToken ct)
    {
        if (req.QuoteId == null && req.SubscriptionId == null)
            throw new InvalidOperationException("Ein Vertrag muss entweder einem Angebot oder einer Serienrechnung/Ratenzahlung zugeordnet sein.");

        var (customer, _, _) = await ResolvePartyDataAsync(req.QuoteId, req.SubscriptionId, ct);
        var contact = customer.Contacts.FirstOrDefault(c => c.IsPrimary) ?? customer.Contacts.FirstOrDefault();
        var loc = customer.Locations.FirstOrDefault(l => l.IsPrimary) ?? customer.Locations.FirstOrDefault();
        var addressSnapshot = new CustomerAddressSnapshotDto(customer.CompanyName, loc?.Street, loc?.ZipCode, loc?.City, loc?.Country, contact?.FullName);

        var allBlocks = await _db.ContractClauseBlocks.Where(b => b.IsActive).ToListAsync(ct);
        var kernBlocks = allBlocks.Where(b => b.Category == "kern" && b.Key != "sonstiges").OrderBy(b => b.SortOrder).ThenBy(b => b.Title).ToList();
        var sonstigesBlock = allBlocks.FirstOrDefault(b => b.Key == "sonstiges");
        var kreativBlocks = allBlocks.Where(b => b.Category == "kreativ").OrderBy(b => b.SortOrder).ToList();

        var sections = new List<ContractSectionDto>();
        foreach (var b in kernBlocks) sections.Add(new ContractSectionDto(b.Title, b.Content));

        sections.Add(new ContractSectionDto("Vergütung", BuildVerguetungText(req)));
        sections.Add(new ContractSectionDto(req.HatFesteLaufzeit ? "Vertragslaufzeit und Kündigung" : "Vertragslaufzeit", BuildLaufzeitText(req)));

        var optionenBlocks = allBlocks.Where(b => b.Category == "optionen" && req.OptionaleKlauselKeys.Contains(b.Key)).OrderBy(b => b.SortOrder).ToList();
        foreach (var b in optionenBlocks) sections.Add(new ContractSectionDto(b.Title, b.Content));

        // Known categories first in this order, any further (admin-created) Leistungs-category after them.
        var categoryOrder = new[] { "webseiten", "software", "design", "marketing", "beratung", "wartung" };
        var reserved = new[] { "kern", "kreativ", "optionen" };
        static int Rank(string[] order, string cat) { var i = Array.IndexOf(order, cat); return i < 0 ? order.Length : i; }
        var leistungsBlocks = allBlocks.Where(b => req.LeistungsBlockKeys.Contains(b.Key) && !reserved.Contains(b.Category))
            .OrderBy(b => Rank(categoryOrder, b.Category)).ThenBy(b => b.Category).ThenBy(b => b.SortOrder).ToList();
        if (!string.IsNullOrWhiteSpace(req.Leistungsbeschreibung))
        {
            var lb = req.Leistungsbeschreibung.Trim();
            if (lb.Length > 6000) throw new InvalidOperationException("Die Leistungsbeschreibung ist zu lang (max. 6.000 Zeichen).");
            if (lb.Contains("[bitte", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Die Leistungsbeschreibung enthält noch Platzhalter „[bitte …]“.");
            sections.Add(new ContractSectionDto("Leistungsbeschreibung", lb));
        }
        foreach (var b in leistungsBlocks) sections.Add(new ContractSectionDto(b.Title, b.Content));

        if (leistungsBlocks.Any(b => b.IsCreativeWork))
            foreach (var b in kreativBlocks) sections.Add(new ContractSectionDto(b.Title, b.Content));

        if (sonstigesBlock != null) sections.Add(new ContractSectionDto(sonstigesBlock.Title, sonstigesBlock.Content));

        ContractTemplate? schnellstart = req.SchnellstartTemplateId != null
            ? await _db.ContractTemplates.FindAsync(new object[] { req.SchnellstartTemplateId.Value }, ct)
            : null;

        var contractNumber = await _seq.NextNumberAsync("AgencyContract", DateTime.UtcNow.Year, "AV", 4, ct, includeYear: false);
        var contract = new AgencyContract
        {
            ContractNumber = contractNumber,
            CustomerId = customer.Id,
            QuoteId = req.QuoteId,
            SubscriptionId = req.SubscriptionId,
            ContractTemplateId = schnellstart?.Id,
            ContractTypeName = schnellstart?.Name ?? "Agenturvertrag",
            Status = AgencyContractStatus.Draft,
            SectionsJson = JsonSerializer.Serialize(sections),
            TotalContractValue = req.VerguetungBetrag,
            CustomerAddressSnapshot = JsonSerializer.Serialize(addressSnapshot),
            RetentionUntil = DateTimeOffset.UtcNow.AddYears(10)
        };
        _db.AgencyContracts.Add(contract);
        await _db.SaveChangesAsync(ct);
        await _activity.LogAsync(customer.Id, "AgencyContract", contract.Id, "Created", $"Vertrag {contract.ContractNumber} ({contract.ContractTypeName}) per Assistent angelegt", ct: ct);
        return (await GetByIdAsync(contract.Id, ct))!;
    }
}

// === Journal ===
public class JournalServiceImpl : IJournalService
{
    private readonly AppDbContext _db; private readonly IMapper _m;
    public JournalServiceImpl(AppDbContext db, IMapper m) { _db = db; _m = m; }
    public async Task<PagedResult<JournalEntryDto>> GetEntriesAsync(PaginationParams p, CancellationToken ct)
    {
        var q = _db.JournalEntries.Include(e => e.Lines).AsQueryable();
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(e => e.BookingDate).Skip((p.Page-1)*p.PageSize).Take(p.PageSize).ToListAsync(ct);
        return new PagedResult<JournalEntryDto>(_m.Map<List<JournalEntryDto>>(items), total, p.Page, p.PageSize);
    }
    public async Task<JournalEntryDto> CreateAsync(CreateJournalEntryRequest req, CancellationToken ct)
    {
        var count = await _db.JournalEntries.CountAsync(ct);
        var entry = new JournalEntry { EntryNumber = $"BU-{FiscalYear.Current}-{(count+1):D4}", BookingDate = req.BookingDate, Description = req.Description, Reference = req.Reference };
        foreach (var l in req.Lines) entry.Lines.Add(new JournalEntryLine { AccountNumber = l.AccountNumber, AccountName = l.AccountName, IsDebit = l.IsDebit, Amount = l.Amount, Note = l.Note });
        _db.JournalEntries.Add(entry); await _db.SaveChangesAsync(ct);
        return _m.Map<JournalEntryDto>(entry);
    }
    public async Task PostAsync(Guid id, CancellationToken ct)
    {
        var e = await _db.JournalEntries.Include(x => x.Lines).FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        if (!e.IsBalanced) throw new InvalidOperationException("Buchung ist nicht ausgeglichen.");
        e.Status = JournalEntryStatus.Posted; e.IsFinalized = true; e.FinalizedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
    }
}

// === Bank Transaction ===
public class BankTransactionServiceImpl : IBankTransactionService
{
    private readonly AppDbContext _db; private readonly IMapper _m;
    public BankTransactionServiceImpl(AppDbContext db, IMapper m) { _db = db; _m = m; }
    public async Task<PagedResult<BankTransactionDto>> GetTransactionsAsync(PaginationParams p, CancellationToken ct)
    {
        var q = _db.BankTransactions.AsQueryable();
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(t => t.TransactionDate).Skip((p.Page-1)*p.PageSize).Take(p.PageSize).ToListAsync(ct);
        return new PagedResult<BankTransactionDto>(_m.Map<List<BankTransactionDto>>(items), total, p.Page, p.PageSize);
    }
    public async Task MatchAsync(Guid id, MatchBankTransactionRequest req, CancellationToken ct)
    {
        var t = await _db.BankTransactions.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        t.MatchedInvoiceId = req.InvoiceId; t.MatchedExpenseId = req.ExpenseId; t.Status = BankTransactionStatus.Matched;
        await _db.SaveChangesAsync(ct);
    }
}

// === Chart of Accounts ===
public class ChartOfAccountServiceImpl : IChartOfAccountService
{
    private readonly AppDbContext _db; private readonly IMapper _m;
    public ChartOfAccountServiceImpl(AppDbContext db, IMapper m) { _db = db; _m = m; }
    public async Task<List<ChartOfAccountDto>> GetAllAsync(CancellationToken ct) => _m.Map<List<ChartOfAccountDto>>(await _db.ChartOfAccounts.Where(a => a.IsActive).OrderBy(a => a.AccountNumber).ToListAsync(ct));
}

// === Email Template ===
public class EmailTemplateServiceImpl : IEmailTemplateService
{
    private readonly AppDbContext _db;
    public EmailTemplateServiceImpl(AppDbContext db) { _db = db; }
    public async Task<List<EmailTemplateDto>> GetAllAsync(CancellationToken ct) => await _db.EmailTemplates.OrderBy(t => t.Key).Select(t => new EmailTemplateDto(t.Id, t.Key, t.Subject, t.Body, t.VariablesSchema, t.IsActive)).ToListAsync(ct);
    public async Task<EmailTemplateDto> CreateAsync(CreateEmailTemplateRequest req, CancellationToken ct) { var t = new EmailTemplate { Key = req.Key, Subject = req.Subject, Body = req.Body, VariablesSchema = req.VariablesSchema, IsActive = req.IsActive }; _db.EmailTemplates.Add(t); await _db.SaveChangesAsync(ct); return new EmailTemplateDto(t.Id, t.Key, t.Subject, t.Body, t.VariablesSchema, t.IsActive); }
    public async Task<EmailTemplateDto> UpdateAsync(Guid id, CreateEmailTemplateRequest req, CancellationToken ct) { var t = await _db.EmailTemplates.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); t.Key = req.Key; t.Subject = req.Subject; t.Body = req.Body; t.VariablesSchema = req.VariablesSchema; t.IsActive = req.IsActive; await _db.SaveChangesAsync(ct); return new EmailTemplateDto(t.Id, t.Key, t.Subject, t.Body, t.VariablesSchema, t.IsActive); }
    public async Task DeleteAsync(Guid id, CancellationToken ct) { var t = await _db.EmailTemplates.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); _db.EmailTemplates.Remove(t); await _db.SaveChangesAsync(ct); }
}

// === Contact List ===
public class ContactListServiceImpl : IContactListService
{
    private readonly AppDbContext _db;
    public ContactListServiceImpl(AppDbContext db) { _db = db; }
    public async Task<PagedResult<ContactListDto>> GetAllContactsAsync(PaginationParams p, CancellationToken ct)
    {
        var q = _db.Contacts.Include(c => c.Customer).AsQueryable();
        if (!string.IsNullOrWhiteSpace(p.Search)) q = q.Where(c => (c.FirstName + " " + c.LastName).ToLower().Contains(p.Search.ToLower()) || c.Email.ToLower().Contains(p.Search.ToLower()) || c.Customer.CompanyName.ToLower().Contains(p.Search.ToLower()));
        var total = await q.CountAsync(ct);
        var items = await q.OrderBy(c => c.Customer.CompanyName).ThenBy(c => c.LastName).Skip((p.Page-1)*p.PageSize).Take(p.PageSize)
            .Select(c => new ContactListDto(c.Id, c.FirstName, c.LastName, c.Email, c.Phone, c.Position, c.IsPrimary, c.CustomerId, c.Customer.CompanyName)).ToListAsync(ct);
        return new PagedResult<ContactListDto>(items, total, p.Page, p.PageSize);
    }
}

// === Team Members ===
public class TeamMemberServiceImpl : ITeamMemberService
{
    private readonly AppDbContext _db;
    public TeamMemberServiceImpl(AppDbContext db) { _db = db; }
    private static TeamMemberDto ToDto(TeamMember m) => new(m.Id, m.FirstName, m.LastName, m.FullName, m.Email, m.Phone, m.JobTitle, m.IsActive, m.AppUserId);
    public async Task<List<TeamMemberDto>> GetAllAsync(CancellationToken ct) => (await _db.TeamMembers.OrderBy(m => m.FirstName).ToListAsync(ct)).Select(ToDto).ToList();
    public async Task<TeamMemberDto> GetByIdAsync(Guid id, CancellationToken ct) { var m = await _db.TeamMembers.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); return ToDto(m); }
    public async Task<TeamMemberDto> CreateAsync(CreateTeamMemberRequest req, CancellationToken ct) { var m = new TeamMember { FirstName = req.FirstName, LastName = req.LastName, Email = req.Email, Phone = req.Phone, JobTitle = req.JobTitle, AppUserId = req.AppUserId }; _db.TeamMembers.Add(m); await _db.SaveChangesAsync(ct); return ToDto(m); }
    public async Task<TeamMemberDto> UpdateAsync(Guid id, UpdateTeamMemberRequest req, CancellationToken ct) { var m = await _db.TeamMembers.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); m.FirstName = req.FirstName; m.LastName = req.LastName; m.Email = req.Email; m.Phone = req.Phone; m.JobTitle = req.JobTitle; m.IsActive = req.IsActive; m.AppUserId = req.AppUserId; await _db.SaveChangesAsync(ct); return ToDto(m); }
    public async Task DeleteAsync(Guid id, CancellationToken ct) { var m = await _db.TeamMembers.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); _db.TeamMembers.Remove(m); await _db.SaveChangesAsync(ct); }
}

// === Products ===
public class ProductServiceImpl : IProductService
{
    private readonly AppDbContext _db;
    public ProductServiceImpl(AppDbContext db) { _db = db; }
    private static TeamMemberDto MemberDto(TeamMember m) => new(m.Id, m.FirstName, m.LastName, m.FullName, m.Email, m.Phone, m.JobTitle, m.IsActive, m.AppUserId);
    private static ProductDto ToDto(Product p) => new(p.Id, p.Name, p.Description, p.Unit, p.DefaultPrice, p.IsActive, p.TeamMembers?.Select(ptm => MemberDto(ptm.TeamMember)).ToList() ?? new());
    private async Task<Product> Include(Guid id, CancellationToken ct) => await _db.Products.Include(p => p.TeamMembers).ThenInclude(ptm => ptm.TeamMember).FirstOrDefaultAsync(p => p.Id == id, ct) ?? throw new KeyNotFoundException();
    public async Task<List<ProductDto>> GetAllAsync(CancellationToken ct) => (await _db.Products.Include(p => p.TeamMembers).ThenInclude(ptm => ptm.TeamMember).OrderBy(p => p.Name).ToListAsync(ct)).Select(ToDto).ToList();
    public async Task<ProductDto> GetByIdAsync(Guid id, CancellationToken ct) => ToDto(await Include(id, ct));
    public async Task<ProductDto> CreateAsync(CreateProductRequest req, CancellationToken ct) { var p = new Product { Name = req.Name, Description = req.Description, Unit = req.Unit, DefaultPrice = req.DefaultPrice }; _db.Products.Add(p); await _db.SaveChangesAsync(ct); return new ProductDto(p.Id, p.Name, p.Description, p.Unit, p.DefaultPrice, p.IsActive, new()); }
    public async Task<ProductDto> UpdateAsync(Guid id, UpdateProductRequest req, CancellationToken ct) { var p = await Include(id, ct); p.Name = req.Name; p.Description = req.Description; p.Unit = req.Unit; p.DefaultPrice = req.DefaultPrice; p.IsActive = req.IsActive; await _db.SaveChangesAsync(ct); return ToDto(p); }
    public async Task DeleteAsync(Guid id, CancellationToken ct) { var p = await _db.Products.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); _db.Products.Remove(p); await _db.SaveChangesAsync(ct); }
    public async Task AddTeamMemberAsync(Guid productId, Guid teamMemberId, CancellationToken ct) { if (!await _db.Set<ProductTeamMember>().AnyAsync(x => x.ProductId == productId && x.TeamMemberId == teamMemberId, ct)) { _db.Set<ProductTeamMember>().Add(new ProductTeamMember { ProductId = productId, TeamMemberId = teamMemberId }); await _db.SaveChangesAsync(ct); } }
    public async Task RemoveTeamMemberAsync(Guid productId, Guid teamMemberId, CancellationToken ct) { var ptm = await _db.Set<ProductTeamMember>().FindAsync(new object[] { productId, teamMemberId }, ct); if (ptm != null) { _db.Set<ProductTeamMember>().Remove(ptm); await _db.SaveChangesAsync(ct); } }
}

// === Price Lists ===
public class PriceListServiceImpl : IPriceListService
{
    private readonly AppDbContext _db;
    public PriceListServiceImpl(AppDbContext db) { _db = db; }
    private static PriceListItemDto ItemDto(PriceListItem i) => new(i.Id, i.Title, i.Description, i.Unit, i.UnitPrice, i.SortOrder);
    private static PriceListDto ToDto(PriceList pl) => new(pl.Id, pl.CustomerId, pl.Name, pl.Description, pl.IsTemplate, pl.IsActive, pl.Items?.OrderBy(i => i.SortOrder).Select(ItemDto).ToList() ?? new());
    private async Task<PriceList> Include(Guid id, CancellationToken ct) => await _db.PriceLists.Include(pl => pl.Items).FirstOrDefaultAsync(pl => pl.Id == id, ct) ?? throw new KeyNotFoundException();
    public async Task<List<PriceListDto>> GetByCustomerAsync(Guid customerId, CancellationToken ct) => (await _db.PriceLists.Include(pl => pl.Items).Where(pl => pl.CustomerId == customerId && !pl.IsTemplate).OrderBy(pl => pl.Name).ToListAsync(ct)).Select(ToDto).ToList();
    public async Task<List<PriceListDto>> GetTemplatesAsync(CancellationToken ct) => (await _db.PriceLists.Include(pl => pl.Items).Where(pl => pl.IsTemplate).OrderBy(pl => pl.Name).ToListAsync(ct)).Select(ToDto).ToList();
    public async Task<PriceListDto> GetByIdAsync(Guid id, CancellationToken ct) => ToDto(await Include(id, ct));
    public async Task<PriceListDto> CreateAsync(CreatePriceListRequest req, CancellationToken ct) { var pl = new PriceList { CustomerId = req.CustomerId, Name = req.Name, Description = req.Description, IsTemplate = req.IsTemplate }; _db.PriceLists.Add(pl); await _db.SaveChangesAsync(ct); return new PriceListDto(pl.Id, pl.CustomerId, pl.Name, pl.Description, pl.IsTemplate, pl.IsActive, new()); }
    public async Task<PriceListDto> UpdateAsync(Guid id, UpdatePriceListRequest req, CancellationToken ct) { var pl = await Include(id, ct); pl.Name = req.Name; pl.Description = req.Description; pl.IsActive = req.IsActive; await _db.SaveChangesAsync(ct); return ToDto(pl); }
    public async Task DeleteAsync(Guid id, CancellationToken ct) { var pl = await _db.PriceLists.Include(p => p.Items).FirstOrDefaultAsync(p => p.Id == id, ct) ?? throw new KeyNotFoundException(); _db.PriceListItems.RemoveRange(pl.Items); _db.PriceLists.Remove(pl); await _db.SaveChangesAsync(ct); }
    public async Task<PriceListDto> CloneToCustomerAsync(ClonePriceListRequest req, CancellationToken ct)
    {
        var tpl = await Include(req.TemplateId, ct);
        var copy = new PriceList { CustomerId = req.CustomerId, Name = tpl.Name, Description = tpl.Description, IsTemplate = false, IsActive = true };
        copy.Items = tpl.Items.Select(i => new PriceListItem { Title = i.Title, Description = i.Description, Unit = i.Unit, UnitPrice = i.UnitPrice, SortOrder = i.SortOrder }).ToList();
        _db.PriceLists.Add(copy);
        await _db.SaveChangesAsync(ct);
        return ToDto(copy);
    }
    public async Task<PriceListItemDto> AddItemAsync(Guid priceListId, UpsertPriceListItemRequest req, CancellationToken ct) { var item = new PriceListItem { PriceListId = priceListId, Title = req.Title, Description = req.Description, Unit = req.Unit, UnitPrice = req.UnitPrice, SortOrder = req.SortOrder }; _db.PriceListItems.Add(item); await _db.SaveChangesAsync(ct); return ItemDto(item); }
    public async Task<PriceListItemDto> UpdateItemAsync(Guid priceListId, Guid itemId, UpsertPriceListItemRequest req, CancellationToken ct) { var item = await _db.PriceListItems.FirstOrDefaultAsync(i => i.Id == itemId && i.PriceListId == priceListId, ct) ?? throw new KeyNotFoundException(); item.Title = req.Title; item.Description = req.Description; item.Unit = req.Unit; item.UnitPrice = req.UnitPrice; item.SortOrder = req.SortOrder; await _db.SaveChangesAsync(ct); return ItemDto(item); }
    public async Task RemoveItemAsync(Guid priceListId, Guid itemId, CancellationToken ct) { var item = await _db.PriceListItems.FirstOrDefaultAsync(i => i.Id == itemId && i.PriceListId == priceListId, ct) ?? throw new KeyNotFoundException(); _db.PriceListItems.Remove(item); await _db.SaveChangesAsync(ct); }
}

// === Opportunities ===
public class OpportunityServiceImpl : IOpportunityService
{
    private readonly AppDbContext _db;
    public OpportunityServiceImpl(AppDbContext db) { _db = db; }
    private IQueryable<Opportunity> Query() => _db.Opportunities.Include(o => o.Customer).Include(o => o.Contact).Include(o => o.AssignedTo);
    private static OpportunityListDto ToListDto(Opportunity o) => new(o.Id, o.CustomerId, o.Customer?.CompanyName ?? "", o.Title, o.Stage, o.Probability, o.ExpectedRevenue, o.CloseDate, o.AssignedTo?.FullName, o.CreatedAt, o.LostReason, o.ClosedAt);
    private static OpportunityDetailDto ToDetailDto(Opportunity o) => new(o.Id, o.CustomerId, o.Customer?.CompanyName ?? "", o.ContactId, o.Contact != null ? $"{o.Contact.FirstName} {o.Contact.LastName}" : null, o.Title, o.Stage, o.Probability, o.ExpectedRevenue, o.CloseDate, o.AssignedToTeamMemberId, o.AssignedTo?.FullName, o.Source, o.LostReason, o.QuoteId, o.Notes, o.CreatedAt);
    public async Task<List<OpportunityListDto>> GetAllAsync(Guid? customerId, OpportunityStage? stage, CancellationToken ct) { var q = Query().AsQueryable(); if (customerId.HasValue) q = q.Where(o => o.CustomerId == customerId.Value); if (stage.HasValue) q = q.Where(o => o.Stage == stage.Value); return (await q.OrderByDescending(o => o.CreatedAt).ToListAsync(ct)).Select(ToListDto).ToList(); }
    public async Task<OpportunityDetailDto?> GetByIdAsync(Guid id, CancellationToken ct) { var o = await Query().FirstOrDefaultAsync(x => x.Id == id, ct); return o == null ? null : ToDetailDto(o); }
    public async Task<OpportunityDetailDto> CreateAsync(CreateOpportunityRequest req, CancellationToken ct) { var o = new Opportunity { CustomerId = req.CustomerId, ContactId = req.ContactId, Title = req.Title, Stage = req.Stage, Probability = req.Probability, ExpectedRevenue = req.ExpectedRevenue, CloseDate = req.CloseDate, AssignedToTeamMemberId = req.AssignedToTeamMemberId, Source = req.Source, Notes = req.Notes }; _db.Opportunities.Add(o); await _db.SaveChangesAsync(ct); return ToDetailDto(await Query().FirstAsync(x => x.Id == o.Id, ct)); }
    public async Task<OpportunityDetailDto> UpdateAsync(Guid id, UpdateOpportunityRequest req, CancellationToken ct) { var o = await Query().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException(); o.ContactId = req.ContactId; o.Title = req.Title; o.Probability = req.Probability; o.ExpectedRevenue = req.ExpectedRevenue; o.CloseDate = req.CloseDate; o.AssignedToTeamMemberId = req.AssignedToTeamMemberId; o.Source = req.Source; o.LostReason = req.LostReason; o.QuoteId = req.QuoteId; o.Notes = req.Notes; await _db.SaveChangesAsync(ct); return ToDetailDto(await Query().FirstAsync(x => x.Id == id, ct)); }
    public async Task<OpportunityDetailDto> UpdateStageAsync(Guid id, UpdateOpportunityStageRequest req, CancellationToken ct)
    {
        var o = await _db.Opportunities.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException();
        var reason = req.LostReason?.Trim();
        // Verlustgrund ist Pflicht – nur so lässt sich später auswerten, woran Aufträge scheitern.
        if (req.Stage == OpportunityStage.ClosedLost && string.IsNullOrEmpty(reason) && string.IsNullOrWhiteSpace(o.LostReason))
            throw new ArgumentException("Bitte einen Verlustgrund angeben.");
        if (!string.IsNullOrEmpty(reason)) o.LostReason = reason.Length > 200 ? reason[..200] : reason;
        var wasClosed = o.Stage is OpportunityStage.ClosedWon or OpportunityStage.ClosedLost;
        o.Stage = req.Stage;
        if (req.Stage == OpportunityStage.ClosedWon) { o.Probability = 100; if (!wasClosed) o.ClosedAt = DateTimeOffset.UtcNow; }
        else if (req.Stage == OpportunityStage.ClosedLost) { o.Probability = 0; if (!wasClosed) o.ClosedAt = DateTimeOffset.UtcNow; }
        else if (wasClosed) { o.ClosedAt = null; if (o.Probability is 0 or 100) o.Probability = DefaultProbability(req.Stage); }
        await _db.SaveChangesAsync(ct);
        return ToDetailDto(await Query().FirstAsync(x => x.Id == id, ct));
    }
    private static int DefaultProbability(OpportunityStage s) => s switch { OpportunityStage.Qualification => 10, OpportunityStage.Proposal => 40, OpportunityStage.Negotiation => 70, _ => 50 };

    /// <summary>Gewichteter Forecast (Wert × Wahrscheinlichkeit) offener Opportunities nach erwartetem Abschlussmonat
    /// (Europe/Berlin, laufender Monat + 5 Folgemonate) sowie Gewonnen/Verloren und Verlustgründe der letzten 12 Monate.</summary>
    public async Task<OpportunityForecastDto> GetForecastAsync(CancellationToken ct)
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var now = DateTimeOffset.UtcNow;
        var local = TimeZoneInfo.ConvertTime(now, berlin);
        var open = await _db.Opportunities.AsNoTracking()
            .Where(o => o.Stage != OpportunityStage.ClosedWon && o.Stage != OpportunityStage.ClosedLost)
            .Select(o => new { o.ExpectedRevenue, o.Probability, o.CloseDate }).ToListAsync(ct);
        static decimal W(decimal value, int p) => Math.Round(value * Math.Clamp(p, 0, 100) / 100m, 2);
        var firstOfMonth = new DateTime(local.Year, local.Month, 1);
        var months = Enumerable.Range(0, 6).Select(i => firstOfMonth.AddMonths(i)).Select(m =>
        {
            var inMonth = open.Where(o => o.CloseDate.HasValue && TimeZoneInfo.ConvertTime(o.CloseDate.Value, berlin) is var d && d.Year == m.Year && d.Month == m.Month).ToList();
            return new ForecastMonthDto(m.Year, m.Month, inMonth.Sum(o => o.ExpectedRevenue), inMonth.Sum(o => W(o.ExpectedRevenue, o.Probability)), inMonth.Count);
        }).ToList();
        var monthStart = new DateTimeOffset(firstOfMonth, berlin.GetUtcOffset(firstOfMonth));
        var undated = open.Where(o => !o.CloseDate.HasValue).ToList();
        var overdue = open.Where(o => o.CloseDate.HasValue && o.CloseDate.Value < monthStart).ToList();
        var since = now.AddMonths(-12);
        var closed = await _db.Opportunities.AsNoTracking()
            .Where(o => (o.Stage == OpportunityStage.ClosedWon || o.Stage == OpportunityStage.ClosedLost) && (o.ClosedAt ?? o.UpdatedAt ?? o.CreatedAt) >= since)
            .Select(o => new { o.Stage, o.ExpectedRevenue, o.LostReason }).ToListAsync(ct);
        var won = closed.Where(o => o.Stage == OpportunityStage.ClosedWon).ToList();
        var lost = closed.Where(o => o.Stage == OpportunityStage.ClosedLost).ToList();
        var reasons = lost.GroupBy(o => string.IsNullOrWhiteSpace(o.LostReason) ? "Ohne Angabe" : o.LostReason!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new LostReasonDto(g.Key, g.Count(), g.Sum(o => o.ExpectedRevenue)))
            .OrderByDescending(r => r.Count).ThenByDescending(r => r.Value).Take(10).ToList();
        return new OpportunityForecastDto(open.Sum(o => o.ExpectedRevenue), open.Sum(o => W(o.ExpectedRevenue, o.Probability)), open.Count,
            undated.Sum(o => W(o.ExpectedRevenue, o.Probability)), undated.Count, overdue.Sum(o => W(o.ExpectedRevenue, o.Probability)), overdue.Count,
            months, won.Count, lost.Count, won.Sum(o => o.ExpectedRevenue), reasons);
    }
    public async Task DeleteAsync(Guid id, CancellationToken ct) { var o = await _db.Opportunities.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); o.IsDeleted = true; o.DeletedAt = DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); }
}

// === Support Tickets ===
public class SupportTicketServiceImpl : ISupportTicketService
{
    private readonly AppDbContext _db; private readonly GentleSuite.API.Hubs.AppNotifier _notifier; private readonly ICurrentUserService _cu;
    public SupportTicketServiceImpl(AppDbContext db, GentleSuite.API.Hubs.AppNotifier notifier, ICurrentUserService cu) { _db = db; _notifier = notifier; _cu = cu; }
    private IQueryable<SupportTicket> Query() => _db.SupportTickets.Include(t => t.Customer).Include(t => t.AssignedTo).Include(t => t.Comments);
    private static TicketListDto ToListDto(SupportTicket t) => new(t.Id, t.CustomerId, t.Customer?.CompanyName ?? "", t.Title, t.Priority, t.Status, t.Category, t.AssignedTo?.FullName, t.SlaDueDate, t.CreatedAt, t.Comments.Count);
    private static TicketDetailDto ToDetailDto(SupportTicket t) => new(t.Id, t.CustomerId, t.Customer?.CompanyName ?? "", t.SubscriptionId, t.Title, t.Description, t.Priority, t.Status, t.Category, t.AssignedToTeamMemberId, t.AssignedTo?.FullName, t.SlaDueDate, t.ResolvedAt, t.CreatedAt, t.Comments.OrderBy(c => c.CreatedAt).Select(c => new TicketCommentDto(c.Id, c.Content, c.AuthorName, c.IsInternal, c.CreatedAt)).ToList());
    public async Task<List<TicketListDto>> GetAllAsync(Guid? customerId, TicketStatus? status, TicketPriority? priority, CancellationToken ct) { var q = Query().AsQueryable(); if (customerId.HasValue) q = q.Where(t => t.CustomerId == customerId.Value); if (status.HasValue) q = q.Where(t => t.Status == status.Value); if (priority.HasValue) q = q.Where(t => t.Priority == priority.Value); return (await q.OrderByDescending(t => t.CreatedAt).ToListAsync(ct)).Select(ToListDto).ToList(); }
    public async Task<TicketDetailDto?> GetByIdAsync(Guid id, CancellationToken ct) { var t = await Query().FirstOrDefaultAsync(x => x.Id == id, ct); return t == null ? null : ToDetailDto(t); }
    public async Task<TicketDetailDto> CreateAsync(CreateTicketRequest req, CancellationToken ct)
    {
        var t = new SupportTicket { CustomerId = req.CustomerId, SubscriptionId = req.SubscriptionId, Title = req.Title, Description = req.Description, Priority = req.Priority, Category = req.Category, AssignedToTeamMemberId = req.AssignedToTeamMemberId };
        if (req.SubscriptionId.HasValue)
        {
            var sub = await _db.CustomerSubscriptions.Include(s => s.Plan).ThenInclude(p => p.SupportPolicy).FirstOrDefaultAsync(s => s.Id == req.SubscriptionId.Value, ct);
            if (sub?.Plan?.SupportPolicy != null)
            {
                var target = req.Priority switch
                {
                    TicketPriority.Critical => sub.Plan.SupportPolicy.S0ResponseTarget,
                    TicketPriority.High => sub.Plan.SupportPolicy.S1ResponseTarget,
                    TicketPriority.Medium => sub.Plan.SupportPolicy.S2ResponseTarget,
                    _ => sub.Plan.SupportPolicy.S3ResponseTarget
                };
                if (TryParseResponseTarget(target, out var duration))
                    t.SlaDueDate = DateTimeOffset.UtcNow.Add(duration);
            }
        }
        _db.SupportTickets.Add(t); await _db.SaveChangesAsync(ct);
        var created = await Query().FirstAsync(x => x.Id == t.Id, ct);
        await _notifier.NotifyAsync("ticket-created", $"Neues Ticket: {t.Title}", $"{created.Customer?.CompanyName} · Priorität {t.Priority}", "/tickets", _cu.UserId);
        return ToDetailDto(created);
    }
    public async Task<TicketDetailDto> UpdateAsync(Guid id, UpdateTicketRequest req, CancellationToken ct) { var t = await Query().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException(); t.Title = req.Title; t.Description = req.Description; t.Priority = req.Priority; t.Category = req.Category; t.AssignedToTeamMemberId = req.AssignedToTeamMemberId; t.SubscriptionId = req.SubscriptionId; await _db.SaveChangesAsync(ct); return ToDetailDto(await Query().FirstAsync(x => x.Id == id, ct)); }
    public async Task<TicketDetailDto> UpdateStatusAsync(Guid id, UpdateTicketStatusRequest req, CancellationToken ct) { var t = await _db.SupportTickets.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); t.Status = req.Status; if (req.Status == TicketStatus.Resolved || req.Status == TicketStatus.Closed) t.ResolvedAt ??= DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); return ToDetailDto(await Query().FirstAsync(x => x.Id == id, ct)); }
    public async Task<TicketCommentDto> AddCommentAsync(Guid id, AddTicketCommentRequest req, CancellationToken ct) { var c = new TicketComment { TicketId = id, Content = req.Content, IsInternal = req.IsInternal }; _db.TicketComments.Add(c); await _db.SaveChangesAsync(ct); return new TicketCommentDto(c.Id, c.Content, c.AuthorName, c.IsInternal, c.CreatedAt); }
    public async Task DeleteAsync(Guid id, CancellationToken ct) { var t = await _db.SupportTickets.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); t.IsDeleted = true; t.DeletedAt = DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); }

    private static bool TryParseResponseTarget(string? raw, out TimeSpan duration)
    {
        duration = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var lower = raw.Trim().ToLowerInvariant();
        var parts = lower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        if (!double.TryParse(parts[0], out var amount)) return false;
        if (lower.Contains("tag")) { duration = TimeSpan.FromDays(amount); return true; }
        if (lower.Contains("min")) { duration = TimeSpan.FromMinutes(amount); return true; }
        duration = TimeSpan.FromHours(amount);
        return true;
    }
}

// === CRM Activities ===
public class CrmActivityServiceImpl : ICrmActivityService
{
    private readonly AppDbContext _db;
    public CrmActivityServiceImpl(AppDbContext db) { _db = db; }
    private IQueryable<CrmActivity> Query() => _db.CrmActivities.Include(a => a.Customer).Include(a => a.AssignedTo);
    private static CrmActivityListDto ToListDto(CrmActivity a) => new(a.Id, a.CustomerId, a.Customer?.CompanyName, a.Type, a.Subject, a.Status, a.DueDate, a.CompletedAt, a.AssignedTo?.FullName, a.CreatedAt);
    private static CrmActivityDetailDto ToDetailDto(CrmActivity a) => new(a.Id, a.CustomerId, a.Customer?.CompanyName, a.ProjectId, a.OpportunityId, a.TicketId, a.Type, a.Subject, a.Description, a.Status, a.DueDate, a.CompletedAt, a.Duration, a.Direction, a.AssignedToTeamMemberId, a.AssignedTo?.FullName, a.CreatedAt);
    public async Task<List<CrmActivityListDto>> GetAllAsync(Guid? customerId, Guid? opportunityId, Guid? ticketId, CancellationToken ct) { var q = Query().AsQueryable(); if (customerId.HasValue) q = q.Where(a => a.CustomerId == customerId.Value); if (opportunityId.HasValue) q = q.Where(a => a.OpportunityId == opportunityId.Value); if (ticketId.HasValue) q = q.Where(a => a.TicketId == ticketId.Value); return (await q.OrderByDescending(a => a.CreatedAt).ToListAsync(ct)).Select(ToListDto).ToList(); }
    public async Task<CrmActivityDetailDto?> GetByIdAsync(Guid id, CancellationToken ct) { var a = await Query().FirstOrDefaultAsync(x => x.Id == id, ct); return a == null ? null : ToDetailDto(a); }
    public async Task<CrmActivityDetailDto> CreateAsync(CreateCrmActivityRequest req, CancellationToken ct) { var a = new CrmActivity { CustomerId = req.CustomerId, ProjectId = req.ProjectId, OpportunityId = req.OpportunityId, TicketId = req.TicketId, Type = req.Type, Subject = req.Subject, Description = req.Description, DueDate = req.DueDate, Duration = req.Duration, Direction = req.Direction, AssignedToTeamMemberId = req.AssignedToTeamMemberId }; _db.CrmActivities.Add(a); await _db.SaveChangesAsync(ct); return ToDetailDto(await Query().FirstAsync(x => x.Id == a.Id, ct)); }
    public async Task<CrmActivityDetailDto> UpdateAsync(Guid id, UpdateCrmActivityRequest req, CancellationToken ct) { var a = await _db.CrmActivities.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); a.Subject = req.Subject; a.Description = req.Description; a.DueDate = req.DueDate; a.Duration = req.Duration; a.Direction = req.Direction; a.AssignedToTeamMemberId = req.AssignedToTeamMemberId; await _db.SaveChangesAsync(ct); return ToDetailDto(await Query().FirstAsync(x => x.Id == id, ct)); }
    public async Task<CrmActivityDetailDto> CompleteAsync(Guid id, CompleteCrmActivityRequest req, CancellationToken ct) { var a = await _db.CrmActivities.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); a.Status = CrmActivityStatus.Completed; a.CompletedAt = req.CompletedAt ?? DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); return ToDetailDto(await Query().FirstAsync(x => x.Id == id, ct)); }
    public async Task DeleteAsync(Guid id, CancellationToken ct) { var a = await _db.CrmActivities.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException(); a.IsDeleted = true; a.DeletedAt = DateTimeOffset.UtcNow; await _db.SaveChangesAsync(ct); }
}

// === File Storage ===
public class LocalFileStorageService : IFileStorageService
{
    private readonly string _base;
    public LocalFileStorageService(string basePath = "uploads") { _base = basePath; Directory.CreateDirectory(_base); }
    public async Task<string> UploadAsync(Stream stream, string fileName, string contentType, CancellationToken ct) { var dir = Path.Combine(_base, DateTime.UtcNow.ToString("yyyy/MM")); Directory.CreateDirectory(dir); var path = Path.Combine(dir, $"{Guid.NewGuid()}{Path.GetExtension(fileName)}"); using var fs = File.Create(path); await stream.CopyToAsync(fs, ct); return path; }
    public Task<Stream> DownloadAsync(string path, CancellationToken ct) => Task.FromResult<Stream>(File.OpenRead(path));
    public Task DeleteAsync(string path, CancellationToken ct) { if (File.Exists(path)) File.Delete(path); return Task.CompletedTask; }
}

// === Export (Steuerbereich) ===
public class ExportServiceImpl(AppDbContext db, IPdfService pdf, IFileStorageService storage) : IExportService
{
    public async Task<ExportYearStatsDto> GetYearStatsAsync(int year, CancellationToken ct)
    {
        var (from, to) = FiscalYear.Range(year);
        var invCount = await db.Invoices.CountAsync(i => i.IsFinalized && i.InvoiceDate >= from && i.InvoiceDate < to, ct);
        var invTotal = await db.Invoices.Where(i => i.IsFinalized && i.InvoiceDate >= from && i.InvoiceDate < to).SumAsync(i => (decimal?)i.GrossTotal, ct) ?? 0;
        var expCount = await db.Expenses.CountAsync(e => e.ExpenseDate >= from && e.ExpenseDate < to, ct);
        var expTotal = await db.Expenses.Where(e => e.ExpenseDate >= from && e.ExpenseDate < to).SumAsync(e => (decimal?)e.GrossAmount, ct) ?? 0;
        var expWithReceipt = await db.Expenses.CountAsync(e => e.ExpenseDate >= from && e.ExpenseDate < to && e.ReceiptPath != null, ct);
        return new ExportYearStatsDto(year, invCount, invTotal, expCount, expTotal, expWithReceipt);
    }

    public async Task<byte[]> ExportYearZipAsync(int year, bool includeInvoices, bool includeExpenses, CancellationToken ct)
    {
        var (from, to) = FiscalYear.Range(year);
        var co = await db.CompanySettings.FirstOrDefaultAsync(ct) ?? new CompanySettings();
        var summary = new StringBuilder("Typ;Nummer;Datum;Partner;Netto (EUR);MwSt (EUR);Brutto (EUR);Status\n");

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (includeInvoices)
            {
                var invoices = await db.Invoices
                    .Include(i => i.Customer).ThenInclude(c => c.Contacts)
                    .Include(i => i.Customer).ThenInclude(c => c.Locations)
                    .Include(i => i.Lines)
                    .Where(i => i.IsFinalized && i.InvoiceDate >= from && i.InvoiceDate < to)
                    .OrderBy(i => i.InvoiceDate)
                    .ToListAsync(ct);

                foreach (var inv in invoices)
                {
                    var pdfBytes = await pdf.GenerateInvoicePdfAsync(inv, co, ct);
                    var safe = SanitizeFileName(inv.Customer.CompanyName);
                    var entry = zip.CreateEntry($"Rechnungen/{inv.InvoiceNumber}_{safe}.pdf", CompressionLevel.Fastest);
                    using var es = entry.Open();
                    await es.WriteAsync(pdfBytes, ct);
                    summary.AppendLine($"Rechnung;{inv.InvoiceNumber};{inv.InvoiceDate:dd.MM.yyyy};{inv.Customer.CompanyName};{inv.NetTotal:N2};{inv.VatAmount:N2};{inv.GrossTotal:N2};{inv.Status}");
                }
            }

            if (includeExpenses)
            {
                var expenses = await db.Expenses
                    .Where(e => e.ExpenseDate >= from && e.ExpenseDate < to)
                    .OrderBy(e => e.ExpenseDate)
                    .ToListAsync(ct);

                foreach (var exp in expenses)
                {
                    if (!string.IsNullOrEmpty(exp.ReceiptPath))
                    {
                        try
                        {
                            using var receiptStream = await storage.DownloadAsync(exp.ReceiptPath, ct);
                            var ext = Path.GetExtension(exp.ReceiptPath);
                            var name = $"{exp.ExpenseDate:yyyy-MM-dd}_{SanitizeFileName(exp.Supplier ?? exp.Description ?? "Ausgabe")}{ext}";
                            var entry = zip.CreateEntry($"Ausgaben/{name}", CompressionLevel.Fastest);
                            using var es = entry.Open();
                            await receiptStream.CopyToAsync(es, ct);
                        }
                        catch { /* skip unreadable receipts */ }
                    }
                    summary.AppendLine($"Ausgabe;{exp.ExpenseNumber ?? ""};{exp.ExpenseDate:dd.MM.yyyy};{exp.Supplier ?? ""};{exp.NetAmount:N2};{exp.VatAmount:N2};{exp.GrossAmount:N2};{exp.Status}");
                }
            }

            // DATEV Jahres-CSV
            var datevBytes = BuildDatevYearlyCsv(year, from, to, co, includeInvoices, includeExpenses);
            var datevEntry = zip.CreateEntry($"DATEV_{year}.csv", CompressionLevel.Fastest);
            await using (var datevEs = datevEntry.Open())
            {
                await datevEs.WriteAsync(datevBytes, ct);
            }

            // Zusammenfassung CSV
            var sumEntry = zip.CreateEntry($"Zusammenfassung_{year}.csv", CompressionLevel.Fastest);
            await using (var sumEs = sumEntry.Open())
            {
                await sumEs.WriteAsync(Encoding.UTF8.GetBytes(summary.ToString()), ct);
            }
        }

        ms.Position = 0;
        return ms.ToArray();
    }

    private byte[] BuildDatevYearlyCsv(int year, DateTimeOffset from, DateTimeOffset to, CompanySettings co, bool inclInv, bool inclExp)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"\"EXTF\";700;21;\"Buchungsstapel\";7;;;;;\"\";\"\";\"\";\"{co.TaxId ?? ""}\";;;;;{year}0101;4;;;;;;\"\";\"\"]");
        sb.AppendLine("Umsatz (ohne Soll/Haben-Kz);Soll/Haben-Kz;WKZ Umsatz;Kurs;Basisumsatz;WKZ Basisumsatz;Konto;Gegenkonto (ohne BU-Schluessel);BU-Schluessel;Belegdatum;Belegfeld 1;Belegfeld 2;Skonto;Buchungstext");
        if (inclInv)
        {
            var invs = db.Invoices.Include(i => i.Lines).Where(i => i.IsFinalized && i.InvoiceDate >= from && i.InvoiceDate < to).ToList();
            foreach (var inv in invs)
            {
                var sign = inv.Type == InvoiceType.Cancellation ? -1 : 1;
                foreach (var line in inv.Lines)
                {
                    var account = line.VatPercent == 19 ? "8400" : line.VatPercent == 7 ? "8300" : "8100";
                    var amount = (sign * line.GrossTotal).ToString("F2").Replace(".", ",");
                    sb.AppendLine($"{amount};S;EUR;;;;\"{account}\";\"1400\";;{inv.InvoiceDate:ddMM};\"{inv.InvoiceNumber}\";;;\"{line.Title}\"");
                }
            }
        }
        if (inclExp)
        {
            var exps = db.Expenses.Include(e => e.Category).Where(e => e.Status == ExpenseStatus.Booked && e.ExpenseDate >= from && e.ExpenseDate < to).ToList();
            foreach (var exp in exps)
            {
                var account = exp.Category?.AccountNumber ?? "4590";
                var amount = exp.GrossAmount.ToString("F2").Replace(".", ",");
                sb.AppendLine($"{amount};S;EUR;;;;\"{account}\";\"1600\";;{exp.ExpenseDate:ddMM};\"{exp.ExpenseNumber ?? ""}\";;;\"{exp.Supplier ?? exp.Description ?? ""}\"");
            }
        }
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    private static string SanitizeFileName(string s) =>
        string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.');
}
