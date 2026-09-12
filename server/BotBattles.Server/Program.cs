using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using BotBattles.Simulation;
using BotBattles.Inference;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);
builder.Services.AddSingleton<PlatformDb>();
builder.Services.AddRateLimiter(options => { options.RejectionStatusCode = 429; options.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) })); });
builder.Services.AddSingleton<ReplayStore>();
builder.Services.AddHostedService(services => services.GetRequiredService<ReplayStore>());
builder.Services.AddSingleton<TrainingStudio>();
builder.Services.AddHostedService(services => services.GetRequiredService<TrainingStudio>());
builder.Services.AddSingleton<Competition>();
builder.Services.AddHostedService(services => services.GetRequiredService<Competition>());
var app = builder.Build();
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var modelDirectory = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "../../models/bow-v1"));
var dist = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "../../dist"));
if (Directory.Exists(dist))
{
    var files = new PhysicalFileProvider(dist);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
}
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(context.Request.Method))
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (context.Request.Headers["Sec-Fetch-Site"] == "cross-site"
            || (!string.IsNullOrEmpty(origin) && (!Uri.TryCreate(origin, UriKind.Absolute, out var source) || !(source.IsLoopback || source.Authority == context.Request.Host.Value))))
        { context.Response.StatusCode = 403; return; }
    }
    try { await next(); }
    catch (Exception e) when (!context.Response.HasStarted && e is ArgumentException or UnauthorizedAccessException or InvalidOperationException)
    { context.Response.StatusCode = e is UnauthorizedAccessException ? (context.RequestServices.GetRequiredService<PlatformDb>().User(context) is null ? 401 : 403) : e is InvalidOperationException ? 409 : 400; await context.Response.WriteAsJsonAsync(new { error = e.Message }); }
});
app.MapStudio();
app.MapPlatform();
app.MapGet("/api/health", () => Results.Ok(new { status = "ok", rulesVersion = Arena.RulesVersion, tickRate = Arena.TickRate }));
app.MapGet("/api/models", () => File.Exists(Path.Combine(modelDirectory, "manifest.json"))
    ? Results.Text(File.ReadAllText(Path.Combine(modelDirectory, "manifest.json")), "application/json") : Results.Json(new { available = false }));
app.MapGet("/api/replays", async (HttpContext ctx, ReplayStore store, PlatformDb db) =>
{ var user = db.User(ctx); return Results.Json((await store.List()).Where(r => r.FirstName != "You" || user is not null && db.CanUseReplay(user, r.Id))); });
app.MapGet("/api/replays/{id}", async (HttpContext ctx, string id, ReplayStore store, PlatformDb db) =>
{ var replay = await store.Get(id); if (replay is null) return Results.NotFound(); if (replay.Summary.FirstName == "You" && !db.CanUseReplay(db.User(ctx) ?? "", id)) return Results.NotFound(); return Results.Json(replay); });
app.MapGet("/api/replays/{id}/verify", async (string id, ReplayStore store) =>
{
    var replay = await store.Get(id);
    if (replay is null) return Results.NotFound();
    try { ReplayRecorder.Verify(replay); return Results.Json(new { valid = true, ticks = replay.Summary.Ticks, checkpoints = replay.Hashes.Length }); }
    catch (Exception e) when (e is InvalidDataException or ArgumentException) { return Results.Json(new { valid = false, error = e.Message }, statusCode: 422); }
});
app.MapGet("/api/replays/{id}/demonstrations", async (HttpContext ctx, string id, ReplayStore store, PlatformDb db) =>
{
    if (!db.CanUseReplay(db.RequireUser(ctx), id)) throw new UnauthorizedAccessException("Only your own matches can be used as demonstrations.");
    var replay = await store.Get(id);
    if (replay is null) return Results.NotFound();
    ReplayRecorder.Verify(replay);
    var arena = Arena.FromInitial(replay.Initial);
    var examples = new List<object>();
    foreach (var input in replay.Inputs)
    {
        if (input.CancelDraw) { arena.Pause(); arena.Resume(); }
        examples.Add(new { tick = arena.Tick, observation = PolicyContract.Observe(arena, 0), action = input.First });
        arena.Step(input.First, input.Second);
    }
    return Results.Json(new { rulesVersion = Arena.RulesVersion, observationVersion = PolicyContract.Version,
        actionFormat = "raw movement/aim vectors and draw; not categorical policy actions", replayId = id, examples });
});
app.Map("/ws/play", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
    // This is a local prototype, not a public matchmaking endpoint.
    // Reject cross-site socket creation while allowing the local Vite development origin.
    var origin = context.Request.Headers.Origin.ToString();
    if (!string.IsNullOrEmpty(origin) && (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        || !(uri.IsLoopback || uri.Authority == context.Request.Host.Value))) { context.Response.StatusCode = 403; return; }

    var useLearned = context.Request.Query["opponent"] == "learned";
    var database = context.RequestServices.GetRequiredService<PlatformDb>();
    var studio = context.RequestServices.GetRequiredService<TrainingStudio>();
    var userId = database.User(context);
    var personalFighter = context.Request.Query["fighter"].ToString();
    var liveLearning = useLearned && context.Request.Query["learn"] == "true" && personalFighter.Length > 0;
    if (personalFighter.Length > 0) database.Own(database.RequireUser(context), personalFighter);
    var chosenDirectory = modelDirectory;
    var chosenName = "Bow apprentice";
    if (useLearned && context.Request.Query["fighter"].ToString() is { Length: > 0 } fighterId)
    {
        try { (chosenDirectory, chosenName) = context.RequestServices.GetRequiredService<TrainingStudio>().Deployed(fighterId); }
        catch (ArgumentException) { context.Response.StatusCode = 404; return; }
    }
    if (useLearned && !File.Exists(Path.Combine(modelDirectory, "manifest.json"))) { context.Response.StatusCode = 409; return; }
    var learned = useLearned ? new LearnedPolicy(chosenDirectory) : null;
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    var token = cancellation.Token;
    var sync = new object();
    var arena = new Arena();
    uint seed = 42;
    var bot = new SparringBot(seed);
    var opponentName = useLearned ? chosenName : "Sparring bot";
    var recorder = new ReplayRecorder(arena, seed, "You", opponentName, learned?.Hash);
    var recorded = false;
    var store = context.RequestServices.GetRequiredService<ReplayStore>();
    var input = FighterInput.Idle;
    var lastInput = Environment.TickCount64;
    StudioJob? lesson = null;
    Task? lessonTask = null;
    var learningStatus = liveLearning ? "Collecting your play · aim, move, and shoot" : "off";
    var lessonAttempts = 0; var lastLessonTick = 0;
    var lessonParent = personalFighter.Length > 0 ? studio.Active(personalFighter).Id : "";
    void LearnFromDuel()
    {
        if (!liveLearning || lessonAttempts >= 4 || arena.Tick < 32 || lessonTask is { IsCompleted: false } || lesson?.Status is "running" or "cancelling") return;
        if (arena.Status != "ended" && arena.Tick - lastLessonTick < 360) return;
        lastLessonTick = arena.Tick; lessonAttempts++;
        var example = recorder.Finish(arena, "live demonstration");
        learningStatus = "Learning from your current duel";
        lessonTask = Task.Run(async () =>
        {
            try { var job = await studio.Train(new(personalFighter, lessonParent, "balanced", "balanced", "quick", []), example); lock (sync) lesson = job; }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { lock (sync) learningStatus = e.Message; }
        });
    }
    void Save(string reason)
    {
        if (recorded || arena.Tick == 0) return;
        recorded = store.Enqueue(recorder.Finish(arena, reason));
        if (recorded && userId is not null) database.ReplayOwner(userId, recorder.Id);
        if (!recorded) app.Logger.LogWarning("Replay queue full; recording {Id} was not saved", recorder.Id);
    }

    var receive = Task.Run(async () =>
    {
        var buffer = new byte[2048];
        try
        {
            while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var length = 0;
                WebSocketReceiveResult message;
                do
                {
                    message = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), token);
                    if (message.MessageType == WebSocketMessageType.Close) return;
                    length += message.Count;
                    if (message.MessageType != WebSocketMessageType.Text || length >= buffer.Length) return;
                } while (!message.EndOfMessage);
                var command = JsonSerializer.Deserialize<ClientCommand>(buffer.AsSpan(0, length), json);
                if (command is null) continue;
                lock (sync)
                {
                    switch (command.Type)
                    {
                        case "input":
                            input = new FighterInput(command.MoveX, command.MoveY, command.AimX, command.AimY, command.Draw).Sanitized();
                            lastInput = Environment.TickCount64;
                            break;
                        case "start": arena.Start(); break;
                        case "pause":
                            if (arena.Status == "playing") { arena.Pause(); recorder.CancelDraw(); }
                            input = FighterInput.Idle; break;
                        case "resume": arena.Resume(); input = FighterInput.Idle; lastInput = Environment.TickCount64; break;
                        case "restart":
                            Save("restarted");
                            if (liveLearning && lesson?.Status == "completed" && lessonParent != lesson.VersionId)
                            {
                                var updated = new LearnedPolicy(studio.ModelPath(lesson.VersionId)); learned?.Dispose(); learned = updated;
                                lessonParent = lesson.VersionId; opponentName = studio.FighterName(personalFighter) + " · v" + lesson.Number;
                                learningStatus = "New learning applied to this round";
                            }
                            arena = new Arena();
                            lastLessonTick = 0;
                            bot = new SparringBot(++seed);
                            recorder = new ReplayRecorder(arena, seed, "You", opponentName, learned?.Hash); recorded = false;
                            input = FighterInput.Idle;
                            lastInput = Environment.TickCount64;
                            arena.Start();
                            break;
                    }
                }
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or JsonException) { }
        finally { cancellation.Cancel(); }
    }, token);

    try
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / Arena.TickRate));
        var frame = 0;
        do
        {
            byte[]? packet = null;
            lock (sync)
            {
                if (Environment.TickCount64 - lastInput > 1500 && arena.Status == "playing")
                {
                    arena.Pause();
                    recorder.CancelDraw();
                    input = FighterInput.Idle;
                }
                if (arena.Status == "playing")
                {
                    var other = learned?.Decide(arena, 1) ?? bot.Decide(arena);
                    arena.Step(input, other); recorder.Record(arena, input, other);
                    LearnFromDuel();
                    if (arena.Status == "ended") Save("completed");
                }
                if (frame++ % 2 == 0)
                {
                    var node = JsonSerializer.SerializeToNode(arena.Snapshot(), json)!;
                    node["replayId"] = recorder.Id; node["opponentName"] = opponentName; node["modelHash"] = learned?.Hash;
                    if (liveLearning) node["learning"] = JsonSerializer.SerializeToNode(new { enabled = true, status = lesson?.Status is "running" or "cancelling" ? "Learning from your duel" : lesson?.Status == "completed" ? (lessonParent == lesson.VersionId ? "Updated AI in this round · keep teaching" : "New version ready · restart to face it") : learningStatus,
                        jobId = lesson?.Id, samples = lesson?.AcceptedSamples ?? 0, state = lesson?.Status ?? "collecting", version = lesson?.Number, updates = lessonAttempts, limit = 4 }, json);
                    packet = JsonSerializer.SerializeToUtf8Bytes(node, json);
                }
            }
            if (packet is not null)
                await socket.SendAsync(packet, WebSocketMessageType.Text, true, token);
        } while (await timer.WaitForNextTickAsync(token));
    }
    catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
    finally
    {
        cancellation.Cancel();
        await receive;
        lock (sync) Save("disconnected");
        if (lessonTask is not null) await lessonTask;
        learned?.Dispose();
        if (socket.State == WebSocketState.CloseReceived)
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Session closed", CancellationToken.None);
    }
});
app.Run();

record ClientCommand(string Type, float MoveX = 0, float MoveY = 0, float AimX = 1, float AimY = 0, bool Draw = false);
