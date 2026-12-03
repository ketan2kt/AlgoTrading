using System.Text.Json;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class BankNiftyOpposingRotationTests
{
    [Fact]
    public void RecordedOpposingImpulseDeferredButConfirmedResumptionWinnerRetained()
    {
        using var stream = typeof(BankNiftyOpposingRotationTests).Assembly.GetManifestResourceStream(
            "TradingSystem.UnitTests.RegressionFixtures.bank-opposing-rotation-20261203.json")!;
        using var doc = JsonDocument.Parse(stream);
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var at = row.GetProperty("at").GetDateTimeOffset();
            var expected = row.GetProperty("expected").ValueKind == JsonValueKind.Null ? (Direction?)null :
                Enum.Parse<Direction>(row.GetProperty("expected").GetString()!);
            foreach (var mirror in new[] { false, true })
            {
                var bars = row.GetProperty("bars").EnumerateArray().Select((b, i) =>
                {
                    var time = b.GetProperty("at").GetDateTimeOffset();
                    Assert.True(time.AddMinutes(1) <= at);
                    decimal Price(string key) => b.GetProperty(key).GetDecimal();
                    return new Candle(new Guid(i,0,0,0,0,0,0,0,0,0,1), Guid.Empty, time, 60,
                        mirror ? 140000-Price("o") : Price("o"), mirror ? 140000-Price("l") : Price("h"),
                        mirror ? 140000-Price("h") : Price("l"), mirror ? 140000-Price("c") : Price("c"),
                        0,"RecordedRegressionFixture");
                }).ToArray();
                Assert.Equal(mirror && expected is not null ? expected == Direction.Buy ? Direction.Sell : Direction.Buy : expected,
                    IndexMomentumBreakoutPolicy.EvaluateBankNifty(bars).Direction);
            }
        }
    }
}
