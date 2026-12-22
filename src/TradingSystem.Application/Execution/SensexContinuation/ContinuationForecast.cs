using System.Text.Json;
namespace TradingSystem.Application.Execution.SensexContinuation;

public sealed class ContinuationForecast
{
    private sealed record Spec(int Schema, string[] Columns, Block[] Blocks);
    private sealed record Block(int Head, int Start, int End, double Bias, double[][][] Trees);
    private readonly Block[] blocks;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private ContinuationForecast(Block[] blocks) => this.blocks = blocks;

    private static readonly Lazy<ContinuationForecast> Shipped = new(() =>
    {
        using var stream = typeof(ContinuationForecast).Assembly.GetManifestResourceStream("SensexContinuation.Model")
            ?? throw new InvalidDataException("Missing Sensex continuation model.");
        return Load(stream);
    });

    public static ContinuationForecast Packaged => Shipped.Value;

    public bool Supports(DateOnly session)
    {
        int period = session.Year * 100 + session.Month;
        return blocks.Count(x => period >= x.Start && period < x.End) == 3;
    }

    public static ContinuationForecast Load(Stream stream)
    {
        var spec = JsonSerializer.Deserialize<Spec>(stream, JsonOptions) ?? throw new InvalidDataException("No model.");
        if (spec.Schema != 1 || !spec.Columns.SequenceEqual(MarketFeatures.Names) || spec.Blocks.Length == 0)
            throw new InvalidDataException("Wrong model or feature order.");
        foreach (var b in spec.Blocks)
        {
            if (b.Head is < 0 or > 2 || b.Start >= b.End || b.Trees.Length == 0 || !double.IsFinite(b.Bias) ||
                b.Start % 100 is < 1 or > 12 || b.End % 100 is < 1 or > 12 ||
                spec.Blocks.Any(x => x != b && x.Head == b.Head && x.Start < b.End && b.Start < x.End))
                throw new InvalidDataException("Invalid forecast period.");
            foreach (var tree in b.Trees)
            {
                if (tree.Length == 0) throw new InvalidDataException("Empty tree.");
                for (var i=0; i<tree.Length; i++)
                {
                    var n = tree[i];
                    if (n.Length != 6 || !n.All(double.IsFinite) ||
                        n[0] < 0 || n[0] >= spec.Columns.Length || n[0] != (int)n[0] ||
                        n[4] is not (0 or 1) || n[2] != (int)n[2] || n[3] != (int)n[3] ||
                        ((n[2] != 0 || n[3] != 0) && (n[2] <= i || n[3] <= i || n[2] >= tree.Length || n[3] >= tree.Length)))
                        throw new InvalidDataException("Invalid node.");
                }
            }
        }
        // A partial update must not look valid at startup then silently disable
        // the watcher in a future month. Earlier heads use different split dates.
        foreach (var start in spec.Blocks.Select(b => b.Start).Distinct())
            if (spec.Blocks.Count(b => b.Start <= start && start < b.End) != 3)
                throw new InvalidDataException("Forecast is missing a head.");
        if (spec.Blocks.GroupBy(b => b.Head).Select(g => g.Max(b => b.End)).Distinct().Count() != 1 ||
            spec.Blocks.Any(b => b.End < spec.Blocks.Max(x => x.End) &&
                !spec.Blocks.Any(x => x.Head == b.Head && x.Start == b.End)))
            throw new InvalidDataException("Forecast has a gap.");
        return new(spec.Blocks);
    }

    // Each head estimates net from a different entry style. Never use a later training block.
    internal (int Kind, double Score)? Best(DateOnly session, float[] features)
    {
        int month = session.Year*100 + session.Month;
        (int Kind, double Score)? best = null;
        int count=0;
        foreach (var b in blocks)
        {
            if (month < b.Start || month >= b.End) continue;
            count++;
            var sum=b.Bias;
            foreach (var tree in b.Trees)
            {
                var n=tree[0];
                while (n[2]!=0)
                {
                    var val=features[(int)n[0]];
                    var left=float.IsNaN(val) ? n[4]!=0 : val<=n[1];
                    n=tree[(int)n[left?2:3]];
                }
                sum+=n[5];
            }
            if (double.IsFinite(sum) && sum > (best?.Score ?? 0)) best=(b.Head,sum);
        }
        return count==3 ? best : null;
    }
}
