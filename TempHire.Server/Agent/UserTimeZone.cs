using System.Text.RegularExpressions;

namespace TempHire.Server.Agent;

/// <summary>
/// The user's date today.
///
/// <para>
/// The same moment is a different day in different time zones, and neither the server's time zone
/// nor UTC need be the user's.  Only the browser knows it, so the client sends its name with each
/// question, and the date is worked out here from the server's clock in UTC.  A name
/// (<c>America/Los_Angeles</c>) rather than an offset from UTC, because the offset changes with
/// daylight saving time.  The client doesn't send the date itself, so a wrong clock on the user's
/// computer doesn't matter.
/// </para>
/// </summary>
public static partial class UserTimeZone
{
    private const int MaxLength = 64;

    /// <summary>
    /// The date at <paramref name="now"/> in the time zone, or the UTC date if the name is missing,
    /// isn't an IANA name or isn't known here (a browser can know a newer one).  The date is then
    /// off by a day at most, which is better than not answering the question.
    /// </summary>
    public static DateOnly Today(string timeZone, DateTimeOffset now) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Find(timeZone)).DateTime);

    /// <summary>
    /// .NET finds IANA names on Windows too.  The check of the name comes first: it is the client's
    /// text, and on Linux, .NET looks it up as a file name in the time zone folder.
    /// </summary>
    private static TimeZoneInfo Find(string timeZone) =>
        timeZone is { Length: <= MaxLength }
        && IanaName().IsMatch(timeZone)
        && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var found)
            ? found
            : TimeZoneInfo.Utc;

    /// <summary>Letters, digits, <c>_</c>, <c>+</c> and <c>-</c>, in parts separated by <c>/</c>: no dots or spaces.</summary>
    [GeneratedRegex(@"\A[A-Za-z0-9_+\-]+(/[A-Za-z0-9_+\-]+)*\z")]
    private static partial Regex IanaName();
}
