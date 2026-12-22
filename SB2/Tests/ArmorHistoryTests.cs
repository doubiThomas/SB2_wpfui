using System.IO;

namespace SB2;

internal static class ArmorHistoryTests
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("受击记录 · " + message);
    }

    private static void Status(ArmorLog log, uint total, uint boot = 42, uint rightImpacts = 0)
    {
        byte[] body = new byte[45];
        body[0] = 7;
        BitConverter.TryWriteBytes(body.AsSpan(4), boot);
        body[8] = 3;
        BitConverter.TryWriteBytes(body.AsSpan(9), (ushort)180);
        BitConverter.TryWriteBytes(body.AsSpan(11), (ushort)200);
        BitConverter.TryWriteBytes(body.AsSpan(13), total - rightImpacts);
        BitConverter.TryWriteBytes(body.AsSpan(41), rightImpacts);
        log.Accept(new Frame(6, total, 2000, body), 7, 0, 2000);
    }

    private static void Batch(ArmorLog log, uint first, params byte[] codes)
    {
        byte[] body = new byte[8 + 5 * codes.Length];
        body[0] = 7;
        BitConverter.TryWriteBytes(body.AsSpan(4), log.Boot);
        for (int i = 0; i < codes.Length; i++)
        {
            BitConverter.TryWriteBytes(body.AsSpan(8 + 5 * i), 1999u);
            body[12 + 5 * i] = codes[i];
        }
        log.Accept(new Frame(7, first, 2000, body), 7, 1, 2000);
    }

    public static void Run()
    {
        ClearAndReplay();
        NotesAndCsv();
        MissingAndReordered();
        PersistCutoff();
    }

    private static void ClearAndReplay()
    {
        var log = new ArmorLog();
        log.Connect(42);
        Status(log, 600);
        Batch(log, 600, 0);
        Check(log.ClearHistory() && log.Cleared == 600 && log.Records.Count == 0, "清空明细");
        Check(log.Hp == 180 && log.MaxHp == 200 && log.Counts()!.All(n => n == 0), "清空四面统计但保留血量");
        Check(log.Pending == 0 && log.Lost == 0 && log.Query(500) == null, "不再查询已清空的缺口");

        log.Connect(56);
        Status(log, 603);
        Check(log.Counts()![0] == 3, "同次上电重连后扣除旧基数");
        int hits = 0;
        log.Hit += (_, _, _) => hits++;
        Batch(log, 599, 0, 0, 1);
        Check(log.Records.Keys.SequenceEqual([601u]) && hits == 1, "跨清空边界只接收新事件并触发一次特效");
        Check(log.Pending == 2 && log.Lost == 0 && BitConverter.ToUInt32(log.Query(300)!, 4) == 602,
            "从清空后首个缺口继续补传");
        Status(log, 1200);
        Check(log.Pending == 512 && log.Lost == 87, "已覆盖数量排除清空部分及仍保留的明细");

        log.Connect(57);
        Status(log, 1, 57);
        Batch(log, 1, 0);
        Check(log.Cleared == 0 && log.Records.Keys.SequenceEqual([1u]) && log.Counts()![0] == 1,
            "主控重启后恢复原始序号和计数");
    }

    private static void NotesAndCsv()
    {
        var log = new ArmorLog();
        Status(log, 12);
        log.Note = "靶位 A";
        Batch(log, 11, 0, 0x51);
        log.Records[11].Note = "弹丸,\"左侧\"";
        log.Note = "靶位 B";
        Batch(log, 11, 0, 0x51);
        Batch(log, 1, 0, 1, 2, 3, 0, 1, 2);
        Batch(log, 8, 0, 1, 2);
        Check(log.Records[1].Note == "靶位 B" && log.Records[12].Note == "靶位 A", "首次接收和补传时复制当时的备注");
        log.Records[2].Note = "上行\r\n下行";
        string[] formulas = ["=1+2", " +1", "\t@SUM(1)", "-3"];
        for (int i = 0; i < formulas.Length; i++) log.Records[(uint)i + 3].Note = formulas[i];

        string[] rows = log.Csv().ToArray();
        Check(rows.Length == 13 && rows[0] == "序号,上电时间,上电毫秒,方向,方向码,类型,备注", "导出全部分页及备注列");
        Check(rows[1] == "1,00:00:01.999,1999,前,0,弹丸攻击,靶位 B" &&
              rows[12] == "12,00:00:01.999,1999,左,1,撞击,靶位 A", "乱序接收后按事件号导出");
        Check(rows[11].EndsWith(",\"弹丸,\"\"左侧\"\"\"", StringComparison.Ordinal) &&
              rows[2].EndsWith(",\"上行\r\n下行\"", StringComparison.Ordinal), "重复补传保留手改备注并转义 CSV");
        for (int i = 0; i < formulas.Length; i++)
            Check(rows[i + 3].EndsWith(",'" + formulas[i], StringComparison.Ordinal), "备注防止公式执行");
        log.ClearHistory();
        Check(log.Csv().Count() == 1 && log.Note == "靶位 B", "清空逐条备注后保留新记录模板");
    }

    private static void MissingAndReordered()
    {
        var log = new ArmorLog();
        Status(log, 7);
        Batch(log, 9, 0); // 明细 8 丢失，清空时无法推断完整基数。
        log.ClearHistory();
        Status(log, 12, rightImpacts: 1);
        Check(log.Counts()!.All(n => n == 0), "缺包时不能按累计快照估算本轮统计");
        Batch(log, 11, 0x53);
        Check(log.RecordNumber(log.Records[11]) == 2 && log.Csv().Last().StartsWith("2,"),
            "补传前的序号保留缺口");
        Batch(log, 9, 0, 0, 0x53);
        Check(log.Counts() is [1, 0, 0, 0, 0, 0, 0, 1] && log.Pending == 1,
            "降级后只统计清空之后收到的明细，旧记录和重复记录不计入");
        Check(log.Records.Keys.SequenceEqual([10u, 11u]) && log.Csv().Skip(1).SequenceEqual([
            "1,00:00:01.999,1999,前,0,弹丸攻击,", "2,00:00:01.999,1999,右,3,撞击,"]),
            "乱序补传后保留板端去重键，CSV 按本轮序号升序导出");
        log.ClearHistory();
        Status(log, 14, rightImpacts: 2);
        Check(log.Counts() is [1, 0, 0, 0, 0, 0, 0, 1], "完整快照到达后再次清空可恢复基数统计");
        Batch(log, 15, 0x53);
        log.ClearHistory();
        Status(log, 16, rightImpacts: 3);
        Check(log.Counts() is [1, 0, 0, 0, 0, 0, 0, 0], "连续清空按主控累计值和未上报的明细计算基数");
    }

    private static void PersistCutoff()
    {
        var dir = Directory.CreateTempSubdirectory("sb2-armor-");
        string path = Path.Combine(dir.FullName, "cutoff.json");
        try
        {
            var original = new ArmorLog(path);
            Status(original, 599, rightImpacts: 1);
            Batch(original, 600, 0);
            Check(original.Counts() is [599, 0, 0, 0, 0, 0, 0, 1], "实时明细先于快照");
            Check(original.ClearHistory() && File.Exists(path) && original.Counts()!.All(n => n == 0),
                "清空时将未进入快照的实时增量计入基数");
            Batch(original, 600, 0, 0x53);
            Check(original.Counts() is [0, 0, 0, 0, 0, 0, 0, 1], "快照追上清空位置前只统计新明细");
            Status(original, 601, rightImpacts: 2);
            Check(original.Counts() is [0, 0, 0, 0, 0, 0, 0, 1], "快照追上后不重复统计");

            var reopened = new ArmorLog(path);
            Status(reopened, 603, rightImpacts: 2);
            Check(reopened.Counts() is [2, 0, 0, 0, 0, 0, 0, 1], "重开应用后按保存的分方向基数统计");
            Batch(reopened, 600, 0, 0x53);
            Check(reopened.Cleared == 600 && reopened.Records.Keys.SequenceEqual([601u]), "重开应用恢复同次上电清空位置");
            var other = new ArmorLog(path);
            Status(other, 603, 43);
            Check(other.Cleared == 0 && other.Counts()![0] == 603, "另一上电标签不受影响");
            var stale = new ArmorLog(path);
            Status(stale, 3);
            Check(stale.Cleared == 0 && stale.Pending == 3, "越界清空序号无效");

            // 1.1.0 只保存 Boot 和 Id。非法基数也不能使已清除的明细重新出现。
            File.WriteAllText(path, "{\"Boot\":42,\"Id\":600}");
            var exact = new ArmorLog(path);
            Status(exact, 600, rightImpacts: 1);
            Status(exact, 602, rightImpacts: 2);
            Check(exact.Counts() is [1, 0, 0, 0, 0, 0, 0, 1], "1.1.0 标记可用相同序号的首帧快照恢复基数");
            foreach (string? basis in new[] { null, "[600]", "[1,0,0,0,0,0,0,0]", "[601,-1,0,0,0,0,0,0]", "false" })
            {
                string extra = basis == null ? "" : ",\"CountBase\":" + basis;
                File.WriteAllText(path, "{\"Boot\":42,\"Id\":600" + extra + "}");
                var legacy = new ArmorLog(path);
                Status(legacy, 603);
                Batch(legacy, 600, 0, 0);
                Check(legacy.Cleared == 600 && legacy.Counts()![0] == 1 && legacy.Pending == 2,
                    $"无可用基数仍保留清空位置并按明细统计 · {basis ?? "1.1.0"}");
            }
            File.WriteAllText(path, "损坏的数据");
            var damaged = new ArmorLog(path);
            Status(damaged, 3);
            Check(damaged.Cleared == 0 && damaged.Pending == 3, "存储损坏时正常补传");
            var unwritable = new ArmorLog(Path.Combine(path, "invalid.json"));
            Status(unwritable, 3);
            Batch(unwritable, 3, 0);
            Check(!unwritable.ClearHistory() && unwritable.Cleared == 3 && unwritable.Records.Count == 0,
                "保存失败仍清空当前进程的记录并返回失败");
        }
        finally
        {
            File.Delete(path);
            dir.Delete();
        }
    }
}
