using Microsoft.Extensions.Configuration;

namespace TradingSystem.Infrastructure;

// A stale recorder setting must fail closed, never start a second trading host.
public static class ReplayRecorderHosting
{
    public static bool IsRecorder(IConfiguration configuration) =>
        configuration["ApplicationRole"] == "ReplayRecorder";
}
