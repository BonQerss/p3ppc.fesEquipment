using p3ppc.fesEquipment.Configuration;
using System.Diagnostics;

namespace p3ppc.fesEquipment;

internal sealed unsafe class EquipmentRegistry
{
    internal const ushort Default = 0xFFFF;

    internal const int ItemCount = 0x500;
    internal const int Characters = 11;
    internal const int Slots = 4;
    private const int EffectSlots = 3;

    private const int NearestSnapshotDistance = 6;
    private const long FullCheckIntervalMs = 250;

    private struct Pending
    {
        internal ushort Item;
        internal ushort Effect;
        internal int Index;
        internal long Time;
    }

    internal readonly object Sync = new();

    private readonly SnapshotStore _store;
    private Config _config;

    private readonly Dictionary<ushort, List<ushort>> _bag = new();
    private readonly ushort[] _equippedEffect = new ushort[Characters * Slots];

    private readonly byte[] _countShadow = new byte[ItemCount];
    private readonly ushort[] _equipShadow = new ushort[Characters * Slots];
    private bool _shadowValid;

    // The game moves a copy between the bag and a character in two separate calls, so each half waits here for the other
    private readonly List<Pending> _pendingAdds = new();
    private readonly List<Pending> _unequipped = new();
    private readonly List<Pending> _removed = new();
    private readonly List<Pending> _expectedRemovals = new();
    private readonly long _window = Stopwatch.Frequency * 30 / 1000;
    private volatile bool _hasPending;
    private bool _dirty;
    private long _lastChange;

    private byte* _gameCounts;
    private Func<int, int, ushort>? _readEquipped;
    private long _lastFullCheck;

    internal EquipmentRegistry(SnapshotStore store, Config config)
    {
        _store = store;
        _config = config;
        Array.Fill(_equippedEffect, Default);
    }

    internal bool HasPending => _hasPending;

    internal void UpdateConfig(Config config) => _config = config;

    internal void Attach(byte* gameCounts, Func<int, int, ushort> readEquipped)
    {
        _gameCounts = gameCounts;
        _readEquipped = readEquipped;
    }

    internal static bool IsTracked(ushort item) => FesTables.ItemPool.ContainsKey(item);

    internal ushort GetEquippedEffect(int index) => _equippedEffect[index];


    internal void CountChanging(ushort item)
    {
        Tick();
        if (!_shadowValid || _countShadow[item] != _gameCounts[item])
        {
            Resync("an item count changed outside the tracked setters");
        }
    }

    internal void CountChanged(ushort item, int old, int now)
    {
        _countShadow[item] = (byte)now;
        if (old == now)
        {
            return;
        }

        long time = Stopwatch.GetTimestamp();
        _dirty = true;
        _lastChange = time;
        _hasPending = true;
        if (!IsTracked(item))
        {
            return;
        }

        for (int i = old; i < now; i++)
        {
            int unequipped = FindLast(_unequipped, item);
            if (unequipped >= 0)
            {
                BagOf(item).Add(_unequipped[unequipped].Effect);
                _unequipped.RemoveAt(unequipped);
            }
            else
            {
                _pendingAdds.Add(new Pending { Item = item, Effect = Default, Time = time });
            }
        }

        for (int i = now; i < old; i++)
        {
            int pendingAdd = FindLast(_pendingAdds, item);
            if (pendingAdd >= 0)
            {
                _pendingAdds.RemoveAt(pendingAdd);
                continue;
            }

            var bag = BagOf(item);
            if (bag.Count == 0)
            {
                Utils.LogDebug($"Item 0x{item:X3}: the game removed a copy the registry did not have.");
                continue;
            }

            int expected = FindLast(_expectedRemovals, item);
            if (expected >= 0)
            {
                int position = bag.LastIndexOf(_expectedRemovals[expected].Effect);
                bag.RemoveAt(position >= 0 ? position : bag.Count - 1);
                _expectedRemovals.RemoveAt(expected);
                continue;
            }

            ushort effect = bag[^1];
            bag.RemoveAt(bag.Count - 1);
            _removed.Add(new Pending { Item = item, Effect = effect, Time = time });
        }
    }

    internal void EquipChanging(int character, int slot, ushort current)
    {
        Tick();
        if (!_shadowValid || _equipShadow[character * Slots + slot] != current)
        {
            Resync("equipment changed outside the tracked setters");
        }
    }

    internal void EquipChanged(int character, int slot, ushort oldItem, ushort newItem)
    {
        int index = character * Slots + slot;
        _equipShadow[index] = newItem;
        if (oldItem == newItem)
        {
            return;
        }

        long time = Stopwatch.GetTimestamp();
        _dirty = true;
        _lastChange = time;
        _hasPending = true;
        if (slot >= EffectSlots)
        {
            return;
        }

        ushort oldEffect = _equippedEffect[index];
        _equippedEffect[index] = Default;

        if (IsTracked(oldItem))
        {
            // The game usually returns the old copy to the bag just before changing the slot.
            int pendingAdd = FindLast(_pendingAdds, oldItem);
            if (pendingAdd >= 0)
            {
                _pendingAdds.RemoveAt(pendingAdd);
                BagOf(oldItem).Add(oldEffect);
            }
            else
            {
                _unequipped.Add(new Pending { Item = oldItem, Effect = oldEffect, Time = time });
            }
        }

        if (IsTracked(newItem))
        {
            int removed = FindLast(_removed, newItem);
            if (removed >= 0)
            {
                _equippedEffect[index] = _removed[removed].Effect;
                _removed.RemoveAt(removed);
            }
            else if (_bag.TryGetValue(newItem, out var bag) && bag.Count > 0)
            {
                _equippedEffect[index] = bag[^1];
                _expectedRemovals.Add(new Pending { Item = newItem, Effect = bag[^1], Index = index, Time = time });
            }

            if (_config.LogRolls)
            {
                Utils.Log($"Character {character} slot {slot}: now wearing item 0x{newItem:X3} with {Describe(_equippedEffect[index])}.");
            }
        }
    }


    internal IReadOnlyList<ushort> GetBag(ushort item)
    {
        return _bag.TryGetValue(item, out var bag) ? bag : Array.Empty<ushort>();
    }

    internal bool SelectForEquip(ushort item, int position, ushort effect)
    {
        if (!_bag.TryGetValue(item, out var bag) || position < 0 || position >= bag.Count || bag[position] != effect)
        {
            return false;
        }

        bag.RemoveAt(position);
        bag.Add(effect);
        return true;
    }

    internal bool SwapWorn(int character, int slot, ushort item, int position, ushort effect)
    {
        int index = character * Slots + slot;
        if (slot >= EffectSlots || _equipShadow[index] != item || !_bag.TryGetValue(item, out var bag)
            || position < 0 || position >= bag.Count || bag[position] != effect)
        {
            return false;
        }

        bag[position] = _equippedEffect[index];
        _equippedEffect[index] = effect;
        _dirty = true;
        _lastChange = Stopwatch.GetTimestamp();
        _hasPending = true;

        if (_config.LogRolls)
        {
            Utils.Log($"Character {character} slot {slot}: switched to the copy of item 0x{item:X3} with {Describe(effect)}.");
        }

        return true;
    }


    internal void Tick()
    {
        if (!_hasPending)
        {
            return;
        }

        lock (Sync)
        {
            long now = Stopwatch.GetTimestamp();

            for (int i = _pendingAdds.Count - 1; i >= 0; i--)
            {
                if (now - _pendingAdds[i].Time < _window)
                {
                    continue;
                }

                ushort item = _pendingAdds[i].Item;
                ushort effect = _config.RollEffects ? Roll(item) : Default;
                BagOf(item).Add(effect);
                _pendingAdds.RemoveAt(i);
                if (_config.LogRolls)
                {
                    Utils.Log($"New copy of item 0x{item:X3}: {Describe(effect)} (you now hold {BagOf(item).Count}).");
                }
            }

            DropExpired(_unequipped, now, "left a character and was not returned to the bag");
            DropExpired(_removed, now, "left the bag");

            for (int i = _expectedRemovals.Count - 1; i >= 0; i--)
            {
                if (now - _expectedRemovals[i].Time < _window)
                {
                    continue;
                }

                var pending = _expectedRemovals[i];
                if (_equipShadow[pending.Index] == pending.Item)
                {
                    _equippedEffect[pending.Index] = Default;
                }

                _expectedRemovals.RemoveAt(i);
            }

            if (_pendingAdds.Count + _unequipped.Count + _removed.Count + _expectedRemovals.Count > 0 || now - _lastChange < _window)
            {
                return;
            }

            _hasPending = false;
            if (_dirty && _shadowValid)
            {
                _dirty = false;
                Reconcile();
                _store.Put(Capture());
            }
        }
    }

    internal void FullCheck(bool force)
    {
        long time = Environment.TickCount64;
        if (!force && time - _lastFullCheck < FullCheckIntervalMs)
        {
            return;
        }

        lock (Sync)
        {
            _lastFullCheck = time;
            if (_gameCounts == null || _readEquipped == null)
            {
                return;
            }

            bool same = _shadowValid && new ReadOnlySpan<byte>(_gameCounts, ItemCount).SequenceEqual(_countShadow);
            for (int character = 1; same && character < Characters; character++)
            {
                for (int slot = 0; slot < Slots; slot++)
                {
                    if (_readEquipped(character, slot) != _equipShadow[character * Slots + slot])
                    {
                        same = false;
                        break;
                    }
                }
            }

            if (!same)
            {
                Resync("the game's equipment data was replaced (load, new game or first check)");
            }
        }
    }

    private void Resync(string reason)
    {
        if (_gameCounts == null || _readEquipped == null)
        {
            return;
        }

        new ReadOnlySpan<byte>(_gameCounts, ItemCount).CopyTo(_countShadow);
        for (int character = 1; character < Characters; character++)
        {
            for (int slot = 0; slot < Slots; slot++)
            {
                _equipShadow[character * Slots + slot] = _readEquipped(character, slot);
            }
        }

        _shadowValid = true;
        _pendingAdds.Clear();
        _unequipped.Clear();
        _removed.Clear();
        _expectedRemovals.Clear();
        _hasPending = false;
        _dirty = false;

        ulong hash = HashShadows();
        if (_store.TryGet(hash, out var exact))
        {
            Restore(exact);
            Reconcile();
            Utils.LogDebug($"Resync ({reason}): restored the recorded state for this inventory.");
            return;
        }

        var nearest = _store.FindNearest(_countShadow, _equipShadow, NearestSnapshotDistance);
        if (nearest != null)
        {
            Restore(nearest);
            Utils.LogDebug($"Resync ({reason}): no exact record, continued from the closest recorded state.");
        }
        else
        {
            _bag.Clear();
            Array.Fill(_equippedEffect, Default);
            Utils.LogDebug($"Resync ({reason}): no record for this inventory, every copy keeps its ordinary effect.");
        }

        Reconcile();
        _store.Put(Capture());
    }

    private void Reconcile()
    {
        foreach (ushort item in FesTables.ItemPool.Keys)
        {
            int count = _countShadow[item];
            if (count == 0)
            {
                _bag.Remove(item);
                continue;
            }

            var bag = BagOf(item);
            if (bag.Count != count)
            {
                Utils.LogDebug($"Item 0x{item:X3}: registry had {bag.Count} copies, the game has {count}; adjusted.");
            }

            while (bag.Count < count)
            {
                bag.Add(Default);
            }

            if (bag.Count > count)
            {
                bag.RemoveRange(count, bag.Count - count);
            }
        }

        for (int index = 0; index < _equippedEffect.Length; index++)
        {
            if (index % Slots >= EffectSlots || !IsTracked(_equipShadow[index]))
            {
                _equippedEffect[index] = Default;
            }
        }
    }

    private Snapshot Capture()
    {
        var counts = new List<(ushort, byte)>();
        for (int item = 0; item < ItemCount; item++)
        {
            if (_countShadow[item] != 0)
            {
                counts.Add(((ushort)item, _countShadow[item]));
            }
        }

        return new Snapshot
        {
            Hash = HashShadows(),
            Counts = counts.ToArray(),
            Equips = (ushort[])_equipShadow.Clone(),
            Bag = _bag.Where(x => x.Value.Count > 0).OrderBy(x => x.Key).Select(x => (x.Key, x.Value.ToArray())).ToArray(),
            EquippedEffects = (ushort[])_equippedEffect.Clone(),
        };
    }

    private void Restore(Snapshot snapshot)
    {
        _bag.Clear();
        foreach (var (item, effects) in snapshot.Bag)
        {
            if (IsTracked(item))
            {
                _bag[item] = new List<ushort>(effects);
            }
        }

        Array.Fill(_equippedEffect, Default);
        for (int index = 0; index < _equippedEffect.Length && index < snapshot.EquippedEffects.Length; index++)
        {
            if (index < snapshot.Equips.Length && snapshot.Equips[index] == _equipShadow[index])
            {
                _equippedEffect[index] = snapshot.EquippedEffects[index];
            }
        }
    }

    private ulong HashShadows()
    {
        ulong hash = 14695981039346656037;
        foreach (byte count in _countShadow)
        {
            hash = (hash ^ count) * 1099511628211;
        }

        foreach (ushort item in _equipShadow)
        {
            hash = (hash ^ (byte)item) * 1099511628211;
            hash = (hash ^ (byte)(item >> 8)) * 1099511628211;
        }

        return hash;
    }

    private static ushort Roll(ushort item)
    {
        byte[] pool = FesTables.Pools[FesTables.ItemPool[item]];
        uint roll = (uint)Random.Shared.Next(100);
        uint cumulative = 0;
        for (int entry = 0; entry < 16; entry++)
        {
            cumulative += pool[entry * 2];
            if (roll <= cumulative)
            {
                return pool[entry * 2 + 1];
            }
        }

        return pool[31];
    }

    private void DropExpired(List<Pending> list, long now, string what)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (now - list[i].Time < _window)
            {
                continue;
            }

            Utils.LogDebug($"A copy of item 0x{list[i].Item:X3} with {Describe(list[i].Effect)} {what}.");
            list.RemoveAt(i);
        }
    }

    private List<ushort> BagOf(ushort item)
    {
        if (!_bag.TryGetValue(item, out var bag))
        {
            bag = new List<ushort>();
            _bag[item] = bag;
        }

        return bag;
    }

    private static int FindLast(List<Pending> list, ushort item)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].Item == item)
            {
                return i;
            }
        }

        return -1;
    }

    private static string Describe(ushort effect) => effect == Default ? "its ordinary effect" : $"effect 0x{effect:X2}";
}
