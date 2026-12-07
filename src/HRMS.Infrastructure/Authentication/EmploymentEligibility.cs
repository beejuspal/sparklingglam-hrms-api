namespace HRMS.Infrastructure.Authentication;

/// <summary>Employment dates use the organization's calendar; leaving date is the inclusive last working day.</summary>
public static class EmploymentEligibility
{
    public static bool IsEligible(DateTime utcNow, string timeZoneId, string? status, DateTime? joiningDate, DateTime? leavingDate)
    {
        if (status != "Active" || joiningDate is null) return false;
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), zone).Date;
            return joiningDate.Value.Date <= today && (leavingDate is null || leavingDate.Value.Date >= today);
        }
        catch (TimeZoneNotFoundException) { return false; }
        catch (InvalidTimeZoneException) { return false; }
    }
}
