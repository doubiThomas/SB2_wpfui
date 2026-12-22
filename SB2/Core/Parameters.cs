using System.IO;

namespace SB2;

internal sealed class Parameters
{
    public static readonly (string Name, float Min, float Max)[] Motion =
    [
        ("平移加速度 · m/s²", .1f, 5), ("平移减速度 · m/s²", .1f, 10),
        ("舵向目标最大角速度 · rad/s", .1f, 18), ("舵向目标最大角加速度 · rad/s²", 1, 180),
        ("cos³ 补偿死区 · rad", 0, .2f), ("微分滤波历史权重", 0, 1), ("行走功率预算 · W", 1, 50)
    ];
    private readonly float[] applied;
    public float[] Draft { get; }
    public uint Revision { get; }
    public bool Changed => !Draft.SequenceEqual(applied);

    public Parameters(Reply reply)
    {
        if (reply.Body.Length != 268) throw new InvalidDataException("参数回读长度不匹配");
        Revision = reply.Revision;
        applied = new float[67];
        Buffer.BlockCopy(reply.Body, 0, applied, 0, 268);
        if (!applied.All(float.IsFinite)) throw new InvalidDataException("读回参数含无效值");
        Draft = (float[])applied.Clone();
    }

    public static (string Name, float Min, float Max) Field(int index, bool legacy)
    {
        if (index >= 60) return Motion[index - 60];
        int loop = index % 15 / 5;
        string unit = loop == 1 ? "rad/s" : "raw";
        float limit = loop switch
        {
            0 => legacy ? 3276.8f : 16384,
            1 => (float)((15 + 320 * 2 * Math.PI / 60) / 2),
            _ => 9000
        };
        return (index % 5) switch
        {
            0 => ("Kp", 0, 20000), 1 => ("Ki", 0, 30000), 2 => ("Kd", 0, 100),
            3 => ($"积分限幅 · {unit}", 0, loop == 0 ? 3276.8f : limit),
            _ => ($"输出限幅 · {unit}", .000001f, limit)
        };
    }

    public void CopyWheel(int source)
    {
        for (int i = 0; i < 4; ++i) Array.Copy(Draft, source * 15, Draft, i * 15, 15);
    }

    public string? Error(bool legacy)
    {
        for (int i = 0; i < Draft.Length; i++)
        {
            var field = Field(i, legacy);
            if (!float.IsFinite(Draft[i]) || Draft[i] < field.Min || Draft[i] > field.Max)
                return $"参数 {i} · {field.Name} 应在 {field.Min} 至 {field.Max} 之间";
            if (i < 60 && i % 5 == 3 && Draft[i-2] > 0 && Draft[i] <= 0)
                return $"参数 {i} · Ki 大于零时，积分限幅也须大于零";
        }
        return null;
    }

    public byte[] Serialize(bool legacy)
    {
        if (Error(legacy) is { } message) throw new ArgumentException(message);
        byte[] buffer = new byte[272];
        BitConverter.TryWriteBytes(buffer, Revision);
        Buffer.BlockCopy(Draft, 0, buffer, 4, 268);
        return buffer;
    }
}
