namespace TradingSystem.Application.Diagnostics;

// Null means no unambiguous observation, never a zero-volume minute.
public sealed record SensexVolumeMinute(DateTimeOffset Close, long? Groww, long? Upstox);
public sealed record SensexVolumeReport(DateOnly Session, Guid ContractId, string Symbol,
    string GrowwStatus, string UpstoxStatus, IReadOnlyList<SensexVolumeMinute> Minutes);

public interface ISensexVolumeAudit
{
    Task<SensexVolumeReport?> ReadAsync(CancellationToken cancellationToken);
}
