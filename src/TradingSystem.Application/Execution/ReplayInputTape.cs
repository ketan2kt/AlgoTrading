using System.Security.Cryptography;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace TradingSystem.Application.Execution;

public sealed record ReplayInputValue(string Key, string Json);

// Each stream starts with a checkpoint. Later observations contain only changed
// values/removals, but retain every observation clock, including unchanged polls.
public sealed record ReplayInputFrame(string Version, string BuildVersion, Guid Epoch, long Sequence,
    string Market, string Engine, string Series, string Source,
    DateTimeOffset ObservedAtUtc, bool Checkpoint, string? PreviousHash,
    IReadOnlyList<ReplayInputValue> Upserts, IReadOnlyList<string> Removed,
    string StateHash, string Hash)
{
    // Omit on legacy frames so their original hashes remain reproducible.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PolicyBuildId { get; init; }
}

// The same reducer is used by capture and replay. Prepare is side-effect free:
// capture advances it only AFTER the existing durable spool confirms append.
public sealed class ReplayInputTape
{
    public const string Version = "observed-input-tape-v1";
    private static readonly string BuildVersion = typeof(ReplayInputTape).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unversioned";
    private const int MaximumValues = 6000;
    private Dictionary<string, string> values = new(StringComparer.Ordinal);
    private ReplayInputFrame? last;
    private IReadOnlyList<ReplayInputValue>? snapshot;

    public DateTimeOffset? LastObservedAtUtc => last?.ObservedAtUtc;
    public string? LastSource => last?.Source;
    public ReplayInputFrame? Head => last;
    public static bool HasValidIntegrity(ReplayInputFrame frame) => frame.Hash == Hash(frame);

    // Capture can avoid preparing/hashing an identical poll which it would
    // discard anyway before the heartbeat deadline. Compare exact previously
    // validated bytes; never skip a revision, deletion, duplicate or source switch.
    public bool HasSameInputState(string source, IReadOnlyList<ReplayInputValue> observed)
    {
        if (last is null || source != last.Source || observed.Count != values.Count) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in observed)
            if (item is null || string.IsNullOrWhiteSpace(item.Key) || !seen.Add(item.Key) ||
                !values.TryGetValue(item.Key, out var prior) || prior != item.Json) return false;
        return true;
    }

    // Reader-local checkpoints share immutable strings/frames but not mutable
    // dictionaries. Capture never uses these forks or changes its commit order.
    internal ReplayInputTape Fork() => new() { values = new(values, StringComparer.Ordinal), last = last, snapshot = snapshot };

    public IReadOnlyList<ReplayInputValue> Snapshot => snapshot ??= Array.AsReadOnly(values.OrderBy(x => x.Key, StringComparer.Ordinal)
        .Select(x => new ReplayInputValue(x.Key, x.Value)).ToArray());

    public ReplayInputFrame Prepare(string market, string engine, string series,
        string source, DateTimeOffset observedAtUtc, IReadOnlyList<ReplayInputValue> observed)
    {
        var next = Index(observed);
        var checkpoint = last is null;
        var frame = new ReplayInputFrame(Version, BuildVersion, last?.Epoch ?? Guid.NewGuid(),
            (last?.Sequence ?? 0) + 1, market, engine, series, source,
            observedAtUtc.ToUniversalTime(), checkpoint, last?.Hash,
            next.Where(x => checkpoint || !values.TryGetValue(x.Key, out var prior) || prior != x.Value)
                .OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new ReplayInputValue(x.Key, x.Value)).ToArray(),
            values.Keys.Where(x => !next.ContainsKey(x)).Order(StringComparer.Ordinal).ToArray(),
            Digest(next), "") { PolicyBuildId = typeof(ReplayInputTape).Module.ModuleVersionId.ToString("N") };
        ValidateIdentity(frame);
        return frame with { Hash = Hash(frame) };
    }

    public void Apply(ReplayInputFrame frame)
    {
        ValidateIdentity(frame);
        if (frame.Hash != Hash(frame)) throw new InvalidDataException("Replay input frame integrity failed.");
        var upserts = Index(frame.Upserts);
        if (frame.Removed.Count > MaximumValues || frame.Removed.Distinct(StringComparer.Ordinal).Count() != frame.Removed.Count ||
            frame.Removed.Any(upserts.ContainsKey))
            throw new InvalidDataException("Replay input removals are inconsistent.");
        var next = frame.Checkpoint ? new Dictionary<string, string>(StringComparer.Ordinal) : new(values, StringComparer.Ordinal);
        foreach (var key in frame.Removed)
            if (!next.Remove(key)) throw new InvalidDataException("Replay input removal has no preceding value.");
        foreach (var item in upserts) next[item.Key] = item.Value;
        if (next.Count > MaximumValues || Digest(next) != frame.StateHash)
            throw new InvalidDataException("Replay input state integrity failed.");
        values = next;
        if (frame.Checkpoint || frame.Upserts.Count != 0 || frame.Removed.Count != 0) snapshot = null;
        last = frame;
    }

    private void ValidateIdentity(ReplayInputFrame frame)
    {
        if (frame.Version != Version || frame.Upserts is null || frame.Removed is null ||
            string.IsNullOrWhiteSpace(frame.StateHash) || string.IsNullOrWhiteSpace(frame.BuildVersion) ||
            frame.Epoch == Guid.Empty || frame.Sequence <= 0 ||
            string.IsNullOrWhiteSpace(frame.Market) || string.IsNullOrWhiteSpace(frame.Engine) ||
            string.IsNullOrWhiteSpace(frame.Series) || string.IsNullOrWhiteSpace(frame.Source))
            throw new InvalidDataException("Replay input identity is invalid.");
        if (last is null)
        {
            if (!frame.Checkpoint || frame.Sequence != 1 || frame.PreviousHash is not null || frame.Removed.Count != 0)
                throw new InvalidDataException("Replay input stream needs its original checkpoint.");
        }
        else if (frame.Checkpoint || frame.Epoch != last.Epoch || frame.BuildVersion != last.BuildVersion ||
                 frame.Sequence != last.Sequence + 1 ||
                 frame.PreviousHash != last.Hash || frame.Market != last.Market || frame.Engine != last.Engine ||
                 frame.Series != last.Series || frame.ObservedAtUtc < last.ObservedAtUtc ||
                 frame.ObservedAtUtc.ToOffset(TimeSpan.FromHours(5.5)).Date !=
                 last.ObservedAtUtc.ToOffset(TimeSpan.FromHours(5.5)).Date)
            throw new InvalidDataException("Replay input stream is missing, reordered or belongs to another epoch.");
    }

    private static Dictionary<string, string> Index(IReadOnlyList<ReplayInputValue> items)
    {
        if (items.Count > MaximumValues) throw new InvalidDataException("Replay input series is too large.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        long size = 0;
        foreach (var item in items)
        {
            if (item is null || item.Json is null || string.IsNullOrWhiteSpace(item.Key) ||
                item.Key.Length > 300 || item.Json.Length > 131072 ||
                (size += item.Json.Length) > 8 * 1024 * 1024 ||
                !result.TryAdd(item.Key, item.Json))
                throw new InvalidDataException("Replay input key is invalid or duplicated.");
            using var document = JsonDocument.Parse(item.Json);
        }
        return result;
    }

    private static string Digest(Dictionary<string, string> state) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(state.OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new ReplayInputValue(x.Key, x.Value)))));
    private static string Hash(ReplayInputFrame frame) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame with { Hash = "" }))));
}
