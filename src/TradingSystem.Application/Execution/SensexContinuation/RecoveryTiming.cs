using System.Text.Json;

namespace TradingSystem.Application.Execution.SensexContinuation;

// A dated contrast of two choices: fresh recovery minus opening offer. The fitted
// interaction with a changed watch is unnecessary: those setups always wait.
internal static class RecoveryTiming
{
    private sealed record Model(int Schema, string[] Columns, Block[] Blocks);
    private sealed record Block(int Month, int TrainedThrough, double[] Center, double[] Scale,
        double Bias, double[] Call, double[] Put);
    private const string Columns = "side age minute dte head0 head2 watchChanged rank timeFraction rangeFraction minVolume priceRatio volumeRatio location delta curve distance sourceRange return paidDistance closeFromLow signalVolume adjustedMove body spotMove residual openGap sensex1 nifty1 spread1 sensex5 nifty5 spread5 sensex15 nifty15 spread15";
    private static readonly Lazy<Block[]> Packaged = new(Load);

    private static Block[] Load()
    {
        using var stream = typeof(RecoveryTiming).Assembly.GetManifestResourceStream("SensexContinuation.Timing")
            ?? throw new InvalidDataException("Missing Sensex timing model.");
        var model = JsonSerializer.Deserialize<Model>(stream);
        if (model is not { Schema: 1, Blocks.Length: > 0 } || !model.Columns.SequenceEqual(Columns.Split(' ')))
            throw new InvalidDataException("Wrong Sensex timing model schema.");
        int last = 0;
        foreach (var b in model.Blocks)
        {
            if (b.Month <= last || b.Month % 100 is < 1 or > 12 || b.TrainedThrough / 100 >= b.Month ||
                !double.IsFinite(b.Bias) || b.Scale.Any(x => x <= 0) ||
                new[] { b.Center, b.Scale, b.Call, b.Put }.Any(v =>
                    v.Length != model.Columns.Length || !v.All(double.IsFinite)))
                throw new InvalidDataException("Invalid Sensex timing block.");
            last = b.Month;
        }
        return model.Blocks;
    }

    internal static bool Wait(SessionData data, EntryPlan signal, RecoveryStrike choice, Premium bar)
    {
        if (signal.Strike != signal.Setup.OriginalStrike) return true;
        var month = data.Session.Year * 100 + data.Session.Month;
        var block = Packaged.Value.LastOrDefault(b => b.Month <= month);
        if (block is null) return false; // Before the first 40 historical sessions.
        var s = signal.Setup;
        var r = signal.Minute;
        var spot = (double)data.Cash[r - 1].Close;
        var now = (double)data.Cash[r].Close;
        var move = s.Side * (now - spot);
        var intrinsic = s.Side * (spot - choice.Strike);
        var c = (double)choice.Price;
        var u = (double)choice.Unit;
        var close = (double)bar.Close;
        var low = (double)bar.Low;
        var weights = s.Side > 0 ? block.Call : block.Put;
        var contrast = block.Bias;
        var i = 0;
        void Add(double value)
        {
            // Missing optional observations (e.g. a flat bar) map to the historical median.
            if (double.IsFinite(value))
                contrast += weights[i] * Math.Clamp((value - block.Center[i]) / block.Scale[i], -3, 3);
            i++;
        }

        Add(s.Side);
        Add(r - s.Minute);
        Add(r / 375d);
        Add(data.DaysToExpiry);
        Add(s.Kind == 0 ? 1 : 0);
        Add(s.Kind == 2 ? 1 : 0);
        Add(0); // scored and watched strikes match
        Add(s.Score);
        Add((c - Math.Max(0, intrinsic)) / c);
        Add(u / c);
        Add(choice.MinimumVolume / choice.MeanVolume);
        Add(c / (double)signal.ReferenceClose);
        Add(choice.Volume / choice.MeanVolume);
        Add((close - low) / ((double)bar.High - low));
        Add(choice.Delta);
        Add(choice.Curve);
        Add(intrinsic / spot);
        Add((double)choice.SourceUnit / u);
        Add(close / c - 1);
        Add((c - choice.Paid) / u);
        Add((close - low) / u);
        Add((double)bar.Volume / choice.MeanVolume);
        Add(0); // no relative move between the scored and watched strikes
        Add(choice.Body / u);
        Add(move / u);
        Add((close - c - choice.Delta * move) / u);
        Add((double)bar.Open / c - 1);
        foreach (var lookback in new[] { 1, 5, 15 })
        {
            var cashReturn = s.Side * (now / (double)data.Cash[r - lookback].Close - 1);
            var niftyReturn = data.Nifty[r - lookback] > 0
                ? s.Side * (data.Nifty[r] / data.Nifty[r - lookback] - 1) : double.NaN;
            Add(cashReturn);
            Add(niftyReturn);
            Add(cashReturn - niftyReturn);
        }
        if (i != weights.Length) throw new InvalidDataException("Mismatched timing features.");
        return contrast > 0;
    }
}
