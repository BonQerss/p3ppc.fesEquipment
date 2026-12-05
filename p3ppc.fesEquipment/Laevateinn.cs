using System.Runtime.InteropServices;
using CriFs.V2.Hook.Interfaces;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.Enums;
using Reloaded.Hooks.Definitions.X64;
using IReloadedHooks = Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks;

namespace p3ppc.fesEquipment;

internal unsafe class Laevateinn
{
    private const int ModelType = 0xE4;
    private const int ModelId = 0xE6;
    private const int EffectQueues = 0xBC8;
    private const int FieldWeapon = 10;
    private const int Sword = 0x17;
    private const string NoFire = "Laevateinn has no fire";

    private readonly byte[] _fireBytes;
    private readonly nint _fire;
    private IAsmHook? _battleHook;
    private IHook<GetInitBinFileDelegate>? _getInitBinFileHook;
    private IHook<DrawModelDelegate>? _drawModelHook;
    private nint _fieldEffectQueues;
    private bool _handedOver;
    private bool _movedAfterMap;

    internal Laevateinn(IReloadedHooks hooks, ICriFsRedirectorApi criFs, string folder)
    {
        string model = Path.Combine(folder, "wp017.GMO");
        string effect = Path.Combine(folder, "LAEVATEINN.EPL");
        _fireBytes = File.ReadAllBytes(effect);
        _fire = Marshal.AllocHGlobal(_fireBytes.Length);
        Marshal.Copy(_fireBytes, 0, _fire, _fireBytes.Length);

        criFs.AddBindCallback(bind =>
        {
            Bind(bind, @"R2\model\weapon\wp017.GMO", model);
            Bind(bind, @"R2\model\effect\LAEVATEINN.EPL", effect);
        });

        nint path = Marshal.StringToHGlobalAnsi("model/effect/LAEVATEINN.EPL");

        // Battle weapons always load ROKET.EPL for the sword's effect helper, so they get the fire instead
        Utils.SigScan("66 41 83 BE E4 00 00 00 07 75 ?? 31 D2 48 8D 0D ?? ?? ?? ?? E8", "the weapon effect load", address =>
        {
            string[] asm =
            {
                "use64",
                $"cmp word [r14+{ModelId}], {Sword}",
                "jne done",
                $"mov rcx, {path}",
                "label done",
            };
            _battleHook = hooks.CreateAsmHook(asm, address + 20, AsmHookBehaviour.ExecuteFirst).Activate();
        }, NoFire);

        Utils.SigScan("48 89 5C 24 18 55 56 57 41 56 41 57 48 81 EC 40 02 00 00 48 8B 05 ?? ?? ?? ?? 48 31 E0 48 89 84 24 30 02 00 00 48 89 CF 48 89 D3 48 8D 0D", "GetInitBinFile", address =>
        {
            _getInitBinFileHook = hooks.CreateHook<GetInitBinFileDelegate>(GetInitBinFile, address).Activate();
        }, NoFire);

        // Gives the field sword the field's own effect queues, otherwise the dungeon map draws over the fire
        Utils.SigScan("F6 47 28 02 74 ?? 48 8B 97 68 01 00 00 48 8D 0D ?? ?? ?? ?? E8", "the field effect queues", address =>
        {
            _fieldEffectQueues = address + 20 + *(int*)(address + 16);
        }, NoFire);

        Utils.SigScan("40 53 41 54 48 83 EC 48 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 44 24 28 4C 8B E1 48 8B DA 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 8B 83 E8 00 00 00 0F BA E0 0C", "the model draw", address =>
        {
            _drawModelHook = hooks.CreateHook<DrawModelDelegate>(DrawModel, address).Activate();
        }, NoFire);
    }

    // Added after every mod's own copy, so this one wins
    private static void Bind(ICriFsRedirectorApi.BindContext bind, string key, string file)
    {
        if (!bind.RelativePathToFileMap.TryGetValue(key, out var files))
        {
            files = new List<ICriFsRedirectorApi.BindFileInfo>();
            bind.RelativePathToFileMap[key] = files;
        }
        files.Add(new ICriFsRedirectorApi.BindFileInfo { FullPath = file, ModId = "p3ppc.fesEquipment", LastWriteTime = File.GetLastWriteTimeUtc(file) });
    }

    private nint GetInitBinFile(nint path, int* size)
    {
        var file = _getInitBinFileHook!.OriginalFunction(path, size);
        if (file != 0 || path <= 1 || !string.Equals(Marshal.PtrToStringAnsi(path), "model/pack/ROKI.EPL", StringComparison.OrdinalIgnoreCase))
        {
            return file;
        }

        if (!_handedOver)
        {
            Utils.Log("Gave the field Laevateinn its fire effect.");
            _handedOver = true;
        }
        if (size != null)
        {
            *size = _fireBytes.Length;
        }
        return _fire;
    }

    private void DrawModel(nint queue, nint model)
    {
        if (_fieldEffectQueues != 0 && *(ushort*)(model + ModelType) == FieldWeapon && *(ushort*)(model + ModelId) == Sword
            && *(nint*)(model + EffectQueues) != _fieldEffectQueues)
        {
            *(nint*)(model + EffectQueues) = _fieldEffectQueues;
            if (!_movedAfterMap)
            {
                Utils.Log("Moved the field Laevateinn's fire after the dungeon map.");
                _movedAfterMap = true;
            }
        }
        _drawModelHook!.OriginalFunction(queue, model);
    }

    [Function(CallingConventions.Microsoft)]
    private delegate nint GetInitBinFileDelegate(nint path, int* size);

    [Function(CallingConventions.Microsoft)]
    private delegate void DrawModelDelegate(nint queue, nint model);
}
