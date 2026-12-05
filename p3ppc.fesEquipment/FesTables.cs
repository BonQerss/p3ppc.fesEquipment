using System.Buffers.Binary;

namespace p3ppc.fesEquipment;

internal static class FesTables
{
    private static readonly int[] SectionStrides = { 0x28, 0x10, 0x20, 0x20, 0x24, 0x1C, 0x1C, 0x10, 0x20, 0x14, 0x20, 0x8, 0xC };
    private const int SectionHeader = 0x10;
    private const int WeaponSection = 0, BodySection = 2, FeetSection = 3, PoolSection = 10;
    private const int WeaponPoolOffset = 0x14, ArmorPoolOffset = 0xC;
    private const ushort WeaponBase = 0x000, BodyBase = 0x200, FeetBase = 0x300;

    internal static readonly Dictionary<byte, byte[]> Pools = new();
    internal static readonly Dictionary<ushort, byte> ItemPool = new();
    internal static readonly Dictionary<ushort, byte> FixedEffect = new();

    internal static bool Load(string path)
    {
        Pools.Clear();
        ItemPool.Clear();
        FixedEffect.Clear();

        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            Utils.LogError($"Could not read the FES item table at {path}", ex);
            return false;
        }

        var sections = new (int Offset, int Count)[SectionStrides.Length];
        int offset = 0;
        for (int i = 0; i < SectionStrides.Length; i++)
        {
            if (offset + SectionHeader > data.Length)
            {
                Utils.LogError("The FES item table is truncated; is it FES's EVENT/ITEMTBL.BIN?");
                return false;
            }

            int count = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
            if (count < 0 || offset + SectionHeader + (long)count * SectionStrides[i] > data.Length)
            {
                Utils.LogError("The FES item table has an unexpected layout; is it FES's EVENT/ITEMTBL.BIN?");
                return false;
            }

            sections[i] = (offset + SectionHeader, count);
            offset += SectionHeader + count * SectionStrides[i];
        }

        var (poolStart, poolCount) = sections[PoolSection];
        for (int pool = 0; pool < poolCount && pool <= byte.MaxValue; pool++)
        {
            Pools[(byte)pool] = data.AsSpan(poolStart + pool * 0x20, 0x20).ToArray();
        }

        AddItems(data, sections[WeaponSection], SectionStrides[WeaponSection], WeaponPoolOffset, WeaponBase);
        AddItems(data, sections[BodySection], SectionStrides[BodySection], ArmorPoolOffset, BodyBase);
        AddItems(data, sections[FeetSection], SectionStrides[FeetSection], ArmorPoolOffset, FeetBase);
        return ItemPool.Count > 0;
    }

    private static void AddItems(byte[] data, (int Offset, int Count) section, int stride, int poolOffset, ushort firstItem)
    {
        for (int row = 0; row < section.Count; row++)
        {
            ushort pool = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(section.Offset + row * stride + poolOffset));
            if (pool > byte.MaxValue || !Pools.TryGetValue((byte)pool, out var entries))
            {
                continue;
            }

            var effects = Effects(entries);
            ushort item = (ushort)(firstItem + row);
            if (effects.Count > 1)
            {
                ItemPool[item] = (byte)pool;
            }
            else if (effects.Count == 1)
            {
                FixedEffect[item] = effects.First();
            }
        }
    }

    // Naginatas aren't in FES. P3P gives each one the same attack as its Makoto sword counterpart, so it rolls that sword's pool
    internal static unsafe int AddNaginatas(byte* items)
    {
        const int EntrySize = 56, OneHandedSword = 2, Naginata = 256;
        var swordPools = new Dictionary<ushort, byte>();
        for (ushort item = 0; item < 0x200; item++)
        {
            byte* entry = items + item * EntrySize;
            if (*(ushort*)(entry + 4) == OneHandedSword && ItemPool.TryGetValue(item, out byte pool))
                swordPools.TryAdd(*(ushort*)(entry + 8), pool);
        }

        int added = 0;
        for (ushort item = 0; item < 0x200; item++)
        {
            byte* entry = items + item * EntrySize;
            if (*(ushort*)(entry + 4) == Naginata && swordPools.TryGetValue(*(ushort*)(entry + 8), out byte pool) && ItemPool.TryAdd(item, pool))
                added++;
        }
        return added;
    }

    // FES rolls 0-99 against the running total of the weights and falls back to the last entry
    private static HashSet<byte> Effects(byte[] pool)
    {
        var effects = new HashSet<byte>();
        int cumulative = 0;
        for (int entry = 0; entry < 16; entry++)
        {
            if (pool[entry * 2] > 0 && cumulative < 100)
            {
                effects.Add(pool[entry * 2 + 1]);
            }

            cumulative += pool[entry * 2];
        }

        if (cumulative < 99)
        {
            effects.Add(pool[31]);
        }

        return effects;
    }
}
