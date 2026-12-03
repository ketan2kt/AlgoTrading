// Native database exports can contain pre-open observations. Production normal
// engines seed from the regular exchange session, never those earlier bars.
internal static class ReplayStudySessionInputs
{
    internal static bool RegularSession(DateTimeOffset openTimeUtc)
    {
        var time = TimeOnly.FromDateTime(openTimeUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
        return time >= new TimeOnly(9,15) && time < new TimeOnly(15,30);
    }
}
