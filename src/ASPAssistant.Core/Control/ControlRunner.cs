using System.Diagnostics;

namespace ASPAssistant.Core.Control;

public sealed record ControlStep(GameAction Action, string Text = "", string State = "pending",
    string? Problem = null, string? Preview = null, bool? Verified = null);
public sealed record ControlJob(string Id, string Source, string Mode, string State, ControlStep[] Steps,
    string? Reason, string? Message, DateTimeOffset StartedAt, DateTimeOffset? EndedAt);

public sealed class ControlLostException(string message) : IOException(message);
public sealed class ControlScreenException(string message) : Exception(message);

public sealed class ControlRunner(string directory, IActionCompiler compiler, Func<ControlFrame, CompiledAction, byte[]> render)
{
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private TaskCompletionSource<string>? _answer;
    private ControlJob? _job;
    private string? _reason;
    private int? _round;
    private int _count;
    private long? _lastInput;
    public ControlJob? Current { get { lock (_gate) return _job; } }
    public Task Completion { get; private set; } = Task.CompletedTask;
    public event Action<ControlJob>? Changed;

    public ControlJob Start(string source, string requested, string ceiling, GameAction[] actions,
        Func<GameAction, CancellationToken, Task<ControlFrame>> capture, Func<IGameInput> beginInput,
        ControlRunOptions? options = null,
        Func<GameAction, ControlFrame, CompileResult>? fastCompile = null,
        Func<CancellationToken, Task>? preStepGuard = null,
        Func<GameAction, CompiledAction, ControlFrame, IGameInput, CancellationToken, Task<bool?>>? fastVerify = null)
    {
        static int Level(string mode) => mode switch
        {
            "dryRun" => 0, "confirm" => 1, "auto" => 2, _ => throw new ArgumentException("执行模式无效。")
        };
        lock (_gate)
        {
            if (_stop != null) throw new InvalidOperationException("上一批操作还没做完");
            var mode = Level(requested) < Level(ceiling) ? requested : ceiling;
            var job = new ControlJob(Guid.NewGuid().ToString("N"), source, mode, "running",
                actions.Select(a => new ControlStep(a)).ToArray(), null, null, DateTimeOffset.UtcNow, null);
            _job = job;
            _reason = null;
            _stop = new();
            Changed?.Invoke(job);
            Completion = Task.Run(() => Execute(job, capture, beginInput, options, fastCompile, preStepGuard, fastVerify, _stop.Token));
            return job;
        }
    }

    public void Confirm(string id, string answer)
    {
        lock (_gate)
            if (_job?.Id == id && answer is "run" or "skip") _answer?.TrySetResult(answer);
    }

    public void Stop(string reason)
    {
        lock (_gate)
        {
            if (_stop is null || _reason != null) return;
            _reason = reason;
            _stop.Cancel();
        }
    }

    private void Update(int index, ControlStep step, string state = "running")
    {
        lock (_gate)
        {
            var steps = (ControlStep[])_job!.Steps.Clone();
            steps[index] = step;
            _job = _job with { Steps = steps, State = state };
            Changed?.Invoke(_job);
        }
    }

    private async Task Execute(ControlJob job, Func<GameAction, CancellationToken, Task<ControlFrame>> capture,
        Func<IGameInput> beginInput, ControlRunOptions? options,
        Func<GameAction, ControlFrame, CompileResult>? fastCompile,
        Func<CancellationToken, Task>? preStepGuard,
        Func<GameAction, CompiledAction, ControlFrame, IGameInput, CancellationToken, Task<bool?>>? fastVerify,
        CancellationToken token)
    {
        int i = 0;
        bool awaitingReceipt = false;
        string? failure = null, problem = null;
        IGameInput? input = null;
        bool fastBatch = options?.FastPlacement == true && job.Mode == "auto" && fastCompile is not null && job.Steps.Length > 0;
        var batchClock = Stopwatch.StartNew();
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(directory, job.Id));
            foreach (var old in folder.Parent!.EnumerateDirectories().Where(d => d.Name != job.Id && Guid.TryParseExact(d.Name, "N", out _))
                .OrderByDescending(d => d.CreationTimeUtc).Skip(19)) old.Delete(true);
            if (job.Mode != "dryRun" && job.Steps.Length > 0)
            {
                token.ThrowIfCancellationRequested();
                input = beginInput();
                if (input is PcGameInput pc) pc.Activate();
            }
            if (fastBatch)
            {
                // 极速放置模式（参考 MAA）：批次开始仅校验一次画面与几何，全程跳过逐格 OCR、PNG 编码与 250ms 节流。
                var batchFrame = await capture(job.Steps[0].Action, token);
                for (; i < job.Steps.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (preStepGuard is not null) await preStepGuard(token);
                    var step = job.Steps[i] with { State = "running" };
                    var result = fastCompile!(step.Action, batchFrame);
                    if (result.Plan is not { } plan) { failure = result.Reason; problem = result.Problem; break; }
                    step = step with { Text = plan.Text };
                    Update(i, step);
                    if (batchFrame.State?.Round.Value is int round && _round != round) { _round = round; _count = 0; }
                    if (_count >= 60) { failure = "limit"; problem = "本休整期已达到 60 个动作。"; break; }
                    _count++;
                    string trace = string.Join(" -> ", plan.Steps.Select(s => s switch
                    {
                        DragStep d =>
                            $"drag({ControlGesture.Pixel(d.X1, d.Y1, batchFrame.Width, batchFrame.Height).X},{ControlGesture.Pixel(d.X1, d.Y1, batchFrame.Width, batchFrame.Height).Y}" +
                            $"->{ControlGesture.Pixel(d.X2, d.Y2, batchFrame.Width, batchFrame.Height).X},{ControlGesture.Pixel(d.X2, d.Y2, batchFrame.Width, batchFrame.Height).Y} {d.HoldMs}+{d.MoveMs}+{d.ReleaseMs}ms)",
                        TapStep t => $"tap({ControlGesture.Pixel(t.X, t.Y, batchFrame.Width, batchFrame.Height).X},{ControlGesture.Pixel(t.X, t.Y, batchFrame.Width, batchFrame.Height).Y})",
                        WaitStep w => $"wait({w.Ms}ms)",
                        KeyStep k => $"key({k.Key})",
                        _ => s.GetType().Name
                    }));
                    AppLogger.Info("Control", $"{job.Id} step {i + 1}/{job.Steps.Length} {plan.Text} [{trace}]");
                    foreach (var command in plan.Steps)
                    {
                        token.ThrowIfCancellationRequested();
                        awaitingReceipt = true;
                        try { await input!.RunAsync(command, token); }
                        finally { _lastInput = Stopwatch.GetTimestamp(); }
                    }
                    bool last = i == job.Steps.Length - 1;
                    bool expandedShop = options!.IsShopExpanded?.Invoke() == true;
                    int settleMs = last ? Math.Max(120, plan.SettleMs)
                        : expandedShop && job.Steps[i + 1].Action is MoveAction { From.Zone: "bench" } ? 220
                        : Math.Max(80, plan.SettleMs);
                    await Task.Delay(settleMs, token);
                    bool? verified = null;
                    if (fastVerify is not null)
                    {
                        verified = await fastVerify(step.Action, plan, batchFrame, input!, token);
                        if (verified != true)
                        {
                            Update(i, step with { Verified = verified });
                            failure = "verify";
                            problem = verified is false ? "画面变化与动作不符，已停止后续操作。" : "无法确认动作结果，等待重新识别。";
                            break;
                        }
                    }
                    awaitingReceipt = false;
                    Update(i, step with { State = "done", Verified = verified });
                }
            }
            else
            {
                ControlFrame? nextFrame = null;
                int stage = 0;
                for (; i < job.Steps.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var step = job.Steps[i] with { State = "running" };
                    Update(i, step);
                    if (nextFrame == null) stage = 0;
                    var before = nextFrame ?? await capture(step.Action, token);
                    nextFrame = null;
                    var result = compiler.Compile(step.Action, before);
                    if (result.Plan is not { } plan) { failure = result.Reason; problem = result.Problem; break; }
                    var file = stage == 0 ? $"{i + 1}.png" : $"{i + 1}-{stage + 1}.png";
                    var path = Path.Combine(folder.FullName, file);
                    await File.WriteAllBytesAsync(path, render(before, plan), token);
                    step = step with { Text = plan.Text, Preview = $"https://control.local/{job.Id}/{file}" };
                    Update(i, step);
                    if (job.Mode == "confirm")
                    {
                        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                        lock (_gate) { _answer = answer; Update(i, step, "waitingConfirm"); }
                        var decision = await answer.Task.WaitAsync(token);
                        lock (_gate) _answer = null;
                        if (decision == "skip") { Update(i, step with { State = "skipped" }); continue; }
                        Update(i, step);
                        token.ThrowIfCancellationRequested();
                        if (input is PcGameInput confirmedPc) confirmedPc.Activate();
                        before = await capture(step.Action, token);
                        result = compiler.Compile(step.Action, before);
                        if (result.Plan is null) { failure = result.Reason; problem = result.Problem; break; }
                        // 重截后坐标会有一两像素的识别抖动，只比对动作描述（目标是谁、在哪格）
                        if (plan.Text != result.Plan.Text)
                        { failure = "mismatch"; problem = "确认期间目标已变化。"; break; }
                        plan = result.Plan;
                    }
                    if (before.State?.Round.Value is int round && _round != round) { _round = round; _count = 0; }
                    if (_count >= 60) { failure = "limit"; problem = "本休整期已达到 60 个动作。"; break; }
                    _count++;
                    if (job.Mode == "dryRun") { Update(i, step with { State = "done" }); continue; }
                    token.ThrowIfCancellationRequested();
                    // 两个动作之间也沿用上一次输入结束的时间。
                    foreach (var command in plan.Steps)
                    {
                        if (_lastInput is long last)
                        {
                            var delay = TimeSpan.FromMilliseconds(250) - Stopwatch.GetElapsedTime(last);
                            if (delay > TimeSpan.Zero) await Task.Delay((int)Math.Ceiling(delay.TotalMilliseconds), token);
                        }
                        token.ThrowIfCancellationRequested();
                        awaitingReceipt = true;
                        try { await input!.RunAsync(command, token); }
                        finally { _lastInput = Stopwatch.GetTimestamp(); }
                    }
                    await Task.Delay(plan.SettleMs, token);
                    var after = await capture(step.Action, token);
                    var verification = compiler.Verify(step.Action, before, after);
                    if (verification.Ok != true)
                    {
                        await Task.Delay(800, token);
                        after = await capture(step.Action, token);
                        verification = compiler.Verify(step.Action, before, after);
                        if (verification.Ok != true)
                        {
                            string extension = after.Image[0] == 0xff ? "jpg" : "png";
                            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, $"{i + 1}-after.{extension}"), after.Image, token);
                            Update(i, step with { Verified = verification.Ok });
                            failure = "verify"; problem = verification.Problem ?? "画面核对未通过。"; break;
                        }
                    }
                    awaitingReceipt = false;
                    if (plan.Continue && !verification.Complete)
                    {
                        nextFrame = after;
                        stage++;
                        i--;
                        continue;
                    }
                    Update(i, step with { State = "done", Verified = verification.Ok, Problem = verification.Problem });
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            // 输入已开始后，截图或识别抛错也不能按发令前失败重试同一笔交易。
            failure = e is ControlLostException ? "lost" : awaitingReceipt ? "verify"
                : e is ControlScreenException ? "screen" : "error";
            problem = e.Message;
        }
        finally
        {
            batchClock.Stop();
            (input as IDisposable)?.Dispose();
            lock (_gate)
            {
                var reason = _reason ?? failure;
                var state = reason == null ? "done" : _reason != null || reason == "lost" ? "stopped" : "failed";
                var steps = _job!.Steps.Select((s, n) => s.State is "pending" or "running"
                    ? s with { State = n == i && state == "failed" ? "failed" : "cancelled", Problem = n == i ? problem : null }
                    : s).ToArray();
                _job = _job with { State = state, Steps = steps, Reason = reason,
                    Message = reason == null ? null : $"第 {Math.Min(i + 1, steps.Length)} 步：{problem ?? StopText(reason)}", EndedAt = DateTimeOffset.UtcNow };
                _answer = null;
                _stop!.Dispose();
                _stop = null;
                AppLogger.Info("Control", $"{job.Id} {job.Source} {job.Mode} fast={fastBatch} {state} {reason} 步骤={Math.Min(i + 1, steps.Length)}/{steps.Length} 耗时={batchClock.ElapsedMilliseconds}ms");
                Changed?.Invoke(_job);
            }
        }
    }

    private static string StopText(string reason) => reason switch
    {
        "disabled" => "自动操作已关闭", "lost" => "游戏连接已断开", "hotkey" => "按下停止键",
        "input" => "检测到玩家输入", _ => "已停止"
    };
}
