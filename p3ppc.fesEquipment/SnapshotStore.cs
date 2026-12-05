using System.Buffers.Binary;

namespace p3ppc.fesEquipment;

internal sealed class Snapshot
{
    internal ulong Hash;
    internal long Sequence;

    internal (ushort Item, byte Count)[] Counts = Array.Empty<(ushort, byte)>();

    internal ushort[] Equips = Array.Empty<ushort>();

    internal (ushort Item, ushort[] Effects)[] Bag = Array.Empty<(ushort, ushort[])>();

    internal ushort[] EquippedEffects = Array.Empty<ushort>();
}

internal sealed class SnapshotStore
{
    private const uint RecordMagic = 0x31514546; // "FEQ1"
    private const byte PayloadVersion = 1;
    private const long CompactAboveBytes = 16 * 1024 * 1024;

    private readonly string _path;
    private readonly Dictionary<ulong, Snapshot> _snapshots = new();
    private long _nextSequence = 1;
    private bool _writeFailed;

    internal SnapshotStore(string path)
    {
        _path = path;
    }

    internal int Count => _snapshots.Count;

    internal bool TryGet(ulong hash, out Snapshot snapshot) => _snapshots.TryGetValue(hash, out snapshot!);

    internal void Load()
    {
        if (!File.Exists(_path))
        {
            return;
        }

        byte[] data;
        try
        {
            data = File.ReadAllBytes(_path);
        }
        catch (Exception ex)
        {
            Utils.LogError("Could not read the equipment journal", ex);
            return;
        }

        int offset = 0;
        int records = 0;
        while (offset + 12 <= data.Length)
        {
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
            int length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 4));
            if (magic != RecordMagic || length <= 0 || offset + 8 + length + 4 > data.Length)
            {
                break;
            }

            var payload = data.AsSpan(offset + 8, length);
            uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 8 + length));
            if (checksum != Checksum(payload))
            {
                break;
            }

            var snapshot = Decode(payload);
            if (snapshot != null)
            {
                snapshot.Sequence = _nextSequence++;
                _snapshots[snapshot.Hash] = snapshot;
            }

            offset += 8 + length + 4;
            records++;
        }

        if (offset < data.Length)
        {
            Utils.Log($"The equipment journal has {data.Length - offset} unreadable bytes at the end (an interrupted write); they are ignored.");
        }

        Utils.LogDebug($"Loaded {records} journal records, {_snapshots.Count} distinct states.");

        if (data.Length > CompactAboveBytes || offset < data.Length)
        {
            Compact();
        }
    }

    internal void Put(Snapshot snapshot)
    {
        snapshot.Sequence = _nextSequence++;
        _snapshots[snapshot.Hash] = snapshot;

        if (_writeFailed)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
            WriteRecord(stream, snapshot);
            stream.Flush(true);
        }
        catch (Exception ex)
        {
            _writeFailed = true;
            Utils.LogError("Could not write the equipment journal; rolled effects will not persist this session", ex);
        }
    }

    internal Snapshot? FindNearest(ReadOnlySpan<byte> counts, ReadOnlySpan<ushort> equips, int maxDistance)
    {
        int total = 0;
        foreach (byte c in counts)
        {
            total += c;
        }

        Snapshot? best = null;
        int bestDistance = int.MaxValue;
        foreach (var snapshot in _snapshots.Values)
        {
            int distance = total;
            foreach (var (item, count) in snapshot.Counts)
            {
                int game = item < counts.Length ? counts[item] : 0;
                distance += Math.Abs(count - game) - game;
            }

            if (distance > maxDistance)
            {
                continue;
            }

            for (int i = 0; i < equips.Length && i < snapshot.Equips.Length; i++)
            {
                if (equips[i] != snapshot.Equips[i])
                {
                    distance++;
                }
            }

            if (distance > maxDistance)
            {
                continue;
            }

            if (distance < bestDistance || (distance == bestDistance && snapshot.Sequence > best!.Sequence))
            {
                best = snapshot;
                bestDistance = distance;
            }
        }

        return best;
    }

    private void Compact()
    {
        try
        {
            string temp = _path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                foreach (var snapshot in _snapshots.Values.OrderBy(x => x.Sequence))
                {
                    WriteRecord(stream, snapshot);
                }

                stream.Flush(true);
            }

            File.Replace(temp, _path, _path + ".bak");
            Utils.LogDebug("Equipment journal compacted.");
        }
        catch (Exception ex)
        {
            Utils.LogError("Could not compact the equipment journal (the existing file is left as it is)", ex);
        }
    }

    private static void WriteRecord(Stream stream, Snapshot snapshot)
    {
        byte[] payload = Encode(snapshot);
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(header, RecordMagic);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], payload.Length);
        Span<byte> footer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(footer, Checksum(payload));

        stream.Write(header);
        stream.Write(payload);
        stream.Write(footer);
    }

    private static byte[] Encode(Snapshot snapshot)
    {
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        writer.Write(PayloadVersion);
        writer.Write(snapshot.Hash);

        writer.Write((ushort)snapshot.Counts.Length);
        foreach (var (item, count) in snapshot.Counts)
        {
            writer.Write(item);
            writer.Write(count);
        }

        writer.Write((byte)snapshot.Equips.Length);
        foreach (ushort item in snapshot.Equips)
        {
            writer.Write(item);
        }

        writer.Write((ushort)snapshot.Bag.Length);
        foreach (var (item, effects) in snapshot.Bag)
        {
            writer.Write(item);
            writer.Write((byte)effects.Length);
            foreach (ushort effect in effects)
            {
                writer.Write(effect);
            }
        }

        writer.Write((byte)snapshot.EquippedEffects.Length);
        foreach (ushort effect in snapshot.EquippedEffects)
        {
            writer.Write(effect);
        }

        writer.Flush();
        return memory.ToArray();
    }

    private static Snapshot? Decode(ReadOnlySpan<byte> payload)
    {
        try
        {
            using var memory = new MemoryStream(payload.ToArray());
            using var reader = new BinaryReader(memory);
            if (reader.ReadByte() != PayloadVersion)
            {
                return null;
            }

            var snapshot = new Snapshot { Hash = reader.ReadUInt64() };

            snapshot.Counts = new (ushort, byte)[reader.ReadUInt16()];
            for (int i = 0; i < snapshot.Counts.Length; i++)
            {
                snapshot.Counts[i] = (reader.ReadUInt16(), reader.ReadByte());
            }

            snapshot.Equips = new ushort[reader.ReadByte()];
            for (int i = 0; i < snapshot.Equips.Length; i++)
            {
                snapshot.Equips[i] = reader.ReadUInt16();
            }

            snapshot.Bag = new (ushort, ushort[])[reader.ReadUInt16()];
            for (int i = 0; i < snapshot.Bag.Length; i++)
            {
                ushort item = reader.ReadUInt16();
                var effects = new ushort[reader.ReadByte()];
                for (int j = 0; j < effects.Length; j++)
                {
                    effects[j] = reader.ReadUInt16();
                }

                snapshot.Bag[i] = (item, effects);
            }

            snapshot.EquippedEffects = new ushort[reader.ReadByte()];
            for (int i = 0; i < snapshot.EquippedEffects.Length; i++)
            {
                snapshot.EquippedEffects[i] = reader.ReadUInt16();
            }

            return snapshot;
        }
        catch (EndOfStreamException)
        {
            return null;
        }
    }

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint hash = 2166136261;
        foreach (byte b in data)
        {
            hash = (hash ^ b) * 16777619;
        }

        return hash;
    }
}
