using System.Security.Cryptography;
using System.Text.Json;

namespace BotBattles.Simulation;

public record RecordedInput(int Tick, FighterInput First, FighterInput Second, bool CancelDraw);
public record StateHash(int Tick, string Hash);
public record ReplaySummary(string Id, DateTimeOffset CreatedAt, string FirstName, string SecondName,
    int Ticks, int? Winner, string Reason, string RulesVersion, string? ModelHash);
public record ReplayDocument(int FormatVersion, ReplaySummary Summary, uint Seed, ArenaSnapshot Initial,
    RecordedInput[] Inputs, ArenaSnapshot[] Frames, StateHash[] Hashes);

public sealed class ReplayRecorder
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string Id { get; } = Guid.NewGuid().ToString("N");
    private readonly DateTimeOffset createdAt = DateTimeOffset.UtcNow;
    private readonly uint seed;
    private readonly string firstName;
    private readonly string secondName;
    private readonly string? modelHash;
    private readonly ArenaSnapshot initial;
    private readonly List<RecordedInput> inputs = [];
    private readonly List<ArenaSnapshot> frames = [];
    private readonly List<StateHash> hashes = [];
    private bool cancelDraw;

    public ReplayRecorder(Arena arena, uint seed, string firstName = "You", string secondName = "Sparring bot", string? modelHash = null)
    {
        this.seed = seed; this.firstName = firstName; this.secondName = secondName; this.modelHash = modelHash;
        initial = arena.Snapshot();
        frames.Add(initial);
        hashes.Add(new(0, Hash(initial)));
    }
    public void CancelDraw() => cancelDraw = true;
    public void Record(Arena arena, FighterInput first, FighterInput second)
    {
        // Preserve the exact inputs passed to Step; re-normalizing would add float rounding.
        inputs.Add(new(arena.Tick, first, second, cancelDraw));
        cancelDraw = false;
        if (arena.Tick % 6 == 0 || arena.Status == "ended") frames.Add(arena.Snapshot());
        if (arena.Tick % 60 == 0 || arena.Status == "ended") hashes.Add(new(arena.Tick, Hash(arena.Snapshot())));
    }
    public ReplayDocument Finish(Arena arena, string reason)
    {
        // A pause only changes control state. Keep the final playback frame aligned with recorded ticks.
        if (frames[^1].Tick != arena.Tick) frames.Add(arena.Snapshot());
        return new(1, new(Id, createdAt, firstName, secondName, arena.Tick, arena.Winner,
            arena.EndReason ?? reason, Arena.RulesVersion, modelHash), seed, initial, inputs.ToArray(), frames.ToArray(), hashes.ToArray());
    }
    public static string Hash(ArenaSnapshot state) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(state, Json)));

    public static void Verify(ReplayDocument replay)
    {
        if (replay.FormatVersion != 1) throw new ArgumentException("Unsupported replay format");
        var arena = Arena.FromInitial(replay.Initial);
        var hashes = replay.Hashes.Where(h => h.Tick > 0).ToDictionary(h => h.Tick, h => h.Hash);
        foreach (var step in replay.Inputs)
        {
            if (step.Tick != arena.Tick + 1) throw new InvalidDataException("Non-sequential replay input");
            if (step.CancelDraw) { arena.Pause(); arena.Resume(); }
            arena.Step(step.First, step.Second);
            if (hashes.TryGetValue(arena.Tick, out var hash) && hash != Hash(arena.Snapshot()))
                throw new InvalidDataException($"Replay diverged at tick {arena.Tick}");
        }
        if (arena.Tick != replay.Summary.Ticks) throw new InvalidDataException("Incomplete replay inputs");
    }
}
