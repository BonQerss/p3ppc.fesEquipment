using CriFs.V2.Hook.Interfaces;
using p3ppc.fesEquipment.Configuration;
using p3ppc.fesEquipment.Template;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using Reloaded.Mod.Interfaces;
using System.Diagnostics;
using IReloadedHooks = Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks;

namespace p3ppc.fesEquipment;

public unsafe class Mod : ModBase
{
    private readonly IModLoader _modLoader;
    private readonly IReloadedHooks _hooks = null!;
    private Config _configuration;

    private readonly SnapshotStore _store = null!;
    private readonly EquipmentRegistry _registry = null!;
    private readonly EquipMenu _equipMenu = null!;
    private Timer? _timer;

    private IHook<GetCharacterEquipmentDelegate>? _getCharacterEquipmentHook;
    private IHook<GetItemPassiveDelegate>? _getItemPassiveHook;
    private FusedWeaponSlotDelegate? _fusedWeaponSlot;
    private IHook<SetItemNumDelegate>? _setItemNumHook;
    private Laevateinn? _laevateinn;
    private readonly List<IHook<SetCharacterEquipmentDelegate>> _setCharacterEquipmentHooks = new();
    private byte* _itemCounts;
    private byte** _itemTable;
    private bool _naginatasAdded;
    private volatile bool _ready;

    // The game reads which item is in a slot right before asking for its effect, so the slot is remembered between the two calls
    [ThreadStatic] private static bool t_pairValid;
    [ThreadStatic] private static ushort t_pairItem;
    [ThreadStatic] private static int t_pairIndex;
    [ThreadStatic] private static long t_pairTime;
    private static readonly long PairWindow = Stopwatch.Frequency * 2 / 1000;

    private const ushort RandomEffectText = 130;
    [ThreadStatic] private static bool t_describing;
    private IHook<RenderItemDescriptionDelegate>? _renderItemDescriptionHook;
    private IHook<RenderShopItemDelegate>? _renderShopItemHook;
    private IHook<RenderShopItemDelegate>? _renderAntiqueItemHook;

    public Mod(ModContext context)
    {
        _modLoader = context.ModLoader;
        _configuration = context.Configuration;

        if (!Utils.Initialise(context.Logger, _configuration, _modLoader))
        {
            return;
        }

        if (context.Hooks == null)
        {
            Utils.LogError("Reloaded Hooks is not ready; enable the shared hooks mod.");
            return;
        }

        _hooks = context.Hooks;
        string modDir = _modLoader.GetDirectoryForModId(context.ModConfig.ModId);
        if (_configuration.LaevateinnFlames)
        {
            StartLaevateinn(modDir);
        }

        if (!FesTables.Load(FindTable(modDir, Path.Combine("P3F", "EVENT", "ITEMTBL.BIN"))))
        {
            Utils.LogError("No FES effect pools loaded; the mod stays inactive.");
            return;
        }

        string journal = Path.Combine(_modLoader.GetModConfigDirectory(context.ModConfig.ModId), "equipment.journal");
        _store = new SnapshotStore(journal);
        _store.Load();
        _registry = new EquipmentRegistry(_store, _configuration);
        _equipMenu = new EquipMenu(_registry, () => _ready, (character, slot) => _getCharacterEquipmentHook!.OriginalFunction(character, slot));
        _equipMenu.Initialise(_hooks, () =>
        {
            if (_equipMenu.Ready)
            {
                Utils.LogDebug("Equip menu hooks ready.");
            }
        });

        Utils.SigScan("48 89 05 ?? ?? ?? ?? 44 89 C2", "Item Table", address =>
        {
            _itemTable = (byte**)Utils.GetGlobalAddress(address + 3);
        });

        Utils.SigScan("48 89 5C 24 ?? 57 48 83 EC 20 0F B7 F9 48 0F BF DA", "GetCharacterEquipment", address =>
        {
            _getCharacterEquipmentHook = _hooks.CreateHook<GetCharacterEquipmentDelegate>(GetCharacterEquipment, address).Activate();
            CheckReady();
        });

        Utils.SigScan("48 89 5C 24 ?? 57 48 83 EC 20 0F B7 F9 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 0F B7 CF E8 ?? ?? ?? ?? 48 63 D8 85 C0 78 ?? 83 FB 1E 7C ?? 8B 15 ?? ?? ?? ?? 48 8D 0D ?? ?? ?? ?? FF C2 E8", "GetItemPassive", address =>
        {
            // Finds the item's slot in the Nihil weapon table, -1 for every other item
            _fusedWeaponSlot = _hooks.CreateWrapper<FusedWeaponSlotDelegate>(address + 33 + *(int*)(address + 29), out _);
            _getItemPassiveHook = _hooks.CreateHook<GetItemPassiveDelegate>(GetItemPassive, address).Activate();
            CheckReady();
        });

        Utils.SigScan("48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 60 0F B7 D9 0F 29 74 24 50 48 8D 0D ?? ?? ?? ?? 0F 28 F3 44 89 C7 89 D6 E8", "RenderItemDescription", address =>
        {
            _renderItemDescriptionHook = _hooks.CreateHook<RenderItemDescriptionDelegate>(RenderItemDescription, address).Activate();
        });

        // The shops draw their own effect line instead of using the description box
        Utils.SigScan("48 8B C4 56 57 41 54 41 56 41 57 48 81 EC C0 00 00 00", "RenderShopItem", address =>
        {
            _renderShopItemHook = _hooks.CreateHook<RenderShopItemDelegate>(task => Describing(() => _renderShopItemHook!.OriginalFunction(task)), address).Activate();
        });

        Utils.SigScan("48 8B C4 48 89 58 10 48 89 70 18 48 89 78 20 55 41 54 41 55 41 56 41 57 48 8D 6C 24 90 48 81 EC 70 01 00 00 0F 29 70 C8 0F 29 78 B8 44 0F 29 40 A8 44 0F 29 48 98 44 0F 29 50 88 44 0F 29 98 78 FF FF FF 44 0F 29 A0 68 FF FF FF 44 0F 29 A8 58 FF FF FF 44 0F 29 B0 48 FF FF FF 44 0F 29 B8 38 FF FF FF 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 45 C0 48 8B D9", "RenderAntiqueItem", address =>
        {
            _renderAntiqueItemHook = _hooks.CreateHook<RenderShopItemDelegate>(task => Describing(() => _renderAntiqueItemHook!.OriginalFunction(task)), address).Activate();
        });

        Utils.SigScan("48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 20 0F B7 F9 0F B6 DA 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? BA 63 00 00 00", "SetItemNum", address =>
        {
            byte* code = (byte*)address;
            if (code[50] != 0x48 || code[51] != 0x8D || code[52] != 0x35 || code[61] != 0x88 || code[62] != 0x94 || code[63] != 0x30)
            {
                Utils.LogError("SetItemNum does not have the expected layout; the mod stays inactive.");
                return;
            }

            _itemCounts = (byte*)Utils.GetGlobalAddress(address + 53) + *(int*)(address + 64);
            _setItemNumHook = _hooks.CreateHook<SetItemNumDelegate>(SetItemNum, address).Activate();
            CheckReady();
        });

        // P3P has two copies of this function
        Utils.SigScanAll("48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 20 0F B7 F1 48 0F BF DA 48 8D 0D ?? ?? ?? ?? 41 0F B7 F8", "SetCharacterEquipment", address =>
        {
            int index = _setCharacterEquipmentHooks.Count;
            SetCharacterEquipmentDelegate handler = (character, type, item) => SetCharacterEquipment(index, character, type, item);
            // Added to the list before activating so the handler can always reach its original
            var hook = _hooks.CreateHook(handler, address);
            _setCharacterEquipmentHooks.Add(hook);
            hook.Activate();
            Utils.LogDebug($"SetCharacterEquipment body {index + 1} hooked.");
            CheckReady();
        });

        _timer = new Timer(_ =>
        {
            try
            {
                if (_ready && _registry.HasPending)
                {
                    _registry.Tick();
                }
            }
            catch (Exception ex)
            {
                Utils.LogError("Equipment tracking failed", ex);
            }
        }, null, 50, 50);
    }

    private void StartLaevateinn(string modDir)
    {
        var controller = _modLoader.GetController<ICriFsRedirectorApi>();
        if (controller == null || !controller.TryGetTarget(out var criFs) || criFs == null)
        {
            Utils.LogError("CRI FS Hook isn't loaded, so Laevateinn has no fire.");
            return;
        }

        try
        {
            _laevateinn = new Laevateinn(_hooks, criFs, Path.Combine(modDir, "Laevateinn"));
        }
        catch (Exception ex)
        {
            Utils.LogError("Laevateinn has no fire", ex);
        }
    }

    // Another mod can ship its own P3F table at the same path, the last one loaded wins
    private string FindTable(string modDir, string path)
    {
        string found = Path.Combine(modDir, path);
        foreach (var mod in _modLoader.GetActiveMods())
        {
            string candidate = Path.Combine(_modLoader.GetDirectoryForModId(mod.Generic.ModId), path);
            if (File.Exists(candidate))
            {
                found = candidate;
            }
        }

        if (!found.StartsWith(modDir))
        {
            Utils.Log($"Using {path} from {found}.");
        }
        return found;
    }

    private void CheckReady()
    {
        if (_ready || _getCharacterEquipmentHook == null || _getItemPassiveHook == null || _setItemNumHook == null || _setCharacterEquipmentHooks.Count == 0)
        {
            return;
        }

        _registry.Attach(_itemCounts, (character, slot) => _getCharacterEquipmentHook.OriginalFunction((ushort)character, (ushort)slot));
        _ready = true;
        Utils.Log($"Ready. {FesTables.ItemPool.Count} items roll FES effects from {FesTables.Pools.Count} pools; {_store.Count} recorded inventory states.");
    }

    private ushort GetCharacterEquipment(ushort character, ushort type)
    {
        if (!_naginatasAdded && _ready && _itemTable != null && *_itemTable != null)
        {
            _naginatasAdded = true;
            lock (_registry.Sync)
            {
                Utils.Log($"{FesTables.AddNaginatas(*_itemTable)} naginatas roll like their Makoto swords.");
            }
        }

        ushort item = _getCharacterEquipmentHook!.OriginalFunction(character, type);
        if (!_ready || type > 2 || character < 1 || character >= EquipmentRegistry.Characters)
        {
            return item;
        }

        _registry.FullCheck(false);

        t_pairValid = EquipmentRegistry.IsTracked(item);
        if (t_pairValid)
        {
            t_pairItem = item;
            t_pairIndex = character * EquipmentRegistry.Slots + type;
            t_pairTime = Stopwatch.GetTimestamp();
        }

        return item;
    }

    private ushort GetItemPassive(ushort item)
    {
        if (EquipMenu.TryGetDescriptionEffect(item, out ushort described))
        {
            t_pairValid = false;
            return described;
        }

        if (t_describing && _ready && _configuration.RollEffects && EquipmentRegistry.IsTracked(item))
        {
            return RandomEffectText;
        }

        if (t_pairValid)
        {
            t_pairValid = false;
            if (t_pairItem == item && Stopwatch.GetTimestamp() - t_pairTime < PairWindow)
            {
                ushort effect = _registry.GetEquippedEffect(t_pairIndex);
                if (effect != EquipmentRegistry.Default)
                {
                    return effect;
                }
            }
        }

        // Nihil weapons get their effect from the fused Persona
        ushort passive = _getItemPassiveHook!.OriginalFunction(item);
        if (FesTables.FixedEffect.TryGetValue(item, out byte fes) && fes != passive
            && (fes == 0 ? _configuration.RemovePortableEffects : _configuration.RestoreChangedEffects) && _fusedWeaponSlot!(item) < 0)
        {
            return fes;
        }

        return passive;
    }

    private void RenderItemDescription(ushort item, int x, int y, float unused, int color, int p6, int p7) =>
        Describing(() => _renderItemDescriptionHook!.OriginalFunction(item, x, y, unused, color, p6, p7));

    private static void Describing(Action render)
    {
        bool previous = t_describing;
        t_describing = true;
        try
        {
            render();
        }
        finally
        {
            t_describing = previous;
        }
    }

    private void SetItemNum(short itemId, byte num)
    {
        ushort item = (ushort)itemId;
        if (!_ready || item >= EquipmentRegistry.ItemCount)
        {
            _setItemNumHook!.OriginalFunction(itemId, num);
            return;
        }

        lock (_registry.Sync)
        {
            _registry.CountChanging(item);
            int old = _itemCounts[item];
            _setItemNumHook!.OriginalFunction(itemId, num);
            _registry.CountChanged(item, old, _itemCounts[item]);
        }
    }

    private void SetCharacterEquipment(int hook, ushort character, ushort type, ushort item)
    {
        var original = _setCharacterEquipmentHooks[hook].OriginalFunction;
        if (!_ready || type >= EquipmentRegistry.Slots || character < 1 || character >= EquipmentRegistry.Characters)
        {
            original(character, type, item);
            return;
        }

        lock (_registry.Sync)
        {
            ushort old = _getCharacterEquipmentHook!.OriginalFunction(character, type);
            _registry.EquipChanging(character, type, old);
            original(character, type, item);
            _registry.EquipChanged(character, type, old, item);
        }
    }

    public override void ConfigurationUpdated(Config configuration)
    {
        _configuration = configuration;
        Utils.UpdateConfig(configuration);
        _registry?.UpdateConfig(configuration);
    }

    [Function(CallingConventions.Microsoft)]
    private delegate ushort GetCharacterEquipmentDelegate(ushort character, ushort type);

    [Function(CallingConventions.Microsoft)]
    private delegate void SetCharacterEquipmentDelegate(ushort character, ushort type, ushort item);

    [Function(CallingConventions.Microsoft)]
    private delegate void SetItemNumDelegate(short itemId, byte num);

    [Function(CallingConventions.Microsoft)]
    private delegate ushort GetItemPassiveDelegate(ushort itemId);

    [Function(CallingConventions.Microsoft)]
    private delegate int FusedWeaponSlotDelegate(ushort itemId);

    [Function(CallingConventions.Microsoft)]
    private delegate void RenderShopItemDelegate(nint task);

    [Function(CallingConventions.Microsoft)]
    private delegate void RenderItemDescriptionDelegate(ushort item, int x, int y, float unused, int color, int p6, int p7);

#pragma warning disable CS8618
    public Mod() { }
#pragma warning restore CS8618
}
