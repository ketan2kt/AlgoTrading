using System.Text.Json;

namespace TradingSystem.UnitTests;

public sealed class EntryStudySettingsIdentityTests
{
    private static string Key(string value)
    {
        using var json = JsonDocument.Parse(value);
        return EntryStudyComparison.CanonicalSettings(json.RootElement);
    }

    [Fact]
    public void KnownLegacyBankDisplayedSizeDefaultMatchesOnlyExplicitStrictProfile()
    {
        var old = Key("""{"Dates":["2026-11-20"],"Lots":5}""");
        Assert.Equal(old, Key("""{"Lots":5,"RequireDisplayedFillSize":true,"Dates":["2026-11-20"],"ResearchProfile":"DisplayedSizeResearch"}"""));
        Assert.NotEqual(old, Key("""{"Dates":["2026-11-20"],"Lots":5,"RequireDisplayedFillSize":false,"ResearchProfile":"RecordedSidesPaperQuantityResearch"}"""));
        Assert.NotEqual(old, Key("""{"Dates":["2026-11-20"],"Lots":6}"""));
    }

    [Fact]
    public void InconsistentProfileMetadataCannotBeNormalizedIntoPassing()
    {
        Assert.Throws<InvalidDataException>(() => Key("""{"Dates":["2026-11-20"],"RequireDisplayedFillSize":false,"ResearchProfile":"DisplayedSizeResearch"}"""));
    }
}
