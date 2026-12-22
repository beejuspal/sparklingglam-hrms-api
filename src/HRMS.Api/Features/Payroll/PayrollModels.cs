using HRMS.Infrastructure.Payroll;

namespace HRMS.Api.Features.Payroll;

public sealed record SalaryComponentInput(string Name, decimal Amount);
public sealed record SalaryStructureInput(string EffectiveFrom, decimal BasicMonthly, bool SsfEnrolled, decimal? CitMonthly, string TaxStatus,
    SalaryComponentInput[]? Allowances, SalaryComponentInput[]? Deductions);
public sealed record SalaryStructureItem(Guid Id, Guid EmployeeId, string EffectiveFrom, decimal BasicMonthly, bool SsfEnrolled, decimal CitMonthly, string TaxStatus,
    SalaryComponentInput[] Allowances, SalaryComponentInput[] Deductions, DateTime CreatedAtUtc);
public sealed record SalaryEmployeeItem(Guid EmployeeId, string EmployeeCode, string EmployeeName, string Status, SalaryStructureItem? Current);

public sealed record TaxSlabInput(decimal? UpperLimit, decimal Rate);
public sealed record PayrollSettingsInput(decimal SsfEmployeeRate, decimal SsfEmployerRate, bool SsfExemptsFirstSlab, decimal? RetirementDeductionCap,
    TaxSlabInput[] SingleSlabs, TaxSlabInput[] MarriedSlabs);
/// <summary>SettingsFromFiscalYear is the year whose rates apply (the latest saved at or before FiscalYear); null when none are saved.</summary>
public sealed record PayrollSettingsItem(int FiscalYear, string FiscalYearLabel, int? SettingsFromFiscalYear, decimal SsfEmployeeRate, decimal SsfEmployerRate,
    bool SsfExemptsFirstSlab, decimal? RetirementDeductionCap, TaxSlabInput[] SingleSlabs, TaxSlabInput[] MarriedSlabs);

public sealed record PayrollRunCreate(int BsYear, int BsMonth);
public sealed record PayrollRunAction(string Version, string? Remarks = null);
public sealed record FestivalInput(string Version, bool Include, decimal? Amount);
public sealed record GoLiveInput(string? Date);
public sealed record GoLiveItem(string? Date);
public sealed record PaidDaysAdjustmentInput(string Version, decimal Days, string? Reason);
public sealed record PayrollRunItem(Guid Id, int BsYear, int BsMonth, int FiscalYear, string FromDate, string ToDate, int MonthDays, string Status, string[] Warnings,
    int EmployeeCount, decimal TotalGross, decimal TotalNet, Guid CreatedByUserId, Guid? SubmittedByUserId, DateTime? SubmittedAtUtc,
    Guid? ApprovedByUserId, DateTime? ApprovedAtUtc, DateTime CalculatedAtUtc, string Version, bool MonthEnded, bool NeedsRecalculation);
public sealed record PayrollLineItem(Guid Id, Guid EmployeeId, string EmployeeCode, string EmployeeName, decimal PaidDays, decimal AbsentDays, decimal BasicMonthly,
    decimal EarnedBasic, decimal Allowances, bool IncludeFestival, decimal? FestivalAmount, decimal Festival, decimal Gross, decimal SsfEmployee, decimal SsfEmployer,
    decimal Cit, decimal Tds, decimal OtherDeductions, decimal TotalDeductions, decimal Net, PayLine[] Items, string[] Warnings, decimal UnpaidLeaveDays, decimal AdjustmentDays = 0, string? AdjustmentReason = null);
public sealed record PayrollHistoryItem(Guid ActorUserId, string Action, string? Remarks, DateTime CreatedAtUtc);
public sealed record PayrollRunDetail(PayrollRunItem Run, PayrollLineItem[] Lines, PayrollHistoryItem[] History);
public sealed record PayslipSummary(Guid LineId, Guid RunId, int BsYear, int BsMonth, string FromDate, string ToDate, decimal Gross, decimal TotalDeductions, decimal Net, DateTime? ApprovedAtUtc);
public sealed record PayslipDetail(Guid LineId, Guid RunId, int BsYear, int BsMonth, string FromDate, string ToDate, int MonthDays, string RunStatus,
    string OrganizationName, DateTime? ApprovedAtUtc, PayrollLineItem Line);
