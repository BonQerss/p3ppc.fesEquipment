using p3ppc.fesEquipment.Configuration;
using Reloaded.Memory.Sigscan.Definitions;
using Reloaded.Memory.SigScan.ReloadedII.Interfaces;
using Reloaded.Mod.Interfaces;
using System.Diagnostics;

namespace p3ppc.fesEquipment;

internal static unsafe class Utils
{
    private const string LogPrefix = "[FES Equipment]";

    private static ILogger _logger = null!;
    private static Config _config = null!;
    private static IStartupScanner _startupScanner = null!;
    private static IScannerFactory? _scannerFactory;
    private static int _moduleSize;

    internal static nint BaseAddress { get; private set; }

    internal static bool Initialise(ILogger logger, Config config, IModLoader modLoader)
    {
        _logger = logger;
        _config = config;

        using var thisProcess = Process.GetCurrentProcess();
        BaseAddress = thisProcess.MainModule!.BaseAddress;
        _moduleSize = thisProcess.MainModule!.ModuleMemorySize;

        var startupScannerController = modLoader.GetController<IStartupScanner>();
        if (startupScannerController == null || !startupScannerController.TryGetTarget(out var startupScanner) || startupScanner == null)
        {
            LogError("Reloaded SigScan is not ready, so the mod stopped.");
            return false;
        }

        _startupScanner = startupScanner;
        modLoader.GetController<IScannerFactory>()?.TryGetTarget(out _scannerFactory);
        return true;
    }

    internal static void UpdateConfig(Config config) => _config = config;

    internal static void Log(string message) => _logger.WriteLine($"{LogPrefix} {message}");

    internal static void LogDebug(string message)
    {
        if (_config.DebugEnabled)
        {
            _logger.WriteLine($"{LogPrefix} {message}");
        }
    }

    internal static void LogError(string message, Exception exception) => _logger.WriteLine($"{LogPrefix} ERROR: {message}: {exception.Message}", System.Drawing.Color.Red);

    internal static void LogError(string message) => _logger.WriteLine($"{LogPrefix} ERROR: {message}", System.Drawing.Color.Red);

    internal static void SigScan(string pattern, string name, Action<nint> action, string failure = "the mod stays inactive")
    {
        _startupScanner.AddMainModuleScan(pattern, result =>
        {
            if (!result.Found)
            {
                LogError($"Unable to find {name}; {failure}.");
                return;
            }

            try
            {
                action(result.Offset + BaseAddress);
            }
            catch (Exception ex)
            {
                LogError($"Failed to initialise {name}", ex);
            }
        });
    }

    internal static void SigScanAll(string pattern, string name, Action<nint> action)
    {
        SigScan(pattern, name, first =>
        {
            action(first);

            if (_scannerFactory == null)
            {
                LogDebug($"{name}: scanner factory unavailable, only the first match is hooked.");
                return;
            }

            var scanner = _scannerFactory.CreateScanner((byte*)BaseAddress, _moduleSize);
            int offset = (int)(first - BaseAddress) + 1;
            while (offset < _moduleSize)
            {
                var result = scanner.FindPattern(pattern, offset);
                if (!result.Found)
                {
                    break;
                }

                action(BaseAddress + result.Offset);
                offset = result.Offset + 1;
            }
        });
    }

    internal static nuint GetGlobalAddress(nint ptrAddress)
    {
        return (nuint)(*(int*)ptrAddress + ptrAddress + 4);
    }
}
