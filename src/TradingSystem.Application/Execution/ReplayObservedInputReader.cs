using System.Text.Json;

namespace TradingSystem.Application.Execution;

public sealed record ReplayResolvedDecision(ReplayDecisionObservation Observation,
    IReadOnlyDictionary<string, IReadOnlyList<ReplayInputValue>> Inputs);
public sealed record ReplayObservedInputReadResult(int VerifiedObservations, int UnsupportedObservations,
    IReadOnlyList<string> Issues)
{
    public bool SealedInputTails { get; init; }
    // All captured inputs are intact and sealed, not a full-session/cadence
    // certificate. Original-policy audit must additionally reconcile against
    // the complete independent ledger; opportunity comparisons stay strict.
    public bool SealedRecordedInputsIntact { get; init; }
    // Visible before close: absence of a broken hash chain does not prove the
    // regular engine kept evaluating. These are not invented quote gaps/fills.
    public IReadOnlyList<ReplayDecisionClockGap> ObservedClockGaps { get; init; } = [];
    public bool CompleteInputJournal => SealedInputTails && VerifiedObservations > 0 &&
        UnsupportedObservations == 0 && Issues.Count == 0;
}
public sealed record ReplayDecisionClockGap(string Market, DateTimeOffset FromUtc, DateTimeOffset ToUtc);

// Reconstruct exact referenced versions, not the latest/final market rows. The
// callback can run production policies independently; recorded outcomes are NOT
// entry instructions. Gaps in one stream do not discard another market's data.
public static class ReplayObservedInputReader
{
    public static void RequirePolicyBuild(IReadOnlyList<ReplayInputFrame> frames, string buildId)
    {
        if (!frames.Any(x => x.Series != "session-seal") ||
            frames.Any(x => x.Series != "session-seal" && x.PolicyBuildId != buildId))
            throw new InvalidDataException("Observed frames are not bound to the selected original policy build.");
    }

    public static ReplayObservedInputReadResult Read(IReadOnlyList<ReplayInputFrame> frames,
        Action<ReplayResolvedDecision> evaluate, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(evaluate);
        return ReadCore(frames, evaluate, token);
    }

    // An integrity check validates every chain/state and exact decision head,
    // but has no consumer for reconstructed historical policy arrays.
    public static ReplayObservedInputReadResult Audit(IReadOnlyList<ReplayInputFrame> frames,
        CancellationToken token = default) => ReadCore(frames, null, token);

    private static ReplayObservedInputReadResult ReadCore(IReadOnlyList<ReplayInputFrame> frames,
        Action<ReplayResolvedDecision>? evaluate, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var issues = new List<string>();
        var streams = new Dictionary<(string, string, string, Guid), Stream>();
        var rejected = new HashSet<(string, string, string, Guid)>();
        // Archive batch retries may repeat byte-identical frames. Their content
        // content hash is the idempotency key; conflicting sequences still fail.
        // Disk-backed journals retain compact headers, not a second full copy
        // of every JSON delta. Exact payloads remain checksummed on disk and are
        // fetched by a bounded chunk index only when their stream needs them.
        var diskBacked = frames is IHistoricalObservedInputPath { Reference.Format: 2 };
        var locations = new Dictionary<string, int>(StringComparer.Ordinal);
        var headers = new List<ReplayInputFrame>();
        var position = 0;
        foreach (var frame in frames)
        {
            token.ThrowIfCancellationRequested();
            if (!ReplayInputTape.HasValidIntegrity(frame))
            { rejected.Add(Key(frame)); issues.Add(frame.Market + ": input frame checksum failed."); }
            if (locations.TryAdd(frame.Hash, position))
                headers.Add(diskBacked ? frame with { Upserts = [], Removed = [] } : frame);
            position++;
        }
        ReplayInputFrame Payload(ReplayInputFrame header) => diskBacked ? frames[locations[header.Hash]] : header;
        var unique = headers.ToArray();
        // A later binary may seal surviving capture tails after an after-hours
        // rollout. The seal is a checksummed receipt, not a new policy input.
        // Its exact referenced heads are still verified below; actual input or
        // decision build changes remain disqualifying.
        var policyFrames = unique.Where(x => x.Series != "session-seal");
        if (policyFrames.Select(x => x.BuildVersion).Distinct(StringComparer.Ordinal).Skip(1).Any() ||
            policyFrames.Select(x => x.PolicyBuildId).Distinct(StringComparer.Ordinal).Skip(1).Any())
            issues.Add("Input journal contains different application builds; one original policy cannot certify this session.");
        foreach (var configuration in unique.Where(x => x.Series == "configuration").GroupBy(x => (x.Market, x.Engine)))
            if (configuration.Select(x => x.StateHash).Distinct(StringComparer.Ordinal).Skip(1).Any())
                issues.Add(configuration.Key.Market + ": configuration changed inside the session; a single frozen policy is not certified.");
        foreach (var group in unique.GroupBy(Key))
        {
            token.ThrowIfCancellationRequested();
            try { if (!rejected.Contains(group.Key)) streams.Add(group.Key, new Stream(group.OrderBy(x => x.Sequence).ToArray(), Payload, token)); }
            catch (Exception exception) when (exception is InvalidDataException or JsonException)
            { rejected.Add(group.Key); issues.Add(group.Key + ": invalid or incomplete input chain."); }
        }
        var verified = 0;
        var unsupported = 0;
        var observations = new List<ReplayDecisionObservation>();
        foreach (var frame in unique.Where(x => x.Series == "decision-events")
                     .OrderBy(x => x.ObservedAtUtc).ThenBy(x => x.Market, StringComparer.Ordinal)
                     .ThenBy(x => x.Engine, StringComparer.Ordinal).ThenBy(x => x.Sequence))
        {
            token.ThrowIfCancellationRequested();
            if (rejected.Contains(Key(frame))) { unsupported++; continue; }
            var value = Payload(frame).Upserts.SingleOrDefault(x => x.Key == "observation");
            if (value is null) { unsupported++; issues.Add("Decision event payload is missing."); continue; }
            ReplayDecisionObservation? observation;
            try { observation = JsonSerializer.Deserialize<ReplayDecisionObservation>(value.Json); }
            catch (JsonException) { observation = null; }
            if (observation is null || observation.Market != frame.Market || observation.Engine != frame.Engine ||
                observation.ObservedAtUtc > frame.ObservedAtUtc)
            { unsupported++; issues.Add("Decision event identity or clock is invalid."); continue; }
            var heads = new Dictionary<string, ReplayInputFrame>(StringComparer.Ordinal);
            var resolved = new Dictionary<string, IReadOnlyList<ReplayInputValue>>(StringComparer.Ordinal);
            foreach (var reference in observation.Inputs)
            {
                var key = (frame.Market, frame.Engine, reference.Series, reference.Epoch);
                if (!streams.TryGetValue(key, out var stream)) continue;
                var head = stream.Find(reference.Sequence);
                if (head is null || head.Hash != reference.Hash || head.BuildVersion != frame.BuildVersion) continue;
                heads[reference.Series] = head;
                if (evaluate is not null) resolved[reference.Series] = stream.SnapshotAt(reference.Sequence);
            }
            var failures = ReplayDecisionInputValidation.Validate(observation, heads);
            if (failures.Count != 0)
            { unsupported++; issues.AddRange(failures.Select(x => frame.Market + ": " + x)); continue; }
            evaluate?.Invoke(new(observation, resolved));
            // Coverage needs clocks only; audit outcome JSON and references are
            // already consumed and must not accumulate for an entire session.
            observations.Add(observation with { EvidenceJson = "", Inputs = [] });
            verified++;
        }
        var sealedHeads = new HashSet<string>(StringComparer.Ordinal);
        foreach (var frame in unique.Where(x => x.Series == "session-seal" && !rejected.Contains(Key(x))))
        {
            var payload = Payload(frame).Upserts.SingleOrDefault(x => x.Key == "seal");
            try
            {
                var seal = payload is null ? null : JsonSerializer.Deserialize<ReplayInputSessionSeal>(payload.Json);
                if (seal is null || seal.Market != frame.Market || seal.Engine != frame.Engine ||
                    seal.SealedAtUtc != frame.ObservedAtUtc ||
                    seal.Date != DateOnly.FromDateTime(frame.ObservedAtUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime) ||
                    TimeOnly.FromDateTime(seal.SealedAtUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime) < new TimeOnly(15, 35))
                    throw new InvalidDataException("Session seal identity/clock is invalid.");
                var verifiedHeads = new List<string>();
                foreach (var head in seal.Heads)
                {
                    if (!streams.TryGetValue((seal.Market, seal.Engine, head.Series, head.Epoch), out var stream) ||
                        stream.Find(head.Sequence) is not { } target || target.Hash != head.Hash ||
                        target.ObservedAtUtc > seal.SealedAtUtc)
                        throw new InvalidDataException("Session seal references an unavailable input head.");
                    verifiedHeads.Add(head.Hash);
                }
                foreach (var hash in verifiedHeads) sealedHeads.Add(hash);
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException)
            { issues.Add(frame.Market + ": end-of-session seal is invalid."); }
        }
        var tails = unique.Where(x => x.Series != "session-seal").GroupBy(Key).Select(x => x.MaxBy(y => y.Sequence)!).ToArray();
        var sealedTails = tails.Length > 0 && tails.All(x => sealedHeads.Contains(x.Hash));
        var sealedRecordedInputsIntact = false;
        if (!sealedTails) issues.Add("Input journal is not sealed through its recorded tails; individual usable observations remain available.");
        if (sealedTails)
        {
            foreach (var recorded in tails.GroupBy(x => (x.Market,
                         Date: DateOnly.FromDateTime(x.ObservedAtUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime))))
                if (!observations.Any(x => x.Engine == "regular" && x.Market == recorded.Key.Market &&
                    DateOnly.FromDateTime(x.ObservedAtUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime) == recorded.Key.Date))
                    issues.Add(recorded.Key.Market + ": regular decision clock is absent; management-only evidence is not a full day.");
            sealedRecordedInputsIntact = verified > 0 && unsupported == 0 && issues.Count == 0;
            foreach (var market in observations.Where(x => x.Engine == "regular")
                         .GroupBy(x => (x.Market, Date: DateOnly.FromDateTime(x.ObservedAtUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime))))
            {
                var open = new DateTimeOffset(market.Key.Date.ToDateTime(new TimeOnly(9, 15)), TimeSpan.FromHours(5.5)).ToUniversalTime();
                var close = open.AddHours(6);
                var cursor = open;
                var cycles = market.GroupBy(x => x.CycleId)
                             .Select(x => (Start: x.Min(y => y.CycleStartedAtUtc), End: x.Max(y => y.ObservedAtUtc)))
                             .OrderBy(x => x.Start).ToArray();
                foreach (var cycle in cycles)
                {
                    if (cycle.End < open || cycle.Start > close) continue;
                    if (cycle.Start - cursor > TimeSpan.FromSeconds(5))
                        issues.Add(FormattableString.Invariant($"{market.Key.Market}: decision-clock gap {cursor:O} to {cycle.Start:O}."));
                    if (cycle.End > cursor) cursor = cycle.End;
                }
                if (close - cursor > TimeSpan.FromSeconds(5))
                    issues.Add(FormattableString.Invariant($"{market.Key.Market}: decision clock ends at {cursor:O}, before the required {close:O}."));
            }
        }
        return new(verified, unsupported, issues.Distinct(StringComparer.Ordinal).ToArray())
            { SealedInputTails = sealedTails, SealedRecordedInputsIntact = sealedRecordedInputsIntact,
                ObservedClockGaps = ObservedGaps(observations) };
    }

    private static List<ReplayDecisionClockGap> ObservedGaps(IEnumerable<ReplayDecisionObservation> observations)
    {
        var gaps = new List<ReplayDecisionClockGap>();
        foreach (var market in observations.Where(x => x.Engine == "regular").GroupBy(x =>
            (x.Market, Date: DateOnly.FromDateTime(x.ObservedAtUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime))))
        {
            var open = new DateTimeOffset(market.Key.Date.ToDateTime(new TimeOnly(9, 15)), TimeSpan.FromHours(5.5)).ToUniversalTime();
            var close = open.AddHours(6);
            var cursor = open;
            foreach (var cycle in market.GroupBy(x => x.CycleId).Select(x =>
                (Start: x.Min(y => y.CycleStartedAtUtc), End: x.Max(y => y.ObservedAtUtc))).OrderBy(x => x.Start))
            {
                if (cycle.End < open || cycle.Start > close) continue;
                if (cycle.Start - cursor > TimeSpan.FromSeconds(5)) gaps.Add(new(market.Key.Market, cursor, cycle.Start));
                if (cycle.End > cursor) cursor = cycle.End;
            }
        }
        return gaps;
    }

    private static (string, string, string, Guid) Key(ReplayInputFrame frame) =>
        (frame.Market, frame.Engine, frame.Series, frame.Epoch);

    private sealed class Stream
    {
        private readonly ReplayInputFrame[] frames;
        private readonly Func<ReplayInputFrame, ReplayInputFrame> payload;
        private readonly CancellationToken token;
        private ReplayInputTape cursor = new();
        private readonly SortedDictionary<int, ReplayInputTape> checkpoints = [];
        private int index;
        public Stream(ReplayInputFrame[] frames, Func<ReplayInputFrame, ReplayInputFrame> payload, CancellationToken token)
        {
            this.frames = frames;
            this.payload = payload;
            this.token = token;
            // Validate once, including tails that no decision happened to reference.
            var validation = new ReplayInputTape();
            foreach (var frame in frames) { token.ThrowIfCancellationRequested(); validation.Apply(payload(frame)); }
        }
        public ReplayInputFrame? Find(long sequence) => sequence >= 1 && sequence <= frames.Length
            ? frames[checked((int)sequence - 1)] : null;
        public IReadOnlyList<ReplayInputValue> SnapshotAt(long sequence)
        {
            if (sequence < index)
            {
                var saved = checkpoints.LastOrDefault(x => x.Key <= sequence);
                cursor = saved.Value?.Fork() ?? new();
                index = saved.Key;
            }
            while (index < sequence)
            {
                token.ThrowIfCancellationRequested();
                cursor.Apply(payload(frames[index++]));
                if (index % 64 == 0 && checkpoints.TryAdd(index, cursor.Fork()) && checkpoints.Count > 4)
                    checkpoints.Remove(checkpoints.First().Key);
            }
            return cursor.Snapshot;
        }
    }
}
