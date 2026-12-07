namespace Supermarket.Domain;

/// <summary>ShiftAssignment.status: a Manager plans DRAFT rows, publishing makes them SCHEDULED (visible to Staff), CANCELLED ends one.</summary>
public static class ShiftAssignmentStatus
{
    public const string Draft = "DRAFT", Scheduled = "SCHEDULED", Cancelled = "CANCELLED";
}
public static class WorkShiftStatus
{
    public const string Active = "ACTIVE", Inactive = "INACTIVE";
}
public static class ShiftRules
{
    public static readonly int[] AllowedHours = [4];
    public const int MinimumZoneStaff = 1;
    public const double MaxDailyHours = 8;
    public static readonly TimeSpan MinimumNotice = TimeSpan.FromHours(24);
    // At the cutoff the assignment is locked, just like an expired SWAP/COVER request.
    public static DateTime ChangeDeadline(DateTime startsAt) => startsAt - MinimumNotice;
    public static bool CanChange(DateTime startsAt, DateTime now) => now < ChangeDeadline(startsAt);
    /// <summary>Longest range a schedule read or publish covers.</summary>
    public const int MaxRangeDays = 31;

    /// <summary>An end time at or before the start time means the shift ends the next day.</summary>
    public static double Hours(TimeOnly start, TimeOnly end)
    {
        var minutes = (end.ToTimeSpan() - start.ToTimeSpan()).TotalMinutes;
        return (minutes <= 0 ? minutes + 24 * 60 : minutes) / 60;
    }
    public static string WorkShift(string? name, TimeOnly start, TimeOnly end)
    {
        var clean = Rules.Text(name, 200, "Shift name");
        Rules.Require(start != end && AllowedHours.Contains((int)Hours(start, end)) && Hours(start, end) % 1 == 0, "INVALID_SHIFT_LENGTH",
            "A shift must last exactly 4 hours.");
        return clean;
    }
    /// <summary>Daily recurring windows, including overnight shifts. Touching endpoints are allowed.</summary>
    public static bool Overlaps(TimeOnly start, TimeOnly end, TimeOnly otherStart, TimeOnly otherEnd)
    {
        var a = start.ToTimeSpan().TotalSeconds;
        var b = a + Hours(start, end) * 3600;
        var c = otherStart.ToTimeSpan().TotalSeconds;
        var length = Hours(otherStart, otherEnd) * 3600;
        return new[] { c - 86400, c, c + 86400 }.Any(x => a < x + length && x < b);
    }
    /// <summary>Monday of the local Monday-Sunday work week containing the date.</summary>
    public static DateOnly WeekStart(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
    public static void Monday(DateOnly weekStart)
        => Rules.Require(WeekStart(weekStart) == weekStart, "INVALID_WEEK_START", "weekStart must be a Monday.");
    public static void Range(DateOnly from, DateOnly to)
        => Rules.Require(to >= from && to.DayNumber - from.DayNumber < MaxRangeDays, "INVALID_RANGE", $"The date range must be ordered and at most {MaxRangeDays} days.");
}
