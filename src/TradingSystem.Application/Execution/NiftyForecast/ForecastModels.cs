using System.Text.Json;

namespace TradingSystem.Application.Execution;

// Histogram regressors use double inputs and a learned missing branch. The
// opportunity forest was trained with float32 splits, -9999 missing values,
// and two separate expected-payoff outputs. None is a win probability.
internal sealed record ForecastModels(
    ForecastModels.Model Travel, double Cut, ForecastModels.Model Interest,
    ForecastModels.Model Tilt, ForecastModels.Model Score)
{
    private static readonly Lazy<ForecastModels> Packaged = new(() =>
    {
        using var data = typeof(ForecastModels).Assembly.GetManifestResourceStream("NiftyForecast.Model")
            ?? throw new InvalidDataException("Nifty forecast model missing");
        return JsonSerializer.Deserialize<ForecastModels>(data)
            ?? throw new InvalidDataException("Cannot read Nifty forecast weights");
    });

    internal static ForecastModels Current => Packaged.Value;

    internal sealed record Model(string[] Features, double Bias, double[][][] Trees)
    {
        internal double Predict(Dictionary<string, double> inputs, int output = 0)
        {
            var forest = output > 0;
            var x = new double[Features.Length];
            for (int i = 0; i < x.Length; ++i)
            {
                var value = inputs[Features[i]];
                if (!double.IsFinite(value)) value = forest ? -9999 : double.NaN;
                x[i] = forest ? (float)value : value;
            }

            double sum = Bias;
            foreach (var tree in Trees)
            {
                var node = tree[0];
                while (node[2] > 0)
                {
                    double value = x[(int)node[0]];
                    bool left = double.IsNaN(value) ? node[4] == 1 : value <= node[1];
                    node = tree[(int)node[left ? 2 : 3]];
                }
                sum += node[output == 2 ? 6 : 5];
            }
            return forest ? sum / Trees.Length : sum;
        }
    }
}
