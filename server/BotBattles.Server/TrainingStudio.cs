using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotBattles.Inference;
using BotBattles.Simulation;

public record StudioFighter(string Id, string Name, string ActiveVersionId, DateTimeOffset CreatedAt);
public record StudioVersion(string Id, string FighterId, int Number, string? ParentId, string Drill, string Focus,
    DateTimeOffset CreatedAt, JsonObject Metrics, JsonArray Curve, JsonObject Replays, int Decisions, int Episodes,
    double ElapsedSeconds, int HumanSamples, string Sha256);
public sealed class StudioJob
{
    public string Id { get; set; } = "";
    public string FighterId { get; set; } = "";
    public string ParentId { get; set; } = "";
    public string VersionId { get; set; } = "";
    public string Drill { get; set; } = "";
    public string Focus { get; set; } = "";
    public string Budget { get; set; } = "";
    public string Status { get; set; } = "running";
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public int Number { get; set; }
    public int Decisions { get; set; }
    public int AcceptedSamples { get; set; }
    public int SkippedSamples { get; set; }
    public string[] DemonstrationIds { get; set; } = [];
}
public sealed class StudioState
{
    public List<StudioFighter> Fighters { get; set; } = [];
    public List<StudioVersion> Versions { get; set; } = [];
    public List<StudioJob> Jobs { get; set; } = [];
}
public record TrainRequest(string FighterId, string ParentId, string Drill, string Focus, string Budget, string[]? DemonstrationIds);

/// <summary>Single local training slot. Each completed model is immutable; deployment is an explicit pointer change.</summary>
public sealed class TrainingStudio : IHostedService
{
    private readonly object sync = new();
    private readonly string root;
    private readonly string directory;
    private readonly StudioState state;
    private CancellationTokenSource? cancellation;
    private Task? activeTask;
    private readonly ReplayStore replayStore;
    private readonly ILogger<TrainingStudio> logger;
    private readonly PlatformDb database;
    public TrainingStudio(IWebHostEnvironment environment, ReplayStore replayStore, ILogger<TrainingStudio> logger, PlatformDb database)
    {
        root = Path.GetFullPath(Path.Combine(environment.ContentRootPath, "../.."));
        directory = Path.Combine(root, "data/studio"); Directory.CreateDirectory(directory);
        this.replayStore = replayStore; this.logger = logger;
        this.database = database;
        var file = Path.Combine(directory, "state.json");
        state = database.ReadDocument<StudioState>("studio") ?? (File.Exists(file) ? JsonSerializer.Deserialize<StudioState>(File.ReadAllText(file), ReplayRecorder.Json)! : new());
        foreach (var job in state.Jobs.Where(j => j.Status is "running" or "cancelling"))
        { job.Status = "interrupted"; job.Error = "The server stopped during training. Your previous versions are safe. Start another session to continue."; }
        Save();
        if (state.Fighters.Count == 0) Create("Arrow");
    }
    public Task StartAsync(CancellationToken token) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken token)
    {
        lock (sync) cancellation?.Cancel();
        if (activeTask is not null) await activeTask.WaitAsync(token);
    }
    private void Save()
    {
        database.WriteDocument("studio", state);
    }
    private string VersionPath(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid version.");
        return Path.Combine(directory, "versions", id);
    }
    private static string Name(string? name)
    {
        name = name?.Trim() ?? "";
        if (name.Length is < 1 or > 32 || name.Any(char.IsControl)) throw new ArgumentException("Choose a name between 1 and 32 characters.");
        return name;
    }
    public JsonObject Snapshot()
    {
        lock (sync)
        {
            var result = JsonSerializer.SerializeToNode(state, ReplayRecorder.Json)!.AsObject();
            foreach (var item in result["jobs"]!.AsArray())
            {
                var job = item!.AsObject(); var progress = Path.Combine(directory, "jobs", job["id"]!.GetValue<string>(), "progress.json");
                try { if (File.Exists(progress)) job["progress"] = JsonNode.Parse(File.ReadAllText(progress)); }
                catch (Exception e) when (e is IOException or JsonException) { }
            }
            result["trainingAvailable"] = File.Exists(Path.Combine(root, ".venv/Scripts/python.exe"))
                && File.Exists(Path.Combine(root, "server/BotBattles.Worker/bin/Release/net9.0/BotBattles.Worker.dll"));
            return result;
        }
    }
    public StudioFighter Create(string name)
    {
        lock (sync)
        {
            if (state.Fighters.Count >= 1000) throw new ArgumentException("The local studio has reached its fighter limit.");
            name = Name(name); var id = Guid.NewGuid().ToString("N"); var versionId = Guid.NewGuid().ToString("N");
            var baseline = Path.Combine(root, "models/bow-v1"); var destination = VersionPath(versionId);
            Directory.CreateDirectory(destination);
            foreach (var file in new[] { "policy.onnx", "manifest.json" }) File.Copy(Path.Combine(baseline, file), Path.Combine(destination, file));
            using var policy = new LearnedPolicy(destination);
            var metrics = JsonNode.Parse(File.ReadAllText(Path.Combine(baseline, "studio-benchmark.json")))!.AsObject();
            var fighter = new StudioFighter(id, name, versionId, DateTimeOffset.UtcNow);
            state.Fighters.Add(fighter);
            state.Versions.Add(new(versionId, id, 1, null, "starter", "balanced", DateTimeOffset.UtcNow,
                metrics, [], new(), 0, 0, 0, 0, policy.Hash));
            Save(); return fighter;
        }
    }
    public void Rename(string fighterId, string name)
    {
        lock (sync)
        {
            var index = state.Fighters.FindIndex(f => f.Id == fighterId);
            if (index < 0) throw new ArgumentException("Fighter not found.");
            state.Fighters[index] = state.Fighters[index] with { Name = Name(name) }; Save();
        }
    }
    public void Deploy(string fighterId, string versionId)
    {
        lock (sync)
        {
            var index = state.Fighters.FindIndex(f => f.Id == fighterId);
            if (index < 0 || !state.Versions.Any(v => v.Id == versionId && v.FighterId == fighterId)) throw new ArgumentException("Version not found for this fighter.");
            using var validated = new LearnedPolicy(VersionPath(versionId));
            state.Fighters[index] = state.Fighters[index] with { ActiveVersionId = versionId }; Save();
        }
    }
    public (string Directory, string Name) Deployed(string fighterId)
    {
        lock (sync)
        {
            var fighter = state.Fighters.FirstOrDefault(f => f.Id == fighterId) ?? throw new ArgumentException("Fighter not found.");
            var version = state.Versions.Single(v => v.Id == fighter.ActiveVersionId);
            return (VersionPath(version.Id), $"{fighter.Name} · v{version.Number}");
        }
    }
    public StudioVersion Active(string fighter) { lock (sync) return state.Versions.Single(v => v.Id == state.Fighters.Single(f => f.Id == fighter).ActiveVersionId); }
    public StudioVersion Version(string version) { lock (sync) return state.Versions.FirstOrDefault(v => v.Id == version) ?? throw new ArgumentException("Version not found."); }
    public string FighterName(string fighter) { lock (sync) return state.Fighters.Single(f => f.Id == fighter).Name; }
    public string ModelPath(string version) => VersionPath(version);
    public StudioJob? Job(string id) { lock (sync) return state.Jobs.FirstOrDefault(j => j.Id == id); }
    public object? Feed(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        var path = Path.Combine(directory, "jobs", id, "feed.json");
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null; } catch (IOException) { return null; }
    }
    public async Task<StudioJob> Train(TrainRequest request, ReplayDocument? liveReplay = null)
    {
        if (!new[] { "aim", "pressure", "range", "balanced" }.Contains(request.Drill)) throw new ArgumentException("Choose a valid drill.");
        if (!new[] { "balanced", "accuracy", "pressure", "survival" }.Contains(request.Focus)) throw new ArgumentException("Choose a valid coaching focus.");
        var decisions = request.Budget switch { "quick" => 8192, "standard" => 24576, "extended" => 65536, _ => throw new ArgumentException("Choose a valid session length.") };
        var demoIds = request.DemonstrationIds?.Distinct().ToArray() ?? [];
        if (demoIds.Length > 3) throw new ArgumentException("Choose up to three demonstration matches.");
        var examples = new List<object>(); var skipped = 0;
        var sources = new List<ReplayDocument>();
        foreach (var id in demoIds) sources.Add(await replayStore.Get(id) ?? throw new ArgumentException("A demonstration could not be found."));
        if (liveReplay is not null) sources.Add(liveReplay);
        foreach (var replay in sources)
        {
            if (replay.Summary.FirstName != "You") throw new ArgumentException("Choose matches you played yourself.");
            ReplayRecorder.Verify(replay); var arena = Arena.FromInitial(replay.Initial);
            foreach (var input in replay.Inputs)
            {
                if (input.CancelDraw) { arena.Pause(); arena.Resume(); }
                if (arena.Tick % PolicyContract.DecisionTicks == 0)
                {
                    var me = arena.Fighters[0]; var target = arena.Fighters[1]; var raw = input.First;
                    var offset = MathF.IEEERemainder(MathF.Atan2(raw.AimY, raw.AimX) - MathF.Atan2(target.Y - me.Y, target.X - me.X), MathF.PI * 2);
                    if (Math.Abs(offset) <= .6f)
                    {
                        var move = MathF.Abs(raw.MoveX) + MathF.Abs(raw.MoveY) < .15f ? 0 : 1 + ((int)MathF.Round(MathF.Atan2(raw.MoveY, raw.MoveX) / (MathF.PI / 4)) + 8) % 8;
                        examples.Add(new { observation = PolicyContract.Observe(arena, 0), action = new[] { move, Math.Clamp(12 + (int)MathF.Round(offset / .05f), 0, 24), raw.Draw ? 1 : 0 } });
                    }
                    else skipped++;
                }
                arena.Step(input.First, input.Second);
            }
        }
        if (sources.Count > 0 && examples.Count < 8) throw new ArgumentException("Aim near your opponent for at least eight usable moments before training.");
        lock (sync)
        {
            if (state.Jobs.Any(j => j.Status is "running" or "cancelling")) throw new InvalidOperationException("A training session is already running. Finish or cancel it first.");
            var fighter = state.Fighters.FirstOrDefault(f => f.Id == request.FighterId) ?? throw new ArgumentException("Fighter not found.");
            var parent = state.Versions.FirstOrDefault(v => v.Id == request.ParentId && v.FighterId == fighter.Id) ?? throw new ArgumentException("Starting version not found.");
            var python = Path.Combine(root, ".venv/Scripts/python.exe");
            if (!File.Exists(python)) throw new InvalidOperationException("The training environment is not installed. Follow the project setup instructions.");
            var job = new StudioJob { Id = Guid.NewGuid().ToString("N"), VersionId = Guid.NewGuid().ToString("N"), FighterId = fighter.Id,
                ParentId = parent.Id, Drill = request.Drill, Focus = request.Focus, Budget = request.Budget, Decisions = decisions,
                Number = state.Versions.Where(v => v.FighterId == fighter.Id).Max(v => v.Number) + 1,
                AcceptedSamples = examples.Count, SkippedSamples = skipped, DemonstrationIds = demoIds };
            var jobDirectory = Path.Combine(directory, "jobs", job.Id); Directory.CreateDirectory(jobDirectory);
            var config = new { parentDirectory = VersionPath(parent.Id), outputDirectory = Path.Combine(jobDirectory, "output"),
                versionId = job.VersionId, fighterName = fighter.Name, number = job.Number, drill = job.Drill, focus = job.Focus,
                decisions, seed = Random.Shared.Next(100000, 1000000), demonstrations = examples };
            File.WriteAllText(Path.Combine(jobDirectory, "request.json"), JsonSerializer.Serialize(config, ReplayRecorder.Json));
            state.Jobs.Add(job); Save(); cancellation?.Dispose(); cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var token = cancellation.Token;
            activeTask = Task.Run(() => Execute(job, jobDirectory, python, token));
            return job;
        }
    }
    public void Cancel(string id)
    {
        lock (sync)
        {
            var job = state.Jobs.FirstOrDefault(j => j.Id == id) ?? throw new ArgumentException("Session not found.");
            if (job.Status != "running") return;
            job.Status = "cancelling"; Save(); cancellation?.Cancel();
        }
    }
    private async Task Execute(StudioJob job, string jobDirectory, string python, CancellationToken token)
    {
        try
        {
            var start = new ProcessStartInfo(python) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(Path.Combine(root, "training/session.py")); start.ArgumentList.Add("--request"); start.ArgumentList.Add(Path.Combine(jobDirectory, "request.json"));
            using var process = Process.Start(start) ?? throw new IOException("Could not start the trainer.");
            using var registration = token.Register(() => { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(token);
            File.WriteAllText(Path.Combine(jobDirectory, "trainer.log"), await stdout + "\n" + await stderr);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException("Training could not finish. Your starting version is unchanged. See the local session log for details.");
            var output = Path.Combine(jobDirectory, "output");
            using var model = new LearnedPolicy(output); model.Logits(new float[PolicyContract.ObservationSize]);
            var result = JsonNode.Parse(File.ReadAllText(Path.Combine(output, "result.json")))!.AsObject();
            if (result["metrics"]?["benchmarkId"]?.GetValue<string>() != "studio-benchmark-v1" || result["metrics"]?["matches"]?.GetValue<int>() != 80
                || result["sha256"]?.GetValue<string>() != model.Hash) throw new InvalidDataException("The new model did not pass validation.");
            // Validate recorded results before making the version visible.
            var replayDirectory = Path.Combine(output, "replays");
            foreach (var file in Directory.EnumerateFiles(replayDirectory, "*.json.gz"))
            {
                using var gzip = new System.IO.Compression.GZipStream(File.OpenRead(file), System.IO.Compression.CompressionMode.Decompress);
                var replay = JsonSerializer.Deserialize<ReplayDocument>(gzip, ReplayRecorder.Json)!; ReplayRecorder.Verify(replay);
            }
            lock (sync)
            {
                token.ThrowIfCancellationRequested();
                var destination = VersionPath(job.VersionId);
                if (!Path.GetFullPath(output).StartsWith(Path.GetFullPath(Path.Combine(directory, "jobs")) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || !Path.GetFullPath(destination).StartsWith(Path.GetFullPath(Path.Combine(directory, "versions")) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Invalid model destination.");
                Directory.Move(output, destination);
                foreach (var file in Directory.EnumerateFiles(Path.Combine(destination, "replays")))
                    File.Copy(file, Path.Combine(root, "data/replays", Path.GetFileName(file)), true);
                state.Versions.Add(new(job.VersionId, job.FighterId, job.Number, job.ParentId, job.Drill, job.Focus, DateTimeOffset.UtcNow,
                    result["metrics"]!.AsObject(), result["curve"]!.AsArray(), result["replays"]!.AsObject(), job.Decisions,
                    result["episodes"]!.GetValue<int>(), result["elapsedSeconds"]!.GetValue<double>(), job.AcceptedSamples, model.Hash));
                job.Status = "completed"; Save();
            }
        }
        catch (OperationCanceledException)
        {
            lock (sync) { job.Error = job.Status == "cancelling" ? "Cancelled. Your previous versions are safe." : "Training was interrupted or exceeded the ten-minute limit. Your previous versions are safe.";
                job.Status = job.Status == "cancelling" ? "cancelled" : "interrupted"; Save(); }
        }
        catch (Exception e)
        {
            logger.LogError(e, "Training job {Id} failed", job.Id);
            lock (sync) { job.Status = "failed"; job.Error = e is IOException ? e.Message : "The training result could not be validated. Your previous versions are safe."; Save(); }
        }
    }
}
