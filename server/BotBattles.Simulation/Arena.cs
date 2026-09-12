namespace BotBattles.Simulation;

public readonly record struct FighterInput(float MoveX, float MoveY, float AimX, float AimY, bool Draw)
{
    public static FighterInput Idle => new(0, 0, 1, 0, false);

    public FighterInput Sanitized()
    {
        if (!float.IsFinite(MoveX) || !float.IsFinite(MoveY) || !float.IsFinite(AimX) || !float.IsFinite(AimY))
            return Idle;
        var (mx, my) = Arena.Normalize(MoveX, MoveY, false);
        var (ax, ay) = Arena.Normalize(AimX, AimY, true);
        return new(mx, my, ax, ay, Draw);
    }
}

public sealed class Fighter(int id, float x, float y)
{
    public Fighter Copy() => (Fighter)MemberwiseClone();
    public int Id { get; } = id;
    public float X { get; set; } = x;
    public float Y { get; set; } = y;
    public float Vx { get; set; }
    public float Vy { get; set; }
    public float AimX { get; set; } = id == 0 ? 1 : -1;
    public float AimY { get; set; }
    public int Health { get; set; } = 100;
    public int ChargeTicks { get; set; }
    public int RecoveryTicks { get; set; }
    public int Hits { get; set; }
    public int Shots { get; set; }
    public int DamageDealt { get; set; }
    public int LastHitTick { get; set; } = -100;
}

public sealed class Arrow(int id, int owner, float x, float y, float vx, float vy, int damage)
{
    public Arrow Copy() => (Arrow)MemberwiseClone();
    public int Id { get; } = id;
    public int Owner { get; } = owner;
    public float X { get; set; } = x;
    public float Y { get; set; } = y;
    public float Vx { get; } = vx;
    public float Vy { get; } = vy;
    public int Damage { get; } = damage;
    public int Age { get; set; }
}

public record CombatEvent(int Id, int Tick, string Kind, float X, float Y, int Owner, int Value);
public record ArenaSnapshot(string RulesVersion, int Tick, string Status, int? Winner, string? EndReason,
    int Width, int Height, int DurationTicks, Fighter[] Fighters, Arrow[] Arrows, CombatEvent[] Events);

/// <summary>
/// Headless, fixed-step combat. No rendering, IO, wall clock, or neural-network dependency.
/// Reproducible for identical inputs on the supported runtime; cross-platform bit-exactness is not promised.
/// </summary>
public sealed class Arena
{
    public const string RulesVersion = "bow-arena-v1";
    public const int Width = 1000;
    public const int Height = 600;
    public const int TickRate = 60;
    public const int DurationTicks = TickRate * 120;
    public const float Wall = 24;
    public const float HalfBody = 14;
    public const float MoveSpeed = 235;
    public const int MaxChargeTicks = 60;
    public const int MinChargeTicks = 6;
    public const int RecoveryTicks = 24;
    public const float Dt = 1f / TickRate;

    public Fighter[] Fighters { get; } = [new(0, 210, 300), new(1, 790, 300)];
    public List<Arrow> Arrows { get; } = [];
    public List<CombatEvent> Events { get; } = [];
    public int Tick { get; private set; }
    public string Status { get; private set; } = "ready";
    public int? Winner { get; private set; }
    public string? EndReason { get; private set; }
    private int nextArrow;
    private int nextEvent;

    public void Start() { if (Status == "ready") Status = "playing"; }
    public void Pause()
    {
        if (Status != "playing") return;
        Status = "paused";
        foreach (var fighter in Fighters) { fighter.ChargeTicks = 0; fighter.Vx = fighter.Vy = 0; }
    }
    public void Resume() { if (Status == "paused") Status = "playing"; }

    public void Step(FighterInput first, FighterInput second)
    {
        if (Status != "playing") return;
        Tick++;
        // Both actions are supplied before either is applied.
        Apply(Fighters[0], first.Sanitized());
        Apply(Fighters[1], second.Sanitized());
        SeparateBodies();
        AdvanceArrows();
        Events.RemoveAll(e => Tick - e.Tick > 45);
        if (Fighters.Any(f => f.Health <= 0))
        {
            Status = "ended";
            Winner = Fighters[0].Health == Fighters[1].Health ? null : Fighters[0].Health > 0 ? 0 : 1;
            EndReason = "knockout";
        }
        else if (Tick >= DurationTicks)
        {
            Status = "ended";
            Winner = Fighters[0].Health == Fighters[1].Health ? null : Fighters[0].Health > Fighters[1].Health ? 0 : 1;
            EndReason = "time";
        }
    }

    private void Apply(Fighter f, FighterInput input)
    {
        f.AimX = input.AimX;
        f.AimY = input.AimY;
        var speed = MoveSpeed * (input.Draw && f.RecoveryTicks == 0 ? .65f : 1f);
        var oldX = f.X;
        var oldY = f.Y;
        f.X = Math.Clamp(f.X + input.MoveX * speed * Dt, Wall + HalfBody, Width - Wall - HalfBody);
        f.Y = Math.Clamp(f.Y + input.MoveY * speed * Dt, Wall + HalfBody, Height - Wall - HalfBody);
        f.Vx = (f.X - oldX) / Dt;
        f.Vy = (f.Y - oldY) / Dt;
        if (f.RecoveryTicks > 0) { f.RecoveryTicks--; return; }
        if (input.Draw) { f.ChargeTicks = Math.Min(MaxChargeTicks, f.ChargeTicks + 1); return; }
        if (f.ChargeTicks >= MinChargeTicks)
        {
            var power = (float)f.ChargeTicks / MaxChargeTicks;
            var speedArrow = 460 + 340 * power;
            var damage = (int)MathF.Round(18 + 22 * power);
            // Spawn at the body centre so close-range arrows cannot skip an adjacent opponent.
            Arrows.Add(new(++nextArrow, f.Id, f.X, f.Y, f.AimX * speedArrow, f.AimY * speedArrow, damage));
            f.RecoveryTicks = RecoveryTicks;
            f.Shots++;
            Events.Add(new(++nextEvent, Tick, "shot", f.X, f.Y, f.Id, damage));
        }
        f.ChargeTicks = 0;
    }

    private void SeparateBodies()
    {
        var a = Fighters[0];
        var b = Fighters[1];
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var overlapX = HalfBody * 2 - MathF.Abs(dx);
        var overlapY = HalfBody * 2 - MathF.Abs(dy);
        if (overlapX <= 0 || overlapY <= 0) return;
        if (overlapX < overlapY)
        {
            var correction = (dx >= 0 ? 1 : -1) * overlapX / 2;
            a.X -= correction;
            b.X += correction;
        }
        else
        {
            var correction = (dy >= 0 ? 1 : -1) * overlapY / 2;
            a.Y -= correction;
            b.Y += correction;
        }
        foreach (var f in Fighters)
        {
            f.X = Math.Clamp(f.X, Wall + HalfBody, Width - Wall - HalfBody);
            f.Y = Math.Clamp(f.Y, Wall + HalfBody, Height - Wall - HalfBody);
        }
    }

    private void AdvanceArrows()
    {
        // Evaluate every arrow even after a lethal hit, allowing simultaneous knockouts.
        for (var i = Arrows.Count - 1; i >= 0; i--)
        {
            var arrow = Arrows[i];
            var nx = arrow.X + arrow.Vx * Dt;
            var ny = arrow.Y + arrow.Vy * Dt;
            var target = Fighters[1 - arrow.Owner];
            if (SegmentHitsBox(arrow.X, arrow.Y, nx, ny, target.X, target.Y, HalfBody + 2, out var t))
            {
                var damage = Math.Min(target.Health, arrow.Damage);
                target.Health = Math.Max(0, target.Health - arrow.Damage);
                target.LastHitTick = Tick;
                Fighters[arrow.Owner].Hits++;
                Fighters[arrow.Owner].DamageDealt += damage;
                Events.Add(new(++nextEvent, Tick, "hit", arrow.X + (nx - arrow.X) * t, arrow.Y + (ny - arrow.Y) * t, arrow.Owner, damage));
                Arrows.RemoveAt(i);
                continue;
            }
            arrow.X = nx;
            arrow.Y = ny;
            arrow.Age++;
            if (nx <= Wall || nx >= Width - Wall || ny <= Wall || ny >= Height - Wall || arrow.Age >= 180)
            {
                Events.Add(new(++nextEvent, Tick, "wall", Math.Clamp(nx, Wall, Width - Wall), Math.Clamp(ny, Wall, Height - Wall), arrow.Owner, 0));
                Arrows.RemoveAt(i);
            }
        }
    }

    public ArenaSnapshot Snapshot() => new(RulesVersion, Tick, Status, Winner, EndReason, Width, Height,
        DurationTicks, Fighters.Select(f => f.Copy()).ToArray(), Arrows.Select(a => a.Copy()).ToArray(), Events.ToArray());

    public static Arena FromInitial(ArenaSnapshot snapshot)
    {
        if (snapshot.RulesVersion != RulesVersion || snapshot.Tick != 0 || snapshot.Fighters.Length != 2 || snapshot.Arrows.Length != 0)
            throw new ArgumentException("Unsupported initial state");
        var arena = new Arena();
        for (var i = 0; i < 2; i++) arena.Fighters[i] = snapshot.Fighters[i].Copy();
        arena.Start();
        return arena;
    }

    public static (float X, float Y) Normalize(float x, float y, bool always)
    {
        var length = MathF.Sqrt(x * x + y * y);
        if (!float.IsFinite(length) || length < .0001f) return always ? (1, 0) : (0, 0);
        return length > 1 || always ? (x / length, y / length) : (x, y);
    }

    public static bool SegmentHitsBox(float x0, float y0, float x1, float y1, float cx, float cy, float half, out float time)
    {
        float enter = 0, leave = 1;
        var hit = Slab(x0, x1 - x0, cx - half, cx + half, ref enter, ref leave)
            && Slab(y0, y1 - y0, cy - half, cy + half, ref enter, ref leave);
        time = enter;
        return hit;
    }

    private static bool Slab(float origin, float delta, float min, float max, ref float enter, ref float leave)
    {
        if (MathF.Abs(delta) < .000001f) return origin >= min && origin <= max;
        var a = (min - origin) / delta;
        var b = (max - origin) / delta;
        if (a > b) (a, b) = (b, a);
        enter = Math.Max(enter, a);
        leave = Math.Min(leave, b);
        return enter <= leave;
    }
}
