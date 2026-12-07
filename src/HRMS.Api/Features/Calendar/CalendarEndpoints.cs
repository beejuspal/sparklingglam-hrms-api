using System.Globalization;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Calendar;

public static class CalendarEndpoints
{
    private static readonly string[] Months = ["Baishakh", "Jestha", "Ashadh", "Shrawan", "Bhadra", "Ashwin", "Kartik", "Mangsir", "Poush", "Magh", "Falgun", "Chaitra"];
    private static string Text(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Text(BikramDate date) => $"{date.Year:D4}-{date.Month:D2}-{date.Day:D2}";

    public static IEndpointRouteBuilder MapCalendarDates(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/calendar").WithTags("Calendar dates").RequireAuthorization()
            .AddEndpointFilter<AuthRequestFilter>().AddEndpointFilter<PeopleErrorFilter>();
        group.MapGet("/metadata", async (SqlConnectionFactory connections, IOptions<AuthOptions> auth, TimeProvider clock, CancellationToken ct) =>
        {
            await using var connection = await connections.OpenAsync(ct);
            var zone = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition("SELECT TimeZoneId FROM org.Organizations WHERE Id=@Org AND Status='Active';", new { Org = auth.Value.OrganizationId }, commandTimeout: 5, cancellationToken: ct)) ?? throw PeopleFailure.Missing();
            DateOnly today;
            try { today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), TimeZoneInfo.FindSystemTimeZoneById(zone)).DateTime); }
            catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
            { throw PeopleFailure.Conflict("The organization timezone is unavailable. Ask HR to review the configuration."); }
            return Results.Ok(new
            {
                minAd = Text(BikramSambatCalendar.MinGregorian),
                maxAd = Text(BikramSambatCalendar.MaxGregorian),
                minBs = Text(BikramSambatCalendar.MinBikram),
                maxBs = Text(BikramSambatCalendar.MaxBikram),
                months = Months.Select((name, index) => new { value = index + 1, name }),
                todayAd = Text(today),
                todayBs = Text(BikramSambatCalendar.FromGregorian(today)),
                timeZoneId = zone
            });
        });
        group.MapGet("/convert", (string? ad = null, string? bs = null) =>
        {
            if ((ad is null) == (bs is null)) throw InvalidDate();
            try
            {
                DateOnly gregorian; BikramDate bikram;
                if (ad is not null)
                {
                    if (!DateOnly.TryParseExact(ad, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out gregorian)) throw InvalidDate();
                    bikram = BikramSambatCalendar.FromGregorian(gregorian);
                }
                else
                {
                    if (bs!.Length != 10 || bs[4] != '-' || bs[7] != '-' ||
                        !int.TryParse(bs.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) ||
                        !int.TryParse(bs.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month) ||
                        !int.TryParse(bs.AsSpan(8, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var day)) throw InvalidDate();
                    bikram = new(year, month, day); gregorian = BikramSambatCalendar.ToGregorian(bikram);
                }
                return Results.Ok(new { ad = Text(gregorian), bs = Text(bikram), bsYear = bikram.Year, bsMonth = bikram.Month, bsDay = bikram.Day, daysInBsMonth = BikramSambatCalendar.DaysInMonth(bikram.Year, bikram.Month) });
            }
            catch (ArgumentException) { throw InvalidDate(); }
        });
        return endpoints;
    }

    private static PeopleFailure InvalidDate() => new("invalid_calendar_date", 400, "Enter one valid AD or Bikram Sambat date within the supported calendar range.");
}
