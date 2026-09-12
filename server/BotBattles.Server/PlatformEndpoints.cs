public static class PlatformEndpoints
{
    public record Credentials(string Username, string Password);
    public record FighterChoice(string FighterId);
    public record TournamentChoice(string Name, int Capacity);
    public static void MapPlatform(this WebApplication app)
    {
        app.MapGet("/api/account", (HttpContext ctx, PlatformDb db) => Results.Json(db.Profile(db.User(ctx))));
        app.MapPost("/api/account/register", (HttpContext ctx, Credentials input, PlatformDb db, TrainingStudio studio) => Results.Json(db.Authenticate(ctx, input.Username, input.Password, true, studio))).RequireRateLimiting("auth");
        app.MapPost("/api/account/login", (HttpContext ctx, Credentials input, PlatformDb db, TrainingStudio studio) => Results.Json(db.Authenticate(ctx, input.Username, input.Password, false, studio))).RequireRateLimiting("auth");
        app.MapPost("/api/account/logout", (HttpContext ctx, PlatformDb db) => { db.Logout(ctx); return Results.Ok(); });
        app.MapGet("/api/competition", (HttpContext ctx, Competition competition, PlatformDb db) => Results.Json(competition.Snapshot(db.User(ctx))));
        app.MapGet("/api/tournaments/{id}/matches", (string id, Competition competition) => Results.Json(competition.TournamentMatches(id)));
        app.MapPost("/api/competition/queue", (HttpContext ctx, FighterChoice input, Competition competition, PlatformDb db) => { competition.Join(db.RequireUser(ctx), input.FighterId); return Results.Accepted(); });
        app.MapDelete("/api/competition/queue", (HttpContext ctx, Competition competition, PlatformDb db) => { competition.Leave(db.RequireUser(ctx)); return Results.Ok(); });
        app.MapPost("/api/tournaments", (HttpContext ctx, TournamentChoice input, Competition competition, PlatformDb db) => Results.Json(new { id = competition.CreateTournament(db.RequireUser(ctx), input.Name, input.Capacity) }));
        app.MapPost("/api/tournaments/{id}/enter", (HttpContext ctx, string id, FighterChoice input, Competition competition, PlatformDb db) => { competition.Enter(db.RequireUser(ctx), id, input.FighterId); return Results.Ok(); });
        app.MapDelete("/api/tournaments/{id}/entry", (HttpContext ctx, string id, Competition competition, PlatformDb db) => { competition.Withdraw(db.RequireUser(ctx), id); return Results.Ok(); });
        app.MapPost("/api/tournaments/{id}/start", (HttpContext ctx, string id, Competition competition, PlatformDb db) => { competition.StartTournament(db.RequireUser(ctx), id); return Results.Accepted(); });
    }
}
