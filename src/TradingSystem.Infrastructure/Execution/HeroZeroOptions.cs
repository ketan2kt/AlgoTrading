namespace TradingSystem.Infrastructure.Execution;

public sealed class HeroZeroOptions
{
    public const string SectionName = "PaperTrading:HeroZero";
    public bool Enabled { get; init; } = true;
    public int ScanIntervalSeconds { get; init; } = 30;
    public int ManagementIntervalSeconds { get; init; } = 5;
    public string EntryWindowStart { get; init; } = "14:25";
    public string EntryCutoff { get; init; } = "15:00";
    public string ForcedExit { get; init; } = "15:20";
    public decimal TargetPremium { get; init; } = 20m;
    public decimal MinimumPremium { get; init; } = 5m;
    public decimal MaximumPremium { get; init; } = 40m;
    public decimal SensexTargetPremium { get; init; } = 50m;
    public decimal SensexMaximumPremium { get; init; } = 100m;
    public decimal MaximumSpreadPercent { get; init; } = 15m;
    public decimal MaximumPremiumImbalancePercent { get; init; } = 25m;
    public decimal MinimumCandidateScore { get; init; } = 0.55m;
    public decimal MaximumCombinedPremium { get; init; } = 70m;
    public decimal CombinedStopLossPercent { get; init; } = 35m;
    public decimal CombinedProfitActivationPercent { get; init; } = 15m;
    public decimal WinnerActivationMultiple { get; init; } = 1.35m;
    public decimal WinnerTrailingFraction { get; init; } = 0.25m;
    public int NearbyContractsPerSide { get; init; } = 8;
    public decimal NiftyMaximumStrikeDistance { get; init; } = 100m;
    public decimal SensexMaximumStrikeDistance { get; init; } = 250m;
}
