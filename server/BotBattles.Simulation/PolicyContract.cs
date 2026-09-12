namespace BotBattles.Simulation;

/// <summary>Public observation/action boundary, shared by training and deployed inference.</summary>
public static class PolicyContract
{
    public const string Version = "bow-policy-v1";
    public const int ObservationSize = 48;
    public const int DecisionTicks = 4;
    public static readonly int[] ActionSizes = [9, 25, 2];
    public static readonly (float X, float Y)[] Moves = [(0,0), (1,0), (1,1), (0,1), (-1,1), (-1,0), (-1,-1), (0,-1), (1,-1)];

    public static float[] Observe(Arena arena, int id)
    {
        var me = arena.Fighters[id]; var other = arena.Fighters[1 - id];
        var sign = id == 0 ? 1f : -1f;
        var x = id == 0 ? me.X : Arena.Width - me.X;
        var y = id == 0 ? me.Y : Arena.Height - me.Y;
        var dx = (other.X - me.X) * sign; var dy = (other.Y - me.Y) * sign;
        var obs = new float[ObservationSize];
        float[] body = [x / 1000, y / 600, me.Vx * sign / 235, me.Vy * sign / 235,
            me.Health / 100f, me.ChargeTicks / 60f, me.RecoveryTicks / 24f, me.AimX * sign, me.AimY * sign,
            dx / 1000, dy / 600, other.Vx * sign / 235, other.Vy * sign / 235,
            other.Health / 100f, other.ChargeTicks / 60f, other.RecoveryTicks / 24f,
            other.AimX * sign, other.AimY * sign, MathF.Sqrt(dx * dx + dy * dy) / 1000,
            1f - arena.Tick / (float)Arena.DurationTicks,
            (x - Arena.Wall) / 1000, (1000 - Arena.Wall - x) / 1000,
            (y - Arena.Wall) / 600, (600 - Arena.Wall - y) / 600];
        body.CopyTo(obs, 0);
        var arrows = arena.Arrows.OrderBy(a => (a.X - me.X) * (a.X - me.X) + (a.Y - me.Y) * (a.Y - me.Y)).ThenBy(a => a.Id).Take(4);
        var offset = 24;
        foreach (var a in arrows)
        {
            obs[offset++] = (a.X - me.X) * sign / 1000;
            obs[offset++] = (a.Y - me.Y) * sign / 600;
            obs[offset++] = a.Vx * sign / 800;
            obs[offset++] = a.Vy * sign / 800;
            obs[offset++] = a.Owner == id ? 0 : 1;
            obs[offset++] = 1;
        }
        return obs;
    }

    public static FighterInput Decode(Arena arena, int id, int[] action)
    {
        if (action.Length != 3 || action.Where((a, i) => a < 0 || a >= ActionSizes[i]).Any())
            throw new ArgumentException("Action must be [movement 0..8, aim offset 0..24, draw 0..1]");
        var me = arena.Fighters[id]; var other = arena.Fighters[1 - id];
        var angle = MathF.Atan2(other.Y - me.Y, other.X - me.X) + (action[1] - 12) * .05f;
        var sign = id == 0 ? 1 : -1;
        var (mx, my) = Moves[action[0]];
        return new(mx * sign, my * sign, MathF.Cos(angle), MathF.Sin(angle), action[2] == 1);
    }

    // Used only to generate labelled demonstrations. Deployed learned policies do not call this.
    public static int[] Teacher(Arena arena, int id)
    {
        var me = arena.Fighters[id]; var other = arena.Fighters[1 - id];
        var dx = other.X - me.X; var dy = other.Y - me.Y;
        var distance = MathF.Sqrt(dx * dx + dy * dy);
        var (tx, ty) = Arena.Normalize(dx, dy, true);
        var strafe = MathF.Sin(arena.Tick / 110f) >= 0 ? 1 : -1;
        var approach = distance > 320 ? .9f : distance < 200 ? -.8f : 0;
        var mx = tx * approach - ty * strafe;
        var my = ty * approach + tx * strafe;
        if (me.X < 95) mx += 2; if (me.X > 905) mx -= 2;
        if (me.Y < 95) my += 2; if (me.Y > 505) my -= 2;
        var sign = id == 0 ? 1 : -1;
        var moveAngle = MathF.Atan2(my * sign, mx * sign);
        var move = 1 + ((int)MathF.Round(moveAngle / (MathF.PI / 4)) + 8) % 8;
        // Predict for a typical nearly full-draw arrow, then discretize to the public action space.
        var flight = distance / 740f;
        var aim = MathF.Atan2(dy + other.Vy * flight, dx + other.Vx * flight);
        var offset = MathF.IEEERemainder(aim - MathF.Atan2(dy, dx), MathF.PI * 2);
        return [move, Math.Clamp(12 + (int)MathF.Round(offset / .05f), 0, 24), me.ChargeTicks < 52 ? 1 : 0];
    }
}
