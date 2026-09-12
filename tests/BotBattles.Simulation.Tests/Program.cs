using System.Text.Json;
using BotBattles.Simulation;

var tests = new (string Name, Action Run)[]
{
    ("Fighters stay inside the rectangular arena", () =>
    {
        var arena = Running();
        for (var i = 0; i < 600; i++) arena.Step(new(-1, -1, 1, 0, false), FighterInput.Idle);
        Equal(Arena.Wall + Arena.HalfBody, arena.Fighters[0].X);
        Equal(Arena.Wall + Arena.HalfBody, arena.Fighters[0].Y);
    }),
    ("Diagonal movement has the same speed as cardinal movement", () =>
    {
        var a = Running(); var b = Running();
        a.Step(new(1, 0, 1, 0, false), FighterInput.Idle);
        b.Step(new(1, 1, 1, 0, false), FighterInput.Idle);
        Equal(a.Fighters[0].X - 210, MathF.Sqrt(MathF.Pow(b.Fighters[0].X - 210, 2) + MathF.Pow(b.Fighters[0].Y - 300, 2)), .001f);
    }),
    ("Full draw creates a travelling arrow that damages only the opponent", () =>
    {
        var arena = Running();
        for (var i = 0; i < 60; i++) arena.Step(new(0, 0, 1, 0, true), FighterInput.Idle);
        Check(arena.Arrows.Count == 0, "An arrow fired before release");
        arena.Step(FighterInput.Idle, FighterInput.Idle);
        Check(arena.Arrows.Count == 1 && arena.Fighters[1].Health == 100, "Shot was instant");
        for (var i = 0; i < 60; i++) arena.Step(FighterInput.Idle, FighterInput.Idle);
        Check(arena.Fighters[1].Health == 60 && arena.Fighters[0].Health == 100, "Incorrect damage");
        Check(arena.Fighters[0].Hits == 1 && arena.Fighters[0].Shots == 1, "Incorrect stats");
    }),
    ("Swept collision detects arrows crossing a fighter within one tick", () =>
    {
        var arena = Running();
        arena.Arrows.Add(new(1, 0, 700, 300, 12000, 0, 40));
        arena.Step(FighterInput.Idle, FighterInput.Idle);
        Check(arena.Fighters[1].Health == 60 && arena.Arrows.Count == 0, "Projectile tunnelled through fighter");
    }),
    ("Brief clicks do not fire and recovery blocks immediate repeat shots", () =>
    {
        var arena = Running();
        for (var i = 0; i < 5; i++) arena.Step(new(0, 0, 1, 0, true), FighterInput.Idle);
        arena.Step(FighterInput.Idle, FighterInput.Idle);
        Check(arena.Fighters[0].Shots == 0, "Sub-minimum draw fired");
        for (var i = 0; i < 10; i++) arena.Step(new(0, 0, 1, 0, true), FighterInput.Idle);
        arena.Step(FighterInput.Idle, FighterInput.Idle);
        for (var i = 0; i < 10; i++) arena.Step(new(0, 0, 1, 0, true), FighterInput.Idle);
        arena.Step(FighterInput.Idle, FighterInput.Idle);
        Check(arena.Fighters[0].Shots == 1, "Recovery allowed another shot");
    }),
    ("Drawing slows movement and charge is capped", () =>
    {
        var arena = Running();
        arena.Step(new(1, 0, 1, 0, true), FighterInput.Idle);
        Equal(Arena.MoveSpeed * .65f / 60, arena.Fighters[0].X - 210, .001f);
        for (var i = 0; i < 100; i++) arena.Step(new(0, 0, 1, 0, true), FighterInput.Idle);
        Check(arena.Fighters[0].ChargeTicks == 60, "Charge exceeded maximum");
    }),
    ("Pause freezes time and cancels a partially drawn shot", () =>
    {
        var arena = Running();
        for (var i = 0; i < 20; i++) arena.Step(new(0, 0, 1, 0, true), FighterInput.Idle);
        arena.Pause();
        var tick = arena.Tick;
        arena.Step(FighterInput.Idle, FighterInput.Idle);
        Check(arena.Tick == tick && arena.Fighters[0].ChargeTicks == 0, "Paused state changed");
        arena.Resume(); arena.Step(FighterInput.Idle, FighterInput.Idle);
        Check(arena.Fighters[0].Shots == 0, "Resume fired a cancelled draw");
    }),
    ("Identical actions and bot seed reproduce every snapshot", () =>
    {
        var a = Running(); var b = Running();
        var botA = new SparringBot(753); var botB = new SparringBot(753);
        for (var i = 0; i < 2000; i++)
        {
            var input = new FighterInput(MathF.Sin(i * .05f), MathF.Cos(i * .03f), 1, .2f, i % 100 < 60);
            a.Step(input, botA.Decide(a)); b.Step(input, botB.Decide(b));
            Check(JsonSerializer.Serialize(a.Snapshot()) == JsonSerializer.Serialize(b.Snapshot()), $"Divergence at tick {i}");
        }
    }),
    ("Simultaneous lethal arrows result in a draw", () =>
    {
        var arena = Running();
        arena.Fighters[0].Health = arena.Fighters[1].Health = 20;
        arena.Arrows.Add(new(1, 0, 770, 300, 1200, 0, 40));
        arena.Arrows.Add(new(2, 1, 230, 300, -1200, 0, 40));
        arena.Step(FighterInput.Idle, FighterInput.Idle);
        Check(arena.Status == "ended" && arena.Winner is null, "Simultaneous knockout not drawn");
    }),
    ("Timeout uses remaining health and ended matches cannot advance", () =>
    {
        var arena = Running();
        arena.Fighters[1].Health = 80;
        for (var i = 0; i < Arena.DurationTicks; i++) arena.Step(FighterInput.Idle, FighterInput.Idle);
        Check(arena.Status == "ended" && arena.Winner == 0 && arena.EndReason == "time", "Incorrect timeout result");
        arena.Step(FighterInput.Idle, FighterInput.Idle);
        Check(arena.Tick == Arena.DurationTicks, "Ended match kept running");
    }),
    ("Non-finite and oversized input cannot corrupt the simulation", () =>
    {
        var arena = Running();
        arena.Step(new(float.NaN, float.PositiveInfinity, 0, 0, true), FighterInput.Idle);
        Equal(210, arena.Fighters[0].X);
        arena.Step(new(999, -999, 999, 0, true), FighterInput.Idle);
        Check(float.IsFinite(arena.Fighters[0].X), "Non-finite position");
        Check(MathF.Abs(arena.Fighters[0].Vx) <= Arena.MoveSpeed, "Movement input exceeded speed cap");
    }),
};

tests = tests.Concat(new (string Name, Action Run)[]
{
    ("Snapshots own their state instead of changing after another step", () =>
    {
        var arena = Running(); var snapshot = arena.Snapshot();
        arena.Step(new(1, 0, 1, 0, false), FighterInput.Idle);
        Equal(210, snapshot.Fighters[0].X);
    }),
    ("Recorded actions reproduce checkpoints across pause/resume and JSON round trips", () =>
    {
        var arena = new Arena(); var recorder = new ReplayRecorder(arena, 42); arena.Start();
        var bot = new SparringBot(42);
        for (var i = 0; i < 900 && arena.Status == "playing"; i++)
        {
            if (i % 97 == 0) { arena.Pause(); recorder.CancelDraw(); arena.Resume(); }
            var input = new FighterInput(MathF.Sin(i), MathF.Cos(i), .8237f, .5578f, i % 90 < 60);
            var other = bot.Decide(arena); arena.Step(input, other); recorder.Record(arena, input, other);
        }
        var replay = recorder.Finish(arena, "interrupted");
        var roundTrip = JsonSerializer.Deserialize<ReplayDocument>(JsonSerializer.Serialize(replay, ReplayRecorder.Json), ReplayRecorder.Json)!;
        ReplayRecorder.Verify(roundTrip);
        var badInputs = roundTrip.Inputs.ToArray();
        badInputs[0] = badInputs[0] with { First = new(1, 1, -1, 0, false) };
        var rejected = false;
        try { ReplayRecorder.Verify(roundTrip with { Inputs = badInputs }); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "Modified actions were accepted");
    }),
    ("Policy observations are finite, fixed-size, masked, and perspective symmetric", () =>
    {
        var arena = Running(); var a = PolicyContract.Observe(arena, 0); var b = PolicyContract.Observe(arena, 1);
        Check(a.Length == 48 && a.All(float.IsFinite), "Invalid observations");
        Check(a.Skip(24).All(x => x == 0), "Unused projectile slots are not masked");
        Check(a.Zip(b).All(pair => Math.Abs(pair.First - pair.Second) < .0001), "Perspective mirror differs");
        var input = PolicyContract.Decode(arena, 0, [0, 12, 1]);
        Equal(1, input.AimX); Equal(0, input.AimY);
        Check(input.Draw && input.MoveX == 0, "Invalid decoded action");
    }),
}).ToArray();

var failed = 0;
foreach (var test in tests)
{
    try { test.Run(); Console.WriteLine($"PASS {test.Name}"); }
    catch (Exception e) { failed++; Console.WriteLine($"FAIL {test.Name}: {e.Message}"); }
}
Console.WriteLine($"\n{tests.Length - failed}/{tests.Length} simulation checks passed.");
Environment.ExitCode = failed > 0 ? 1 : 0;

static Arena Running() { var arena = new Arena(); arena.Start(); return arena; }
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static void Equal(float expected, float actual, float tolerance = .0001f)
{ Check(MathF.Abs(expected - actual) <= tolerance, $"Expected {expected}, received {actual}"); }
