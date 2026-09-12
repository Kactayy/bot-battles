using System.Text.Json;
using BotBattles.Simulation;
using BotBattles.Inference;
using static PlatformDb;

public sealed class Competition(PlatformDb db, TrainingStudio studio, ReplayStore replays, ILogger<Competition> logger) : BackgroundService
{
    public object Snapshot(string? user)
    {
        lock (db.Gate)
        {
            using var c = db.Open();
            var matches = Rows(c, "SELECT m.*,ua.username AS nameA,ub.username AS nameB FROM matches m JOIN users ua ON ua.id=m.a JOIN users ub ON ub.id=m.b ORDER BY m.created DESC LIMIT 100");
            foreach (var m in matches) if (m["result"] is string result) m["result"] = JsonSerializer.Deserialize<JsonElement>(result);
            return new { me = db.Profile(user), leaderboard = Rows(c, "SELECT u.id,u.username,r.* FROM ratings r JOIN users u ON u.id=r.userId WHERE r.games>0 ORDER BY r.elo DESC,r.wins DESC,u.username LIMIT 100"),
                queue = Rows(c, "SELECT userId,fighterId,versionId,joined FROM queue WHERE userId=$0", user).FirstOrDefault(),
                waiting = Rows(c, "SELECT COUNT(*) AS count FROM queue")[0]["count"], matches,
                ratedPlayers = Rows(c, "SELECT COUNT(*) AS count FROM ratings WHERE games>0")[0]["count"],
                tournaments = Rows(c, "SELECT t.*,u.username AS host,(SELECT COUNT(*) FROM entrants WHERE tournamentId=t.id) AS entered FROM tournaments t JOIN users u ON u.id=t.ownerId ORDER BY created DESC LIMIT 50"),
                entrants = Rows(c, "SELECT e.*,u.username FROM entrants e JOIN users u ON u.id=e.userId"),
                players = Rows(c, "SELECT COUNT(*) AS count FROM users")[0]["count"] };
        }
    }
    public object TournamentMatches(string id)
    {
        lock (db.Gate) { using var c = db.Open(); var matches = Rows(c, "SELECT m.*,ua.username AS nameA,ub.username AS nameB FROM matches m JOIN users ua ON ua.id=m.a JOIN users ub ON ub.id=m.b WHERE m.tournamentId=$0 ORDER BY m.round,m.created", id);
            foreach (var m in matches) if (m["result"] is string result) m["result"] = JsonSerializer.Deserialize<JsonElement>(result); return matches; }
    }
    public void Join(string user, string fighter)
    {
        db.Own(user, fighter); var version = studio.Active(fighter);
        lock (db.Gate)
        {
            using var c = db.Open();
            if (Rows(c, "SELECT 1 FROM matches WHERE (a=$0 OR b=$0) AND status IN ('pending','running')", user).Count > 0) throw new InvalidOperationException("Your AI already has a match in progress.");
            if (Rows(c, "SELECT 1 FROM queue WHERE userId=$0", user).Count > 0) throw new InvalidOperationException("You are already queued.");
            Run(c, "INSERT INTO queue VALUES($0,$1,$2,$3)", user, fighter, version.Id, Now());
        }
    }
    public void Leave(string user) { lock (db.Gate) { using var c = db.Open(); Run(c, "DELETE FROM queue WHERE userId=$0", user); } }
    public string CreateTournament(string user, string name, int capacity)
    {
        name = name?.Trim() ?? "";
        if (name.Length is < 3 or > 50 || name.Any(char.IsControl) || capacity is not (4 or 8)) throw new ArgumentException("Choose a tournament name (3–50 characters) and 4 or 8 places.");
        lock (db.Gate) { using var c = db.Open(); if (Rows(c, "SELECT 1 FROM tournaments WHERE ownerId=$0 AND status IN ('open','running')", user).Count >= 3) throw new InvalidOperationException("Finish your existing tournaments first."); var id = Id(); Run(c, "INSERT INTO tournaments VALUES($0,$1,$2,$3,'open',$4,NULL)", id, user, name, capacity, Now()); return id; }
    }
    public void Enter(string user, string tournament, string fighter)
    {
        db.Own(user, fighter); var version = studio.Active(fighter);
        lock (db.Gate)
        {
            using var c = db.Open(); using var tx = c.BeginTransaction();
            var t = Rows(c, "SELECT * FROM tournaments WHERE id=$0", tournament).FirstOrDefault() ?? throw new ArgumentException("Tournament not found.");
            if ((string)t["status"]! != "open") throw new InvalidOperationException("Registration is closed.");
            var entrants = Rows(c, "SELECT * FROM entrants WHERE tournamentId=$0", tournament);
            if (entrants.Any(e => (string)e["userId"]! == user)) throw new InvalidOperationException("You are already entered.");
            if (entrants.Count >= Convert.ToInt32(t["capacity"])) throw new InvalidOperationException("This tournament is full.");
            Run(c, "INSERT INTO entrants VALUES($0,$1,$2,$3)", tournament, user, fighter, version.Id); tx.Commit();
        }
    }
    public void Withdraw(string user, string tournament) { lock (db.Gate) { using var c = db.Open(); Run(c, "DELETE FROM entrants WHERE userId=$0 AND tournamentId=$1 AND EXISTS(SELECT 1 FROM tournaments WHERE id=$1 AND status='open')", user, tournament); } }
    public void StartTournament(string user, string tournament)
    {
        lock (db.Gate)
        {
            using var c = db.Open(); using var tx = c.BeginTransaction();
            var t = Rows(c, "SELECT * FROM tournaments WHERE id=$0 AND ownerId=$1", tournament, user).FirstOrDefault() ?? throw new UnauthorizedAccessException("Only the tournament host can start it.");
            if ((string)t["status"]! != "open") throw new InvalidOperationException("This tournament has already started.");
            var entrants = Rows(c, "SELECT * FROM entrants WHERE tournamentId=$0 ORDER BY userId", tournament).OrderBy(_ => Random.Shared.Next()).ToArray();
            if (entrants.Length is not (2 or 4 or 8)) throw new InvalidOperationException("Start with 2, 4, or 8 entrants so every fighter has an opponent.");
            for (var i = 0; i < entrants.Length; i += 2) AddMatch(c, "tournament", tournament, 1, entrants[i], entrants[i + 1]);
            Run(c, "UPDATE tournaments SET status='running' WHERE id=$0", tournament); tx.Commit();
        }
    }
    private static void AddMatch(Microsoft.Data.Sqlite.SqliteConnection c, string kind, string? tournament, int round, Dictionary<string, object?> a, Dictionary<string, object?> b)
    {
        Run(c, "INSERT INTO matches(id,kind,tournamentId,round,a,b,fighterA,fighterB,versionA,versionB,status,seed,created) VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9,'pending',$10,$11)",
            Id(), kind, tournament, round, a["userId"], b["userId"], a["fighterId"], b["fighterId"], a["versionId"], b["versionId"], Random.Shared.Next(1, int.MaxValue), Now());
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        lock (db.Gate) { using var c = db.Open(); Run(c, "UPDATE matches SET status='pending' WHERE status='running'"); }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Dictionary<string, object?>? match;
                lock (db.Gate)
                {
                    using var c = db.Open(); using var tx = c.BeginTransaction();
                    // Queue entries expire after 30 minutes; the user can join again explicitly.
                    Run(c, "DELETE FROM queue WHERE joined<$0", DateTimeOffset.UtcNow.AddMinutes(-30).ToString("O"));
                    var queue = Rows(c, "SELECT q.*,r.elo FROM queue q JOIN ratings r ON r.userId=q.userId WHERE NOT EXISTS(SELECT 1 FROM matches m WHERE (m.a=q.userId OR m.b=q.userId) AND m.status IN ('pending','running')) ORDER BY joined");
                    if (queue.Count >= 2)
                    {
                        var a = queue[0]; var age = (DateTimeOffset.UtcNow - DateTimeOffset.Parse((string)a["joined"]!)).TotalSeconds;
                        var b = queue.Skip(1).OrderBy(q => Math.Abs(Convert.ToInt32(q["elo"]) - Convert.ToInt32(a["elo"]))).First();
                        if (Math.Abs(Convert.ToInt32(b["elo"]) - Convert.ToInt32(a["elo"])) <= 150 + age * 10)
                        {
                            AddMatch(c, "ranked", null, 0, a, b); Run(c, "DELETE FROM queue WHERE userId=$0 OR userId=$1", a["userId"], b["userId"]);
                        }
                    }
                    match = Rows(c, "SELECT * FROM matches WHERE status='pending' ORDER BY created LIMIT 1").FirstOrDefault();
                    if (match is not null) Run(c, "UPDATE matches SET status='running' WHERE id=$0", match["id"]);
                    tx.Commit();
                }
                if (match is not null) await RunMatch(match, stoppingToken);
                else await Task.Delay(750, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { logger.LogError(e, "Competition worker error"); await Task.Delay(1000, stoppingToken); }
        }
    }
    private async Task RunMatch(Dictionary<string, object?> match, CancellationToken token)
    {
        var id = (string)match["id"]!;
        try
        {
            var versionA = studio.Version((string)match["versionA"]!); var versionB = studio.Version((string)match["versionB"]!);
            var stats = new int[2, 3]; double score = 0; var clips = new List<string>(); var random = new Random(Convert.ToInt32(match["seed"]));
            var y = random.Next(120, 481);
            for (var leg = 0; leg < 2; leg++)
            {
                token.ThrowIfCancellationRequested();
                using var a = new LearnedPolicy(studio.ModelPath(versionA.Id)); using var b = new LearnedPolicy(studio.ModelPath(versionB.Id));
                var arena = new Arena(); arena.Fighters[0].Y = y; arena.Fighters[1].Y = Arena.Height - y;
                var first = leg == 0 ? a : b; var second = leg == 0 ? b : a;
                var nameA = studio.FighterName(versionA.FighterId); var nameB = studio.FighterName(versionB.FighterId);
                var recorder = new ReplayRecorder(arena, (uint)Convert.ToInt32(match["seed"]), leg == 0 ? nameA : nameB, leg == 0 ? nameB : nameA, first.Hash);
                arena.Start();
                while (arena.Status == "playing")
                {
                    if (arena.Tick % 240 == 0) token.ThrowIfCancellationRequested();
                    var ai = first.Decide(arena, 0); var bi = second.Decide(arena, 1); arena.Step(ai, bi); recorder.Record(arena, ai, bi);
                }
                score += arena.Winner is null ? .5 : arena.Winner == leg ? 1 : 0;
                for (var p = 0; p < 2; p++) { var f = arena.Fighters[p == 0 ? leg : 1 - leg]; stats[p, 0] += f.DamageDealt; stats[p, 1] += f.Hits; stats[p, 2] += f.Shots; }
                var replay = recorder.Finish(arena, "completed"); ReplayRecorder.Verify(replay); await replays.Write(replay); clips.Add(replay.Summary.Id);
            }
            token.ThrowIfCancellationRequested();
            lock (db.Gate)
            {
                using var c = db.Open(); using var tx = c.BeginTransaction();
                if ((string?)Rows(c, "SELECT status FROM matches WHERE id=$0", id)[0]["status"] != "running") return;
                var a = (string)match["a"]!; var b = (string)match["b"]!;
                var ra = Convert.ToInt32(Rows(c, "SELECT elo FROM ratings WHERE userId=$0", a)[0]["elo"]);
                var rb = Convert.ToInt32(Rows(c, "SELECT elo FROM ratings WHERE userId=$0", b)[0]["elo"]);
                var ranked = (string)match["kind"]! == "ranked";
                var outcome = score > 1 ? 1d : score < 1 ? 0d : .5d;
                var delta = ranked ? (int)Math.Round(32 * (outcome - 1 / (1 + Math.Pow(10, (rb - ra) / 400d)))) : 0;
                string? winner = score > 1 ? a : score < 1 ? b : null;
                string? tieBreak = null;
                if (!ranked && winner is null) { winner = stats[0, 0] == stats[1, 0] ? (random.Next(2) == 0 ? a : b) : stats[0, 0] > stats[1, 0] ? a : b; tieBreak = stats[0, 0] == stats[1, 0] ? "Seeded draw after equal damage" : "Total damage across both legs"; }
                if (ranked)
                {
                    for (var p = 0; p < 2; p++)
                        Run(c, "UPDATE ratings SET elo=elo+$0,games=games+1,wins=wins+$1,losses=losses+$2,draws=draws+$3,damage=damage+$4,hits=hits+$5,shots=shots+$6 WHERE userId=$7",
                            p == 0 ? delta : -delta, winner == (p == 0 ? a : b) ? 1 : 0, winner is not null && winner != (p == 0 ? a : b) ? 1 : 0, winner is null ? 1 : 0, stats[p, 0], stats[p, 1], stats[p, 2], p == 0 ? a : b);
                }
                var result = JsonSerializer.Serialize(new { scoreA = score, scoreB = 2 - score, replays = clips, hashA = versionA.Sha256, hashB = versionB.Sha256,
                    ratingBeforeA = ra, ratingBeforeB = rb, deltaA = delta, deltaB = -delta, damageA = stats[0, 0], damageB = stats[1, 0], tieBreak }, ReplayRecorder.Json);
                Run(c, "UPDATE matches SET status='completed',winner=$0,result=$1 WHERE id=$2", winner, result, id);
                if (!ranked)
                {
                    var tournament = (string)match["tournamentId"]!; var round = Convert.ToInt32(match["round"]);
                    var games = Rows(c, "SELECT * FROM matches WHERE tournamentId=$0 AND round=$1", tournament, round);
                    if (games.All(g => (string)g["status"]! == "completed"))
                    {
                        if (games.Count == 1) Run(c, "UPDATE tournaments SET status='completed',championId=$0 WHERE id=$1", winner, tournament);
                        else
                        {
                            var winners = games.Select(g => Rows(c, "SELECT * FROM entrants WHERE tournamentId=$0 AND userId=$1", tournament, g["winner"])[0]).ToArray();
                            for (var i = 0; i < winners.Length; i += 2) AddMatch(c, "tournament", tournament, round + 1, winners[i], winners[i + 1]);
                        }
                    }
                }
                tx.Commit();
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            logger.LogError(e, "Match {Id} failed", id);
            lock (db.Gate) { using var c = db.Open(); using var tx = c.BeginTransaction(); Run(c, "UPDATE matches SET status='failed',error='The match could not be verified. No rating change.' WHERE id=$0", id);
                if (match["tournamentId"] is string tournament) Run(c, "UPDATE tournaments SET status='interrupted' WHERE id=$0", tournament); tx.Commit(); }
        }
    }
}
