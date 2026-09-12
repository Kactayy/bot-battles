using System.Text.Json;
using System.IO.Compression;
using BotBattles.Simulation;
using BotBattles.Inference;

var root = Directory.GetCurrentDirectory();
var directory = Path.Combine(root, "models/bow-v1");
using var policy = new LearnedPolicy(directory);
using var parity = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "parity.json")));
var observations = parity.RootElement.GetProperty("observations").EnumerateArray().ToArray();
var logits = parity.RootElement.GetProperty("logits").EnumerateArray().ToArray();
var actions = parity.RootElement.GetProperty("actions").EnumerateArray().ToArray();
float maxError = 0;
for (var i = 0; i < observations.Length; i++)
{
    var actual = policy.Logits(observations[i].EnumerateArray().Select(v => v.GetSingle()).ToArray());
    var expected = logits[i].EnumerateArray().Select(v => v.GetSingle()).ToArray();
    maxError = Math.Max(maxError, actual.Zip(expected).Max(pair => Math.Abs(pair.First - pair.Second)));
    if (!LearnedPolicy.Select(actual).SequenceEqual(actions[i].EnumerateArray().Select(v => v.GetInt32())))
        throw new Exception($"C# action mismatch on probe {i}");
}
if (maxError > 1e-4) throw new Exception($"C# logits differ: {maxError}");
Console.WriteLine($"PASS {observations.Length} PyTorch/ONNX/C# probes, identical actions, max logit error {maxError}");

var arena = new Arena(); var recorder = new ReplayRecorder(arena, 60001, "Bow apprentice", "Sparring bot", policy.Hash);
var bot = new SparringBot(60001); arena.Start();
while (arena.Status == "playing")
{
    var first = policy.Decide(arena, 0); var second = bot.Decide(arena);
    arena.Step(first, second); recorder.Record(arena, first, second);
}
var replay = recorder.Finish(arena, "completed"); ReplayRecorder.Verify(replay);
Console.WriteLine($"PASS C# learned-policy match and replay: winner={arena.Winner}, ticks={arena.Tick}");
if (args.Contains("--save-demo"))
{
    var replayDirectory = Path.Combine(root, "data/replays"); Directory.CreateDirectory(replayDirectory);
    // Replace only the generated training demonstration, preserving human recordings.
    var previous = Directory.EnumerateFiles(replayDirectory, "*.meta.json")
        .Select(path => JsonSerializer.Deserialize<ReplaySummary>(File.ReadAllText(path), ReplayRecorder.Json)!)
        .FirstOrDefault(summary => summary.FirstName == "Bow apprentice" && summary.SecondName == "Sparring bot");
    if (previous is not null) replay = replay with { Summary = replay.Summary with { Id = previous.Id } };
    var path = Path.Combine(replayDirectory, replay.Summary.Id);
    using (var gzip = new GZipStream(File.Create(path + ".json.gz"), CompressionLevel.Fastest))
        JsonSerializer.Serialize(gzip, replay, ReplayRecorder.Json);
    File.WriteAllText(path + ".meta.json", JsonSerializer.Serialize(replay.Summary, ReplayRecorder.Json));
    Console.WriteLine("Saved verified learned-fighter demonstration replay.");
}
