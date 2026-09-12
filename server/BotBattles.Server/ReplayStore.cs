using System.IO.Compression;
using System.Text.Json;
using System.Threading.Channels;
using BotBattles.Simulation;

public sealed class ReplayStore : BackgroundService
{
    private readonly string directory;
    private readonly ILogger<ReplayStore> logger;
    private readonly Channel<ReplayDocument> queue = Channel.CreateBounded<ReplayDocument>(32);
    public ReplayStore(IWebHostEnvironment environment, ILogger<ReplayStore> logger)
    {
        directory = Path.GetFullPath(Path.Combine(environment.ContentRootPath, "../../data/replays"));
        Directory.CreateDirectory(directory); this.logger = logger;
    }
    public bool Enqueue(ReplayDocument replay) => queue.Writer.TryWrite(replay);
    public async Task Write(ReplayDocument replay)
    {
        var path = Path.Combine(directory, replay.Summary.Id + ".json.gz");
        await using (var file = File.Create(path + ".tmp"))
        { await using var gzip = new GZipStream(file, CompressionLevel.Fastest); await JsonSerializer.SerializeAsync(gzip, replay, ReplayRecorder.Json); }
        File.Move(path + ".tmp", path, true);
        var meta = Path.Combine(directory, replay.Summary.Id + ".meta.json");
        await File.WriteAllTextAsync(meta + ".tmp", JsonSerializer.Serialize(replay.Summary, ReplayRecorder.Json)); File.Move(meta + ".tmp", meta, true);
    }
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        await foreach (var replay in queue.Reader.ReadAllAsync())
        {
            try
            {
                await Write(replay);
            }
            catch (Exception e) { logger.LogError(e, "Could not persist replay {ReplayId}", replay.Summary.Id); }
        }
    }
    public override async Task StopAsync(CancellationToken token)
    {
        queue.Writer.TryComplete(); await base.StopAsync(token);
    }
    public async Task<ReplaySummary[]> List()
    {
        var result = new List<ReplaySummary>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.meta.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(100))
        {
            try
            {
                var summary = JsonSerializer.Deserialize<ReplaySummary>(await File.ReadAllTextAsync(file), ReplayRecorder.Json);
                if (summary is not null) result.Add(summary);
            }
            catch (JsonException) { }
        }
        return result.OrderByDescending(r => r.CreatedAt).ToArray();
    }
    public async Task<ReplayDocument?> Get(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        var path = Path.Combine(directory, id + ".json.gz");
        if (!File.Exists(path)) return null;
        await using var file = File.OpenRead(path);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        return await JsonSerializer.DeserializeAsync<ReplayDocument>(gzip, ReplayRecorder.Json);
    }
}
