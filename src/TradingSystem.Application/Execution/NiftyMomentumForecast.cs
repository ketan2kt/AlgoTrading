using System.Text.Json;
using TradingSystem.Application.Strategies;

namespace TradingSystem.Application.Execution;

// Frozen 2026 Nifty estimate, trained on 2024–25 completed minutes only.
// Inputs are the same float32 features as the walk-forward study. An unavailable
// 30-minute feature follows the trained missing branch, never a fabricated zero.
internal static class NiftyMomentumForecast
{
    private sealed record Forest(double Bias, double[][][] Trees);
    private static readonly Forest Model = Load();

    private static Forest Load()
    {
        using var data = typeof(NiftyMomentumForecast).Assembly
            .GetManifestResourceStream("NiftyMomentumForecast.json")!;
        return JsonSerializer.Deserialize<Forest>(data)!;
    }

    internal static double Estimate(IReadOnlyList<StrategyPriceBar> bars, NiftyMomentumPolicy.Reference basis,
        NiftyMomentumPolicy.Peer bank, NiftyMomentumPolicy.Peer sensex)
    {
        var n = bars.Count;
        var opening = bars[0].Open;
        var close = bars[^1].Close;
        var unit = basis.Range;
        float Ratio(decimal delta) => (float)(delta / unit);
        float Change(int periods) => Ratio(close - (n > periods ? bars[n - periods - 1].Close : opening));
        float BlockRange(int end)
        {
            var group = bars.Skip(end - 5).Take(5);
            return Ratio(group.Max(b => b.High) - group.Min(b => b.Low));
        }
        float Noise(int blocks) => n <= blocks * 5 ? float.NaN :
            (float)Enumerable.Range(1, blocks).Average(k => (double)BlockRange(n - k * 5));

        var high = bars.Max(b => b.High);
        var low = bars.Min(b => b.Low);
        var movement = Math.Abs(bars[0].Close - opening);
        for (var j = 1; j < n; j++) movement += Math.Abs(bars[j].Close - bars[j - 1].Close);
        var first = bars.Take(15);
        Span<float> f = stackalloc float[31];
        f.Clear();
        f[0] = Change(1);
        f[3] = Change(30);
        f[4] = Change(60);
        f[6] = BlockRange(n);
        f[7] = Noise(3);
        f[8] = Noise(6);
        f[9] = (float)((close - low) / Math.Max(.01m, high - low) - .5m);
        f[10] = Ratio(high - low);
        f[11] = Ratio(close - bars.Average(b => b.Close));
        f[12] = (float)((close - opening) / Math.Max(.01m, movement));
        f[13] = Ratio(close - opening);
        f[14] = (float)basis.MedianOpenMove;
        f[17] = close > first.Max(b => b.High) ? 1 : close < first.Min(b => b.Low) ? -1 : 0;
        f[18] = Ratio(opening - basis.PreviousClose);
        f[19] = (float)((bank.Last - bank.FiveAgo) / bank.Range);
        f[21] = bank.Return15;
        f[23] = (float)((bank.Last - bank.Open) / bank.Range);
        f[24] = (float)((sensex.Last - sensex.Open) / sensex.Range);
        f[27] = Ratio(close - bars.Skip(n - 20).Take(15).Max(b => b.High));
        f[29] = n;
        f[30] = (float)(unit / close);
        var sum = Model.Bias;
        foreach (var tree in Model.Trees)
        {
            // [feature, threshold or leaf value, left child, right child, missing goes left]
            var node = tree[0];
            while (node[0] >= 0)
            {
                var input = f[(int)node[0]];
                var left = float.IsNaN(input) ? node[4] == 1 : input <= node[1];
                node = tree[(int)node[left ? 2 : 3]];
            }
            sum += node[1];
        }
        return sum * (double)unit;
    }
}
