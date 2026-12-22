// Modified for ASP Assistant Arknights on 2026-11-11; see NOTICE.
// 2026-11-12：MuMu 显示区域按实际截图比例映射。
// 2026-11-12：参考 PR #5，改为自动发现与来源选择，共享主窗口及画面区域；只保留截图控制器。
// 2026-11-14：按游戏所在 display 选择实例，非主屏显式指定 ADB 截图目标。
using ASPAssistant.Core.Interop;
using MaaFramework.Binding;
using MaaFramework.Binding.Buffers;

namespace ASPAssistant.Core.Services;

public sealed record GameConnectionState(string? Source = null, IntPtr Window = default,
    string? Problem = null, int Width = 0, int Height = 0);

public sealed class GameConnectionService : IDisposable
{
    public PcWindowCapture WindowCapture { get; } = new();
    private readonly object _gate = new();
    private readonly EmulatorCapture _capture = new();
    private (string Serial, int Display)? _loggedCapture;
    private MaaAdbController? _controller;
    private MaaAdbController? _inputController;
    private MuMuExtras.TouchSession? _mumuTouch;
    private (string Serial, int Display, int Width, int Height)? _inputSessionKey;
    private bool _mumuTouchDisabled;
    private bool _maaInputDisabled;
    private bool _extrasDisabled;
    private bool _usingExtras;
    private EmulatorDevice? _device;
    private IReadOnlyList<EmulatorDevice> _devices = [];
    private DateTime _discoverAfter, _retryAfter;
    private string _source = "auto", _serial = "", _adbAddress = "";
    private GameSourceSelection? _manualSelection;
    private bool _disposed;
    private GameConnectionState _state = new();
    public GameConnectionState State => Volatile.Read(ref _state);
    public EmulatorDevice? ConnectedDevice => Volatile.Read(ref _device);
    public string? ControlInputBackend { get; private set; }

    private void DisposeInputBackendsLocked()
    {
        _mumuTouch?.Dispose();
        _mumuTouch = null;
        _inputController?.Dispose();
        _inputController = null;
        _inputSessionKey = null;
        _mumuTouchDisabled = false;
        _maaInputDisabled = false;
        ControlInputBackend = null;
    }

    private void InvalidateInputBackends()
    {
        lock (_gate) DisposeInputBackendsLocked();
    }

    public Control.IGameInput CreateControlInput(EmulatorDevice device, GameConnectionState state)
    {
        lock (_gate)
        {
            int display = device.DisplayId ?? 0;
            var key = (device.Serial, display, state.Width, state.Height);
            if (_inputSessionKey != key)
            {
                DisposeInputBackendsLocked();
                _inputSessionKey = key;
            }
            bool safe = CrashGuard.AdbSafe || !MuMuFallback.IsLoopback(device.Serial);

            // 1. 优先 MuMu external_renderer_ipc 直连触控（参考 MAA MumuController，亚毫秒级、支持多屏）。
            if (!safe && !_mumuTouchDisabled && device.Kind == "mumu" && device.GamePackage is not null)
            {
                if (_mumuTouch is null)
                {
                    var settings = MuMuExtras.Resolve(device);
                    if (settings is not null)
                        _mumuTouch = MuMuExtras.TouchSession.TryOpen(settings, device.GamePackage, state.Width, state.Height);
                    if (_mumuTouch is null)
                        _mumuTouchDisabled = true;
                }
                if (_mumuTouch is not null)
                {
                    if (ControlInputBackend != "MuMuExtras")
                    {
                        ControlInputBackend = "MuMuExtras";
                        AppLogger.Info("Control", $"emulator input backend=MuMuExtras serial={device.Serial} display={_mumuTouch.DisplayId} size={state.Width}x{state.Height}");
                    }
                    return new Control.MuMuTouchGameInput(_mumuTouch, state.Width, state.Height, InvalidateInputBackends);
                }
            }

            // 2. 次选常驻 MaaAdbController（MaaTouch / Minitouch，参考 MAA，避免每次 move 启动 adb.exe）。
            if (!safe && !_maaInputDisabled && display == 0)
            {
                if (_inputController is null)
                {
                    try
                    {
                        var ctrl = new MaaAdbController(
                            device.AdbPath,
                            device.Serial,
                            AdbScreencapMethods.Encode,
                            AdbInputMethods.Maatouch | AdbInputMethods.MinitouchAndAdbKey | AdbInputMethods.AdbShell,
                            config: device.Config,
                            agentPath: Path.Combine(AppContext.BaseDirectory, "MaaAgentBinary"),
                            link: LinkOption.None);
                        ctrl.SetOption_ScreenshotUseRawSize(true);
                        if (ctrl.LinkStart().Wait() == MaaJobStatus.Succeeded)
                        {
                            _inputController = ctrl;
                        }
                        else
                        {
                            ctrl.Dispose();
                            _maaInputDisabled = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("Control", $"MaaTouch/Minitouch init failed, falling back to AdbShell: {ex.Message}");
                        _maaInputDisabled = true;
                    }
                }
                if (_inputController is not null)
                {
                    if (ControlInputBackend != "MaaTouch")
                    {
                        ControlInputBackend = "MaaTouch";
                        AppLogger.Info("Control", $"emulator input backend=MaaTouch serial={device.Serial} size={state.Width}x{state.Height}");
                    }
                    return new Control.MaaControllerGameInput(_inputController, state.Width, state.Height, InvalidateInputBackends);
                }
            }

            // 3. 兜底 ADB shell input（兼容桥接/非主屏等特殊场景）。
            if (ControlInputBackend != "AdbShell")
            {
                ControlInputBackend = "AdbShell";
                AppLogger.Info("Control", $"emulator input backend=AdbShell serial={device.Serial} display={display}");
            }
            return new Control.AdbGameInput(device.Serial, display, state.Width, state.Height, arguments =>
            {
                var result = EmulatorDisplay.RunAdb(device, arguments);
                if (result.ExitCode != 0) throw new Control.ControlLostException("模拟器输入失败：" + result.Error);
            });
        }
    }
    public bool IsAdb => State.Source is "mumu" or "ldplayer";
    public event Action<GameConnectionState>? Changed;

    public bool Configure(string source, string serial, string adbAddress = "", bool hideCaptureBorder = false)
    {
        lock (_gate)
        {
            WindowCapture.SetHideCaptureBorder(hideCaptureBorder);
            if (_source == source && _serial == serial && _adbAddress == adbAddress) return false;
            _source = source;
            _serial = serial;
            _adbAddress = adbAddress;
            _manualSelection = null;
            WindowCapture.Dispose();
            _controller?.Dispose();
            _controller = null;
            DisposeInputBackendsLocked();
            _extrasDisabled = false;
            _usingExtras = false;
            _device = null;
            _loggedCapture = null;
            _discoverAfter = _retryAfter = default;
            SetState(new());
            return true;
        }
    }

    public static IReadOnlyList<EmulatorDevice> DiscoverEmulatorDevices(bool useFallback = true)
    {
        using var found = MaaToolkit.Shared.AdbDevice.Find();
        var devices = found.Where(d => !d.Name.EndsWith("-LDPlayer", StringComparison.OrdinalIgnoreCase)
                && d.Name.Contains("mumu", StringComparison.OrdinalIgnoreCase))
            .Select(d => new EmulatorDevice(
                System.Text.RegularExpressions.Regex.Replace(d.Name, @"-MuMuPlayer\d*$", "",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                d.AdbPath, MuMuFallback.BridgedSerial(d.AdbSerial), d.Config,
                "mumu")).ToArray();
        var mumu = useFallback ? MuMuFallback.UseIfMissing(devices, MuMuFallback.DiscoverDevices) : devices;
        return mumu.Concat(LdPlayerWindows.DiscoverDevices()).ToArray();
    }

    public static IReadOnlyList<EmulatorWindow> FindEmulatorWindows()
    {
        using var windows = MaaToolkit.Shared.Desktop.Window.Find();
        return windows.Where(w => User32.IsWindowVisible(w.Handle)
                && IsEmbeddedGameWindow(w.Handle))
            .Select(w => new EmulatorWindow(w.Handle, w.Name)).ToArray();
    }

    private static bool IsEmbeddedGameWindow(IntPtr window)
    {
        var display = User32.FindChildWindow(window, "nemudisplay");
        return display != IntPtr.Zero && User32.GetAncestor(display, 2) == window;
    }

    public IntPtr FindGameWindow()
    {
        lock (_gate)
        {
            if (_disposed) return IntPtr.Zero;
            var selected = _adbAddress.Length > 0 && _source != "pc" ? FindManualSource()
                : GameSourceSelection.Find(_source, _serial, User32.FindArknightsWindow,
                FindEmulatorWindows, () =>
                {
                    // 设备发现会调用 ADB；窗口轮询不必每 100 毫秒重新发现。
                    if (DateTime.UtcNow >= _discoverAfter)
                    {
                        _discoverAfter = DateTime.UtcNow.AddSeconds(5);
                        try { _devices = DiscoverEmulatorDevices().Select(EmulatorDisplay.Inspect).ToArray(); }
                        catch { _devices = []; }
                    }
                    return _devices.Select(d => d.Kind == "ldplayer"
                        && !LdPlayerWindows.IsValid(d.Window, d.RenderWindow)
                        ? d with { Window = IntPtr.Zero, RenderWindow = IntPtr.Zero } : d).ToArray();
                });
            var previous = State;
            if (_device != selected.Device || previous.Source != selected.Source || previous.Window != selected.Window)
            {
                WindowCapture.Dispose();
                _controller?.Dispose();
                _controller = null;
                DisposeInputBackendsLocked();
                _extrasDisabled = false;
                _usingExtras = false;
                _device = selected.Device;
                _retryAfter = default;
                if (_device is null) _loggedCapture = null;
                SetState(new(selected.Source, selected.Window, selected.Problem));
            }
            else if (selected.Device is null)
                SetState(new(selected.Source, selected.Window, selected.Problem));
            return selected.Window;
        }
    }

    private GameSourceSelection FindManualSource()
    {
        if (_manualSelection is null || DateTime.UtcNow >= _discoverAfter)
        {
            _discoverAfter = DateTime.UtcNow.AddSeconds(5);
            IReadOnlyList<EmulatorDevice> devices;
            // 手动地址只需要发现 adb 路径，不执行 MuMu 回退中的默认端口连接。
            try { devices = DiscoverEmulatorDevices(useFallback: false).Where(d => File.Exists(d.AdbPath)).ToArray(); }
            catch { devices = []; }
            _manualSelection = GameSourceSelection.FindManual(_source, _adbAddress,
                _source == "ldplayer" ? [] : FindEmulatorWindows(), devices,
                MuMuFallback.FindRunningAdb, EmulatorDisplay.InspectManual);
        }
        return _manualSelection;
    }

    public RECT? GetViewport(IntPtr window)
    {
        if (window == IntPtr.Zero || User32.IsIconic(window)) return null;
        if (!IsAdb) return User32.GetClientRectScreen(window);
        var display = State.Source == "ldplayer" ? _device?.RenderWindow ?? IntPtr.Zero
            : User32.FindChildWindow(window, "nemudisplay");
        if (State.Source == "ldplayer" && !LdPlayerWindows.IsValid(window, display)) return null;
        var bounds = display == IntPtr.Zero ? null : User32.GetClientRectScreen(display);
        var state = State;
        return bounds is { Width: > 0, Height: > 0 } rect
            ? WindowGeometry.FitAspectRatio(rect, state.Width > 0 ? state.Width : 16,
                state.Height > 0 ? state.Height : 9) : null;
    }

    public string? CaptureMethod { get; private set; }

    public byte[]? CaptureAdbScreen(int maxWidth, Action<System.Drawing.Bitmap>? nativeFrame = null)
    {
        lock (_gate)
        {
            if (_disposed || _device is null || !IsAdb || DateTime.UtcNow < _retryAfter) return null;
            var method = _device.DisplayId == 0 ? "MaaFramework ADB auto" : "ADB non-primary display";
            try
            {
                using var image = new MaaImageBuffer();
                if (_device.DisplayId == 0)
                {
                    // 局域网地址（MuMu 桥接网络）连上后 MaaFramework 试截图方式时整个进程崩过（诊断包 44），
                    // 这种地址、以及这台电脑崩过一次以后，只用最基本的两种方式，且跳过 EmulatorExtras。
                    var safe = CrashGuard.AdbSafe || !MuMuFallback.IsLoopback(_device.Serial);
                    bool usedExtras = false;
                    if (!safe && !_extrasDisabled && _device.Kind == "mumu" && (_usingExtras || _controller is null))
                    {
                        try
                        {
                            CaptureExtrasInto(image);
                            _usingExtras = true;
                            method = "MuMu EmulatorExtras";
                            usedExtras = true;
                            CrashGuard.AdbLinked();
                        }
                        catch (Exception ex)
                        {
                            _capture.LogFailure(_device, "MuMu EmulatorExtras", "n/a", ex.Message);
                            _extrasDisabled = true;
                            _usingExtras = false;
                        }
                    }
                    if (!usedExtras)
                    {
                        if (_controller is null)
                        {
                            CrashGuard.AdbStarting();
                            _controller = new MaaAdbController(_device.AdbPath, _device.Serial,
                                safe ? AdbScreencapMethods.Encode | AdbScreencapMethods.EncodeToFileAndPull
                                    : AdbScreencapMethods.Encode | AdbScreencapMethods.EncodeToFileAndPull
                                        | AdbScreencapMethods.RawWithGzip | AdbScreencapMethods.RawByNetcat,
                                AdbInputMethods.AdbShell, config: safe ? "{}" : _device.Config,
                                agentPath: Path.Combine(AppContext.BaseDirectory, "MaaAgentBinary"), link: LinkOption.None);
                            if (_controller.LinkStart().Wait() != MaaJobStatus.Succeeded)
                            {
                                _capture.LogFailure(_device, method, "n/a", "LinkStart failed");
                                _controller.Dispose();
                                _controller = null;
                                _retryAfter = DateTime.UtcNow.AddSeconds(5);
                                SetState(State with { Problem = _adbAddress.Length > 0
                                    ? GameSourceSelection.ManualAdbProblem(_adbAddress)
                                    : _device.Kind == "ldplayer" ? GameSourceSelection.LdAdbProblem : GameSourceSelection.AdbProblem,
                                    Width = 0, Height = 0 });
                                return null;
                            }
                            _controller.SetOption_ScreenshotUseRawSize(true);
                        }
                        var status = _controller.Screencap().Wait();
                        if (status != MaaJobStatus.Succeeded) throw new IOException($"Screencap status={status}");
                        if (!_controller.GetCachedImage(image) || image.IsEmpty) throw new IOException("Cached image is empty");
                        CrashGuard.AdbLinked();
                    }
                }
                else
                {
                    var bytes = _capture.Capture(_device, EmulatorDisplay.RunAdb,
                        png => image.TrySetEncodedData(png) && !image.IsEmpty
                        && WindowGeometry.IsSupportedGameAspectRatio(image.Width, image.Height), out method, CaptureExtras);
                    if (bytes is null)
                    {
                        // 各候选方式已记录具体错误，不再追加一条笼统的失败日志。
                        CaptureFailed();
                        return null;
                    }
                }
                var capture = (Serial: _device.Serial, Display: _device.DisplayId!.Value);
                if (_loggedCapture != capture)
                {
                    AppLogger.Info(_device.DisplayName, $"serial={capture.Serial} display={capture.Display} capture={method}");
                    _loggedCapture = capture;
                }
                var width = image.Width;
                var height = image.Height;
                if (!WindowGeometry.IsSupportedGameAspectRatio(width, height))
                {
                    SetState(State with { Width = width, Height = height,
                        Problem = _device.Kind == "ldplayer"
                            ? $"雷电画面是 {width}×{height}，请在雷电设置 → 性能设置里把分辨率改成横屏 16:9（如 1920×1080）。"
                            : $"MuMu 画面是 {width}×{height}，请在模拟器设置里改成横屏 16:9（如 1920×1080）。" });
                    return null;
                }
                CaptureMethod = method;
                if (nativeFrame is not null && image.TryGetEncodedData(out byte[]? raw) && raw is not null)
                {
                    using var stream = new MemoryStream(raw);
                    using var bitmap = new System.Drawing.Bitmap(stream);
                    nativeFrame(bitmap);
                }
                if (width > maxWidth)
                    image.TryResize(maxWidth, (int)Math.Round(height * (double)maxWidth / width));
                if (!image.TryGetEncodedData(out byte[]? png) || png is null || png.Length == 0)
                    throw new IOException("Encoded image is empty");
                SetState(State with { Width = width, Height = height, Problem = null });
                return png;
            }
            catch (Exception ex)
            {
                _capture.LogFailure(_device, method, "n/a", ex.Message);
                CaptureFailed();
                return null;
            }
            void CaptureFailed()
            {
                _controller?.Dispose();
                _controller = null;
                DisposeInputBackendsLocked();
                _retryAfter = DateTime.UtcNow.AddSeconds(5);
                SetState(State with { Problem = _adbAddress.Length > 0
                    ? GameSourceSelection.ManualAdbProblem(_adbAddress)
                    : $"{_device.DisplayName}游戏画面截图失败，请在设置里导出诊断包反馈。", Width = 0, Height = 0 });
            }
        }
    }

    private void CaptureExtrasInto(MaaImageBuffer image)
    {
        try
        {
            if (_controller is null)
            {
                var settings = MuMuExtras.Resolve(_device!);
                if (settings is null) throw new IOException("未找到 MuMu SDK 安装目录、实例或游戏包名");
                var config = MuMuExtras.Prepare(_device!, settings);
                _controller = new MaaAdbController(_device!.AdbPath, _device.Serial,
                    AdbScreencapMethods.EmulatorExtras, AdbInputMethods.AdbShell, config: config,
                    agentPath: Path.Combine(AppContext.BaseDirectory, "MaaAgentBinary"), link: LinkOption.None);
                if (_controller.LinkStart().Wait() != MaaJobStatus.Succeeded)
                    throw new IOException("LinkStart failed");
                _controller.SetOption_ScreenshotUseRawSize(true);
            }
            var status = _controller.Screencap().Wait();
            if (status != MaaJobStatus.Succeeded) throw new IOException($"Screencap status={status}");
            if (!_controller.GetCachedImage(image) || image.IsEmpty)
                throw new IOException("Cached image is empty");
            if (!WindowGeometry.IsSupportedGameAspectRatio(image.Width, image.Height))
                throw new IOException("图像为空、无效或不是横屏 16:9");
        }
        catch
        {
            _controller?.Dispose();
            _controller = null;
            throw;
        }
    }

    private byte[]? CaptureExtras()
    {
        using var image = new MaaImageBuffer();
        CaptureExtrasInto(image);
        if (!image.TryGetEncodedData(out byte[]? png) || png is null || png.Length == 0)
            throw new IOException("Encoded image is empty");
        return png;
    }

    private void SetState(GameConnectionState state)
    {
        if (State == state) return;
        Volatile.Write(ref _state, state);
        Changed?.Invoke(state);
    }

    // 主屏触控使用 input 的默认屏，兼容不支持 -d 参数的模拟器；副屏仍须显式指定。
    internal static string[] RosterInputArguments(string serial, int display, params string[] gesture) =>
        display == 0 ? ["-s", serial, "shell", "input", .. gesture]
                     : ["-s", serial, "shell", "input", "-d", display.ToString(), .. gesture];

    // 仅在已确认按盟约排序时调用一次，坐标按当前游戏 display 缩放。
    internal void SelectRosterTierAdb(int x, int y)
    {
        lock (_gate)
        {
            var device = _device ?? throw new IOException("模拟器连接已断开。");
            var state = State;
            var point = RosterCoordinates.ToScreen(x, y, state.Width, state.Height);
            var result = EmulatorDisplay.RunAdb(device, RosterInputArguments(device.Serial,
                device.DisplayId ?? 0, "tap", point.X.ToString(), point.Y.ToString()));
            if (result.ExitCode != 0) throw new IOException("模拟器排序切换失败：" + result.Error);
        }
    }

    // 物资页按样图比例横向滑动，显式指定当前游戏 display。
    internal void DragRosterAdb(bool left, int distance)
    {
        lock (_gate)
        {
            var device = _device ?? throw new IOException("模拟器连接已断开。");
            var state = State;
            var (start, end) = RosterCoordinates.Drag(left, distance, state.Width, state.Height);
            int x1 = start.X, x2 = end.X, y = start.Y;
            var result = EmulatorDisplay.RunAdb(device, RosterInputArguments(device.Serial,
                device.DisplayId ?? 0, "swipe", x1.ToString(), y.ToString(), x2.ToString(), y.ToString(), "1100"));
            if (result.ExitCode != 0) throw new IOException("模拟器滑动失败：" + result.Error);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            WindowCapture.Dispose();
            _controller?.Dispose();
            _controller = null;
            DisposeInputBackendsLocked();
            _extrasDisabled = false;
            _usingExtras = false;
        }
    }
}
