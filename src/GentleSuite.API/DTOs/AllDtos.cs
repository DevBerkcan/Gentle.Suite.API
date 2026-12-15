using GentleSuite.Domain.Enums;

namespace GentleSuite.Application.DTOs;

// === Auth ===
public record LoginRequest(string Email, string Password);
public record LoginResponse(string Token, string Email, string FullName, List<string> Roles, DateTimeOffset Expiry, string? UserId = null, string? AvatarUrl = null);

// === Pagination ===
/// <summary>Year: optionaler Geschäftsjahr-Filter (Berliner Kalenderjahr) für Angebote, Rechnungen und Schätzungen.</summary>
public record PaginationParams(int Page = 1, int PageSize = 25, string? Search = null, string? SortBy = null, bool SortDesc = false, int? Year = null);
public record PagedResult<T>(List<T> Items, int TotalCount, int Page, int PageSize)
{
    public int TotalPages => (int)Math.Ceiling(TotalCount / (double)PageSize);
}

// === Customer ===
public record CustomerListDto(Guid Id, string CompanyName, string? CustomerNumber, string? Industry, CustomerStatus Status, string? PrimaryContactName, string? PrimaryContactEmail, int ProjectCount, DateTimeOffset CreatedAt, string? Street = null, string? City = null, decimal TotalRevenue = 0);
public class CustomerDetailDto
{
    public Guid Id { get; set; }
    public string CompanyName { get; set; } = "";
    public string? CustomerNumber { get; set; }
    public string? Industry { get; set; }
    public string? Website { get; set; }
    public string? TaxId { get; set; }
    public string? VatId { get; set; }
    public CustomerStatus Status { get; set; }
    public bool ReminderStop { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public List<ContactDto> Contacts { get; set; } = new();
    public List<LocationDto> Locations { get; set; } = new();
    public List<Guid> DesiredServiceIds { get; set; } = new();
    public bool OnboardingIntakeDone { get; set; }
    public bool IntakePending { get; set; }
    public OpportunitySource? DataSource { get; set; }
    public string? DataSourceNote { get; set; }
    public DateTimeOffset? PrivacyNoticeSentAt { get; set; }
    public string? PrivacyNoticeVersion { get; set; }
    public string? EInvoiceBuyerReference { get; set; }
}
public record CreateCustomerRequest(string CompanyName, string? Industry, string? Website, string? TaxId, string? VatId, CreateContactRequest PrimaryContact, CreateLocationRequest? PrimaryLocation, List<Guid>? DesiredServiceIds, OpportunitySource? DataSource = null, string? DataSourceNote = null);
public record UpdatePrivacyNoticeRequest(string Version);
public record CreateCustomerQuickRequest(string Email, string? CompanyName);
public record CustomerIntakeSubmitRequest(string CompanyName, string FirstName, string LastName, string? Phone, string? Street, string? City, string? ZipCode, string? Country);
public record CustomerIntakeInfoDto(string? CompanyName, string Email, bool AlreadyCompleted);
/// <summary>EInvoiceBuyerReference: null = unverändert lassen, "" = löschen.</summary>
public record UpdateCustomerRequest(string CompanyName, string? Industry, string? Website, string? TaxId, string? VatId, CustomerStatus Status, string? EInvoiceBuyerReference = null);
public record DuplicateCheckRequest(string CompanyName, string? Email, string? Phone, Guid? ExcludeCustomerId = null);
public record DuplicateHitDto(Guid CustomerId, string CompanyName, string? ContactName, string? Email, string? Phone, string MatchType);
public record DuplicateCheckResultDto(bool HasDuplicate, List<DuplicateHitDto> Matches);
public record GdprExportDto(Guid CustomerId, string CompanyName, string? CustomerNumber, string? Industry, string? Website, string? TaxId, string? VatId, List<ContactDto> Contacts, List<LocationDto> Locations, List<CustomerNoteDto> Notes, DateTimeOffset ExportedAt);
public record GdprEraseRequest(string? Reason = null);
public record ContactDto(Guid Id, string FirstName, string LastName, string Email, string? Phone, string? Position, bool IsPrimary);
public record CreateContactRequest(string FirstName, string LastName, string Email, string? Phone, string? Position, bool IsPrimary = false);
public record LocationDto(Guid Id, string Label, string Street, string City, string ZipCode, string Country, bool IsPrimary);
public record CreateLocationRequest(string Label, string Street, string City, string ZipCode, string Country = "Deutschland", bool IsPrimary = true);

// === Notes ===
public record CustomerNoteDto(Guid Id, string Title, string Content, NoteType Type, bool IsPinned, DateTimeOffset CreatedAt, string? CreatedBy);
public record CreateNoteRequest(string Title, string Content, NoteType Type = NoteType.General, bool IsPinned = false);
public record UpdateNoteRequest(string Title, string Content, NoteType Type, bool IsPinned);

// === Onboarding ===
public class OnboardingWorkflowDto
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public Guid? ProjectId { get; set; }
    public string TemplateName { get; set; } = string.Empty;
    public OnboardingStatus Status { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public List<OnboardingStepDto> Steps { get; set; } = new();
}
public record OnboardingStepDto(Guid Id, string Title, string? Description, int SortOrder, OnboardingStepStatus Status, DateTimeOffset? DueDate, List<TaskItemDto> Tasks);
public record TaskItemDto(Guid Id, string Title, string? Description, int SortOrder, TaskItemStatus Status, DateTimeOffset? DueDate, string? AssigneeId);
public record UpdateStepStatusRequest(OnboardingStepStatus Status);
public record UpdateTaskStatusRequest(TaskItemStatus Status);
public record OnboardingTemplateListDto(Guid Id, string Name, bool IsDefault, int StepCount);

// === Project ===
public record ProjectListDto(Guid Id, string Name, ProjectStatus Status, string CustomerName, DateTimeOffset? StartDate, DateTimeOffset? DueDate);
public class ProjectDetailDto
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public ProjectStatus Status { get; set; }
    public DateTimeOffset? StartDate { get; set; }
    public DateTimeOffset? DueDate { get; set; }
    public decimal? BudgetHours { get; set; }
    public decimal TotalLoggedHours { get; set; }
    public List<MilestoneDto> Milestones { get; set; } = new();
    public List<ProjectCommentDto> Comments { get; set; } = new();
}
public record CreateProjectRequest(Guid CustomerId, string Name, string? Description, DateTimeOffset? StartDate, DateTimeOffset? DueDate, string? ManagerId, Guid OnboardingTemplateId, decimal? BudgetHours = null);
public record MilestoneDto(Guid Id, string Title, int SortOrder, DateTimeOffset? DueDate, bool IsCompleted);
public record ProjectCommentDto(Guid Id, string Content, string? AuthorName, DateTimeOffset CreatedAt);
public record CreateMilestoneRequest(string Title, int SortOrder = 0, DateTimeOffset? DueDate = null, bool IsCompleted = false);
public record CreateProjectCommentRequest(string Content);
public record ProjectBoardTaskDto(Guid Id, Guid ProjectId, string Title, string? Description, ProjectBoardTaskStatus Status, int SortOrder, string? AssigneeName, DateTimeOffset? DueDate, DateTimeOffset CreatedAt, string? CreatedBy);
public record CreateProjectBoardTaskRequest(string Title, string? Description, string? AssigneeName, DateTimeOffset? DueDate = null, ProjectBoardTaskStatus Status = ProjectBoardTaskStatus.Todo);
public record UpdateProjectBoardTaskRequest(string Title, string? Description, string? AssigneeName, DateTimeOffset? DueDate = null);
public record MoveProjectBoardTaskRequest(ProjectBoardTaskStatus Status, int SortOrder);

// === Quote ===
public record QuoteListDto(Guid Id, string QuoteNumber, string CustomerName, QuoteStatus Status, SignatureStatus SignatureStatus, decimal GrandTotal, int Version, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, bool HasInvoice = false);
public class QuoteDetailDto
{
    public Guid Id { get; set; }
    public string QuoteNumber { get; set; } = "";
    public Guid QuoteGroupId { get; set; }
    public bool IsCurrentVersion { get; set; }
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    public Guid? ContactId { get; set; }
    public int Version { get; set; }
    public QuoteStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? Subject { get; set; }
    public string? IntroText { get; set; }
    public string? OutroText { get; set; }
    public string? Notes { get; set; }
    public string? InternalNotes { get; set; }
    public string? CustomerComment { get; set; }
    public decimal TaxRate { get; set; }
    public TaxMode TaxMode { get; set; }
    public decimal SubtotalOneTime { get; set; }
    public decimal SubtotalMonthly { get; set; }
    public decimal Subtotal { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal GrandTotal { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public SignatureStatus SignatureStatus { get; set; }
    public string? SignatureData { get; set; }
    public string? SignedByName { get; set; }
    public string? SignedByEmail { get; set; }
    public DateTimeOffset? SignedAt { get; set; }
    public bool B2bAuthorityConfirmed { get; set; }
    public bool RequiresAgencyContract { get; set; }
    public string? PrimaryContactEmail { get; set; }
    public List<QuoteLineDto> Lines { get; set; } = new();
    public List<string>? LegalTextBlockKeys { get; set; }
    public List<LegalTextBlockDto>? LegalTextBlockOptions { get; set; }
    public List<string>? PaymentTermKeys { get; set; }
    public List<PaymentTermOptionDto>? PaymentTermOptions { get; set; }
    public string? ChosenPaymentTermKey { get; set; }
    public List<int>? InstallmentPeriodOptionsMonths { get; set; }
    public int? ChosenInstallmentMonths { get; set; }
    public PaymentPlanConfigDto? PaymentPlanConfig { get; set; }
    public List<PaymentPlanOptionResolvedDto>? PaymentPlanOptions { get; set; }
    public string? ChosenPaymentPlanOptionKey { get; set; }
    public DateTimeOffset? PaymentPlanTransferredAt { get; set; }
}

public record QuoteVersionDto(Guid Id, Guid QuoteGroupId, string QuoteNumber, int Version, bool IsCurrentVersion, QuoteStatus Status, DateTimeOffset CreatedAt, DateTimeOffset? SentAt);
public record QuoteLineDto(Guid Id, Guid? ServiceCatalogItemId, Guid? SubscriptionPlanId, string Title, string? Description, decimal Quantity, decimal UnitPrice, decimal DiscountPercent, QuoteLineType LineType, int VatPercent, int SortOrder, decimal Total);
public record CreateQuoteRequest(Guid CustomerId, Guid? ContactId, string? Subject, string? IntroText, string? OutroText, string? Notes, decimal TaxRate = 19m, TaxMode TaxMode = TaxMode.Standard, List<CreateQuoteLineRequest>? Lines = null, Guid? TemplateId = null, List<string>? LegalTextBlockKeys = null, List<string>? PaymentTermKeys = null, List<int>? InstallmentPeriodOptionsMonths = null);
public record CreateQuoteLineRequest(Guid? ServiceCatalogItemId, string Title, string? Description, decimal Quantity, decimal UnitPrice, decimal DiscountPercent = 0, QuoteLineType LineType = QuoteLineType.OneTime, int VatPercent = 19, int SortOrder = 0, Guid? SubscriptionPlanId = null);
public record SendQuoteRequest(string? RecipientEmail = null, string? Message = null, int ExpirationDays = 14, bool RequireSignature = true);
public record ApprovalRequest(bool Accepted, string? Comment, string? SignatureData, string? SignedByName, string? SignedByEmail, bool B2bAuthorityConfirmed = false, string? ChosenPaymentTermKey = null, int? ChosenInstallmentMonths = null, string? ChosenPaymentPlanOptionKey = null);
public record UpdateQuoteRequest(string? Subject, string? IntroText, string? OutroText, string? Notes, decimal? TaxRate, TaxMode? TaxMode, List<string>? PaymentTermKeys = null, List<int>? InstallmentPeriodOptionsMonths = null, List<string>? LegalTextBlockKeys = null, PaymentPlanConfigDto? PaymentPlanConfig = null);

// === Preisangebot (payment-plan configurator) ===
public record PaymentPlanHybridConfigDto(decimal DownPaymentPercent, decimal TotalAmount, int DurationMonths);
public record PaymentPlanMonthlyConfigDto(decimal TotalAmount);
public record PaymentPlanConfigDto(PaymentPlanHybridConfigDto Hybrid, PaymentPlanMonthlyConfigDto Monthly12, PaymentPlanMonthlyConfigDto Monthly24);
public record PaymentPlanOptionResolvedDto(string Key, string Title, string Subtitle, decimal? DownPayment, decimal? MonthlyAmount, decimal TotalAmount, int? Months);
public record QuoteTemplateDto(Guid Id, string Name, string? Description, List<QuoteTemplateLineDto> Lines);
public record QuoteTemplateLineDto(Guid Id, string Title, string? Description, decimal Quantity, decimal UnitPrice, QuoteLineType LineType, int SortOrder);

// === Invoice (GoBD) ===
public record InvoiceListDto(Guid Id, string InvoiceNumber, InvoiceType Type, string CustomerName, InvoiceStatus Status, decimal GrossTotal, DateTimeOffset InvoiceDate, DateTimeOffset DueDate, DateTimeOffset? PaidAt, string Kind = InvoiceKinds.Standard);

/// <summary>Abgeleitete Rechnungsart für Listen-Filter/Badge. Wird nicht gespeichert, sondern aus
/// Invoice.Type, SubscriptionId (+ CustomerSubscription.IsInstallmentPlan) und
/// CustomerSubscription.DownPaymentInvoiceId berechnet. Die Arten schließen sich gegenseitig aus.</summary>
public static class InvoiceKinds
{
    public const string Standard = "standard";        // normale Einzelrechnung
    public const string Installment = "installment";  // Ratenzahlung (Rate eines Ratenplans)
    public const string DownPayment = "downpayment";  // Anzahlung zu einem Ratenplan
    public const string Recurring = "recurring";      // Serienrechnung (Abo)
    public const string Cancellation = "cancellation"; // Stornorechnung
    public const string CreditNote = "creditnote";    // Gutschrift
    public static readonly string[] All = { Standard, Installment, DownPayment, Recurring, Cancellation, CreditNote };
}
public class InvoiceDetailDto
{
    public Guid Id { get; set; }
    public string InvoiceNumber { get; set; } = "";
    public InvoiceType Type { get; set; }
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    public InvoiceStatus Status { get; set; }
    public TaxMode TaxMode { get; set; }
    public DateTimeOffset InvoiceDate { get; set; }
    public DateTimeOffset DueDate { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public decimal NetTotal { get; set; }
    public decimal VatAmount { get; set; }
    public decimal GrossTotal { get; set; }
    public decimal VatRate { get; set; }
    public string? Subject { get; set; }
    public string? IntroText { get; set; }
    public string? OutroText { get; set; }
    public string? Notes { get; set; }
    public string? PaymentTerms { get; set; }
    public bool IsFinalized { get; set; }
    public DateTimeOffset? FinalizedAt { get; set; }
    public bool ReminderStop { get; set; }
    public List<InvoiceLineDto> Lines { get; set; } = new();
    public List<InvoiceVatSummaryDto> VatSummary { get; set; } = new();
    public List<InvoicePaymentDto> Payments { get; set; } = new();
    public decimal PaidAmount { get; set; }
    public decimal OpenAmount { get; set; }
}
public record InvoiceLineDto(Guid Id, string Title, string? Description, string? Unit, decimal Quantity, decimal UnitPrice, int VatPercent, int SortOrder, decimal NetTotal, decimal VatAmount, decimal GrossTotal, decimal DiscountPercent = 0);
public record InvoicePaymentDto(Guid Id, decimal Amount, DateTimeOffset PaymentDate, string? PaymentMethod, string? Reference);
public record InvoiceVatSummaryDto(int VatPercent, decimal NetAmount, decimal VatAmount, decimal GrossAmount);
public record CreateInvoiceRequest(Guid CustomerId, Guid? QuoteId, string? Subject, string? IntroText, string? OutroText, string? Notes, TaxMode TaxMode = TaxMode.Standard, int PaymentTermDays = 14, List<CreateInvoiceLineRequest>? Lines = null, InvoiceType Type = InvoiceType.Standard);
public record CreateInvoiceLineRequest(string Title, string? Description, string? Unit, decimal Quantity, decimal UnitPrice, int VatPercent = 19, int SortOrder = 0,  int LineType = 0, decimal DiscountPercent = 0);
public record UpdateInvoiceLineRequest(string Title, string? Description, string? Unit, decimal Quantity, decimal UnitPrice, int VatPercent = 19, int SortOrder = 0, int LineType = 0, decimal DiscountPercent = 0);
public record UpdateInvoiceRequest(string? Subject, string? IntroText, string? OutroText, string? Notes, TaxMode TaxMode, DateTimeOffset InvoiceDate, DateTimeOffset DueDate, List<UpdateInvoiceLineRequest> Lines);
public record FinalizeInvoiceRequest(bool SendEmail = true);
public record RecordPaymentRequest(decimal Amount, DateTimeOffset? PaymentDate, string? PaymentMethod, string? Reference, string? Note);
public record CreateCancellationRequest(string? Reason);

// === Expense ===
public record ExpenseListDto(Guid Id, string? ExpenseNumber, string? Supplier, string? CategoryName, decimal GrossAmount, int VatPercent, DateTimeOffset ExpenseDate, ExpenseStatus Status, bool IsRecurring = false, string? EInvoiceFormat = null);
public class ExpenseDetailDto
{
    public Guid Id { get; set; }
    public string? ExpenseNumber { get; set; }
    public string? Supplier { get; set; }
    public string? SupplierTaxId { get; set; }
    public Guid? ExpenseCategoryId { get; set; }
    public string? CategoryName { get; set; }
    public string? Description { get; set; }
    public decimal NetAmount { get; set; }
    public int VatPercent { get; set; }
    public decimal VatAmount { get; set; }
    public decimal GrossAmount { get; set; }
    public string? ReceiptPath { get; set; }
    public DateTimeOffset ExpenseDate { get; set; }
    public ExpenseStatus Status { get; set; }
    public string? AccountNumber { get; set; }
    public bool IsRecurring { get; set; }
    public RecurringInterval? RecurringInterval { get; set; }
    public DateTimeOffset? RecurringNextDate { get; set; }
    public string? SupplierInvoiceNumber { get; set; }
    public string? EInvoiceFormat { get; set; }
}
public record CreateExpenseRequest(string? Supplier, string? SupplierTaxId, Guid? ExpenseCategoryId, string? Description, decimal NetAmount, int VatPercent = 19, DateTimeOffset? ExpenseDate = null, string? AccountNumber = null, bool IsRecurring = false, RecurringInterval? RecurringInterval = null, DateTimeOffset? RecurringNextDate = null);
public record EInvoiceImportResultDto(List<ExpenseDetailDto> Expenses, GentleSuite.Infrastructure.Services.EInvoiceViewDto View, string? Warning);
public record ExpenseCategoryDto(Guid Id, string Name, string? AccountNumber, int SortOrder);

// === Journal ===
public record JournalEntryDto(Guid Id, string EntryNumber, DateTimeOffset BookingDate, string? Description, string? Reference, JournalEntryStatus Status, decimal TotalDebit, decimal TotalCredit, bool IsBalanced, List<JournalEntryLineDto> Lines);
public record JournalEntryLineDto(Guid Id, string AccountNumber, string AccountName, bool IsDebit, decimal Amount, string? Note);
public record CreateJournalEntryRequest(DateTimeOffset BookingDate, string? Description, string? Reference, List<CreateJournalEntryLineRequest> Lines);
public record CreateJournalEntryLineRequest(string AccountNumber, string AccountName, bool IsDebit, decimal Amount, string? Note);

// === Tax ===
public record VatPeriodDto(Guid Id, int Year, int Month, bool IsQuarterly, decimal OutputVat, decimal InputVat, decimal PayableTax, bool IsSubmitted);
public record VatReportDto(int Year, int Month, decimal OutputVat19, decimal OutputVat7, decimal TotalOutputVat, decimal InputVat, decimal PayableTax, decimal NetBase19, decimal NetBase7, List<VatReportLineDto> InvoiceLines, List<VatReportLineDto> ExpenseLines,
    bool SmallBusiness = false, decimal NoVatRevenue = 0, decimal UnjustifiedVat = 0, List<string>? VatDocuments = null, decimal ReverseChargeNet = 0, List<VatKennzahlDto>? Kennzahlen = null, decimal NonDeductibleInputVat = 0);
/// <summary>ELSTER-Kennzahl der UStVA (Ausfüllhilfe): KZ 81/86/46 in vollen Euro, alle übrigen mit Cent.</summary>
public record VatKennzahlDto(string Kz, string Label, decimal Value);
public record VatReportLineDto(string DocumentNumber, DateTimeOffset Date, string? Description, decimal NetAmount, decimal VatAmount, int VatPercent);

// === DATEV ===
public record DatevExportRequest(int Year, int Month, bool IncludeInvoices = true, bool IncludeExpenses = true, bool IncludeJournal = true);

// === Bank ===
public record BankTransactionDto(Guid Id, DateTimeOffset TransactionDate, string? Description, decimal Amount, string? Sender, string? Recipient, string? Reference, BankTransactionStatus Status, Guid? MatchedInvoiceId);
public record MatchBankTransactionRequest(Guid? InvoiceId, Guid? ExpenseId);

// === Integrations (PayPal + GoCardless / Fyrst) ===
public record IntegrationSettingsDto(
    bool PayPalEnabled, string? PayPalClientId, bool PayPalHasSecret, DateTimeOffset? PayPalLastSync,
    bool BankEnabled, string? BankAccountId, string? BankRequisitionId, DateTimeOffset? BankLastSync);
public record UpdatePayPalRequest(string ClientId, string ClientSecret);
public record SetupBankRequest(string GoCardlessSecretId, string GoCardlessSecretKey, string Iban);
public record ConfirmBankRequest(string RequisitionId);

// === Subscription ===
public record SubscriptionPlanDto(Guid Id, string Name, string? Description, decimal MonthlyPrice, BillingCycle BillingCycle, SubscriptionPlanCategory Category, bool IsActive, WorkScopeRuleDto? WorkScopeRule, SupportPolicyDto? SupportPolicy);
public record WorkScopeRuleDto(string? FairUseDescription, List<string> IncludedItems, List<string> ExcludedItems, int? MaxHoursPerMonth);
public record SupportPolicyDto(string? S0ResponseTarget, string? S1ResponseTarget, string? S2ResponseTarget, string? S3ResponseTarget);
public record CustomerSubscriptionDto(Guid Id, Guid PlanId, string PlanName, Guid CustomerId, string? CustomerName, SubscriptionStatus Status, DateTimeOffset StartDate, DateTimeOffset NextBillingDate, decimal MonthlyPrice, BillingCycle ContractBillingCycle, int? ContractDurationMonths, Guid? ContractQuoteId, Guid? QuoteLineId, string? ContractReference, int? ContractVersion, DateTimeOffset? ContractAcceptedAt, string? ContractAcceptedByName, string? ContractAcceptedByEmail, bool BusinessCustomerConfirmed, DateTimeOffset? BusinessCustomerConfirmedAt, DateTimeOffset? ConfirmedAt, string? MollieMandateStatus, DateTimeOffset? MandateEmailSentAt, string? MandateEmailRecipient, string? MandateEmailStatus, string? MandateEmailLastError, int MandateEmailAttemptCount, DateTimeOffset? BillingAuthorizedAt, bool IsInstallmentPlan, decimal? TotalInstallmentAmount, int InstallmentsCompleted, string? InstallmentSourceTitle, decimal PaidAmount = 0, decimal? InstallmentSurchargePercent = null, decimal? DownPaymentPercent = null, Guid? DownPaymentInvoiceId = null, string? PaymentPlanOptionKey = null, string BillingStage = "review", bool RequiresAgencyContract = true,
    // Mollie-Überarbeitung (docs/mollie-api-contract.md §2)
    DateTimeOffset? NextCollectionDate = null, decimal? NextCollectionAmount = null, string? NextCollectionInvoiceNumber = null, bool NextCollectionIsForecast = false, string? NextCollectionBlockedReason = null,
    string? MandateMethod = null, string? MandateAccountLast4 = null, string? MandateSetupUrl = null, int InvoicesPaid = 0, int InvoicesTotal = 0, decimal OutstandingAmount = 0,
    // Letzter Einrichtungsversuch des Kunden über /payment/setup/{token} (LastSetupError = null → erfolgreich bzw. kein Fehler)
    DateTimeOffset? LastSetupAttemptAt = null, string? LastSetupAttemptMethod = null, string? LastSetupError = null, int? SetupAttemptCount = null,
    // Fester Abbuchungstag (1–28) als Ausnahme; null = Standard (Einzug zum Periodenbeginn)
    int? CollectionDayOfMonth = null,
    // Vertragsnachweis außerhalb von Gentlesuite (statt unterschriebenem Agenturvertrag)
    string? ExternalContractReference = null, DateTimeOffset? ExternalContractConfirmedAt = null, string? ExternalContractConfirmedBy = null,
    // Mollie-Einzug oder nur Rechnungsversand (Kunde überweist)
    SubscriptionPaymentMethod PaymentMethod = SubscriptionPaymentMethod.Mollie);
/// <summary>Date = actual collection day (PaymentCollectionDueDate of an issued invoice, else forecast); Amount = gross.</summary>
public record BillingOccurrenceDto(Guid SubscriptionId, string CustomerName, string Title, bool IsInstallmentPlan, DateTimeOffset Date, decimal Amount, bool IsLastInstallment, string? InvoiceNumber = null, bool IsForecast = true);
public record BillingCalendarDto(List<BillingOccurrenceDto> Occurrences, decimal TotalNext30Days, decimal TotalNext90Days);
public record CreateSubscriptionRequest(Guid CustomerId, Guid PlanId, Guid? ContractQuoteId, bool BusinessCustomerConfirmed, DateTimeOffset? StartDate, int? ContractDurationMonths = null);
public record CreateInstallmentPlanRequest(Guid CustomerId, Guid QuoteId, int Months);
public record CreateManualInstallmentPlanRequest(Guid CustomerId, string Title, decimal TotalAmount, decimal? DownPaymentAmount, decimal MonthlyAmount, bool BusinessCustomerConfirmed, DateTimeOffset? FirstInstallmentDate = null);
public record EligibleSubscriptionQuoteDto(Guid Id, string QuoteNumber, int Version, string? Subject, decimal MonthlyPrice, DateTimeOffset AcceptedAt, string? SignedByName, string? SignedByEmail);
public record SubscriptionInvoiceDto(Guid Id, string InvoiceNumber, DateTimeOffset InvoiceDate, DateTimeOffset? BillingPeriodStart, DateTimeOffset? BillingPeriodEnd, decimal GrossTotal, InvoiceStatus Status, string? PaymentCollectionStatus, DateTimeOffset? PaymentCollectionDueDate, int CollectionAttemptCount = 0, DateTimeOffset? PaidAt = null, bool ChargedBack = false, string? LastFailureReason = null);
/// <summary>POST /api/invoices/{id}/collection-date — verschiebt den geplanten SEPA-Einzug einer Abo-Rechnung (Admin).</summary>
public record RescheduleCollectionRequest(DateOnly Date, string? Reason = null, bool NotifyCustomer = false);
/// <summary>PUT /api/subscriptions/{id}/collection-day — fester Abbuchungstag 1–28 oder null (= Standard, Periodenbeginn). Admin.
/// Gilt nur für künftig erstellte Rechnungen; bereits erstellte Rechnungen behalten ihren Einzugstermin.</summary>
public record SetCollectionDayRequest(int? Day);
public record SetPaymentMethodRequest(SubscriptionPaymentMethod PaymentMethod);
/// <summary>PUT /api/subscriptions/{id}/external-contract — Reference null/leer entfernt den Nachweis wieder.</summary>
public record SetExternalContractRequest(string? Reference);
public record UpdateSubscriptionStatusRequest(SubscriptionStatus Status, string? Reason = null);
public record MollieMandateCheckoutDto(string CheckoutUrl, string PaymentId, string Status);
public record MandateEmailResultDto(bool Sent, string? Recipient, DateTimeOffset? SentAt, string Status, string? Error);
/// <summary>Status shown on the public mandate-result page after a customer returns from Mollie's checkout.
/// "valid": a usable recurring mandate now exists. "pending": Mollie/the bank is still processing.
/// "failed": the payment/mandate did not go through (FailureMessage has the reason where Mollie provides one).</summary>
public record MollieMandateStatusDto(string Status, string? FailureMessage);
// Öffentliche Mandats-Einrichtung (docs/mollie-api-contract.md §1)
public record MandateSetupMethodsDto(bool Iban, bool Card);
public record MandateSetupExistingDto(string Method, string? AccountLast4);
public record MandateSetupInfoDto(string Status, string CustomerName, string? ContactName, string CreditorName, string? CreditorId, string? Description, string? AmountText, MandateSetupMethodsDto Methods, string? MandateText, MandateSetupExistingDto? ExistingMandate, DateTimeOffset? NextCollectionDate = null, decimal? NextCollectionAmount = null);
public record MandateSetupIbanRequest(string? AccountHolder, string? Iban, bool Confirm);
public record MandateSetupStatusDto(string Status);
public record MandateSetupCheckoutDto(string CheckoutUrl);
// Zahlungs-Monitoring (docs/mollie-api-contract.md §3)
public record BillingRunDto(DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, bool Succeeded, int InvoicesCreated, int CollectionsStarted, int Failures, string? Error);
public record MandateReconcileRunDto(DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, bool Succeeded, int Updated, string? Error);
public record PaymentIssueDto(string Severity, string Kind, string Title, string? Detail, string? CustomerName, Guid? SubscriptionId, Guid? InvoiceId, DateTimeOffset? Since);
public record PaymentIssueCountsDto(int Critical, int Warning, int Info);
public record PaymentMonitoringDto(BillingRunDto? LastBillingRun, MandateReconcileRunDto? LastMandateReconcile, List<PaymentIssueDto> Issues, PaymentIssueCountsDto Counts);
public record CreatePlanRequest(string Name, string? Description, decimal MonthlyPrice, BillingCycle BillingCycle, SubscriptionPlanCategory Category);
public record UpdatePlanRequest(string Name, string? Description, decimal MonthlyPrice, BillingCycle BillingCycle, SubscriptionPlanCategory Category, bool IsActive);

// === Time Tracking ===
public record TimeEntryDto(Guid Id, Guid? ProjectId, string? ProjectName, Guid? CustomerId, string? CustomerName, string Description, DateTimeOffset Date, decimal Hours, bool IsBillable, bool IsInvoiced, decimal? HourlyRate, DateTimeOffset CreatedAt);
public record CreateTimeEntryRequest(Guid? ProjectId, Guid? CustomerId, string Description, DateTimeOffset Date, decimal Hours, bool IsBillable = true, decimal? HourlyRate = null);
public record TimeEntrySummaryDto(decimal TotalHours, decimal BillableHours, decimal NonBillableHours, decimal BillableAmount);

// === Service Catalog ===
public record ServiceCategoryDto(Guid Id, string Name, string? Description, int SortOrder, List<ServiceCatalogItemDto> Items);
public record ServiceCatalogItemDto(Guid Id, Guid CategoryId, string Name, string? Description, string? ShortCode, decimal? DefaultPrice, QuoteLineType DefaultLineType, int SortOrder);

// === Email ===
public record EmailLogDto(Guid Id, string To, string Subject, EmailStatus Status, string? Error, DateTimeOffset CreatedAt, DateTimeOffset? SentAt, string? TemplateKey);

// === Legal Text ===
public record LegalTextBlockDto(Guid Id, string Key, string Title, string Content, int SortOrder, LegalDocumentType Type, bool AutoAttachToQuotes, string? AttachmentFileName, DateTimeOffset CreatedAt = default, DateTimeOffset? UpdatedAt = null);
public record CreateLegalTextRequest(string Key, string Title, string Content, int SortOrder = 0, LegalDocumentType Type = LegalDocumentType.Sonstiges, bool AutoAttachToQuotes = false);

// === Payment Terms ===
public record PaymentTermOptionDto(Guid Id, string Key, string Title, string Content, int SortOrder);
public record CreatePaymentTermOptionRequest(string Key, string Title, string Content, int SortOrder = 0);

// === Contract Templates ===
public record ContractSectionDto(string Title, string Content);
public record ContractTemplateDto(Guid Id, string Key, string Name, bool IsActive, int SortOrder, List<ContractSectionDto> Sections, List<string>? DefaultBlockKeys = null);
public record CreateContractTemplateRequest(string Key, string Name, List<ContractSectionDto> Sections, int SortOrder = 0, List<string>? DefaultBlockKeys = null);
public record UpdateContractTemplateRequest(string Name, bool IsActive, int SortOrder, List<ContractSectionDto> Sections, List<string>? DefaultBlockKeys = null);

// === Contract Clause Blocks (Leistungsbausteine für den Vertrags-Assistenten) ===
public record ContractClauseBlockDto(Guid Id, string Key, string Category, string Title, string Content, bool IsActive, int SortOrder, bool IsCreativeWork);
public record CreateContractClauseBlockRequest(string Key, string Category, string Title, string Content, int SortOrder = 0, bool IsCreativeWork = false);
public record UpdateContractClauseBlockRequest(string Category, string Title, string Content, bool IsActive, int SortOrder, bool IsCreativeWork);

// === Agency Contracts ===
public record AgencyContractDto(Guid Id, string ContractNumber, Guid CustomerId, string? CustomerName, Guid? QuoteId, string? QuoteNumber, Guid? SubscriptionId, string? SubscriptionTitle, Guid? ContractTemplateId, string ContractTypeName, AgencyContractStatus Status, List<ContractSectionDto> Sections, decimal? TotalContractValue, string? RepSignedByName, DateTimeOffset? RepSignedAt, DateTimeOffset? SentAt, string? CustomerSignedByName, string? CustomerSignedByEmail, DateTimeOffset? CustomerSignedAt, string? CustomerSignatureData, string? DeclineReason, DateTimeOffset CreatedAt, bool IsFinalized);
public record CreateAgencyContractRequest(Guid? QuoteId, Guid? SubscriptionId, Guid ContractTemplateId);
public record UpdateAgencyContractSectionsRequest(List<ContractSectionDto> Sections);
public record ProcessAgencyContractApprovalRequest(bool Accepted, string? SignerName, string? SignerEmail, string? SignatureData, string? DeclineReason);
public record ContractTriageItemDto(Guid Id, string Kind, Guid CustomerId, string CustomerName, string Title, string? Reference, DateTimeOffset SinceDate, Guid? AgencyContractId, AgencyContractStatus? ContractStatus);

/// <summary>Auto-derived party data shown (read-only) at the top of the Vertrags-Assistent — pulled from
/// Customer/Contact/CompanySettings, never re-typed by the user.</summary>
public record ContractPartyPreviewDto(string AuftragnehmerName, string AuftragnehmerAdresse, string AuftraggeberName, string AuftraggeberAdresse, string? AuftraggeberAnsprechpartner, decimal SuggestedBetrag, string SuggestedBetragLabel);
public record CustomerAddressSnapshotDto(string Name, string? Strasse, string? Plz, string? Ort, string? Land, string? Ansprechpartner);
/// <summary>Answers to the Vertrags-Assistent's two real input steps (Rahmenbedingungen + Leistungen). All party/address
/// data is auto-derived server-side from Quote/Subscription/Customer — never re-submitted by the client.</summary>
public record GenerateContractRequest(
    Guid? QuoteId,
    Guid? SubscriptionId,
    decimal VerguetungBetrag,
    string? VerguetungAnmerkung,
    int ZahlungsfristTage,
    bool HatFesteLaufzeit,
    int? LaufzeitMonate,
    int? KuendigungsfristMonate,
    List<string> OptionaleKlauselKeys,
    List<string> LeistungsBlockKeys,
    Guid? SchnellstartTemplateId,
    string? Leistungsbeschreibung = null // projektbezogener Abschnitt, z. B. vom Vertrags-Agenten vorgeschlagen
);

// === Activity ===
public record ActivityLogDto(Guid Id, string EntityType, Guid EntityId, string Action, string? Description, string? UserName, DateTimeOffset CreatedAt);

// === Company Settings ===
public record CompanySettingsDto(Guid Id, string CompanyName, string? LegalName, string Street, string ZipCode, string City, string Country, string? Phone, string? Email, string? Website, string? TaxId, string? VatId, string? BankName, string? Iban, string? Bic, string? RegisterCourt, string? RegisterNumber, string? ManagingDirector, TaxMode DefaultTaxMode, AccountingMode AccountingMode, string? LogoPath, string? InvoiceIntroTemplate, string? InvoiceOutroTemplate, string? QuoteIntroTemplate, string? QuoteOutroTemplate, int InvoicePaymentTermDays, int QuoteValidityDays, string? InternalCopyEmail = null, int QuoteFollowUpDays = 7, bool QuoteFollowUpEmailToCustomer = false, string? QuoteAboutText = null, string? DatevConsultantNumber = null, string? DatevClientNumber = null);
public record UpdateCompanySettingsRequest(string CompanyName, string? LegalName, string Street, string ZipCode, string City, string? Phone, string? Email, string? Website, string? TaxId, string? VatId, string? BankName, string? Iban, string? Bic, string? RegisterCourt, string? RegisterNumber, string? ManagingDirector, TaxMode DefaultTaxMode, AccountingMode AccountingMode, string? InvoiceIntroTemplate, string? InvoiceOutroTemplate, string? QuoteIntroTemplate, string? QuoteOutroTemplate, int InvoicePaymentTermDays, int QuoteValidityDays, string? InternalCopyEmail = null, int? QuoteFollowUpDays = null, bool? QuoteFollowUpEmailToCustomer = null, string? QuoteAboutText = null, string? DatevConsultantNumber = null, string? DatevClientNumber = null);
public record NumberRangeDto(string EntityType, int Year, string Prefix, int NextValue, int Padding);
public record UpdateNumberRangeRequest(string EntityType, int Year, string Prefix, int NextValue, int Padding);
public record ReminderSettingsDto(int Level1Days, int Level2Days, int Level3Days, decimal Level1Fee, decimal Level2Fee, decimal Level3Fee, decimal AnnualInterestPercent);
public record UpdateReminderSettingsRequest(int Level1Days, int Level2Days, int Level3Days, decimal Level1Fee, decimal Level2Fee, decimal Level3Fee, decimal AnnualInterestPercent);
public record UpdateReminderStopRequest(bool ReminderStop);

// === Dashboard ===
public record DashboardKpis(int OpenOnboardings, int OverdueTasks, int OpenQuotes, int OverdueInvoices, int ActiveCustomers, int ActiveSubscriptions, decimal MonthlyRecurringRevenue);
public record FinanceDashboardDto(decimal RevenueThisMonth, decimal RevenueLastMonth, decimal OpenReceivables, decimal OverdueReceivables, int OverdueInvoiceCount, decimal ExpensesThisMonth, decimal VatPayable, decimal TaxReserveRecommendation, List<MonthlyRevenueDto> RevenueChart);
public record MonthlyRevenueDto(int Year, int Month, decimal Revenue, decimal Expenses);

// === Export ===
public record ExportYearStatsDto(int Year, int InvoiceCount, decimal InvoiceGrossTotal, int ExpenseCount, decimal ExpenseGrossTotal, int ExpensesWithReceipt);

// === File ===
public record FileUploadDto(Guid Id, string FileName, string ContentType, long FileSize, DateTimeOffset CreatedAt);

// === Account ===
public record ChartOfAccountDto(Guid Id, string AccountNumber, string Name, AccountType Type, bool IsSystem, bool IsActive);

// === User Management ===
public record UserListDto(string Id, string Email, string FirstName, string LastName, bool IsActive, List<string> Roles, string? AvatarUrl = null)
{
    public string FullName => $"{FirstName} {LastName}".Trim();
}
public record CreateUserRequest(string Email, string FirstName, string LastName, string Password, List<string> Roles);
public record UpdateUserRequest(string FirstName, string LastName, bool IsActive, List<string> Roles);
public record ResetPasswordRequest(string NewPassword);

// === Expense Update ===
public record UpdateExpenseRequest(string? Supplier, string? SupplierTaxId, Guid? ExpenseCategoryId, string? Description, decimal NetAmount, int VatPercent, DateTimeOffset? ExpenseDate, bool IsRecurring = false, RecurringInterval? RecurringInterval = null, DateTimeOffset? RecurringNextDate = null);

// === Expense Category CRUD ===
public record CreateExpenseCategoryRequest(string Name, string? AccountNumber, int SortOrder = 0);
public record UpdateExpenseCategoryRequest(string Name, string? AccountNumber, int SortOrder);

// === Project Update ===
public record UpdateProjectRequest(string Name, string? Description, ProjectStatus Status, DateTimeOffset? StartDate, DateTimeOffset? DueDate, decimal? BudgetHours = null);

// === Time-to-Invoice ===
public record CreateInvoiceFromTimeEntriesRequest(Guid CustomerId, List<Guid> TimeEntryIds, string? Subject = null, int PaymentTermDays = 14);

// === Customer Email ===
public record SendCustomerEmailRequest(string To, string Subject, string Body);

// === Password Reset ===
public record ForgotPasswordRequest(string Email);
public record ResetPasswordConfirmRequest(string Email, string Token, string NewPassword);

// === Service Catalog CRUD ===
public record CreateServiceCategoryRequest(string Name, string? Description, int SortOrder = 0);
public record UpdateServiceCategoryRequest(string Name, string? Description, int SortOrder);
public record CreateServiceItemRequest(Guid CategoryId, string Name, string? Description, string? ShortCode, decimal? DefaultPrice, QuoteLineType DefaultLineType = QuoteLineType.OneTime, int SortOrder = 0);
public record UpdateServiceItemRequest(Guid CategoryId, string Name, string? Description, string? ShortCode, decimal? DefaultPrice, QuoteLineType DefaultLineType, int SortOrder);

// === Quote Template CRUD ===
public record CreateQuoteTemplateRequest(string Name, string? Description, List<CreateQuoteTemplateLineRequest> Lines);
public record CreateQuoteTemplateLineRequest(string Title, string? Description, decimal Quantity, decimal UnitPrice, QuoteLineType LineType, int SortOrder = 0);
public record UpdateQuoteTemplateRequest(string Name, string? Description, List<CreateQuoteTemplateLineRequest> Lines);

// === Onboarding Template CRUD ===
public record CreateOnboardingTemplateRequest(string Name, bool IsDefault, List<CreateOnboardingStepTemplateRequest> Steps);
public record CreateOnboardingStepTemplateRequest(string Title, string? Description, int SortOrder, int DefaultDurationDays = 7, List<CreateOnboardingTaskTemplateRequest>? Tasks = null);
public record CreateOnboardingTaskTemplateRequest(string Title, string? Description, int SortOrder = 0);
public record OnboardingTemplateDetailDto(Guid Id, string Name, bool IsDefault, List<OnboardingStepTemplateDto> Steps);
public record OnboardingStepTemplateDto(Guid Id, string Title, string? Description, int SortOrder, int DefaultDurationDays, List<OnboardingTaskTemplateDto> Tasks);
public record OnboardingTaskTemplateDto(Guid Id, string Title, string? Description, int SortOrder);

// === Email Template ===
public record EmailTemplateDto(Guid Id, string Key, string Subject, string Body, string? VariablesSchema, bool IsActive);
public record CreateEmailTemplateRequest(string Key, string Subject, string Body, string? VariablesSchema, bool IsActive = true);

// === Contact List ===
public record ContactListDto(Guid Id, string FirstName, string LastName, string Email, string? Phone, string? Position, bool IsPrimary, Guid CustomerId, string CompanyName);

// === Contact/Location Update ===
public record UpdateContactRequest(string FirstName, string LastName, string Email, string? Phone, string? Position, bool IsPrimary);
public record UpdateLocationRequest(string Label, string Street, string City, string ZipCode, string Country, bool IsPrimary);

// === Team Members ===
public record TeamMemberDto(Guid Id, string FirstName, string LastName, string FullName, string? Email, string? Phone, string? JobTitle, bool IsActive, string? AppUserId);
public record CreateTeamMemberRequest(string FirstName, string LastName, string? Email, string? Phone, string? JobTitle, string? AppUserId);
public record UpdateTeamMemberRequest(string FirstName, string LastName, string? Email, string? Phone, string? JobTitle, bool IsActive, string? AppUserId);

// === Products ===
public record ProductDto(Guid Id, string Name, string? Description, string Unit, decimal DefaultPrice, bool IsActive, List<TeamMemberDto> TeamMembers);
public record CreateProductRequest(string Name, string? Description, string Unit, decimal DefaultPrice);
public record UpdateProductRequest(string Name, string? Description, string Unit, decimal DefaultPrice, bool IsActive);

// === Price Lists ===
public record PriceListDto(Guid Id, Guid? CustomerId, string Name, string? Description, bool IsTemplate, bool IsActive, List<PriceListItemDto> Items);
public record PriceListItemDto(Guid Id, string Title, string? Description, string Unit, decimal UnitPrice, int SortOrder);
public record CreatePriceListRequest(Guid? CustomerId, string Name, string? Description, bool IsTemplate = false);
public record UpdatePriceListRequest(string Name, string? Description, bool IsActive);
public record UpsertPriceListItemRequest(string Title, string? Description, string Unit, decimal UnitPrice, int SortOrder = 0);
public record ClonePriceListRequest(Guid TemplateId, Guid CustomerId);

// === Opportunities ===
public record OpportunityListDto(Guid Id, Guid CustomerId, string CustomerName, string Title, OpportunityStage Stage, int Probability, decimal ExpectedRevenue, DateTimeOffset? CloseDate, string? AssignedToName, DateTimeOffset CreatedAt, string? LostReason = null, DateTimeOffset? ClosedAt = null);
public record OpportunityDetailDto(Guid Id, Guid CustomerId, string CustomerName, Guid? ContactId, string? ContactName, string Title, OpportunityStage Stage, int Probability, decimal ExpectedRevenue, DateTimeOffset? CloseDate, Guid? AssignedToTeamMemberId, string? AssignedToName, OpportunitySource? Source, string? LostReason, Guid? QuoteId, string? Notes, DateTimeOffset CreatedAt);
public record CreateOpportunityRequest(Guid CustomerId, Guid? ContactId, string Title, OpportunityStage Stage = OpportunityStage.Qualification, int Probability = 10, decimal ExpectedRevenue = 0, DateTimeOffset? CloseDate = null, Guid? AssignedToTeamMemberId = null, OpportunitySource? Source = null, string? Notes = null);
public record UpdateOpportunityRequest(Guid? ContactId, string Title, int Probability, decimal ExpectedRevenue, DateTimeOffset? CloseDate, Guid? AssignedToTeamMemberId, OpportunitySource? Source, string? LostReason, Guid? QuoteId, string? Notes);
public record UpdateOpportunityStageRequest(OpportunityStage Stage, string? LostReason = null);
public record ForecastMonthDto(int Year, int Month, decimal Pipeline, decimal Weighted, int Count);
public record LostReasonDto(string Reason, int Count, decimal Value);
public record OpportunityForecastDto(decimal OpenPipeline, decimal OpenWeighted, int OpenCount, decimal UndatedWeighted, int UndatedCount, decimal OverdueWeighted, int OverdueCount, List<ForecastMonthDto> Months, int WonLast12Months, int LostLast12Months, decimal WonValueLast12Months, List<LostReasonDto> LostReasons);

// === Support Tickets ===
public record TicketListDto(Guid Id, Guid CustomerId, string CustomerName, string Title, TicketPriority Priority, TicketStatus Status, TicketCategory Category, string? AssignedToName, DateTimeOffset? SlaDueDate, DateTimeOffset CreatedAt, int CommentCount);
public record TicketDetailDto(Guid Id, Guid CustomerId, string CustomerName, Guid? SubscriptionId, string Title, string? Description, TicketPriority Priority, TicketStatus Status, TicketCategory Category, Guid? AssignedToTeamMemberId, string? AssignedToName, DateTimeOffset? SlaDueDate, DateTimeOffset? ResolvedAt, DateTimeOffset CreatedAt, List<TicketCommentDto> Comments);
public record TicketCommentDto(Guid Id, string Content, string? AuthorName, bool IsInternal, DateTimeOffset CreatedAt);
public record CreateTicketRequest(Guid CustomerId, Guid? SubscriptionId, string Title, string? Description, TicketPriority Priority = TicketPriority.Medium, TicketCategory Category = TicketCategory.General, Guid? AssignedToTeamMemberId = null);
public record UpdateTicketRequest(string Title, string? Description, TicketPriority Priority, TicketCategory Category, Guid? AssignedToTeamMemberId, Guid? SubscriptionId);
public record UpdateTicketStatusRequest(TicketStatus Status);
public record AddTicketCommentRequest(string Content, bool IsInternal = false);

// === CRM Activities ===
public record CrmActivityListDto(Guid Id, Guid? CustomerId, string? CustomerName, CrmActivityType Type, string Subject, CrmActivityStatus Status, DateTimeOffset? DueDate, DateTimeOffset? CompletedAt, string? AssignedToName, DateTimeOffset CreatedAt);
public record CrmActivityDetailDto(Guid Id, Guid? CustomerId, string? CustomerName, Guid? ProjectId, Guid? OpportunityId, Guid? TicketId, CrmActivityType Type, string Subject, string? Description, CrmActivityStatus Status, DateTimeOffset? DueDate, DateTimeOffset? CompletedAt, int? Duration, CallDirection? Direction, Guid? AssignedToTeamMemberId, string? AssignedToName, DateTimeOffset CreatedAt);
public record CreateCrmActivityRequest(Guid? CustomerId, Guid? ProjectId, Guid? OpportunityId, Guid? TicketId, CrmActivityType Type, string Subject, string? Description, DateTimeOffset? DueDate, int? Duration, CallDirection? Direction, Guid? AssignedToTeamMemberId);
public record UpdateCrmActivityRequest(string Subject, string? Description, DateTimeOffset? DueDate, int? Duration, CallDirection? Direction, Guid? AssignedToTeamMemberId);
public record CompleteCrmActivityRequest(DateTimeOffset? CompletedAt = null);

// === Berichte ===
public record RevenueByCustomerDto(string CustomerName, Guid CustomerId, decimal Revenue, int InvoiceCount);
public record ExpenseByCategoryDto(string CategoryName, decimal Amount, int Count);

// === Globale Suche ===
public record GlobalSearchResultDto(List<SearchHitDto> Customers, List<SearchHitDto> Invoices, List<SearchHitDto> Quotes, List<SearchHitDto> Projects);
public record SearchHitDto(Guid Id, string Title, string? Subtitle, string Route);

// === Kalender ===
public record CalendarEventDto(string Id, DateTimeOffset Date, string Title, string? Subtitle, string Type, string Route, string Color);

// === Kundendokumente ===
public record CustomerDocumentDto(Guid Id, Guid CustomerId, string FileName, string ContentType, long FileSizeBytes, string? Notes, DateTimeOffset CreatedAt);

// === CSV-Import ===
public record CsvImportRowDto(int Row, string CompanyName, string FirstName, string LastName, string Email, string? Phone, string? Position, string? Street, string? City, string? ZipCode, string? Country, string? Industry, string? Website);
public record CsvImportResultDto(int Imported, int Skipped, List<string> Errors);

// === Schätzungen (Aufwandsschätzungen) ===
/// <summary>One bullet / list entry. Label is an optional bold lead-in ("Datenschutz: …").</summary>
public class EstimateItemDto { public string? Label { get; set; } public string Text { get; set; } = string.Empty; }
/// <summary>Module / Ausbaustufe row with a fixed-price range (Pauschale von–bis, netto).</summary>
public class EstimateModuleDto { public string Title { get; set; } = string.Empty; public string? Description { get; set; } public decimal? PriceFrom { get; set; } public decimal? PriceTo { get; set; } }
public class EstimateTimelineRowDto { public string Phase { get; set; } = string.Empty; public string? Period { get; set; } public string? Result { get; set; } }
/// <summary>Everything list-like of an Estimate, persisted as Estimate.ContentJson.</summary>
public class EstimateContentDto
{
    public List<EstimateItemDto> Basis { get; set; } = new();          // 01 Grundlage
    public List<EstimateItemDto> Decisions { get; set; } = new();      // 01 Festlegungen
    public List<EstimateItemDto> Architecture { get; set; } = new();   // 02 Architektur
    public List<EstimateItemDto> Implementation { get; set; } = new(); // 02 Umsetzung
    public List<EstimateItemDto> Pilot { get; set; } = new();          // 02 Pilotbetrieb
    public List<EstimateModuleDto> Modules { get; set; } = new();      // 03 Module
    public List<EstimateModuleDto> Extensions { get; set; } = new();   // 03 Ausbaustufen (optional)
    public List<EstimateItemDto> Assumptions { get; set; } = new();    // 03 Annahmen und Abhängigkeiten
    public List<EstimateItemDto> Exclusions { get; set; } = new();     // 03 Nicht im Umfang enthalten
    public List<EstimateItemDto> Risks { get; set; } = new();          // 04
    public List<EstimateItemDto> OpenQuestions { get; set; } = new();  // 05
    public List<EstimateTimelineRowDto> Timeline { get; set; } = new();// 06
    public List<EstimateItemDto> NextSteps { get; set; } = new();      // 07
}
public record EstimateListDto(Guid Id, string EstimateNumber, string Title, Guid? CustomerId, string? CustomerName, string Version, decimal? FixedPrice, decimal ModulesFrom, decimal ModulesTo, EstimateStatus Status, DateTimeOffset Date, DateTimeOffset CreatedAt);
public record EstimateDto(Guid Id, string EstimateNumber, Guid? CustomerId, string? CustomerName, string? CustomerDisplayName,
    string Title, string? Subtitle, string Version, DateTimeOffset Date, string? PreparedBy, string? ApprovedBy, string? Responsible,
    string Classification, EstimateStatus Status, decimal? FixedPrice, string? FixedPriceLabel,
    string? SituationText, string? ProposalText, string? CostNote, string? OperationText, string? TimelineNote,
    EstimateContentDto Content, decimal ModulesFrom, decimal ModulesTo, decimal ExtensionsFrom, decimal ExtensionsTo,
    DateTimeOffset CreatedAt, DateTimeOffset? UpdatedAt, Guid? QuoteId = null);
/// <summary>"fixed" = Festpreis anteilig auf die Module verteilt, "upper"/"lower"/"middle" = obere/untere Spanne bzw. Mitte je Modul.</summary>
public record CreateQuoteFromEstimateRequest(string PriceMode = "fixed");
/// <summary>Create + update payload (full replace of all editable fields).</summary>
public record SaveEstimateRequest(Guid? CustomerId, string? CustomerDisplayName, string Title, string? Subtitle, string? Version, DateTimeOffset? Date,
    string? PreparedBy, string? ApprovedBy, string? Responsible, string? Classification, EstimateStatus? Status,
    decimal? FixedPrice, string? FixedPriceLabel, string? SituationText, string? ProposalText, string? CostNote, string? OperationText, string? TimelineNote,
    EstimateContentDto? Content);

// === Rechts-Ablauf pro Projekt (Legal-Cockpit-Workflow) ===
public record LegalWorkflowSubStepDto(string Key, string Title, string State, string? Note, DateTimeOffset? At, bool Manual, bool Optional, string? Hint = null);
public record LegalWorkflowStepDto(string Key, int Number, string Title, string Description, string State, List<LegalWorkflowSubStepDto> SubSteps);
public record LegalWorkflowListItemDto(Guid QuoteId, string QuoteNumber, string? Subject, Guid CustomerId, string CustomerName, QuoteStatus QuoteStatus, int DoneSteps, int TotalSteps, string? NextStep, bool HasProblem, DateTimeOffset LastActivity);
public record LegalWorkflowDto(Guid QuoteId, string QuoteNumber, string? Subject, Guid CustomerId, string CustomerName, QuoteStatus QuoteStatus, decimal QuoteTotal,
    Guid? AgencyContractId, string? AgencyContractNumber, Guid? AvContractId, string? ContactEmail, int DoneSteps, int TotalSteps, List<LegalWorkflowStepDto> Steps,
    DateTimeOffset? RightsRequestedAt, string? RightsRequestedTo, DateTimeOffset? RightsGrantedAt, string? RightsGrantedByName, bool RightsReferenceConsent,
    DateTimeOffset? AcceptanceRequestedAt, string? AcceptanceRequestedTo, DateTimeOffset? AcceptanceDeadline, string? AcceptanceScope, string? AcceptanceResult,
    DateTimeOffset? AcceptanceRespondedAt, string? AcceptanceByName, string? AcceptanceRemarks, bool AcceptanceDeemed);
public record UpdateLegalWorkflowItemRequest(string Key, string State, string? Note);
public record SendLegalRequestRequest(string? RecipientEmail, string? Scope = null, int DeadlineDays = 14);
public record PublicRightsReleaseDto(string ProviderName, string CustomerName, string ProjectTitle, string QuoteNumber, string Text, bool AlreadyConfirmed, DateTimeOffset? ConfirmedAt, string? ConfirmedByName, string? ContactName, string? ContactEmail);
public record ConfirmRightsReleaseRequest(string Name, string Email, bool Confirm, bool ReferenceConsent);
public record PublicAcceptanceDto(string ProviderName, string CustomerName, string ProjectTitle, string QuoteNumber, string? Scope, string Text, DateTimeOffset? Deadline, string? Result, DateTimeOffset? RespondedAt, string? ByName, string? ContactName, string? ContactEmail);
public record ProcessAcceptanceRequest(string Result, string Name, string Email, string? Remarks, string? SignatureData);
