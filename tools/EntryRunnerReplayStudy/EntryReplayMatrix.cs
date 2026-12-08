using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

// Reuses the normal option-price policy runners and exact frozen input receipts.
// It does not seed original trades, create prices or weaken execution coverage.
internal static class EntryReplayMatrix
{
    internal static void Run(string controlDirectory, string outputDirectory, string market)
    {
        if (market is not ("all" or "nifty" or "sensex" or "bank" or "bank-paper")) throw new ArgumentException("Unknown market.");
        if (Directory.Exists(outputDirectory) && Directory.EnumerateFileSystemEntries(outputDirectory).Any())
            throw new IOException("Use a new output directory; never mix candidate builds.");
        Directory.CreateDirectory(outputDirectory);
        foreach (var file in Directory.GetFiles(controlDirectory, "*.json").Order())
        {
            var name = Path.GetFileName(file);
            var selected = name.Split('-')[0];
            if (selected is not ("nifty" or "sensex" or "bank") || market != "all" && (market == "bank-paper" ? "bank" : market) != selected) continue;
            var manifestPath = Path.Combine(controlDirectory, "inputs", name);
            var inputs = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(manifestPath))!;
            foreach (var (path, expected) in inputs)
                if (!Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Frozen replay input changed: " + path);
            var directory = Path.GetDirectoryName(inputs.Keys.Single(path => Path.GetFileName(path) == "chart-inputs.json"))!;
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            var root = selected == "bank" ? document.RootElement.GetProperty("reports")[0] : document.RootElement;
            var start = root.GetProperty("windowStart").GetDateTimeOffset().ToOffset(TimeSpan.FromHours(5.5));
            var end = root.GetProperty("windowEnd").GetDateTimeOffset().ToOffset(TimeSpan.FromHours(5.5));
            var day = DateOnly.FromDateTime(start.DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var output = Path.Combine(outputDirectory, name);
            if (selected == "bank") BankSessionReplayStudy.Run(directory, "exact-entry-matrix", output, day,
                start.ToString("HH:mm", CultureInfo.InvariantCulture), end.ToString("HH:mm", CultureInfo.InvariantCulture),
                paperQuantityResearch: market == "bank-paper");
            else NormalSessionReplayStudy.Run(directory, day, selected, "exact-entry-matrix", output,
                start.ToString("HH:mm", CultureInfo.InvariantCulture));
            Console.WriteLine("MATRIX completed " + name);
        }
    }
}
