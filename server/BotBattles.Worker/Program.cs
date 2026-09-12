using System.Text.Json;
using BotBattles.Simulation;

// A persistent, batched line-delimited JSON process. Stdout is protocol-only.
var json = ReplayRecorder.Json;
EnvironmentBatch[] environments = [];
while (Console.ReadLine() is { } line)
{
    try
    {
        var request = JsonSerializer.Deserialize<Request>(line, json) ?? throw new ArgumentException("Missing command");
        object response;
        switch (request.Op)
        {
            case "reset":
                if (request.Seeds is null || request.Seeds.Length is < 1 or > 256) throw new ArgumentException("Expected 1..256 seeds");
                environments = request.Seeds.Select(seed => new EnvironmentBatch(seed, request.Opponent ?? "sparring", request.AutoReset, request.Record)).ToArray();
                response = new { observations = environments.Select(e => PolicyContract.Observe(e.Arena, 0)), teachers = environments.Select(e => PolicyContract.Teacher(e.Arena, 0)), contract = PolicyContract.Version };
                break;
            case "step":
                if (request.Actions?.Length != environments.Length || environments.Length == 0) throw new ArgumentException("Wrong batch size");
                var results = environments.Select((e, i) => e.Step(request.Actions[i])).ToArray();
                response = new { observations = environments.Select(e => PolicyContract.Observe(e.Arena, 0)), teachers = environments.Select(e => PolicyContract.Teacher(e.Arena, 0)), rewards = results.Select(r => r.Reward), dones = results.Select(r => r.Done), results };
                break;
            case "replay":
                if (environments.Length != 1 || environments[0].Recorder is null) throw new ArgumentException("Replay requires one recorded environment");
                response = environments[0].Recorder!.Finish(environments[0].Arena, "interrupted");
                break;
            case "verify":
                var replay = JsonSerializer.Deserialize<ReplayDocument>(File.ReadAllText(request.Path ?? ""), json) ?? throw new ArgumentException("Missing replay");
                ReplayRecorder.Verify(replay); response = new { valid = true, ticks = replay.Summary.Ticks }; break;
            default: throw new ArgumentException("Unknown command");
        }
        Console.WriteLine(JsonSerializer.Serialize(response, json));
    }
    catch (Exception e) { Console.WriteLine(JsonSerializer.Serialize(new { error = e.Message }, json)); }
}

record Request(string Op, uint[]? Seeds = null, int[][]? Actions = null, string? Opponent = null, bool AutoReset = true, bool Record = false, string? Path = null);
record StepResult(float Reward, bool Done, int? Winner, int Tick, int Damage, int Taken, int Shots, int Hits);
sealed class EnvironmentBatch
{
    public Arena Arena { get; private set; } = new();
    public ReplayRecorder? Recorder { get; private set; }
    private uint seed;
    private readonly string opponent;
    private readonly bool autoReset;
    private readonly bool record;
    private SparringBot bot = new();
    public EnvironmentBatch(uint seed, string opponent, bool autoReset, bool record)
    {
        if (opponent is not ("stationary" or "strafer" or "sparring" or "rusher" or "sniper")) throw new ArgumentException("Unknown opponent");
        this.seed = seed; this.opponent = opponent; this.autoReset = autoReset; this.record = record; Reset();
    }
    private void Reset()
    {
        Arena = new Arena();
        var rng = new Random(unchecked((int)seed));
        Arena.Fighters[0].X = 130 + rng.Next(160); Arena.Fighters[0].Y = 100 + rng.Next(400);
        Arena.Fighters[1].X = 710 + rng.Next(160); Arena.Fighters[1].Y = 100 + rng.Next(400);
        bot = new SparringBot(seed);
        Recorder = record ? new ReplayRecorder(Arena, seed, "Learned fighter", opponent) : null;
        Arena.Start();
    }
    public StepResult Step(int[] action)
    {
        if (Arena.Status == "ended") return new(0, true, Arena.Winner, Arena.Tick, Arena.Fighters[0].DamageDealt, Arena.Fighters[1].DamageDealt, Arena.Fighters[0].Shots, Arena.Fighters[0].Hits);
        var beforeDamage = Arena.Fighters[0].DamageDealt; var beforeTaken = Arena.Fighters[1].DamageDealt;
        var input = PolicyContract.Decode(Arena, 0, action);
        for (var tick = 0; tick < PolicyContract.DecisionTicks && Arena.Status == "playing"; tick++)
        {
            var other = opponent switch
            {
                "stationary" => FighterInput.Idle,
                "strafer" => new FighterInput(0, MathF.Sin((Arena.Tick + seed % 180) / 85f) >= 0 ? 1 : -1, -1, 0, false),
                "rusher" => HeldOutOpponent(false),
                "sniper" => HeldOutOpponent(true),
                _ => bot.Decide(Arena)
            };
            Arena.Step(input, other);
            Recorder?.Record(Arena, input, other);
        }
        var me = Arena.Fighters[0]; var them = Arena.Fighters[1];
        var done = Arena.Status == "ended";
        var reward = (me.DamageDealt - beforeDamage) / 40f - (them.DamageDealt - beforeTaken) / 40f - .001f;
        if (done) reward += Arena.Winner == 0 ? 3 : Arena.Winner == 1 ? -3 : 0;
        var result = new StepResult(reward, done, Arena.Winner, Arena.Tick, me.DamageDealt, them.DamageDealt, me.Shots, me.Hits);
        if (done && autoReset) { seed += 997; Reset(); }
        return result;
    }
    // These policies are reserved for evaluation, absent from the training curriculum.
    private FighterInput HeldOutOpponent(bool sniper)
    {
        var me = Arena.Fighters[1]; var target = Arena.Fighters[0];
        var dx = target.X - me.X; var dy = target.Y - me.Y;
        var distance = MathF.Sqrt(dx * dx + dy * dy);
        var (nx, ny) = BotBattles.Simulation.Arena.Normalize(dx, dy, true);
        var direction = sniper ? distance < 400 ? -1 : distance > 520 ? 1 : 0 : 1;
        var flight = sniper ? distance / 800 : 0;
        return new(nx * direction, ny * direction,
            dx + target.Vx * flight, dy + target.Vy * flight,
            me.ChargeTicks < (sniper ? 60 : 20));
    }
}
