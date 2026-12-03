using System.Security.Cryptography;
using System.Text;

namespace TradingSystem.Application.Execution;

public static class DailyReplayVerification
{
    public static DateOnly? DueDate(DateTimeOffset nowUtc)
    {
        var local = nowUtc.ToOffset(TimeSpan.FromHours(5.5));
        return local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            TimeOnly.FromDateTime(local.DateTime) >= new TimeOnly(16, 5)
            ? DateOnly.FromDateTime(local.DateTime) : null;
    }

    // Same queue identity survives process replacement and lost acknowledgments.
    public static Guid RequestId(DateOnly date, string policyFingerprint) => new(SHA256.HashData(
        Encoding.UTF8.GetBytes(FormattableString.Invariant($"daily-paper-verification-v1|{date:yyyy-MM-dd}|{policyFingerprint}"))).AsSpan(0, 16));
}
