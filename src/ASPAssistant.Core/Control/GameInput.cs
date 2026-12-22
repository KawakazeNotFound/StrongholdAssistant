using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using ASPAssistant.Core.Interop;
using ASPAssistant.Core.Services;
using MaaFramework.Binding;

namespace ASPAssistant.Core.Control;

internal static class HighResWait
{
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;
    private const uint WaitObject0 = 0x00000000;
    private const uint Infinite = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr securityAttributes, string? name, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(IntPtr hTimer, ref long dueTime, int period, IntPtr completionRoutine, IntPtr arg,
        [MarshalAs(UnmanagedType.Bool)] bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateEventW(IntPtr securityAttributes, [MarshalAs(UnmanagedType.Bool)] bool manualReset,
        [MarshalAs(UnmanagedType.Bool)] bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint count, IntPtr[] handles,
        [MarshalAs(UnmanagedType.Bool)] bool waitAll, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// 参考 MAA SwipeHelper::high_res_sleep_until：使用 Win32 高分辨率可等待定时器兑现 2ms 级滑动节拍
    /// （不受 Windows 11 后台进程 15.6ms 定时器粒度退化影响），同时支持 CancellationToken 立即唤醒。
    /// </summary>
    public sealed class Pacer : IDisposable
    {
        private IntPtr _timer;
        private IntPtr _cancelEvent;

        public Pacer()
        {
            _timer = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
            if (_timer != IntPtr.Zero)
                _cancelEvent = CreateEventW(IntPtr.Zero, true, false, null);
        }

        public Task WaitAsync(TimeSpan delay, CancellationToken token)
        {
            if (delay <= TimeSpan.Zero)
            {
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }
            if (_timer == IntPtr.Zero || _cancelEvent == IntPtr.Zero || delay.TotalMilliseconds >= 250)
                return Task.Delay(delay, token);

            token.ThrowIfCancellationRequested();
            long due = -(long)(delay.TotalMilliseconds * 10_000);
            if (due >= 0) due = -1;
            if (!SetWaitableTimer(_timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                return Task.Delay(delay, token);

            using var reg = token.CanBeCanceled ? token.Register(() => SetEvent(_cancelEvent)) : default;
            if (token.IsCancellationRequested)
                throw new OperationCanceledException(token);
            uint res = WaitForMultipleObjects(2, [_timer, _cancelEvent], false, Infinite);
            token.ThrowIfCancellationRequested();
            if (res != WaitObject0)
                throw new OperationCanceledException(token);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            if (_cancelEvent != IntPtr.Zero) { CloseHandle(_cancelEvent); _cancelEvent = IntPtr.Zero; }
            if (_timer != IntPtr.Zero) { CloseHandle(_timer); _timer = IntPtr.Zero; }
        }
    }
}

public static class ControlGesture
{
    /// <summary>与 MAA ControllerAPI::TouchHoldMs 对齐的基础按压/抬起保持时间（毫秒）。</summary>
    public const int TouchHoldMs = 50;

    /// <summary>与 MAA ControllerAPI::SwipeIntervalMs 对齐的高精度插值节拍（毫秒）。</summary>
    public const int SwipeIntervalMs = 2;

    public static Point Pixel(double x, double y, int w, int h) => new(
        Math.Clamp((int)Math.Round(x * w), 0, w - 1), Math.Clamp((int)Math.Round(y * h), 0, h - 1));

    /// <summary>参考 MAA SwipeHelper::cubic_spline：初速度 slopeIn、末速度 slopeOut 的三次样条插值。</summary>
    public static double CubicSpline(double slopeIn, double slopeOut, double t)
    {
        t = Math.Clamp(t, 0, 1);
        double a = slopeIn;
        double b = -(2 * slopeIn + slopeOut - 3);
        double c = -(-slopeIn - slopeOut + 2);
        return a * t + b * t * t + c * t * t * t;
    }

    public static async Task Drag(DragStep drag, Point start, Point end, Action<Point> down,
        Action<Point> move, Action<Point> up, CancellationToken token, int minIntervalMs = SwipeIntervalMs)
    {
        var point = start;
        using var pacer = new HighResWait.Pacer();
        down(start);
        try
        {
            if (drag.HoldMs > 0)
                await pacer.WaitAsync(TimeSpan.FromMilliseconds(drag.HoldMs), token);

            int duration = Math.Max(0, drag.MoveMs);
            int interval = Math.Max(minIntervalMs, drag.IntervalMs);
            if (duration > 0)
            {
                // 参考 MAA 绝对节拍控制：第 k 步对齐 start + k * interval，调用耗时吃进预算，超时不补立即继续。
                var clock = Stopwatch.StartNew();
                int step = 0;
                for (int curTime = interval; curTime < duration; curTime += interval)
                {
                    token.ThrowIfCancellationRequested();
                    double progress = CubicSpline(drag.SlopeIn, drag.SlopeOut, (double)curTime / duration);
                    var next = new Point(
                        start.X + (int)Math.Round((end.X - start.X) * progress),
                        start.Y + (int)Math.Round((end.Y - start.Y) * progress));
                    if (next != point)
                    {
                        point = next;
                        move(point);
                    }
                    step++;
                    var remaining = TimeSpan.FromMilliseconds(step * interval) - clock.Elapsed;
                    if (remaining > TimeSpan.Zero)
                        await pacer.WaitAsync(remaining, token);
                }
            }
            token.ThrowIfCancellationRequested();
            point = end;
            move(end);
            if (drag.ReleaseMs > 0)
                await pacer.WaitAsync(TimeSpan.FromMilliseconds(drag.ReleaseMs), token);
        }
        finally { up(point); }
    }
}

public sealed class AdbGameInput(string serial, int display, int width, int height, Action<string[]> send) : IGameInput
{
    private void Command(Point point, params string[] operation) =>
        send(["-s", serial, "shell", "input", "-d", display.ToString(), .. operation, point.X.ToString(), point.Y.ToString()]);

    public async Task RunAsync(InputStep step, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (step)
        {
            case TapStep tap:
                Command(ControlGesture.Pixel(tap.X, tap.Y, width, height), "tap");
                break;
            case DragStep drag:
                // adb shell input 每次调用都会起新进程，最小步距保持 20ms 避免进程风暴。
                await ControlGesture.Drag(drag, ControlGesture.Pixel(drag.X1, drag.Y1, width, height),
                    ControlGesture.Pixel(drag.X2, drag.Y2, width, height), p => Command(p, "motionevent", "DOWN"),
                    p => Command(p, "motionevent", "MOVE"), p => Command(p, "motionevent", "UP"), token, minIntervalMs: 20);
                break;
            case WaitStep wait: await Task.Delay(wait.Ms, token); break;
            default: throw new NotSupportedException("模拟器不支持键盘输入。");
        }
    }
}

/// <summary>参考 MAA MumuController：通过 MuMu external_renderer_ipc.dll 直连触控，亚毫秒级响应且不占鼠标。</summary>
public sealed class MuMuTouchGameInput(MuMuExtras.TouchSession session, int width, int height, Action? onFailure = null) : IGameInput
{
    private void Ensure(bool ok, string op)
    {
        if (!ok)
        {
            onFailure?.Invoke();
            throw new ControlLostException($"MuMu 触控注入失败（{op}）。");
        }
    }

    public async Task RunAsync(InputStep step, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (step)
        {
            case TapStep tap:
            {
                var p = ControlGesture.Pixel(tap.X, tap.Y, width, height);
                Ensure(session.TouchDown(0, p.X, p.Y), "down");
                try { await Task.Delay(ControlGesture.TouchHoldMs, token); }
                finally { session.TouchUp(0); }
                await Task.Delay(ControlGesture.TouchHoldMs, token);
                break;
            }
            case DragStep drag:
                await ControlGesture.Drag(drag,
                    ControlGesture.Pixel(drag.X1, drag.Y1, width, height),
                    ControlGesture.Pixel(drag.X2, drag.Y2, width, height),
                    p => Ensure(session.TouchDown(0, p.X, p.Y), "down"),
                    p => Ensure(session.TouchMove(0, p.X, p.Y), "move"),
                    _ => session.TouchUp(0), token, minIntervalMs: ControlGesture.SwipeIntervalMs);
                // 与 MAA MumuController.cpp:274 一致：抬手后留出 TouchHoldMs 间隔，确保手势完全结束再进入朝向/下一步。
                await Task.Delay(ControlGesture.TouchHoldMs, token);
                break;
            case WaitStep wait:
                await Task.Delay(wait.Ms, token);
                break;
            default:
                throw new NotSupportedException("模拟器不支持键盘输入。");
        }
    }
}

/// <summary>参考 MAA Maatouch/Minitouch：复用常驻 MaaAdbController 触控通道，省去每次 motionevent 启动 adb.exe 的开销。</summary>
public sealed class MaaControllerGameInput(MaaAdbController controller, int width, int height, Action? onFailure = null) : IGameInput
{
    private void Ensure(MaaJobStatus status, string op)
    {
        if (status != MaaJobStatus.Succeeded)
        {
            onFailure?.Invoke();
            throw new ControlLostException($"MaaFramework 模拟器触控失败（{op}: {status}）。");
        }
    }

    public async Task RunAsync(InputStep step, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (step)
        {
            case TapStep tap:
            {
                var p = ControlGesture.Pixel(tap.X, tap.Y, width, height);
                Ensure(controller.TouchDown(0, p.X, p.Y, 0).Wait(), "down");
                try { await Task.Delay(ControlGesture.TouchHoldMs, token); }
                finally { controller.TouchUp(0).Wait(); }
                await Task.Delay(ControlGesture.TouchHoldMs, token);
                break;
            }
            case DragStep drag:
                await ControlGesture.Drag(drag,
                    ControlGesture.Pixel(drag.X1, drag.Y1, width, height),
                    ControlGesture.Pixel(drag.X2, drag.Y2, width, height),
                    p => Ensure(controller.TouchDown(0, p.X, p.Y, 0).Wait(), "down"),
                    p => Ensure(controller.TouchMove(0, p.X, p.Y, 0).Wait(), "move"),
                    _ => controller.TouchUp(0).Wait(), token, minIntervalMs: 4);
                await Task.Delay(ControlGesture.TouchHoldMs, token);
                break;
            case WaitStep wait:
                await Task.Delay(wait.Ms, token);
                break;
            default:
                throw new NotSupportedException("模拟器不支持键盘输入。");
        }
    }
}

public sealed class PcGameInput(nint window) : IGameInput, IDisposable
{
    private User32.POINT? _origin;
    private void CheckWindow()
    {
        if (!User32.IsWindow(window) || User32.IsIconic(window))
            throw new ControlLostException("游戏窗口丢失或已最小化。");
    }

    public void Activate()
    {
        CheckWindow();
        if (_origin is null)
        {
            User32.GetCursorPos(out var origin);
            _origin = origin;
        }
        User32.SetForegroundWindow(window);
    }

    private void CheckForeground()
    {
        CheckWindow();
        if (User32.GetForegroundWindow() != window) throw new ControlLostException("游戏窗口不在前台。");
    }

    public async Task RunAsync(InputStep step, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckForeground();
        var rect = User32.GetClientRectScreen(window) ?? throw new ControlLostException("无法读取游戏客户区。");
        Point Screen(double x, double y)
        {
            var p = ControlGesture.Pixel(x, y, rect.Width, rect.Height);
            return new(rect.Left + p.X, rect.Top + p.Y);
        }
        void Down(Point p)
        {
            CheckForeground();
            User32.SetCursorPos(p.X, p.Y);
            User32.SendMouse(User32.MOUSEEVENTF_MOVE, 1, 0);
            User32.SendMouse(User32.MOUSEEVENTF_MOVE, -1, 0);
            token.ThrowIfCancellationRequested();
            User32.SendMouse(User32.MOUSEEVENTF_LEFTDOWN);
        }
        void MoveTo(Point p)
        {
            CheckForeground();
            User32.GetCursorPos(out var current);
            int dx = p.X - current.X, dy = p.Y - current.Y;
            if (dx != 0 || dy != 0)
                User32.SendMouse(User32.MOUSEEVENTF_MOVE, dx, dy);
        }
        switch (step)
        {
            case WaitStep wait:
            {
                using var pacer = new HighResWait.Pacer();
                await pacer.WaitAsync(TimeSpan.FromMilliseconds(wait.Ms), token);
                break;
            }
            case KeyStep key:
                if (key.Key.Length != 1 || !char.IsAsciiLetterOrDigit(key.Key[0])) throw new ArgumentException("快捷键无效。");
                var vk = char.ToUpperInvariant(key.Key[0]);
                User32.SendScanKey(vk, false);
                try { await Task.Delay(45, token); }
                finally { User32.SendScanKey(vk, true); }
                break;
            case TapStep tap:
                Down(Screen(tap.X, tap.Y));
                try { await Task.Delay(ControlGesture.TouchHoldMs, token); }
                finally { User32.SendMouse(User32.MOUSEEVENTF_LEFTUP); }
                break;
            case DragStep drag:
            {
                var start = Screen(drag.X1, drag.Y1);
                var end = Screen(drag.X2, drag.Y2);
                await ControlGesture.Drag(drag, start, end, Down, p =>
                {
                    MoveTo(p);
                    if (p == end)
                    {
                        // 消除系统指针加速导致的末尾残余偏差，确保落点像素级精准。
                        User32.GetCursorPos(out var landed);
                        if (Math.Abs(landed.X - end.X) > 1 || Math.Abs(landed.Y - end.Y) > 1)
                        {
                            User32.SetCursorPos(end.X, end.Y);
                            User32.SendMouse(User32.MOUSEEVENTF_MOVE, 1, 0);
                            User32.SendMouse(User32.MOUSEEVENTF_MOVE, -1, 0);
                        }
                    }
                }, _ => User32.SendMouse(User32.MOUSEEVENTF_LEFTUP), token, minIntervalMs: ControlGesture.SwipeIntervalMs);
                break;
            }
        }
    }

    public void Dispose()
    {
        if (_origin is { } p) User32.SetCursorPos(p.X, p.Y);
    }
}
