namespace SB2;

internal sealed record ControlState(uint Stamp, byte Flags, byte Imu, byte Mask, int Fault, int Motion, float MaxRate)
{
    public bool Radio => (Flags & 1) != 0;
    public bool Centered => (Flags & 2) != 0;
    public bool Stopped => (Flags & 4) != 0;
    public bool Tuning => (Flags & 16) != 0;
    public bool Web => (Flags & 32) != 0;
    public bool Active => (Flags & 64) != 0;
    public bool Remote => (Flags & 128) != 0;
    public bool Standalone => (Imu & 16) != 0;
    public bool ImuReady => (Imu & 3) == 3;
    public bool Eligible => Web && Radio && Centered && Stopped;
    public bool Braking => Motion == 1;
    // 固件在准备成功后即置 Active，收到首个续行才会把 Motion 的运行标志置为 1。
    // 输出或 IMU 的上次停机标志可能保留到新的有效控制周期。
    public bool CanPrepare => Web && (Eligible || (Standalone && Stopped)) && Motion == 0
        && !Tuning && Mask == 255 && ImuReady && Fault is 0 or 4 or 5;
    public bool CanStart => !Active && CanPrepare;

    public static ControlState? Parse(Frame f, uint nonce, ControlState? previous)
    {
        if (nonce == 0 || f.Sequence != nonce || f.Argument == 0 || f.Body.Length != 4 ||
            (previous != null && unchecked((int)(f.Stamp - previous.Stamp)) < 0)) return null;
        var b = f.Body;
        return new(f.Stamp, b[0], b[1], b[2], b[3] & 31, b[3] >> 5, f.Argument / 1000f);
    }
}

internal sealed record PathLimits(float Speed, float MaxSpeed, float Distance, float MaxDistance,
    bool Timed, float Threshold, float FastYaw, float RageMax)
{
    public static PathLimits? Parse(byte[] b, uint nonce)
    {
        if (nonce == 0 || b.Length is not (21 or 25) || BitConverter.ToUInt32(b) != nonce || b[12] > 1) return null;
        float Mm(int offset) => BitConverter.ToUInt16(b, offset) / 1000f;
        var limits = new PathLimits(Mm(4), Mm(6), Mm(8), Mm(10), b[12] == 1, BitConverter.ToSingle(b, 13),
            BitConverter.ToSingle(b, 17), b.Length == 25 ? BitConverter.ToSingle(b, 21) : 0);
        return limits.Speed >= 0.1f && limits.Speed <= limits.MaxSpeed &&
            limits.Distance >= 0.1f && limits.Distance <= limits.MaxDistance &&
            float.IsFinite(limits.Threshold) && limits.Threshold > 0 &&
            float.IsFinite(limits.FastYaw) && limits.FastYaw > 0 &&
            float.IsFinite(limits.RageMax) && limits.RageMax >= 0 ? limits : null;
    }

    public bool Conflict(float speed, float rate) => speed >= Threshold && Math.Abs(rate) > FastYaw;

    public byte[] Prepare(int id, ControlState state, int axis, float rate, float speed, float distance)
    {
        if (id is < 1 or > 65535) throw new InvalidOperationException("运行号超限，请重新连接");
        if (axis is < 0 or > 5 || !state.CanStart) throw new InvalidOperationException("当前状态不允许启动");
        float max = axis == 5 ? RageMax : state.MaxRate;
        if (!float.IsFinite(rate) || Math.Abs(rate) < .001f || Math.Abs(rate) > max)
            throw new ArgumentException($"角速度绝对值应在 0.001 至 {max} rad/s 之间");
        static ushort Millimeters(float value, float max)
        {
            float mm = value * 1000;
            if (!float.IsFinite(value) || value < .1f || value > max || Math.Abs(mm - MathF.Round(mm)) > .005f)
                throw new ArgumentException("请按固件范围输入速度和距离，最多保留三位小数");
            return checked((ushort)MathF.Round(mm));
        }
        byte[] payload = new byte[14];
        BitConverter.TryWriteBytes(payload, id);
        BitConverter.TryWriteBytes(payload.AsSpan(4), rate);
        if (axis < 4)
        {
            if (Conflict(speed, rate)) throw new ArgumentException("旋转速度超出组合限速");
            BitConverter.TryWriteBytes(payload.AsSpan(8), Millimeters(speed, MaxSpeed));
            BitConverter.TryWriteBytes(payload.AsSpan(10), Millimeters(distance, MaxDistance));
        }
        payload[12] = (byte)axis;
        payload[13] = state.Standalone ? (byte)1 : (byte)0;
        return payload;
    }
}

internal sealed record Overview(uint Stamp, float[][] Wheels, float Power, byte Flags, byte Mask,
    byte Subscription, byte Fault, byte Imu, float Yaw, float Rate, float Target, bool Legacy,
    byte Loss = 0, uint? LossCount = null)
{
    public static readonly string[] Names = ["左前", "右前", "左后", "右后"];
    public static readonly int[] Ids = [1, 4, 2, 3];
    public const float Radius = .058f;
    public bool Online(int index, bool steer) => (Mask & (1 << (Ids[index] - 1 + (steer ? 4 : 0)))) != 0;
    private static readonly string[] Reasons =
    [
        "无", "运动帧中断 ≥ 1000 ms", "运动时间戳过期", "心跳超时 ≥ 3000 ms", "会话关闭", "遥控失联",
        "遥控恢复", "CH7 切档或无效", "摇杆偏离中位", "电机离线", "控制周期异常", "IMU 失联",
        "电机未就绪或输出失败", "请求队列已满", "里程停滞"
    ];
    public string LossReason => Reasons.ElementAtOrDefault(Loss) ?? "未知原因";

    public static Overview? Parse(Frame frame)
    {
        var b = frame.Body;
        if (b.Length is not (97 or 102 or 114)) return null;
        float F(int offset) => BitConverter.ToSingle(b, offset);
        if (b.Length == 114 && (!float.IsFinite(F(102)) || !float.IsFinite(F(106)) || !float.IsFinite(F(110)) ||
            F(102) <= 0 || F(106) <= 0 || Math.Abs(F(110)) > F(106))) return null;
        float[] values = new float[20];
        Buffer.BlockCopy(b, 0, values, 0, 80);
        if (!values.All(float.IsFinite) || !float.IsFinite(F(85)) || !float.IsFinite(F(89)) || !float.IsFinite(F(93)))
            return null;
        return new(frame.Stamp, [values[..4], values[4..8], values[8..12], values[12..16]],
            values[19], b[80], b[81], b[82], b[83], b[84], F(85), F(89), F(93), b.Length != 114,
            b.Length >= 102 ? b[97] : (byte)0, b.Length >= 102 ? BitConverter.ToUInt32(b, 98) : null);
    }
}

internal sealed record Detail(uint Stamp, int Wheel, byte Flags, float[] Values, short Pending, short Limited)
{
    public bool Armed => (Flags & 8) != 0;
    public static Detail? Parse(Frame frame)
    {
        var b = frame.Body;
        if (b.Length != 56 || b[0] > 3) return null;
        float[] values = new float[12];
        Buffer.BlockCopy(b, 8, values, 0, 48);
        return values.All(float.IsFinite) ? new(frame.Stamp, b[0], b[1], values,
            BitConverter.ToInt16(b, 4), BitConverter.ToInt16(b, 6)) : null;
    }
}
