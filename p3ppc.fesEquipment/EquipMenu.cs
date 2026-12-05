using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using IReloadedHooks = Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks;

namespace p3ppc.fesEquipment;

internal sealed unsafe class EquipMenu
{
    private const int SelectedPartyMember = 0x3C;
    private const int SelectedEquipmentType = 0x3E;
    private const int ListOffset = 0x40;
    private const int SelectedEquipment = 0x42;
    private const int Party = 0x52;
    private const int Flags = 0x28;
    private const int Entries = 0x66;
    private const int NumEquipment = 0x1462;
    private const int Capacity = 0x4FF;

    private const short WornRow = -1;
    private const short PlainRow = -2;

    private readonly EquipmentRegistry _registry;
    private readonly Func<bool> _trackingReady;
    private readonly Func<ushort, ushort, ushort> _getEquipment;

    private IHook<SetupItemsDelegate>? _setupItemsHook;
    private IHook<ChangeEquippedDelegate>? _changeEquippedHook;
    private IHook<DisplayDelegate>? _displayHook;

    private nint _rowsInfo;
    private int _rowCount;
    private readonly ushort[] _rowItem = new ushort[Capacity];
    private readonly short[] _rowCopy = new short[Capacity];
    private readonly ushort[] _rowEffect = new ushort[Capacity];
    private readonly (ushort Item, ushort Amount)[] _scratch = new (ushort, ushort)[Capacity];

    [ThreadStatic] private static bool t_describing;
    [ThreadStatic] private static ushort t_describeItem;
    [ThreadStatic] private static ushort t_describeEffect;

    internal EquipMenu(EquipmentRegistry registry, Func<bool> trackingReady, Func<ushort, ushort, ushort> getEquipment)
    {
        _registry = registry;
        _trackingReady = trackingReady;
        _getEquipment = getEquipment;
    }

    internal bool Ready => _setupItemsHook != null && _changeEquippedHook != null && _displayHook != null;

    internal void Initialise(IReloadedHooks hooks, Action onHooked)
    {
        Utils.SigScan("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 41 54 41 55 41 56 41 57 48 83 EC 20 48 8B F1 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 0F BF 46 3C 33 ED 44 0F BF 66 3E", "EquipMenuSetupItems", address =>
        {
            _setupItemsHook = hooks.CreateHook<SetupItemsDelegate>(SetupItems, address).Activate();
            onHooked();
        });

        Utils.SigScan("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 41 56 41 57 48 83 EC 20 48 8B D9 4C 8B F2 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 0F BF 43 3C 44 0F BF 43 42", "ChangeEquipped", address =>
        {
            _changeEquippedHook = hooks.CreateHook<ChangeEquippedDelegate>(ChangeEquipped, address).Activate();
            onHooked();
        });

        Utils.SigScan("4C 8B DC 49 89 5B 18 49 89 73 20 55 57 41 54 41 55 41 57 48 8D 6C 24 90 48 81 EC 70 01 00 00 45 0F 29 43 A8", "EquipMenuDisplay", address =>
        {
            _displayHook = hooks.CreateHook<DisplayDelegate>(Display, address).Activate();
            onHooked();
        });
    }

    internal static bool TryGetDescriptionEffect(ushort item, out ushort effect)
    {
        effect = t_describeEffect;
        return t_describing && item == t_describeItem && effect != EquipmentRegistry.Default;
    }

    private void SetupItems(nint info)
    {
        _setupItemsHook!.OriginalFunction(info);
        if (!_trackingReady())
        {
            _rowsInfo = 0;
            return;
        }

        try
        {
            lock (_registry.Sync)
            {
                Split(info);
            }
        }
        catch (Exception ex)
        {
            _rowsInfo = 0;
            Utils.LogError("Could not split the equip list; it keeps the game's layout", ex);
        }
    }

    private void Split(nint info)
    {
        byte* menu = (byte*)info;
        short* entries = (short*)(menu + Entries);
        int count = *(short*)(menu + NumEquipment);
        if (count < 0 || count > Capacity)
        {
            _rowsInfo = 0;
            return;
        }

        int character = *(ushort*)(menu + Party + 2 * *(short*)(menu + SelectedPartyMember));
        int slot = *(ushort*)(menu + SelectedEquipmentType);
        ushort worn = _getEquipment((ushort)character, (ushort)slot);
        int wornIndex = character * EquipmentRegistry.Slots + slot;

        for (int i = 0; i < count; i++)
        {
            _scratch[i] = ((ushort)entries[i * 2], (ushort)entries[i * 2 + 1]);
        }

        int rows = 0;
        bool full = false;
        for (int i = 0; i < count && !full; i++)
        {
            var (item, amount) = _scratch[i];
            if (!EquipmentRegistry.IsTracked(item))
            {
                full = !AddRow(entries, ref rows, item, amount, PlainRow, EquipmentRegistry.Default);
                continue;
            }

            if (item == worn)
            {
                full = !AddRow(entries, ref rows, item, 1, WornRow, _registry.GetEquippedEffect(wornIndex));
            }

            // Copies with the same effect share one row, like the game's own stacks
            var bag = _registry.GetBag(item);
            for (int copy = 0; copy < bag.Count && !full; copy++)
            {
                ushort effect = bag[copy];
                int first = 0;
                while (bag[first] != effect)
                {
                    first++;
                }
                if (first != copy)
                {
                    continue;
                }

                ushort copies = 0;
                int last = copy;
                for (int other = copy; other < bag.Count; other++)
                {
                    if (bag[other] == effect)
                    {
                        copies++;
                        last = other;
                    }
                }
                full = !AddRow(entries, ref rows, item, copies, (short)last, effect);
            }
        }

        if (full)
        {
            Utils.Log("The equip list is full; some copies are not shown.");
        }

        *(short*)(menu + NumEquipment) = (short)rows;
        _rowCount = rows;
        _rowsInfo = info;

        short* offset = (short*)(menu + ListOffset);
        short* selected = (short*)(menu + SelectedEquipment);
        if (*offset + *selected >= rows)
        {
            *offset = (short)Math.Max(0, rows - 5);
            *selected = (short)Math.Max(0, rows - 1 - *offset);
        }
    }

    private bool AddRow(short* entries, ref int rows, ushort item, ushort amount, short copy, ushort effect)
    {
        if (rows >= Capacity)
        {
            return false;
        }

        entries[rows * 2] = (short)item;
        entries[rows * 2 + 1] = (short)amount;
        _rowItem[rows] = item;
        _rowCopy[rows] = copy;
        _rowEffect[rows] = effect;
        rows++;
        return true;
    }

    private bool TryGetSelectedRow(nint info, out int row)
    {
        byte* menu = (byte*)info;
        row = *(short*)(menu + ListOffset) + *(short*)(menu + SelectedEquipment);
        return info == _rowsInfo && row >= 0 && row < _rowCount && row < *(short*)(menu + NumEquipment)
               && *(ushort*)(menu + Entries + row * 4) == _rowItem[row];
    }

    private ulong ChangeEquipped(nint info, nint state)
    {
        try
        {
            if (_trackingReady() && TryGetSelectedRow(info, out int row) && _rowCopy[row] >= 0)
            {
                byte* menu = (byte*)info;
                ushort character = *(ushort*)(menu + Party + 2 * *(short*)(menu + SelectedPartyMember));
                ushort slot = *(ushort*)(menu + SelectedEquipmentType);
                ushort item = _rowItem[row];

                lock (_registry.Sync)
                {
                    if (_getEquipment(character, slot) == item)
                    {
                        // The game ignores swapping an item for another copy of itself, so swap the copies here
                        if (_registry.SwapWorn(character, slot, item, _rowCopy[row], _rowEffect[row]))
                        {
                            SetupItems(info);
                        }

                        return 0;
                    }

                    _registry.SelectForEquip(item, _rowCopy[row], _rowEffect[row]);
                }
            }
        }
        catch (Exception ex)
        {
            Utils.LogError("Could not pick the selected copy; the game picks one", ex);
        }

        return _changeEquippedHook!.OriginalFunction(info, state);
    }

    private void Display(nint info)
    {
        t_describing = false;
        try
        {
            byte* menu = (byte*)info;
            if (!_trackingReady())
            {
                _displayHook!.OriginalFunction(info);
                return;
            }

            if ((*(uint*)(menu + Flags) & 1) != 0)
            {
                if (TryGetSelectedRow(info, out int row) && _rowCopy[row] != PlainRow)
                {
                    t_describeItem = _rowItem[row];
                    t_describeEffect = _rowEffect[row];
                    t_describing = true;
                }
            }
            else
            {
                ushort character = *(ushort*)(menu + Party + 2 * *(short*)(menu + SelectedPartyMember));
                ushort slot = *(ushort*)(menu + SelectedEquipmentType);
                if (slot < 3 && character >= 1 && character < EquipmentRegistry.Characters)
                {
                    t_describeItem = _getEquipment(character, slot);
                    t_describeEffect = _registry.GetEquippedEffect(character * EquipmentRegistry.Slots + slot);
                    t_describing = EquipmentRegistry.IsTracked(t_describeItem);
                }
            }
        }
        catch (Exception ex)
        {
            t_describing = false;
            Utils.LogError("Equip screen description lookup failed", ex);
        }

        try
        {
            _displayHook!.OriginalFunction(info);
        }
        finally
        {
            t_describing = false;
        }
    }

    [Function(CallingConventions.Microsoft)]
    private delegate void SetupItemsDelegate(nint info);

    [Function(CallingConventions.Microsoft)]
    private delegate ulong ChangeEquippedDelegate(nint info, nint state);

    [Function(CallingConventions.Microsoft)]
    private delegate void DisplayDelegate(nint info);
}
