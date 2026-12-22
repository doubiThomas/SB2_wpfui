namespace SB2;

internal sealed class DemoFeed(long start)
{
    private long lastOverview = -40, lastHit = -2000;
    private readonly uint[] counts = new uint[8];
    private uint total;
    public ArmorLog Armor { get; } = new();

    public Overview? Sample(long now)
    {
        long ms = now - start;
        if (ms - lastOverview < 40) return null;
        lastOverview = ms;
        float t = ms / 1000f;
        float turn = .52f * MathF.Sin(t * .55f), vx = .34f + .12f * MathF.Sin(t * .8f), vy = .16f * MathF.Sin(t * 1.1f);
        float[][] wheels = new float[4][];
        for (int i = 0; i < 4; i++)
        {
            float x = vx - turn * (i % 2 == 1 ? -.187f : .187f);
            float y = vy + turn * (i < 2 ? .187f : -.187f);
            float w = MathF.Sqrt(x * x + y * y) / Overview.Radius, a = MathF.Atan2(y, x);
            wheels[i] = [w, w + .28f * MathF.Sin(t * 9 + i), a, a + .035f * MathF.Sin(t * 6 + i)];
        }

        if (ms - lastHit >= 2000 || !Armor.Fresh(now + 1000))
        {
            bool hit = ms - lastHit >= 2000;
            int side = (int)(total % 4);
            bool impact = ((total + total / 4) & 1) != 0;
            if (hit)
            {
                lastHit = ms;
                total++;
                counts[side + (impact ? 4 : 0)]++;
            }
            byte[] b = new byte[45];
            b[0] = b[4] = 1;
            b[8] = 3;
            BitConverter.TryWriteBytes(b.AsSpan(9), (ushort)(400 - 10 * (total % 40)));
            BitConverter.TryWriteBytes(b.AsSpan(11), (ushort)400);
            Buffer.BlockCopy(counts, 0, b, 13, 32);
            Armor.Accept(new(6, total, (uint)ms, b), 1, now, (uint)ms);
            if (hit)
            {
                BitConverter.TryWriteBytes(b.AsSpan(8), (uint)ms);
                b[12] = (byte)(side + (impact ? 80 : 0));
                Armor.Accept(new(7, total, (uint)ms, b[..13]), 1, now, (uint)ms);
            }
        }
        return new((uint)ms, wheels, 11 + 3 * MathF.Sin(t * 2), 137, 255, 255, 0, 3, MathF.Sin(t * .55f), turn, turn, false);
    }

    public Detail Loop(long now, Overview sample, int index)
    {
        var w = sample.Wheels[index];
        float speed = w[0] - w[1], angle = w[2] - w[3];
        return new((uint)(now - start), index, 8,
            [w[0], w[1], speed, speed * 120, w[2], w[3], angle, angle * 12, angle * 12, 0, angle * 12, angle * 90],
            (short)Math.Round(speed * 150), (short)Math.Round(speed * 120));
    }
}
