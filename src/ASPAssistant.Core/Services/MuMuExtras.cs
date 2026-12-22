using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace ASPAssistant.Core.Services;

public sealed record MuMuExtrasSettings(string Path, int Index, string Library, string Config);

public static class MuMuExtras
{
    public static MuMuExtrasSettings? Resolve(EmulatorDevice device, Func<string, bool>? exists = null,
        Func<string, string>? readManager = null)
    {
        if (device.Kind != "mumu" || device.GamePackage is null) return null;
        exists ??= File.Exists;
        var config = JsonNode.Parse(device.Config)!.AsObject();
        var extras = config["extras"] as JsonObject;
        var mumu = extras?["mumu"] as JsonObject;
        var root = mumu?["path"]?.GetValue<string>();
        var index = mumu?["index"]?.GetValue<int>() ?? 0;
        var library = mumu?["lib"]?.GetValue<string>();
        static string? FindLibrary(string directory, string? adbDir, Func<string, bool> fileExists, out bool isTopLevel)
        {
            var nxMain = System.IO.Path.Combine(directory, "nx_main", "sdk", "external_renderer_ipc.dll");
            if (fileExists(nxMain))
            {
                isTopLevel = true;
                return nxMain;
            }
            if (adbDir is not null)
            {
                var nxDevicePrefix = System.IO.Path.Combine(directory, "nx_device") + System.IO.Path.DirectorySeparatorChar;
                if (adbDir.StartsWith(nxDevicePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var adbSdk = System.IO.Path.Combine(adbDir, "sdk", "external_renderer_ipc.dll");
                    if (fileExists(adbSdk))
                    {
                        isTopLevel = true;
                        return adbSdk;
                    }
                }
            }
            string[] fallbackCandidates =
            [
                System.IO.Path.Combine(directory, "shell", "sdk", "external_renderer_ipc.dll"),
                System.IO.Path.Combine(directory, "sdk", "external_renderer_ipc.dll")
            ];
            isTopLevel = false;
            return fallbackCandidates.FirstOrDefault(fileExists);
        }
        static string? FindManager(string? startDir, Func<string, bool> fileExists)
        {
            var dir = startDir;
            for (var level = 0; level <= 3 && dir is not null; level++)
            {
                var found = new[]
                {
                    System.IO.Path.Combine(dir, "MuMuManager.exe"),
                    System.IO.Path.Combine(dir, "nx_main", "MuMuManager.exe"),
                    System.IO.Path.Combine(dir, "shell", "MuMuManager.exe")
                }.FirstOrDefault(fileExists);
                if (found is not null) return found;
                dir = System.IO.Path.GetDirectoryName(dir);
            }
            return null;
        }
        var adbDir = System.IO.Path.GetDirectoryName(device.AdbPath);
        if (root is null)
        {
            var candidate = adbDir;
            string? fallbackRoot = null;
            string? fallbackLibrary = null;
            for (var level = 0; level <= 3 && candidate is not null; level++)
            {
                var lib = FindLibrary(candidate, adbDir, exists, out var isTopLevel);
                if (lib is not null)
                {
                    if (isTopLevel)
                    {
                        root = candidate;
                        library = lib;
                        break;
                    }
                    if (fallbackRoot is null)
                    {
                        fallbackRoot = candidate;
                        fallbackLibrary = lib;
                    }
                }
                candidate = System.IO.Path.GetDirectoryName(candidate);
            }
            root ??= fallbackRoot;
            library ??= fallbackLibrary;
            if (root is null || library is null) return null;
            var manager = FindManager(root, exists) ?? FindManager(adbDir, exists);
            int? managerIndex = null;
            if (manager is not null)
            {
                var output = readManager is not null ? readManager(manager)
                    : System.Text.Encoding.UTF8.GetString(EmulatorDisplay.RunAdb(
                        device with { AdbPath = manager }, ["info", "-v", "all"]).Output);
                if (!string.IsNullOrWhiteSpace(output))
                    managerIndex = FindManagerIndex(JsonNode.Parse(output), device.Serial.Split(':').Last());
            }
            // 管理器未提供匹配实例时，按 NX 端口布局推断。
            if (!int.TryParse(device.Serial.Split(':').Last(), out var port)
                || (managerIndex is null && (port < 16384 || port > 65535 || (port - 16384) % 32 != 0))) return null;
            index = managerIndex ?? (port - 16384) / 32;
        }
        library ??= FindLibrary(root, adbDir, exists, out _);
        if (library is null) return null;
        if (extras is null) config["extras"] = extras = new JsonObject();
        if (mumu is null) extras["mumu"] = mumu = new JsonObject();
        mumu["enable"] = true;
        mumu["path"] = root;
        mumu["index"] = index;
        mumu["app_package"] = device.GamePackage;
        mumu["app_cloned_index"] = 0;
        return new(root, index, library, config.ToJsonString());
    }

    private static int? FindManagerIndex(JsonNode? node, string port)
    {
        if (node is JsonObject obj)
        {
            if (obj["adb_port"]?.ToString() == port && int.TryParse(obj["index"]?.ToString(), out var index))
                return index;
            foreach (var child in obj)
                if (FindManagerIndex(child.Value, port) is { } found) return found;
        }
        if (node is JsonArray array)
            foreach (var child in array)
                if (FindManagerIndex(child, port) is { } found) return found;
        return null;
    }

    // 仅在创建控制器前调用；异常由截图候选的失败去重统一记录。
    public static string Prepare(EmulatorDevice device, MuMuExtrasSettings settings,
        Func<MuMuExtrasSettings, string, int>? query = null)
    {
        var display = (query ?? QueryDisplay)(settings, device.GamePackage!);
        if (display < 0 || (display == 0 && device.DisplayId != 0))
            throw new IOException($"nemu_get_display_id={display}; dumpsys display={device.DisplayId}");
        return settings.Config;
    }

    // 签名依据 EmulatorExtras 54d3a3a 的 MuMu SDK 头文件：int 句柄、UTF-16 路径、UTF-8 包名。
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Connect([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetDisplay(int handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string package, int clone);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Disconnect(int handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CaptureDisplay(int handle, int displayId, int bufferSize, out int width, out int height, IntPtr pixels);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FingerTouchDown(int handle, int displayId, int fingerId, int x, int y);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FingerTouchUp(int handle, int displayId, int fingerId);

    private static readonly int[] MinInputVersion = [6, 3, 2, 0];

    /// <summary>参考 MAA MumuExtras::check_input_version：低于 6.3.2.0 的 MuMu 外部渲染器触控行为异常。</summary>
    public static bool IsInputVersionSupported(string? versionText)
    {
        if (string.IsNullOrWhiteSpace(versionText)) return false;
        var parts = versionText.Trim().Split('.');
        for (int i = 0; i < MinInputVersion.Length; i++)
        {
            int value = 0;
            if (i < parts.Length && !int.TryParse(parts[i], out value)) return false;
            if (value != MinInputVersion[i]) return value > MinInputVersion[i];
        }
        return true;
    }

    public static bool CheckInputVersion(MuMuExtrasSettings settings, Func<string, bool>? exists = null,
        Func<string, string>? readVersion = null)
    {
        exists ??= File.Exists;
        string? manager = new[]
        {
            System.IO.Path.Combine(settings.Path, "nx_main", "MuMuManager.exe"),
            System.IO.Path.Combine(settings.Path, "shell", "MuMuManager.exe"),
            System.IO.Path.Combine(settings.Path, "MuMuManager.exe")
        }.FirstOrDefault(exists);
        if (manager is null) return false;
        try
        {
            string output = readVersion is not null
                ? readVersion(manager)
                : System.Text.Encoding.UTF8.GetString(EmulatorDisplay.RunAdb(
                    new EmulatorDevice("MuMu", manager, "", "{}", "mumu"), ["version"]).Output);
            if (string.IsNullOrWhiteSpace(output)) return false;
            var node = JsonNode.Parse(output) as JsonObject;
            var version = node?["version"]?.GetValue<string>();
            return IsInputVersionSupported(version);
        }
        catch { return false; }
    }

    public static int QueryDisplay(MuMuExtrasSettings settings, string package)
    {
        var library = NativeLibrary.Load(settings.Library);
        try
        {
            var connect = Marshal.GetDelegateForFunctionPointer<Connect>(NativeLibrary.GetExport(library, "nemu_connect"));
            var query = Marshal.GetDelegateForFunctionPointer<GetDisplay>(NativeLibrary.GetExport(library, "nemu_get_display_id"));
            var disconnect = Marshal.GetDelegateForFunctionPointer<Disconnect>(NativeLibrary.GetExport(library, "nemu_disconnect"));
            var handle = connect(settings.Path, settings.Index);
            if (handle <= 0) throw new IOException($"nemu_connect={handle}");
            try { return query(handle, package, 0); }
            finally { disconnect(handle); }
        }
        finally { NativeLibrary.Free(library); }
    }

    /// <summary>参考 MAA MumuExtras 直连触控会话：亚毫秒级 IPC 注入，不抢鼠标、支持后台与多屏。</summary>
    public sealed class TouchSession : IDisposable
    {
        private IntPtr _library;
        private int _handle;
        private readonly int _displayId;
        private readonly Disconnect _disconnect;
        private readonly FingerTouchDown _touchDown;
        private readonly FingerTouchUp _touchUp;
        private bool _disposed;

        public int Width { get; }
        public int Height { get; }
        public int DisplayId => _displayId;

        private TouchSession(IntPtr library, int handle, int displayId, int width, int height,
            Disconnect disconnect, FingerTouchDown touchDown, FingerTouchUp touchUp)
        {
            _library = library;
            _handle = handle;
            _displayId = displayId;
            Width = width;
            Height = height;
            _disconnect = disconnect;
            _touchDown = touchDown;
            _touchUp = touchUp;
        }

        public static TouchSession? TryOpen(MuMuExtrasSettings settings, string package, int expectedWidth, int expectedHeight)
        {
            if (!CheckInputVersion(settings)) return null;
            IntPtr library = IntPtr.Zero;
            int handle = 0;
            Disconnect? disconnect = null;
            try
            {
                library = NativeLibrary.Load(settings.Library);
                if (!NativeLibrary.TryGetExport(library, "nemu_connect", out var pConnect)
                    || !NativeLibrary.TryGetExport(library, "nemu_disconnect", out var pDisconnect)
                    || !NativeLibrary.TryGetExport(library, "nemu_capture_display", out var pCapture)
                    || !NativeLibrary.TryGetExport(library, "nemu_input_event_finger_touch_down", out var pDown)
                    || !NativeLibrary.TryGetExport(library, "nemu_input_event_finger_touch_up", out var pUp))
                {
                    NativeLibrary.Free(library);
                    return null;
                }
                var connect = Marshal.GetDelegateForFunctionPointer<Connect>(pConnect);
                disconnect = Marshal.GetDelegateForFunctionPointer<Disconnect>(pDisconnect);
                var capture = Marshal.GetDelegateForFunctionPointer<CaptureDisplay>(pCapture);
                var touchDown = Marshal.GetDelegateForFunctionPointer<FingerTouchDown>(pDown);
                var touchUp = Marshal.GetDelegateForFunctionPointer<FingerTouchUp>(pUp);

                handle = connect(settings.Path, settings.Index);
                if (handle <= 0) { NativeLibrary.Free(library); return null; }

                int displayId = 0;
                if (NativeLibrary.TryGetExport(library, "nemu_get_display_id", out var pGetDisplay))
                {
                    var getDisplay = Marshal.GetDelegateForFunctionPointer<GetDisplay>(pGetDisplay);
                    displayId = getDisplay(handle, package, 0);
                    if (displayId < 0) displayId = getDisplay(handle, "default", 0);
                    if (displayId < 0) displayId = 0;
                }

                // 与 MAA MumuController.cpp 一致：核对 display 原生分辨率与截图坐标系，不一致则宁可降级不乱点。
                int ret = capture(handle, displayId, 0, out int width, out int height, IntPtr.Zero);
                if (ret != 0 || width != expectedWidth || height != expectedHeight)
                {
                    AppLogger.Warn("MuMuTouch", $"display resolution mismatch: nemu={width}x{height} ret={ret} expected={expectedWidth}x{expectedHeight}");
                    disconnect(handle);
                    NativeLibrary.Free(library);
                    return null;
                }

                return new TouchSession(library, handle, displayId, width, height, disconnect, touchDown, touchUp);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("MuMuTouch", $"open failed: {ex.Message}");
                if (handle > 0 && disconnect is not null) try { disconnect(handle); } catch { }
                if (library != IntPtr.Zero) try { NativeLibrary.Free(library); } catch { }
                return null;
            }
        }

        // contact 从 0 开始，MuMu SDK finger_id 从 1 开始；MuMu 无独立 move，重复 touch_down 即可。
        public bool TouchDown(int contact, int x, int y) =>
            !_disposed && _touchDown(_handle, _displayId, contact + 1, x, y) == 0;

        public bool TouchMove(int contact, int x, int y) => TouchDown(contact, x, y);

        public bool TouchUp(int contact) =>
            !_disposed && _touchUp(_handle, _displayId, contact + 1) == 0;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_handle > 0)
            {
                try { _disconnect(_handle); } catch { }
                _handle = 0;
            }
            if (_library != IntPtr.Zero)
            {
                try { NativeLibrary.Free(_library); } catch { }
                _library = IntPtr.Zero;
            }
        }
    }
}
