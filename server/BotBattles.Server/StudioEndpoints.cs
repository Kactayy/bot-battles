using System.Text.Json.Nodes;
public static class StudioEndpoints
{
    public static void MapStudio(this WebApplication app)
    {
        app.MapGet("/api/studio", (HttpContext ctx, TrainingStudio studio, PlatformDb db) =>
        {
            var owned = db.Fighters(db.RequireUser(ctx)); var state = studio.Snapshot();
            using var c = db.Open();
            var first = PlatformDb.Rows(c, "SELECT id FROM users ORDER BY created LIMIT 1").FirstOrDefault()?["id"];
            var assigned = PlatformDb.Rows(c, "SELECT fighterId FROM ownership").Select(r => (string)r["fighterId"]!).ToHashSet();
            state["canImportLegacy"] = Equals(db.User(ctx), first) && state["fighters"]!.AsArray().Any(f => !assigned.Contains(f!["id"]!.GetValue<string>()));
            state["globalBusy"] = state["jobs"]!.AsArray().Any(j => j!["status"]!.GetValue<string>() is "running" or "cancelling");
            foreach (var key in new[] { "fighters", "versions", "jobs" }) state[key] = new JsonArray(state[key]!.AsArray().Where(n => owned.Contains(n![key == "fighters" ? "id" : "fighterId"]!.GetValue<string>())).Select(n => n!.DeepClone()).ToArray());
            return Results.Json(state);
        });
        app.MapPost("/api/studio/fighters", (HttpContext ctx, FighterName request, TrainingStudio studio, PlatformDb db) =>
        { var user = db.RequireUser(ctx); if (db.Fighters(user).Count >= 20) throw new ArgumentException("You can keep up to 20 fighters."); var fighter = studio.Create(request.Name); db.Assign(user, fighter); return Results.Json(fighter); });
        app.MapPatch("/api/studio/fighters/{id}", (HttpContext ctx, string id, FighterName request, TrainingStudio studio, PlatformDb db) =>
        { db.Own(db.RequireUser(ctx), id); studio.Rename(id, request.Name); return Results.Ok(); });
        app.MapPost("/api/studio/fighters/{id}/deploy", (HttpContext ctx, string id, VersionChoice request, TrainingStudio studio, PlatformDb db) =>
        { db.Own(db.RequireUser(ctx), id); studio.Deploy(id, request.VersionId); return Results.Ok(); });
        app.MapPost("/api/studio/jobs", async (HttpContext ctx, TrainRequest request, TrainingStudio studio, PlatformDb db) =>
        {
            var user = db.RequireUser(ctx); db.Own(user, request.FighterId);
            foreach (var id in request.DemonstrationIds ?? []) if (!db.CanUseReplay(user, id)) throw new UnauthorizedAccessException("Choose one of your own demonstration matches.");
            return Results.Json(await studio.Train(request), statusCode: 202);
        });
        app.MapPost("/api/studio/jobs/{id}/cancel", (HttpContext ctx, string id, TrainingStudio studio, PlatformDb db) =>
        { var job = studio.Job(id) ?? throw new ArgumentException("Session not found."); db.Own(db.RequireUser(ctx), job.FighterId); studio.Cancel(id); return Results.Ok(); });
        app.MapGet("/api/studio/jobs/{id}/feed", (HttpContext ctx, string id, TrainingStudio studio, PlatformDb db) =>
        { var job = studio.Job(id) ?? throw new ArgumentException("Session not found."); db.Own(db.RequireUser(ctx), job.FighterId); return Results.Json(studio.Feed(id)); });
        app.MapPost("/api/studio/import-legacy", (HttpContext ctx, TrainingStudio studio, PlatformDb db) =>
        {
            var user = db.RequireUser(ctx);
            using var c = db.Open(); var first = PlatformDb.Rows(c, "SELECT id FROM users ORDER BY created LIMIT 1")[0]["id"];
            if (!Equals(user, first)) throw new UnauthorizedAccessException("Only the first account on this installation can import the original local fighters.");
            foreach (var node in studio.Snapshot()["fighters"]!.AsArray()) db.Assign(user, System.Text.Json.JsonSerializer.Deserialize<StudioFighter>(node!.ToJsonString(), BotBattles.Simulation.ReplayRecorder.Json)!);
            return Results.Ok();
        });
    }
    public record FighterName(string Name);
    public record VersionChoice(string VersionId);
}
