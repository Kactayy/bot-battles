using System.Security.Cryptography;
using System.Text.Json;
using BotBattles.Simulation;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace BotBattles.Inference;
public sealed class LearnedPolicy : IDisposable
{
    private readonly InferenceSession session;
    private FighterInput held = FighterInput.Idle;
    public string Hash { get; }
    public LearnedPolicy(string directory)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "manifest.json")));
        var root = manifest.RootElement;
        if (root.GetProperty("contractVersion").GetString() != PolicyContract.Version
            || root.GetProperty("rulesVersion").GetString() != Arena.RulesVersion
            || root.GetProperty("observationSize").GetInt32() != PolicyContract.ObservationSize
            || root.GetProperty("decisionTicks").GetInt32() != PolicyContract.DecisionTicks
            || !root.GetProperty("actionSizes").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual(PolicyContract.ActionSizes))
            throw new InvalidDataException("Model contract does not match the game");
        var path = Path.Combine(directory, "policy.onnx");
        Hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        if (Hash != root.GetProperty("sha256").GetString()) throw new InvalidDataException("Model hash mismatch");
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        session = new InferenceSession(path, options);
    }
    public float[] Logits(float[] observations)
    {
        if (observations.Length != PolicyContract.ObservationSize) throw new ArgumentException("Observation size mismatch");
        var tensor = new DenseTensor<float>(observations, [1, observations.Length]);
        using var outputs = session.Run([NamedOnnxValue.CreateFromTensor("observations", tensor)]);
        var result = outputs.First().AsEnumerable<float>().ToArray();
        if (result.Length != PolicyContract.ActionSizes.Sum() || result.Any(v => !float.IsFinite(v)))
            throw new InvalidDataException("Invalid model output");
        return result;
    }
    public static int[] Select(float[] logits)
    {
        var offset = 0;
        return PolicyContract.ActionSizes.Select(size =>
        {
            var best = 0;
            for (var i = 1; i < size; i++) if (logits[offset + i] > logits[offset + best]) best = i;
            offset += size; return best;
        }).ToArray();
    }
    public FighterInput Decide(Arena arena, int id)
    {
        if (arena.Tick % PolicyContract.DecisionTicks == 0)
            held = PolicyContract.Decode(arena, id, Select(Logits(PolicyContract.Observe(arena, id))));
        return held;
    }
    public void Dispose() => session.Dispose();
}
