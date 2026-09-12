namespace BotBattles.Simulation;

/// <summary>A deliberately imperfect scripted opponent, not a trained AI.</summary>
public sealed class SparringBot(uint seed = 42)
{
    private uint random = seed == 0 ? 42 : seed;
    private FighterInput previous = FighterInput.Idle;
    private float strafe = 1;
    private int nextTurn = 90;
    private int nextShot = 35;
    private int drawUntil;
    private float aimError;

    public FighterInput Decide(Arena arena)
    {
        var self = arena.Fighters[1];
        var enemy = arena.Fighters[0];
        if (arena.Tick >= nextTurn)
        {
            strafe *= -1;
            nextTurn = arena.Tick + 75 + (int)(Next() * 100);
        }
        if (arena.Tick >= nextShot && self.RecoveryTicks == 0 && drawUntil == 0)
        {
            drawUntil = arena.Tick + 38 + (int)(Next() * 22);
            aimError = (Next() - .5f) * .20f;
        }
        var draw = drawUntil > arena.Tick;
        if (drawUntil > 0 && !draw)
        {
            drawUntil = 0;
            nextShot = arena.Tick + 45 + (int)(Next() * 35);
        }
        // Aim and movement react at 10 Hz. Draw/release timing is handled every tick.
        if (arena.Tick % 6 != 0) return previous with { Draw = draw };
        var dx = enemy.X - self.X;
        var dy = enemy.Y - self.Y;
        var distance = MathF.Sqrt(dx * dx + dy * dy);
        var (towardX, towardY) = Arena.Normalize(dx, dy, true);
        var close = distance > 410 ? .6f : distance < 230 ? -.85f : 0;
        var mx = towardX * close - towardY * strafe * .7f;
        var my = towardY * close + towardX * strafe * .7f;
        if (self.X < 100) mx += 1;
        if (self.X > Arena.Width - 100) mx -= 1;
        if (self.Y < 100) my += 1;
        if (self.Y > Arena.Height - 100) my -= 1;
        var lead = distance / 760 * .55f;
        var angle = MathF.Atan2(dy + enemy.Vy * lead, dx + enemy.Vx * lead) + aimError;
        previous = new(mx, my, MathF.Cos(angle), MathF.Sin(angle), draw);
        return previous;
    }

    private float Next()
    {
        random ^= random << 13;
        random ^= random >> 17;
        random ^= random << 5;
        return (random & 0xFFFFFF) / 16777216f;
    }
}
