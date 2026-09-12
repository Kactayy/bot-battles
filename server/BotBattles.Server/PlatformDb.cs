using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Security.Cryptography;
using BotBattles.Simulation;

/// <summary>Single-host SQLite storage. WAL plus transactions protect queue claims and rating settlement.</summary>
public sealed class PlatformDb
{
    public readonly object Gate = new();
    private readonly string connectionString;
    public PlatformDb(IWebHostEnvironment env)
    {
        var directory = Path.GetFullPath(Path.Combine(env.ContentRootPath, "../../data")); Directory.CreateDirectory(directory);
        var databasePath = Environment.GetEnvironmentVariable("BB_DATABASE_PATH") ?? Path.Combine(directory, "platform.db");
        connectionString = new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(databasePath), ForeignKeys = true }.ToString();
        using var c = Open();
        Run(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS schema_version(version INTEGER PRIMARY KEY);
            INSERT OR IGNORE INTO schema_version VALUES(1);
            CREATE TABLE IF NOT EXISTS documents(key TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS users(id TEXT PRIMARY KEY, username TEXT NOT NULL UNIQUE COLLATE NOCASE, password TEXT NOT NULL, created TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS sessions(hash TEXT PRIMARY KEY, userId TEXT NOT NULL REFERENCES users(id), expires TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS ownership(fighterId TEXT PRIMARY KEY, userId TEXT NOT NULL REFERENCES users(id), name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS replay_owners(replayId TEXT PRIMARY KEY, userId TEXT NOT NULL REFERENCES users(id));
            CREATE TABLE IF NOT EXISTS ratings(userId TEXT PRIMARY KEY REFERENCES users(id), elo INTEGER NOT NULL DEFAULT 1000,
                games INTEGER NOT NULL DEFAULT 0, wins INTEGER NOT NULL DEFAULT 0, losses INTEGER NOT NULL DEFAULT 0, draws INTEGER NOT NULL DEFAULT 0,
                damage INTEGER NOT NULL DEFAULT 0, hits INTEGER NOT NULL DEFAULT 0, shots INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS queue(userId TEXT PRIMARY KEY REFERENCES users(id), fighterId TEXT NOT NULL, versionId TEXT NOT NULL, joined TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS tournaments(id TEXT PRIMARY KEY, ownerId TEXT NOT NULL REFERENCES users(id), name TEXT NOT NULL, capacity INTEGER NOT NULL,
                status TEXT NOT NULL, created TEXT NOT NULL, championId TEXT);
            CREATE TABLE IF NOT EXISTS entrants(tournamentId TEXT NOT NULL REFERENCES tournaments(id), userId TEXT NOT NULL REFERENCES users(id),
                fighterId TEXT NOT NULL, versionId TEXT NOT NULL, PRIMARY KEY(tournamentId,userId));
            CREATE TABLE IF NOT EXISTS matches(id TEXT PRIMARY KEY, kind TEXT NOT NULL, tournamentId TEXT REFERENCES tournaments(id), round INTEGER NOT NULL,
                a TEXT NOT NULL REFERENCES users(id), b TEXT NOT NULL REFERENCES users(id), fighterA TEXT NOT NULL, fighterB TEXT NOT NULL,
                versionA TEXT NOT NULL, versionB TEXT NOT NULL, status TEXT NOT NULL, seed INTEGER NOT NULL, created TEXT NOT NULL,
                winner TEXT, result TEXT, error TEXT);
            CREATE INDEX IF NOT EXISTS matches_status ON matches(status,created);
            CREATE INDEX IF NOT EXISTS matches_tournament ON matches(tournamentId,round);
            """);
    }
    public SqliteConnection Open() { var c = new SqliteConnection(connectionString); c.Open(); return c; }
    public static SqliteCommand Command(SqliteConnection c, string sql, params object?[] values)
    {
        var cmd = c.CreateCommand(); cmd.CommandText = sql;
        for (var i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue("$" + i, values[i] ?? DBNull.Value);
        return cmd;
    }
    public static int Run(SqliteConnection c, string sql, params object?[] values) { using var cmd = Command(c, sql, values); return cmd.ExecuteNonQuery(); }
    public static List<Dictionary<string, object?>> Rows(SqliteConnection c, string sql, params object?[] values)
    {
        using var cmd = Command(c, sql, values); using var reader = cmd.ExecuteReader(); var rows = new List<Dictionary<string, object?>>();
        while (reader.Read()) { var row = new Dictionary<string, object?>(); for (var i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i); rows.Add(row); }
        return rows;
    }
    public T? ReadDocument<T>(string key) { lock (Gate) { using var c = Open(); var row = Rows(c, "SELECT json FROM documents WHERE key=$0", key).FirstOrDefault(); return row is null ? default : JsonSerializer.Deserialize<T>((string)row["json"]!, ReplayRecorder.Json); } }
    public void WriteDocument<T>(string key, T value) { lock (Gate) { using var c = Open(); Run(c, "INSERT INTO documents VALUES($0,$1) ON CONFLICT(key) DO UPDATE SET json=excluded.json", key, JsonSerializer.Serialize(value, ReplayRecorder.Json)); } }
    public static string Id() => Guid.NewGuid().ToString("N");
    public static string Now() => DateTimeOffset.UtcNow.ToString("O");
    public string? User(HttpContext context)
    {
        var token = context.Request.Cookies["bb-session"]; if (token is null || token.Length > 100) return null;
        lock (Gate) { using var c = Open(); return Rows(c, "SELECT userId FROM sessions WHERE hash=$0 AND expires>$1", Hash(token), Now()).FirstOrDefault()?["userId"] as string; }
    }
    public string RequireUser(HttpContext context) => User(context) ?? throw new UnauthorizedAccessException("Sign in to continue.");
    public void Own(string user, string fighter)
    {
        lock (Gate) { using var c = Open(); if (Rows(c, "SELECT 1 FROM ownership WHERE fighterId=$0 AND userId=$1", fighter, user).Count == 0) throw new UnauthorizedAccessException("This fighter belongs to another player."); }
    }
    public HashSet<string> Fighters(string user) { lock (Gate) { using var c = Open(); return Rows(c, "SELECT fighterId FROM ownership WHERE userId=$0", user).Select(r => (string)r["fighterId"]!).ToHashSet(); } }
    public void Assign(string user, StudioFighter fighter) { lock (Gate) { using var c = Open(); Run(c, "INSERT OR IGNORE INTO ownership VALUES($0,$1,$2)", fighter.Id, user, fighter.Name); } }
    public void ReplayOwner(string user, string replay) { lock (Gate) { using var c = Open(); Run(c, "INSERT OR IGNORE INTO replay_owners VALUES($0,$1)", replay, user); } }
    public bool CanUseReplay(string user, string replay) { lock (Gate) { using var c = Open(); return Rows(c, "SELECT 1 FROM replay_owners WHERE replayId=$0 AND userId=$1", replay, user).Count > 0; } }
    public object? Profile(string? user) { if (user is null) return null; lock (Gate) { using var c = Open(); return Rows(c, "SELECT u.id,u.username,u.created,r.elo,r.games,r.wins,r.losses,r.draws,r.damage,r.hits,r.shots FROM users u JOIN ratings r ON r.userId=u.id WHERE u.id=$0", user).FirstOrDefault(); } }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
    public object Authenticate(HttpContext context, string username, string password, bool register, TrainingStudio studio)
    {
        username = username?.Trim() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(username, "^[a-zA-Z0-9_]{3,24}$") || password is null || password.Length is < 10 or > 128)
            throw new ArgumentException("Use a 3–24 character username (letters, numbers, underscores) and a 10–128 character password.");
        string user;
        // All studio work stays outside the database gate: studio persistence takes its own lock first.
        lock (Gate)
        {
            using var c = Open(); var found = Rows(c, "SELECT * FROM users WHERE username=$0", username).FirstOrDefault();
            if (register)
            {
                if (found is not null) throw new ArgumentException("That username is already taken.");
                user = Id(); var salt = RandomNumberGenerator.GetBytes(16); var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600000, HashAlgorithmName.SHA256, 32);
                using var tx = c.BeginTransaction();
                Run(c, "INSERT INTO users VALUES($0,$1,$2,$3)", user, username, Convert.ToBase64String(salt) + ":" + Convert.ToBase64String(key), Now());
                Run(c, "INSERT INTO ratings(userId) VALUES($0)", user); tx.Commit();
            }
            else
            {
                var stored = found?["password"] as string;
                var parts = stored?.Split(':'); var salt = parts is null ? new byte[16] : Convert.FromBase64String(parts[0]);
                var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600000, HashAlgorithmName.SHA256, 32);
                if (parts is null || !CryptographicOperations.FixedTimeEquals(key, Convert.FromBase64String(parts[1]))) throw new ArgumentException("Username or password is incorrect.");
                user = (string)found!["id"]!;
            }
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Run(c, "DELETE FROM sessions WHERE expires<=$0", Now());
            Run(c, "INSERT INTO sessions VALUES($0,$1,$2)", Hash(token), user, DateTimeOffset.UtcNow.AddDays(14).ToString("O"));
            context.Response.Cookies.Append("bb-session", token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps, MaxAge = TimeSpan.FromDays(14), Path = "/" });
        }
        if (Fighters(user).Count == 0) Assign(user, studio.Create(username + "'s AI"));
        return Profile(user)!;
    }
    public void Logout(HttpContext context) { var token = context.Request.Cookies["bb-session"]; if (token is not null) { lock (Gate) { using var c = Open(); Run(c, "DELETE FROM sessions WHERE hash=$0", Hash(token)); } } context.Response.Cookies.Delete("bb-session", new CookieOptions { Path = "/" }); }
}
