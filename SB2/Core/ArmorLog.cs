using System.IO;
using System.Text.Json;

namespace SB2;

internal sealed record ArmorEvent(uint Id, uint Ms, int Side, bool Impact)
{
    public string Note { get; set; } = "";
    public static readonly string[] Directions = ["前", "左", "后", "右"];
    public string Time => $"{Ms / 3600000:00}:{Ms / 60000 % 60:00}:{Ms / 1000 % 60:00}.{Ms % 1000:000}";
    public string Direction => Directions[Side];
    public string Kind => Impact ? "撞击" : "弹丸攻击";
}

internal sealed class ArmorLog
{
    private sealed record Cutoff(uint Boot, uint Id, JsonElement CountBase)
    {
        public uint[]? RestoreCounts(uint sequence, uint[] snapshot)
        {
            // 1.1.0 只有截止序号。首帧恰好停在这里时，快照本身就是清空时的基数。
            if (CountBase.ValueKind == JsonValueKind.Undefined && Id == sequence) return snapshot;
            if (CountBase.ValueKind != JsonValueKind.Array || CountBase.GetArrayLength() != 8) return null;
            var result = new uint[8];
            for (int i = 0; i < result.Length; i++)
                if (CountBase[i].ValueKind != JsonValueKind.Number || !CountBase[i].TryGetUInt32(out result[i]))
                    return null;
            return result.Sum(n => (long)n) == Id ? result : null;
        }
    }

    private readonly string? cutoffPath;
    private Cutoff? saved;
    private uint[]? countBase;
    private readonly uint[] detailCounts = new uint[8];
    // 仅记录比当前累计快照更新的事件，键为主控原始序号，值为方向和类别对应的计数下标。
    private readonly Dictionary<uint, int> unreported = [];
    private uint seed, missing, statusStamp, snapshotId;
    private long received, next;
    private uint[]? counts;
    public uint Boot { get; private set; }
    public uint Total { get; private set; }
    public uint Cleared { get; private set; }
    public string Note { get; set; } = "";
    public bool Online { get; private set; }
    public int? Hp { get; private set; }
    public bool DefaultHp { get; private set; }
    public ushort MaxHp { get; private set; }
    public int Pending { get; private set; }
    public long Lost => (long)Total - Cleared - Records.Count - Pending;
    public bool HasStatus => counts != null;
    public bool Fresh(long now) => HasStatus && now - received < 2000;
    public SortedDictionary<uint, ArmorEvent> Records { get; } = new();
    public event Action<int, bool, int>? Hit;

    public ArmorLog(string? cutoffPath = null)
    {
        this.cutoffPath = cutoffPath;
        if (cutoffPath == null) return;
        try
        {
            if (File.Exists(cutoffPath))
                saved = JsonSerializer.Deserialize<Cutoff>(File.ReadAllText(cutoffPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 丢失或损坏的标记不能用来过滤新记录。
        }
    }

    public bool ClearHistory()
    {
        if (Boot == 0 || Total == Cleared) return true;
        // 只有快照之后的每个序号都已收到，才能还原清空时的主控累计值。
        countBase = counts != null && snapshotId >= Cleared && Total - snapshotId == unreported.Count
            ? SnapshotWithEvents(counts) : null;
        Cleared = Total;
        ResetDetails();
        UpdateGaps(0);
        if (cutoffPath == null) return true;
        saved = new(Boot, Cleared, JsonSerializer.SerializeToElement(countBase));
        string temp = $"{cutoffPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(cutoffPath))!);
            File.WriteAllText(temp, JsonSerializer.Serialize(saved));
            File.Move(temp, cutoffPath, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    public void Connect(uint newSeed)
    {
        seed = newSeed;
        counts = null;
        next = 0;
    }

    public byte[]? Query(long now)
    {
        if (now < next || (Fresh(now) && missing == 0)) return null;
        uint first = Fresh(now) ? missing : 0;
        next = now + (first == 0 ? 750 : 350);
        return [.. BitConverter.GetBytes(HasStatus ? Boot : seed), .. BitConverter.GetBytes(first)];
    }

    private void ResetDetails()
    {
        Records.Clear();
        unreported.Clear();
        Array.Clear(detailCounts);
    }

    public uint RecordNumber(ArmorEvent e) => e.Id - Cleared;

    public uint[]? Counts()
    {
        if (counts == null) return null;
        if (Cleared > 0 && (countBase == null || snapshotId < Cleared)) return (uint[])detailCounts.Clone();
        return SnapshotWithEvents(counts, countBase);
    }

    private uint[] SnapshotWithEvents(uint[] snapshot, uint[]? baseline = null)
    {
        var totals = (uint[])snapshot.Clone();
        if (baseline != null)
            for (int i = 0; i < totals.Length; i++)
                totals[i] = totals[i] > baseline[i] ? totals[i] - baseline[i] : 0;
        foreach (int index in unreported.Values) totals[index]++;
        return totals;
    }

    public void Accept(Frame f, uint nonce, long now, uint boardNow)
    {
        var b = f.Body;
        if (nonce == 0 || b.Length < 8 || BitConverter.ToUInt32(b) != nonce) return;
        uint tag = BitConverter.ToUInt32(b, 4);
        if (tag == 0 || (HasStatus && tag != Boot)) return;
        if (f.Type == 6 && b.Length == 45)
        {
            if (HasStatus && unchecked((int)(f.Stamp - statusStamp)) < 0) return;
            uint[] data = new uint[8];
            Buffer.BlockCopy(b, 13, data, 0, 32);
            if (data.Sum(c => (long)c) != f.Sequence) return;
            if (Boot != tag)
            {
                ResetDetails();
                Boot = tag;
                Total = 0;
                var cutoff = saved?.Boot == tag && saved.Id <= f.Sequence ? saved : null;
                Cleared = cutoff?.Id ?? 0;
                countBase = cutoff?.RestoreCounts(f.Sequence, data);
            }
            counts = data;
            statusStamp = f.Stamp;
            snapshotId = f.Sequence;
            foreach (uint id in unreported.Keys)
                if (id <= snapshotId) unreported.Remove(id);
            received = now;
            Online = (b[8] & 1) != 0;
            DefaultHp = (b[8] & 4) != 0;
            Hp = DefaultHp || (b[8] & 3) == 3 ? BitConverter.ToUInt16(b, 9) : null;
            MaxHp = BitConverter.ToUInt16(b, 11);
            Total = Math.Max(Total, snapshotId);
        }
        else if (HasStatus && f.Type == 7 && f.Sequence > 0 && b.Length is >= 13 and <= 43 && (b.Length - 8) % 5 == 0)
        {
            uint id = f.Sequence;
            for (int i = 8; i < b.Length && id != 0; i += 5, id++)
            {
                int side = b[i + 4] & 15, reason = b[i + 4] >> 4;
                uint ms = BitConverter.ToUInt32(b, i);
                if (id <= Cleared || side > 3 || reason is not (0 or 5)) continue;
                if (!Records.TryAdd(id, new(id, ms, side, reason == 5) { Note = this.Note })) continue;
                int index = side + (reason == 5 ? 4 : 0);
                detailCounts[index]++;
                if (id > snapshotId) unreported[id] = index;
                Total = Math.Max(Total, id);
                long age = (long)unchecked(f.Stamp - ms) + Math.Max(0, unchecked((int)(boardNow - f.Stamp)));
                if (age < 1000) Hit?.Invoke(side, reason == 5, (int)age);
            }
        }
        else return;
        UpdateGaps(now);
    }

    private void UpdateGaps(long now)
    {
        uint first = 0;
        Pending = 0;
        for (long i = Math.Max((long)Cleared + 1, (long)Total - 511); i <= Total; i++)
        {
            if (Records.ContainsKey((uint)i)) continue;
            if (first == 0) first = (uint)i;
            Pending++;
        }
        if (missing != first) next = now + 120;
        missing = first;
    }

    // 只有备注是自由文本。为表格软件标记公式前缀，按 CSV 规则转义分隔符和引号。
    private static string CsvNote(string note)
    {
        var text = note.AsSpan().TrimStart();
        if (!text.IsEmpty && text[0] is '=' or '+' or '@' or '-') note = "'" + note;
        return note.IndexOfAny([',', '"', '\r', '\n']) < 0 ? note : "\"" + note.Replace("\"", "\"\"") + "\"";
    }

    public IEnumerable<string> Csv()
    {
        yield return "序号,上电时间,上电毫秒,方向,方向码,类型,备注";
        foreach (var e in Records.Values) yield return $"{RecordNumber(e)},{e.Time},{e.Ms},{e.Direction},{e.Side},{e.Kind},{CsvNote(e.Note)}";
    }
}
