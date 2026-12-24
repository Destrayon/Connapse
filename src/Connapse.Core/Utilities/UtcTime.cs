namespace Connapse.Core.Utilities;

/// <summary>
/// Converts a time from a request to UTC, the only kind Npgsql writes to a <c>timestamptz</c> column. JSON gives a
/// time with an offset (even <c>+00:00</c>) as local time and a time with no offset as unspecified.
/// </summary>
public static class UtcTime
{
    /// <summary>The same moment in UTC. A time with no time zone is read as UTC.</summary>
    public static DateTime? From(DateTime? time) => time switch
    {
        null => null,
        { Kind: DateTimeKind.Unspecified } t => DateTime.SpecifyKind(t, DateTimeKind.Utc),
        { } t => t.ToUniversalTime(),
    };
}
