using System.Diagnostics;
using System.Drawing;
using ASPAssistant.Core.Control;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Placement;
using ASPAssistant.Core.Services;
using StrongholdAssistant.Host;

namespace StrongholdAssistant.Tests;

public sealed class FastPlacementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    [Fact]
    public void CubicSplineMatchesMaaDecelerationCurve()
    {
        Assert.Equal(0d, ControlGesture.CubicSpline(2.0, 0.0, 0.0), 6);
        Assert.Equal(0.75d, ControlGesture.CubicSpline(2.0, 0.0, 0.5), 6);
        Assert.Equal(1d, ControlGesture.CubicSpline(2.0, 0.0, 1.0), 6);
        // Deceleration curve stays monotonically increasing without overshoot.
        double prev = -1;
        for (int i = 0; i <= 50; i++)
        {
            double p = ControlGesture.CubicSpline(2.0, 0.0, i / 50d);
            Assert.True(p >= prev && p <= 1.000001);
            prev = p;
        }
    }

    [Fact]
    public async Task HighResDragIsFastAccurateAndGuaranteedReleaseOnCancel()
    {
        var points = new List<Point>();
        bool upCalled = false;
        var drag = new DragStep(0.1, 0.2, 0.8, 0.6, HoldMs: 25, MoveMs: 120, ReleaseMs: 20, SlopeIn: 2.0, SlopeOut: 0.0, IntervalMs: 2);
        var start = ControlGesture.Pixel(drag.X1, drag.Y1, 1920, 1080);
        var end = ControlGesture.Pixel(drag.X2, drag.Y2, 1920, 1080);

        var sw = Stopwatch.StartNew();
        await ControlGesture.Drag(drag, start, end, p => points.Add(p), p => points.Add(p), _ => upCalled = true, default);
        sw.Stop();

        Assert.True(upCalled);
        Assert.Equal(start, points[0]);
        Assert.Equal(end, points[^1]);
        Assert.True(points.Count >= 15, $"Expected smooth high-res trajectory, got {points.Count} points");
        Assert.InRange(sw.ElapsedMilliseconds, 120, 450);

        // Cancel mid-hold must still release touch promptly.
        using var cts = new CancellationTokenSource(30);
        bool cancelUp = false;
        var slowDrag = new DragStep(0.1, 0.2, 0.8, 0.6, HoldMs: 5000, MoveMs: 200, ReleaseMs: 20);
        var cancelSw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ControlGesture.Drag(slowDrag, start, end, _ => { }, _ => { }, _ => cancelUp = true, cts.Token));
        cancelSw.Stop();
        Assert.True(cancelUp);
        Assert.True(cancelSw.ElapsedMilliseconds < 500);
    }

    [Theory]
    [InlineData("6.3.2.0", true)]
    [InlineData("6.3.2.1", true)]
    [InlineData("6.4", true)]
    [InlineData("7.0.0.0", true)]
    [InlineData("6.3.1.9", false)]
    [InlineData("5.12.0.0", false)]
    [InlineData("", false)]
    [InlineData("invalid", false)]
    public void MuMuInputVersionGateMatchesMaa(string version, bool expected)
    {
        Assert.Equal(expected, MuMuExtras.IsInputVersionSupported(version));
    }

    [Fact]
    public void FastMoveDragClampsMaaDurationAndSpline()
    {
        var shortDrag = ActionCompiler.FastMoveDrag(new(0.4, 0.4), new(0.45, 0.4));
        Assert.Equal(50, shortDrag.HoldMs);
        Assert.Equal(300, shortDrag.MoveMs);
        Assert.Equal(60, shortDrag.ReleaseMs);
        Assert.Equal(2.0, shortDrag.SlopeIn);
        Assert.Equal(0.0, shortDrag.SlopeOut);

        var longDrag = ActionCompiler.FastMoveDrag(new(0.05, 0.1), new(0.95, 0.9));
        Assert.Equal(440, longDrag.MoveMs);
    }

    [Fact]
    public void CompileMoveFastGeneratesMaaMoveAndAimStepsWithoutOcr()
    {
        using var compiler = new ActionCompiler(new ThrowingOcrEngine(), Path.Combine(AppContext.BaseDirectory, "data"));
        var projection = new BoardProjection([
            ((0d, 0d), (0.20, 0.20)),
            ((7d, 0d), (0.80, 0.20)),
            ((7d, 5d), (0.80, 0.70)),
            ((0d, 5d), (0.20, 0.70)),
        ]);
        var anchors = new Dictionary<FieldCell, (double X, double Y)>
        {
            [new("bench", 1, 0)] = (0.20, 0.56),
            [new("board", 0, 0)] = (0.22, 0.22),
            [new("board", 2, 1)] = (0.40, 0.35),
            [new("board", 6, 3)] = (0.78, 0.62),
        };
        var geometry = new FieldOverlayGeometry(projection, anchors, new Dictionary<FieldCell, FieldBadge>(),
            BoardCamera.Collapsed, BossRound: false);

        // Bench -> Board includes MAA drag + 220ms facing-ring wait + long 540px@1080p facing swipe.
        var deploy = compiler.CompileMoveFast(
            new MoveAction(new("bench", 1, 0), new("board", 2, 1), "right", "慕斯"),
            geometry, 1920, 1080, "慕斯");
        Assert.NotNull(deploy.Plan);
        Assert.Equal(3, deploy.Plan!.Steps.Count);
        var drag = Assert.IsType<DragStep>(deploy.Plan.Steps[0]);
        Assert.Equal(50, drag.HoldMs);
        Assert.InRange(drag.MoveMs, 300, 440);
        Assert.Equal(60, drag.ReleaseMs);
        Assert.Equal(2.0, drag.SlopeIn);
        Assert.Equal(0.0, drag.SlopeOut);
        Assert.Equal(new WaitStep(220), deploy.Plan.Steps[1]);
        var aim = Assert.IsType<DragStep>(deploy.Plan.Steps[2]);
        Assert.Equal(160, aim.MoveMs);
        Assert.True((aim.X2 - aim.X1) * 1920 >= 450, $"Expected MAA-length facing swipe >=450px, got {(aim.X2 - aim.X1) * 1920:F1}px");

        // Edge tiles clamp long facing swipe safely inside [0.02, 0.98] without failing bounds check.
        var edgeRight = compiler.CompileMoveFast(
            new MoveAction(new("bench", 1, 0), new("board", 6, 3), "right", "慕斯"),
            geometry, 1920, 1080, "慕斯");
        Assert.NotNull(edgeRight.Plan);
        var edgeAim = Assert.IsType<DragStep>(edgeRight.Plan!.Steps[2]);
        Assert.InRange(edgeAim.X2, 0.02, 0.9801);
        Assert.True((edgeAim.X2 - edgeAim.X1) * 1920 >= 200);

        var edgeUp = compiler.CompileMoveFast(
            new MoveAction(new("bench", 1, 0), new("board", 0, 0), "up", "慕斯"),
            geometry, 1920, 1080, "慕斯");
        Assert.NotNull(edgeUp.Plan);
        var edgeUpAim = Assert.IsType<DragStep>(edgeUp.Plan!.Steps[2]);
        Assert.InRange(edgeUpAim.Y2, 0.0199, 0.98);
        Assert.True(edgeUpAim.Y2 < edgeUpAim.Y1);

        // Board -> Bench has single drag without facing swipe.
        var retreat = compiler.CompileMoveFast(
            new MoveAction(new("board", 2, 1), new("bench", 1, 0), null, "慕斯"),
            geometry, 1920, 1080, "慕斯");
        Assert.NotNull(retreat.Plan);
        Assert.Single(retreat.Plan!.Steps);
        Assert.IsType<DragStep>(retreat.Plan.Steps[0]);

        // Expanded camera applies bench -> board zoom shift compensation.
        var expandedGeo = geometry with { Camera = BoardCamera.Expanded };
        var expandedDeploy = compiler.CompileMoveFast(
            new MoveAction(new("bench", 1, 0), new("board", 2, 1), "right", "慕斯"),
            expandedGeo, 1920, 1080, "慕斯");
        Assert.NotNull(expandedDeploy.Plan);
        var expandedDrag = Assert.IsType<DragStep>(expandedDeploy.Plan!.Steps[0]);
        Assert.NotEqual(drag.Y2, expandedDrag.Y2);

        // Invalid facing returns mismatch.
        var badFacing = compiler.CompileMoveFast(
            new MoveAction(new("bench", 1, 0), new("board", 2, 1), "diagonal", "慕斯"),
            geometry, 1920, 1080, "慕斯");
        Assert.Null(badFacing.Plan);
        Assert.Equal("mismatch", badFacing.Reason);
    }

    [Fact]
    public async Task FastBatchRunnerCapturesOnceAndSkipsSlowThrottleAndPreview()
    {
        int captures = 0;
        int previews = 0;
        int inputSteps = 0;
        int guardCalls = 0;
        var sampleBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "collection-money-one.png"));

        var runner = new ControlRunner(_root, new FailingStandardCompiler(), (frame, _) => { previews++; return frame.Image; });
        var moves = new GameAction[]
        {
            new MoveAction(new("bench", 1, 0), new("board", 2, 1), "right", "甲"),
            new MoveAction(new("bench", 2, 0), new("board", 3, 1), "left", "乙"),
            new MoveAction(new("board", 4, 2), new("bench", 5, 0), null, "丙"),
        };

        var sw = Stopwatch.StartNew();
        runner.Start(
            "auto",
            "auto",
            "auto",
            moves,
            (_, _) =>
            {
                captures++;
                return Task.FromResult(new ControlFrame(sampleBytes, 1920, 1080, null, null, false));
            },
            () => new FastStubInput(() => inputSteps++),
            new ControlRunOptions(FastPlacement: true, IsShopExpanded: () => false),
            fastCompile: (action, _) =>
            {
                var move = (MoveAction)action;
                return new(new(move, $"快摆 {move.Expect}", [new TapStep(0.5, 0.5)], SettleMs: 50), null, null);
            },
            preStepGuard: _ => { guardCalls++; return Task.CompletedTask; });
        await runner.Completion;
        sw.Stop();

        var job = runner.Current!;
        Assert.Equal("done", job.State);
        Assert.Equal(1, captures);
        Assert.Equal(0, previews);
        Assert.Equal(3, inputSteps);
        Assert.Equal(3, guardCalls);
        Assert.All(job.Steps, s => Assert.Equal("done", s.State));
        // 3 steps with 50ms/50ms/60ms settle should finish well below the old 250ms*3+650ms*3 budget.
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Fast batch took too long: {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task FastBatchRunnerStopsImmediatelyWhenGuardDetectsLostTarget()
    {
        int guardCalls = 0;
        int inputSteps = 0;
        var sampleBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "collection-money-one.png"));
        var runner = new ControlRunner(_root, new FailingStandardCompiler(), (frame, _) => frame.Image);
        var moves = new GameAction[]
        {
            new MoveAction(new("bench", 1, 0), new("board", 2, 1), "right", "甲"),
            new MoveAction(new("bench", 2, 0), new("board", 3, 1), "right", "乙"),
        };

        runner.Start(
            "auto",
            "auto",
            "auto",
            moves,
            (_, _) => Task.FromResult(new ControlFrame(sampleBytes, 1920, 1080, null, null, false)),
            () => new FastStubInput(() => inputSteps++),
            new ControlRunOptions(FastPlacement: true),
            fastCompile: (action, _) => new(new(action, "快摆", [new TapStep(0.5, 0.5)], 50), null, null),
            preStepGuard: _ =>
            {
                if (++guardCalls == 2) throw new ControlLostException("窗口已离开前台");
                return Task.CompletedTask;
            });
        await runner.Completion;

        var job = runner.Current!;
        Assert.Equal("stopped", job.State);
        Assert.Equal("lost", job.Reason);
        Assert.Equal(1, inputSteps);
        Assert.Equal(new[] { "done", "cancelled" }, job.Steps.Select(s => s.State));
    }

    [Fact]
    public void PlanAutoPlacementRespectsModePhaseModelAdviceAndBreaksOscillationLoops()
    {
        var updatedAt = "2026-12-22T07:00:00Z";
        var field = new FieldState("map_1", 3, updatedAt,
            [new FieldUnit("bench", 1, 0, 3, "慕斯", "sure")], []);
        var planA = new PlacementResult(updatedAt, updatedAt, "alphaark",
            [new PlacementMove("慕斯", new("bench", 1, 0), new("board", 2, 1), "right")],
            0, [], null, null, []);
        var planB = new PlacementResult(updatedAt, updatedAt, "alphaark",
            [new PlacementMove("慕斯", new("bench", 1, 0), new("board", 1, 0), "down")],
            0, [], null, null, []);
        var planC = new PlacementResult(updatedAt, updatedAt, "alphaark",
            [new PlacementMove("慕斯", new("bench", 1, 0), new("board", 3, 1), "left")],
            0, [], null, null, []);

        var manual = new ControlSettings(Enabled: true, Consent: 1, Mode: "auto", AutoPlacement: false);
        var auto = new ControlSettings(Enabled: true, Consent: 1, Mode: "auto", AutoPlacement: true);
        var dryRun = new ControlSettings(Enabled: true, Consent: 1, Mode: "dryRun", AutoPlacement: true);

        var fieldAdvice = new ShopAdvice(1, "alphaark_bloodwolf", "ready", [], new ShopAction("field", null, "慕斯", "上场 慕斯"), null);
        var endAdvice = new ShopAdvice(2, "alphaark_bloodwolf", "ready", [], new ShopAction("end", null, null, "结束回合"), null);
        var buyAdvice = new ShopAdvice(3, "alphaark_bloodwolf", "ready", [], new ShopAction("buy", 0, "慕斯", "买第 1 格"), null);
        var sellAdvice = new ShopAdvice(4, "alphaark_bloodwolf", "ready", [], new ShopAction("sell", null, "慕斯", "卖出 慕斯"), null);
        var syncingAdvice = new ShopAdvice(5, "alphaark_bloodwolf", "unavailable", ["fieldSyncing"], null, null);

        // Manual / non-auto / battle / detail panel never auto-trigger.
        Assert.Null(HostApi.PlanAutoPlacement(planA, "final", field, manual, "rest", true, false, endAdvice));
        Assert.Null(HostApi.PlanAutoPlacement(planA, "final", field, dryRun, "rest", true, false, endAdvice));
        Assert.Null(HostApi.PlanAutoPlacement(planA, "final", field, auto, "battle", false, false, endAdvice));
        Assert.Null(HostApi.PlanAutoPlacement(planA, "final", field, auto, "rest", true, true, endAdvice));

        // AlphaArk must strictly follow ready placement advice (reject preview, null, unavailable, deploySyncInFlight, buy/sell).
        Assert.Null(HostApi.PlanAutoPlacement(planA, "preview", field, auto, "rest", true, false, buyAdvice));
        Assert.Null(HostApi.PlanAutoPlacement(planA, "midshop", field, auto, "rest", true, false, advice: null));
        Assert.Null(HostApi.PlanAutoPlacement(planA, "midshop", field, auto, "rest", true, false, syncingAdvice));
        Assert.Null(HostApi.PlanAutoPlacement(planA, "midshop", field, auto, "rest", true, false, fieldAdvice, deploySyncInFlight: true));
        Assert.Null(HostApi.PlanAutoPlacement(planA, "midshop", field, auto, "rest", true, false, buyAdvice));
        Assert.Null(HostApi.PlanAutoPlacement(planA, "midshop", field, auto, "rest", true, false, sellAdvice));

        // Real-field-observation watermark blocks re-trigger until a newer real screen observation arrives.
        var t0 = DateTimeOffset.Parse("2026-12-22T07:00:00Z");
        var t1 = t0.AddSeconds(1);
        Assert.Null(HostApi.PlanAutoPlacement(planA, "midshop", field, auto, "rest", true, false, fieldAdvice,
            lastRealFieldObservedAt: t0, waitAfterAt: t0));
        Assert.NotNull(HostApi.PlanAutoPlacement(planA, "midshop", field, auto, "rest", true, false, fieldAdvice,
            lastRealFieldObservedAt: t1, waitAfterAt: t0));

        // AlphaArk midshop & final phases trigger when advice is ready and asks for field/bench/end.
        var mid = HostApi.PlanAutoPlacement(planA, "midshop", field, auto, "rest", true, false, fieldAdvice, remainingDeploy: 1);
        Assert.NotNull(mid);
        Assert.Single(mid!.Value.Actions);

        var finalPlan = HostApi.PlanAutoPlacement(planA, "final", field, auto, "rest", true, false, endAdvice, remainingDeploy: 1);
        Assert.NotNull(finalPlan);
        Assert.Single(finalPlan!.Value.Actions);

        // Multi-signature dedupe + circuit breaker eliminates A <-> B oscillation loops on unchanged board.
        var attempted = new HashSet<string>(StringComparer.Ordinal) { mid.Value.Signature };
        // Repeating A on unchanged board is blocked.
        Assert.Null(HostApi.PlanAutoPlacement(planA, "midshop", field, auto, "rest", true, false, fieldAdvice,
            remainingDeploy: 1, lastBoardStateKey: mid.Value.BoardKey, attemptedSignatures: attempted, attemptsOnBoard: 1));
        // Trying B once on unchanged board is allowed (attempt 2/2).
        var second = HostApi.PlanAutoPlacement(planB, "midshop", field, auto, "rest", true, false, fieldAdvice,
            remainingDeploy: 1, lastBoardStateKey: mid.Value.BoardKey, attemptedSignatures: attempted, attemptsOnBoard: 1);
        Assert.NotNull(second);
        attempted.Add(second!.Value.Signature);
        // Oscillating back to A or proposing C on unchanged board is blocked by both set & circuit breaker.
        Assert.Null(HostApi.PlanAutoPlacement(planA, "midshop", field, auto, "rest", true, false, fieldAdvice,
            remainingDeploy: 1, lastBoardStateKey: mid.Value.BoardKey, attemptedSignatures: attempted, attemptsOnBoard: 2));
        Assert.Null(HostApi.PlanAutoPlacement(planC, "midshop", field, auto, "rest", true, false, fieldAdvice,
            remainingDeploy: 1, lastBoardStateKey: mid.Value.BoardKey, attemptedSignatures: attempted, attemptsOnBoard: 2));

        // Once the real board state changes (e.g. remainingDeploy changes), circuit breaker resets cleanly.
        var afterRealChange = HostApi.PlanAutoPlacement(planC, "midshop", field, auto, "rest", true, false, fieldAdvice,
            remainingDeploy: 2, lastBoardStateKey: mid.Value.BoardKey, attemptedSignatures: attempted, attemptsOnBoard: 2);
        Assert.NotNull(afterRealChange);

        // Built-in (non-alphaark) placement also triggers when AutoPlacement is enabled.
        var builtin = planA with { Goal = "balanced" };
        Assert.NotNull(HostApi.PlanAutoPlacement(builtin, null, field, auto, "rest", true, false));
    }

    [Fact]
    public async Task UnverifiedFastAutoPlacementDoesNotFabricateInferredBoardState()
    {
        Directory.CreateDirectory(_root);
        var api = await HostApi.CreateAsync(Path.Combine(AppContext.BaseDirectory, "data"), _root);
        try
        {
            api.CreateShopReader(new ThrowingOcrEngine());
            api.InitializeField(Path.Combine(AppContext.BaseDirectory, "data"), new ThrowingOcrEngine());
            var from = new FieldCell("bench", 9, 0);
            var to = new FieldCell("board", 1, 1);
            api.SetFieldOperator(from, "杰克");

            var step = new ControlStep(new MoveAction(from, to, "right", "杰克"));
            var job = new ControlJob("auto-fast", "auto", "auto", "running", [step], null, null, DateTimeOffset.UtcNow, null);
            api.RecordControlJob(job);
            api.RecordControlJob(job with
            {
                State = "done",
                Steps = [step with { State = "done", Verified = null }],
                EndedAt = DateTimeOffset.UtcNow
            });

            // Must still show the real pre-move bench cell rather than a fabricated inferred board unit.
            var unit = Assert.Single(api.Field!.Units);
            Assert.Equal(from, unit.Cell);
            Assert.NotEqual("inferred", unit.Source);
        }
        finally
        {
            api.CloseShopAdvice();
        }
    }

    [Fact]
    public void EvaluateMoveReceiptDistinguishesConfirmedFacingPendingUnchangedAndAmbiguous()
    {
        var fromBench = new FieldCell("bench", 9, 0);
        var toEmpty = new FieldCell("board", 1, 1);
        var boardA = new FieldCell("board", 2, 0);
        var boardB = new FieldCell("board", 3, 0);
        var boardSameTier = new FieldCell("board", 4, 0);
        var field = new FieldState("m05", 8, "2026-12-22T08:00:00Z",
        [
            new FieldUnit("bench", 9, 0, 3, "承曦格雷伊", "sure"),
            new FieldUnit("board", 2, 0, 2, "星极", "sure"),
            new FieldUnit("board", 3, 0, 4, "陨星", "sure"),
            new FieldUnit("board", 4, 0, 2, "云迹", "sure"),
        ], []);

        var deploy = new MoveAction(fromBench, toEmpty, "right", "承曦格雷伊");

        // Facing cancel still visible -> FacingPending (triggers single aim retry).
        Assert.Equal(MoveReceiptStatus.FacingPending,
            ActionCompiler.EvaluateMoveReceipt(deploy, field, new Dictionary<FieldCell, int>(), facingCancelVisible: true));

        // Source emptied + dest shows expected tier -> Confirmed.
        Assert.Equal(MoveReceiptStatus.Confirmed,
            ActionCompiler.EvaluateMoveReceipt(deploy, field,
                new Dictionary<FieldCell, int> { [fromBench] = 0, [toEmpty] = 3 }, facingCancelVisible: false));

        // Source emptied + top-row dest occluded + deploy counter decreased by 1 -> Confirmed.
        Assert.Equal(MoveReceiptStatus.Confirmed,
            ActionCompiler.EvaluateMoveReceipt(deploy, field,
                new Dictionary<FieldCell, int> { [fromBench] = 0 }, facingCancelVisible: false,
                beforeRemainingDeploy: 2, afterRemainingDeploy: 1));

        // Source still occupied + dest empty -> Unchanged.
        Assert.Equal(MoveReceiptStatus.Unchanged,
            ActionCompiler.EvaluateMoveReceipt(deploy, field,
                new Dictionary<FieldCell, int> { [fromBench] = 3, [toEmpty] = 0 }, facingCancelVisible: false));

        // Different-tier swap confirmed vs unchanged.
        var diffSwap = new MoveAction(boardA, boardB, "right", "星极");
        Assert.Equal(MoveReceiptStatus.Confirmed,
            ActionCompiler.EvaluateMoveReceipt(diffSwap, field,
                new Dictionary<FieldCell, int> { [boardA] = 4, [boardB] = 2 }, facingCancelVisible: false));
        Assert.Equal(MoveReceiptStatus.Unchanged,
            ActionCompiler.EvaluateMoveReceipt(diffSwap, field,
                new Dictionary<FieldCell, int> { [boardA] = 2, [boardB] = 4 }, facingCancelVisible: false));

        // Same-tier swap cannot be verified by tier badges alone -> Ambiguous (zero fabrication).
        var sameSwap = new MoveAction(boardA, boardSameTier, "right", "星极");
        Assert.Equal(MoveReceiptStatus.Ambiguous,
            ActionCompiler.EvaluateMoveReceipt(sameSwap, field,
                new Dictionary<FieldCell, int> { [boardA] = 2, [boardSameTier] = 2 }, facingCancelVisible: false));
        Assert.False(ActionCompiler.VerifyMoveIdentity(sameSwap, field, field));
        var swapped = field with
        {
            Units = field.Units.Select(unit => unit.Cell == boardA ? unit with { Col = boardSameTier.Col }
                : unit.Cell == boardSameTier ? unit with { Col = boardA.Col } : unit).ToArray()
        };
        Assert.True(ActionCompiler.VerifyMoveIdentity(sameSwap, field, swapped));
        Assert.Null(ActionCompiler.VerifyMoveIdentity(sameSwap, field, swapped with { Round = field.Round + 1 }));
        Assert.Null(ActionCompiler.VerifyMoveIdentity(sameSwap, field, swapped with
        {
            Units = swapped.Units.Select(unit => unit.Cell == boardA ? unit with { Operator = null } : unit).ToArray()
        }));
    }

    [Fact]
    public async Task VerifiedFastAutoPlacementImmediatelyCommitsFieldUpdate()
    {
        Directory.CreateDirectory(_root);
        var api = await HostApi.CreateAsync(Path.Combine(AppContext.BaseDirectory, "data"), _root);
        try
        {
            api.CreateShopReader(new ThrowingOcrEngine());
            api.InitializeField(Path.Combine(AppContext.BaseDirectory, "data"), new ThrowingOcrEngine());
            var from = new FieldCell("bench", 9, 0);
            var to = new FieldCell("board", 1, 1);
            api.SetFieldOperator(from, "杰克");

            FieldState? published = null;
            api.Changed += (kind, payload) => { if (kind == "field") published = (FieldState)payload; };

            var step = new ControlStep(new MoveAction(from, to, "right", "杰克"));
            var job = new ControlJob("auto-verified", "auto", "auto", "running", [step], null, null, DateTimeOffset.UtcNow, null);
            api.RecordControlJob(job);
            api.RecordControlJob(job with
            {
                State = "done",
                Steps = [step with { State = "done", Verified = true }],
                EndedAt = DateTimeOffset.UtcNow
            });

            var unit = Assert.Single(api.Field!.Units);
            Assert.Equal(to, unit.Cell);
            Assert.Equal("杰克", unit.Operator);
            Assert.Equal("drag", unit.Source);
            Assert.NotNull(published);
            Assert.Equal(to, Assert.Single(published!.Units).Cell);
        }
        finally
        {
            api.CloseShopAdvice();
        }
    }

    [Fact]
    public void AlphaArkFieldThrottleDetectsMoneyChangeForManualBenchSell()
    {
        var throttle = new AlphaArkFieldThrottle();
        throttle.RecordScan("1:A|2:B", remainingDeploy: 1, nowTicks: 1000, money: 2);

        // Same round, shop, deploy slots, and money -> throttled.
        Assert.False(throttle.ShouldScan(9, 9, "1:A|2:B", remainingDeploy: 1, nowTicks: 1500, money: 2));

        // Manual bench sell increases money (2 -> 4) without changing shop cards or deploy slots -> triggers scan immediately.
        Assert.True(throttle.ShouldScan(9, 9, "1:A|2:B", remainingDeploy: 1, nowTicks: 1600, money: 4));

        // SyncVerifiedDeploy updates deploy baseline without triggering redundant rescan.
        throttle.RecordScan("1:A|2:B", remainingDeploy: 1, nowTicks: 1700, money: 4);
        throttle.SyncVerifiedDeploy(remainingDeploy: 0, nowTicks: 1800);
        Assert.False(throttle.ShouldScan(9, 9, "1:A|2:B", remainingDeploy: 0, nowTicks: 1900, money: 4));
    }

    [Fact]
    public void AlphaArkLinkStepsFoldInternallyAndFormatOperatorNames()
    {
        var req = new System.Text.Json.Nodes.JsonObject
        {
            ["steps"] = 2,
            ["links"] = new System.Text.Json.Nodes.JsonArray()
        };
        var built = new AlphaArkRankBuildResult(
            req,
            [],
            new Dictionary<int, string> { [201] = "镜匠", [202] = "承曦格雷伊" },
            new Dictionary<int, FieldCell> { [201] = new("board", 1, 0), [202] = new("board", 2, 0) },
            [],
            [],
            [],
            2,
            "m05",
            [],
            null);

        using var linkDoc = System.Text.Json.JsonDocument.Parse("""{"ranked":[{"kind":"link","source":201,"target":202,"logit":1.5}]}""");
        using var endDoc = System.Text.Json.JsonDocument.Parse("""{"ranked":[{"kind":"refresh","logit":1.2}]}""");
        var initialRanked = new[] { linkDoc.RootElement.GetProperty("ranked")[0].Clone() };

        // Label names the linked operators explicitly instead of opaque "建立连携".
        var described = AlphaArkShopPolicy.DescribeAction(
            initialRanked[0],
            new Dictionary<int, int>(),
            new Dictionary<int, string>(),
            built.UidToOperatorName,
            new Dictionary<int, string>(),
            built.UidToCell,
            req);
        Assert.Equal("link", described.Kind);
        Assert.Contains("镜匠", described.Label);
        Assert.Contains("承曦格雷伊", described.Label);

        // FoldInternalLinkSteps records [201, 202] into request["links"], increments steps, and advances to the real action.
        int calls = 0;
        System.Text.Json.Nodes.JsonObject? seenReq = null;
        var (nextBuilt, _, nextRanked) = AlphaArkShopPolicy.FoldInternalLinkSteps(
            built,
            linkDoc.RootElement.Clone(),
            initialRanked,
            simReq =>
            {
                calls++;
                seenReq = simReq.DeepClone().AsObject();
                return endDoc.RootElement.Clone();
            });

        Assert.Equal(1, calls);
        Assert.Single(nextRanked);
        Assert.Equal("refresh", nextRanked[0].GetProperty("kind").GetString());
        Assert.Equal(3, nextBuilt.Request!["steps"]!.GetValue<int>());
        var links = seenReq!["links"]!.AsArray();
        Assert.Single(links);
        Assert.Equal(201, links[0]![0]!.GetValue<int>());
        Assert.Equal(202, links[0]![1]!.GetValue<int>());
        var linked = seenReq["linked"]!.AsArray();
        Assert.Single(linked);
        Assert.Equal(201, linked[0]!.GetValue<int>());
    }

    [Fact]
    public async Task ManualInterruptRevertsAutoPlacementToManualAndEmitsSettings()
    {
        Directory.CreateDirectory(_root);
        var api = await HostApi.CreateAsync(Path.Combine(AppContext.BaseDirectory, "data"), _root);
        try
        {
            api.SaveSettings(api.Settings with
            {
                Control = new ControlSettings(Enabled: true, Consent: ControlSettings.ConsentVersion,
                    Mode: "auto", AutoPlacement: true, FastPlacement: true)
            });
            Assert.True(api.Settings.Control.AutoPlacement);

            SettingsDto? emitted = null;
            api.Changed += (name, val) => { if (name == "settings") emitted = (SettingsDto)val; };

            // Manual UI job stopped does not touch AutoPlacement.
            api.OnControlJobChangedForAutoPlacement(new ControlJob("j1", "ui", "auto", "stopped", [], "user", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            Assert.True(api.Settings.Control.AutoPlacement);
            Assert.Null(emitted);

            // Auto job completed normally keeps AutoPlacement enabled.
            api.OnControlJobChangedForAutoPlacement(new ControlJob("j2", "auto", "auto", "done", [], null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            Assert.True(api.Settings.Control.AutoPlacement);
            Assert.Null(emitted);

            // Auto job interrupted by user mouse/keyboard input reverts to Manual mode immediately.
            api.OnControlJobChangedForAutoPlacement(new ControlJob("j3", "auto", "auto", "stopped", [], "input", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            Assert.False(api.Settings.Control.AutoPlacement);
            Assert.NotNull(emitted);
            Assert.False(emitted!.Control.AutoPlacement);
            Assert.False(api.SettingsStore.LoadSettings().Control.AutoPlacement);
        }
        finally
        {
            api.CloseShopAdvice();
        }
    }

    [Fact]
    public void ShopToggleStepUsesSingleSourceOfTruthForTouchAndKeyboard()
    {
        // Keyboard (PC) always emits A key regardless of resolution or uiScale.
        Assert.Equal(new KeyStep("A"), ActionCompiler.ShopToggleStep(1920, 1080, 1.0, keyboard: true));
        Assert.Equal(new KeyStep("A"), ActionCompiler.ShopToggleStep(1280, 720, 1.5, keyboard: true));

        // Touch (emulator) matches Hud(121, 121) formula with uiScale clamped to [1.0, 100/90].
        var base1080 = Assert.IsType<TapStep>(ActionCompiler.ShopToggleStep(1920, 1080, 1.0, keyboard: false));
        Assert.Equal(1 - 121d / 1920d, base1080.X, 9);
        Assert.Equal(1 - 121d / 1080d, base1080.Y, 9);

        var clampedLow = Assert.IsType<TapStep>(ActionCompiler.ShopToggleStep(1920, 1080, 0.5, keyboard: false));
        Assert.Equal(base1080.X, clampedLow.X, 9);
        Assert.Equal(base1080.Y, clampedLow.Y, 9);

        double maxK = 100d / 90d;
        var max1080 = Assert.IsType<TapStep>(ActionCompiler.ShopToggleStep(1920, 1080, maxK, keyboard: false));
        var clampedHigh = Assert.IsType<TapStep>(ActionCompiler.ShopToggleStep(1920, 1080, 1.8, keyboard: false));
        Assert.Equal(1 - 121d * maxK / 1920d, max1080.X, 9);
        Assert.Equal(1 - 121d * maxK / 1080d, max1080.Y, 9);
        Assert.Equal(max1080.X, clampedHigh.X, 9);
        Assert.Equal(max1080.Y, clampedHigh.Y, 9);

        double s720 = Math.Min(1280d / 1920d, 720d / 1080d);
        var scaled720 = Assert.IsType<TapStep>(ActionCompiler.ShopToggleStep(1280, 720, maxK, keyboard: false));
        Assert.Equal(1 - 121d * s720 * maxK / 1280d, scaled720.X, 9);
        Assert.Equal(1 - 121d * s720 * maxK / 720d, scaled720.Y, 9);

        Assert.Equal(((int)(1920 * .84), (int)(1080 * .88), (int)(1920 * .16), (int)(1080 * .12)),
            ActionCompiler.ShopCollapseLabelRegion(1920, 1080));
    }

    [Fact]
    public async Task AutoShopCollapseAndExpandFlowRespectsModeAndFinishedSpending()
    {
        var openFrame = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-expanded-r14.jpg"));
        var collapsedFrame = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-collapsed-r14.jpg"));
        var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        var shop = new[] { new ShopItem { SlotIndex = 0, Name = "杰克", Price = 2, PriceKnown = true } };

        // Manual mode never calls toggle.
        {
            var dir = Path.Combine(_root, "manual");
            Directory.CreateDirectory(dir);
            var api = await HostApi.CreateAsync(dataDir, dir);
            try
            {
                api.CreateShopReader(new EmptyOcrEngine());
                api.InitializeField(dataDir, new EmptyOcrEngine());
                api.UpdateConnection(new Connection("connected", Source: "pc"));
                api.SaveSettings(api.Settings with
                {
                    ShopAdvice = true,
                    ShopAdviceEngine = "alphaark_bloodwolf",
                    Control = new ControlSettings(Enabled: true, Consent: ControlSettings.ConsentVersion,
                        Mode: "auto", AutoPlacement: false, FastPlacement: true)
                });
                var sent = new List<InputStep>();
                api.AutoShopContextProvider = () => new HostApi.AutoShopToggleContext(
                    () => openFrame,
                    () => Task.FromResult<IGameInput>(new RecordingInput(step => sent.Add(step))),
                    IsKeyboard: true,
                    CheckTarget: () => true);

                var economy = new EconomyReading(Round: 1, Money: 6, Level: 1, UpgradeCost: 6, IsRest: true)
                    { RefreshCost = 1, RemainingDeploy = 2, FreeRefreshCount = 0 };
                await api.ObserveFieldAsync(openFrame, DateTimeOffset.UtcNow, economy, mainScreen: true, shopVisible: true, shop: shop);
                await api.PendingAlphaArkFieldScan;

                Assert.Empty(sent);
                Assert.Null(api.Field);
                Assert.Null(api.GetFreshFieldGeometry(1920, 1080, shopOpen: true, round: 1));
            }
            finally { api.CloseShopAdvice(); }
        }

        // Auto mode with Money > 0: collapse -> scan collapsed frame -> re-expand -> second tick with same shopKey does NOT re-collapse.
        {
            var dir = Path.Combine(_root, "auto-open");
            Directory.CreateDirectory(dir);
            var api = await HostApi.CreateAsync(dataDir, dir);
            try
            {
                api.CreateShopReader(new EmptyOcrEngine());
                api.InitializeField(dataDir, new EmptyOcrEngine());
                api.UpdateConnection(new Connection("connected", Source: "pc"));
                api.SaveSettings(api.Settings with
                {
                    ShopAdvice = true,
                    ShopAdviceEngine = "alphaark_bloodwolf",
                    Control = new ControlSettings(Enabled: true, Consent: ControlSettings.ConsentVersion,
                        Mode: "auto", AutoPlacement: true, FastPlacement: true)
                });
                bool screenShopOpen = true;
                var sent = new List<InputStep>();
                var transitionStates = new List<bool>();
                api.AutoShopContextProvider = () => new HostApi.AutoShopToggleContext(
                    () => screenShopOpen ? openFrame : collapsedFrame,
                    () => Task.FromResult<IGameInput>(new RecordingInput(step =>
                    {
                        sent.Add(step);
                        transitionStates.Add(api.IsAutoShopTransitionInFlight);
                        screenShopOpen = !screenShopOpen;
                    })),
                    IsKeyboard: true,
                    CheckTarget: () => true);

                var t0 = DateTimeOffset.UtcNow;
                var economy = new EconomyReading(Round: 1, Money: 6, Level: 1, UpgradeCost: 6, IsRest: true)
                    { RefreshCost = 1, RemainingDeploy = 2, FreeRefreshCount = 0 };
                await api.ObserveFieldAsync(openFrame, t0, economy, mainScreen: true, shopVisible: true, shop: shop);
                await api.PendingAlphaArkFieldScan;

                Assert.Equal(new InputStep[] { new KeyStep("A"), new KeyStep("A") }, sent);
                Assert.All(transitionStates, Assert.True);
                Assert.True(screenShopOpen);
                Assert.False(api.IsAutoShopTransitionInFlight);
                Assert.NotNull(api.GetFreshFieldGeometry(1920, 1080, shopOpen: false, round: 1));
                Assert.Null(api.GetFreshFieldGeometry(1920, 1080, shopOpen: true, round: 1));

                // Second tick with the same shopKey and remainingDeploy must not ping-pong.
                await api.ObserveFieldAsync(openFrame, t0.AddMilliseconds(300), economy, mainScreen: true, shopVisible: true, shop: shop);
                await api.PendingAlphaArkFieldScan;

                Assert.Equal(2, sent.Count);
            }
            finally { api.CloseShopAdvice(); }
        }

        // Auto mode with Money == 0 and FreeRefresh == 0 (finishedSpending): collapse -> scan -> keep collapsed.
        {
            var dir = Path.Combine(_root, "auto-finished");
            Directory.CreateDirectory(dir);
            var api = await HostApi.CreateAsync(dataDir, dir);
            try
            {
                api.CreateShopReader(new EmptyOcrEngine());
                api.InitializeField(dataDir, new EmptyOcrEngine());
                api.UpdateConnection(new Connection("connected", Source: "pc"));
                api.SaveSettings(api.Settings with
                {
                    ShopAdvice = true,
                    ShopAdviceEngine = "alphaark_bloodwolf",
                    Control = new ControlSettings(Enabled: true, Consent: ControlSettings.ConsentVersion,
                        Mode: "auto", AutoPlacement: true, FastPlacement: true)
                });
                bool screenShopOpen = true;
                var sent = new List<InputStep>();
                api.AutoShopContextProvider = () => new HostApi.AutoShopToggleContext(
                    () => screenShopOpen ? openFrame : collapsedFrame,
                    () => Task.FromResult<IGameInput>(new RecordingInput(step =>
                    {
                        sent.Add(step);
                        screenShopOpen = !screenShopOpen;
                    })),
                    IsKeyboard: true,
                    CheckTarget: () => true);

                var economy = new EconomyReading(Round: 1, Money: 0, Level: 1, UpgradeCost: 6, IsRest: true)
                    { RefreshCost = 1, RemainingDeploy = 2, FreeRefreshCount = 0 };
                await api.ObserveFieldAsync(openFrame, DateTimeOffset.UtcNow, economy, mainScreen: true, shopVisible: true, shop: shop);
                await api.PendingAlphaArkFieldScan;

                Assert.Equal(new InputStep[] { new KeyStep("A") }, sent);
                Assert.False(screenShopOpen);
                Assert.False(api.IsAutoShopTransitionInFlight);
            }
            finally { api.CloseShopAdvice(); }
        }
    }

    [Fact]
    public async Task AutoShopExpandOnShopClosedDeduplicatesToPreventLoops()
    {
        var openFrame = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-expanded-r14.jpg"));
        var collapsedFrame = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-collapsed-r14.jpg"));
        var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        Directory.CreateDirectory(_root);
        var api = await HostApi.CreateAsync(dataDir, _root);
        try
        {
            api.CreateShopReader(new EmptyOcrEngine());
            api.InitializeField(dataDir, new EmptyOcrEngine());
            api.UpdateConnection(new Connection("connected", Source: "pc"));
            api.SaveSettings(api.Settings with
            {
                ShopAdvice = true,
                ShopAdviceEngine = "alphaark_bloodwolf",
                Control = new ControlSettings(Enabled: true, Consent: ControlSettings.ConsentVersion,
                    Mode: "auto", AutoPlacement: true, FastPlacement: true)
            });
            bool screenShopOpen = false;
            var sent = new List<InputStep>();
            api.AutoShopContextProvider = () => new HostApi.AutoShopToggleContext(
                () => screenShopOpen ? openFrame : collapsedFrame,
                () => Task.FromResult<IGameInput>(new RecordingInput(step =>
                {
                    sent.Add(step);
                    screenShopOpen = !screenShopOpen;
                })),
                IsKeyboard: true,
                CheckTarget: () => true);

            var economyR1 = new EconomyReading(Round: 1, Money: 5, Level: 1, UpgradeCost: 6, IsRest: true)
                { RefreshCost = 1, RemainingDeploy = 2, FreeRefreshCount = 0 };
            await api.ObserveBoardTurn(collapsedFrame, DateTimeOffset.UtcNow, economyR1, main: true, visible: false, shop: []);

            // First shopClosed expands once.
            await api.ScheduleAutoExpandShopForModelAsync();
            Assert.Single(sent);
            Assert.True(screenShopOpen);

            // Simulate user manually closing the shop on the same (round, money, fieldUpdatedAt): must NOT loop.
            screenShopOpen = false;
            await api.ScheduleAutoExpandShopForModelAsync();
            Assert.Single(sent);
            Assert.False(screenShopOpen);

            // Resetting auto state clears dedupe and allows expanding again.
            api.ResetAutoPlacementSignature();
            await api.ScheduleAutoExpandShopForModelAsync();
            Assert.Equal(2, sent.Count);
            Assert.True(screenShopOpen);

            // Advancing to a new round also resets dedupe and allows expanding again.
            screenShopOpen = false;
            var economyR2 = economyR1 with { Round = 2 };
            await api.ObserveBoardTurn(collapsedFrame, DateTimeOffset.UtcNow.AddSeconds(1), economyR2, main: true, visible: false, shop: []);
            await api.ScheduleAutoExpandShopForModelAsync();
            Assert.Equal(3, sent.Count);
            Assert.True(screenShopOpen);
        }
        finally { api.CloseShopAdvice(); }
    }

    [Fact]
    public void AutoShopTransitionFreezesAutoPlacement()
    {
        var updatedAt = "2026-12-22T07:00:00Z";
        var field = new FieldState("map_1", 3, updatedAt,
            [new FieldUnit("bench", 1, 0, 3, "慕斯", "sure")], []);
        var plan = new PlacementResult(updatedAt, updatedAt, "alphaark",
            [new PlacementMove("慕斯", new("bench", 1, 0), new("board", 2, 1), "right")],
            0, [], null, null, []);
        var auto = new ControlSettings(Enabled: true, Consent: 1, Mode: "auto", AutoPlacement: true);
        var endAdvice = new ShopAdvice(1, "alphaark_bloodwolf", "ready", [], new ShopAction("end", null, null, "结束回合"), null);

        Assert.NotNull(HostApi.PlanAutoPlacement(plan, "final", field, auto, "rest", true, false, endAdvice,
            autoShopTransitionInFlight: false));
        Assert.Null(HostApi.PlanAutoPlacement(plan, "final", field, auto, "rest", true, false, endAdvice,
            autoShopTransitionInFlight: true));
    }

    [Fact]
    public void AdjustExpandedDropTargetCompensatesBoardToBoardMoves()
    {
        using var compiler = new ActionCompiler(new ThrowingOcrEngine(), Path.Combine(AppContext.BaseDirectory, "data"));
        var projection = new BoardProjection([
            ((0d, 0d), (0.20, 0.20)),
            ((7d, 0d), (0.80, 0.20)),
            ((7d, 5d), (0.80, 0.70)),
            ((0d, 5d), (0.20, 0.70)),
        ]);
        var from = new FieldCell("board", 5, 0);
        var to = new FieldCell("board", 4, 0);
        var anchors = new Dictionary<FieldCell, (double X, double Y)>
        {
            [from] = (0.65, 0.22),
            [to] = (0.55, 0.22),
        };
        var collapsedGeo = new FieldOverlayGeometry(projection, anchors, new Dictionary<FieldCell, FieldBadge>(),
            BoardCamera.Collapsed, BossRound: false);
        var expandedGeo = collapsedGeo with { Camera = BoardCamera.Expanded };
        var bossExpandedGeo = collapsedGeo with { Camera = BoardCamera.Expanded, BossRound = true };
        var move = new MoveAction(from, to, "right", "星极");

        var collapsedPlan = compiler.CompileMoveFast(move, collapsedGeo, 1920, 1080, "星极");
        var expandedPlan = compiler.CompileMoveFast(move, expandedGeo, 1920, 1080, "星极");
        var bossExpandedPlan = compiler.CompileMoveFast(move, bossExpandedGeo, 1920, 1080, "星极");

        Assert.NotNull(collapsedPlan.Plan);
        Assert.NotNull(expandedPlan.Plan);
        Assert.NotNull(bossExpandedPlan.Plan);

        var collapsedDrag = Assert.IsType<DragStep>(collapsedPlan.Plan!.Steps[0]);
        var expandedDrag = Assert.IsType<DragStep>(expandedPlan.Plan!.Steps[0]);
        var bossExpandedDrag = Assert.IsType<DragStep>(bossExpandedPlan.Plan!.Steps[0]);

        // Live bug fix (16:38:10 / 16:38:43): board -> board on Expanded camera shifts target to Collapsed coordinates.
        Assert.True(Math.Abs(expandedDrag.Y2 - collapsedDrag.Y2) > 0.01,
            $"Expected Expanded board->board drop Y2 shift, got collapsed={collapsedDrag.Y2:F4} expanded={expandedDrag.Y2:F4}");
        Assert.True(expandedDrag.Y2 > collapsedDrag.Y2,
            $"Expected Expanded board->board drop Y2 to shift downward toward Collapsed board, got collapsed={collapsedDrag.Y2:F4} expanded={expandedDrag.Y2:F4}");
        // Non-shift guard: BossRound uses a fixed camera and must NOT apply the shift.
        Assert.Equal(collapsedDrag.Y2, bossExpandedDrag.Y2, 6);
    }

    [Fact]
    public void CompileEquipActionUsesEquipmentBagRowAndCollapsesShopWhenOpen()
    {
        var openBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-expanded-r14.jpg"));
        using var stream = new MemoryStream(openBytes);
        using var bmp = new Bitmap(stream);
        var projection = new BoardProjection([
            ((0d, 0d), (0.20, 0.20)),
            ((7d, 0d), (0.80, 0.20)),
            ((7d, 5d), (0.80, 0.70)),
            ((0d, 5d), (0.20, 0.70)),
        ]);
        var target = new FieldCell("board", 2, 1);
        var anchors = new Dictionary<FieldCell, (double X, double Y)> { [target] = (0.40, 0.35) };
        var geo = new FieldOverlayGeometry(projection, anchors, new Dictionary<FieldCell, FieldBadge>(),
            BoardCamera.Expanded, BossRound: false);

        // Single source of truth for bag slot coordinates via EquipmentBagReader.EquipRow & SlotCount.
        Assert.Null(ActionCompiler.ResolveBagPosition(geo, -1));
        Assert.Null(ActionCompiler.ResolveBagPosition(geo, EquipmentBagReader.SlotCount));
        var expectedBag = projection.Project(1 + 1.5, EquipmentBagReader.EquipRow);
        var resolvedBag = ActionCompiler.ResolveBagPosition(geo, 1);
        Assert.NotNull(resolvedBag);
        Assert.Equal(expectedBag.X, resolvedBag!.X, 6);
        Assert.Equal(expectedBag.Y, resolvedBag.Y, 6);

        var field = new FieldState("m05", 14, "2026-12-22T08:40:00Z",
            [new FieldUnit("board", 2, 1, 3, "杰克", "sure")],
            [])
        {
            Bag = [new FieldBagSlot(1, "老旧护盾", null, false, 0.95)]
        };
        var frame = new ControlFrame(openBytes, bmp.Width, bmp.Height, field, null, Keyboard: true);
        using var compiler = new ActionCompiler(new ReadyBoardOcrStub(), Path.Combine(AppContext.BaseDirectory, "data"));

        var action = new EquipAction(1, target, "老旧护盾", "杰克");
        var compiled = compiler.Compile(action, frame);
        Assert.True(compiled.Plan is not null, compiled.Problem);

        // Shop is open -> must prepend ShopToggleStep + WaitStep(350) before FastMoveDrag.
        var steps = compiled.Plan!.Steps;
        Assert.Equal(3, steps.Count);
        Assert.Equal(ActionCompiler.ShopToggleStep(bmp.Width, bmp.Height, GameUiScale.Shop(bmp), keyboard: true), steps[0]);
        Assert.Equal(new WaitStep(350), steps[1]);
        var drag = Assert.IsType<DragStep>(steps[2]);
        Assert.Equal(50, drag.HoldMs);
        Assert.InRange(drag.MoveMs, 300, 440);
        Assert.Equal(60, drag.ReleaseMs);
        Assert.Equal(2.0, drag.SlopeIn);
        Assert.Equal(0.0, drag.SlopeOut);

        // Verify: bag slot emptied -> true; unchanged -> false; occluded -> null.
        var emptiedField = field with { Bag = [] };
        var equippedField = field with
        {
            Bag = [],
            Units = [new FieldUnit("board", 2, 1, 3, "杰克", "sure") { Equipment = [new FieldEquipment("老旧护盾", false)] }]
        };
        var occludedField = field with { Bag = [new FieldBagSlot(1, null, null, true, 0)] };
        Assert.True(compiler.Verify(action, frame, frame with { Field = emptiedField }).Ok);
        Assert.True(compiler.Verify(action, frame, frame with { Field = equippedField }).Ok);
        Assert.False(compiler.Verify(action, frame, frame).Ok);
        Assert.Null(compiler.Verify(action, frame, frame with { Field = occludedField }).Ok);
    }

    [Fact]
    public void PlanAutoActionSupportsFullActionSuiteAndPreventsLoops()
    {
        var updatedAt = "2026-12-22T08:40:00Z";
        var benchCell = new FieldCell("bench", 1, 0);
        var boardCell = new FieldCell("board", 2, 1);
        var field = new FieldState("m05", 5, updatedAt,
        [
            new FieldUnit("bench", 1, 0, 3, "慕斯", "sure"),
            new FieldUnit("board", 2, 1, 4, "杰克", "sure"),
        ], [])
        {
            Bag = [new FieldBagSlot(2, "老旧护盾", null, false, 0.96)]
        };

        MatchState MakeState(int money = 8, int level = 3, bool frozen = false, bool slot0Bought = false, int slot0Price = 3, string slot0Name = "星极")
        {
            var s = new MatchState
            {
                Round = MatchFact<int?>.Of(5),
                MapId = MatchFact<string?>.Of("m05"),
                Money = MatchFact<int?>.Of(money),
                Level = MatchFact<int?>.Of(level),
                Frozen = MatchFact<bool?>.Of(frozen),
            };
            s.Shop[0] = new MatchCard
            {
                Bought = MatchFact<bool?>.Of(slot0Bought),
                Price = MatchFact<int?>.Of(slot0Price),
                Card = MatchFact<MatchEntity?>.Of(new MatchEntity { Name = MatchFact<string?>.Of(slot0Name) })
            };
            return s;
        }

        var state = MakeState();
        var manual = new ControlSettings(Enabled: true, Consent: 1, Mode: "auto", AutoPlacement: false);
        var auto = new ControlSettings(Enabled: true, Consent: 1, Mode: "auto", AutoPlacement: true);
        var placement = new PlacementResult(updatedAt, updatedAt, "alphaark",
            [new PlacementMove("慕斯", benchCell, new("board", 3, 1), "right")],
            0, [], null, null, []);

        var buyAdvice = new ShopAdvice(1, "alphaark_bloodwolf", "ready", [], new ShopAction("buy", 0, "char_1", "买第 1 格"), null);
        var offerAdvice = new ShopAdvice(2, "alphaark_bloodwolf", "ready", [], new ShopAction("offer", 0, "char_1", "免费选第 1 格"), null);
        var sellAdvice = new ShopAdvice(3, "alphaark_bloodwolf", "ready", [], new ShopAction("sell", null, "慕斯", "卖出 慕斯", TargetCell: benchCell), null);
        var equipAdvice = new ShopAdvice(4, "alphaark_bloodwolf", "ready", [], new ShopAction("equip", null, "杰克", "装备 老旧护盾", TargetCell: boardCell, BagSlot: 2, ItemName: "老旧护盾"), null);
        var refreshAdvice = new ShopAdvice(5, "alphaark_bloodwolf", "ready", [], new ShopAction("refresh", null, null, "刷新商店"), null);
        var upgradeAdvice = new ShopAdvice(6, "alphaark_bloodwolf", "ready", [], new ShopAction("upgrade", null, null, "升级调度中心"), null);
        var freezeAdvice = new ShopAdvice(7, "alphaark_bloodwolf", "ready", [], new ShopAction("freeze", null, null, "冻结商店"), null);
        var fieldAdvice = new ShopAdvice(8, "alphaark_bloodwolf", "ready", [], new ShopAction("field", null, "慕斯", "上场 慕斯", TargetCell: benchCell), null);
        var benchAdvice = new ShopAdvice(9, "alphaark_bloodwolf", "ready", [], new ShopAction("bench", null, "杰克", "下场 杰克", TargetCell: boardCell), null);
        var endAdvice = new ShopAdvice(10, "alphaark_bloodwolf", "ready", [], new ShopAction("end", null, null, "结束回合"), null);
        var adaptAdvice = new AdaptAdvice("ok", null, 3, "bounty", "AlphaArk",
        [
            new AdaptCard(0, "c0", "选项A", null, null, null, 2, 0.2, 0.2),
            new AdaptCard(1, "c1", "选项B", null, null, null, 1, 1.4, 0.6),
            new AdaptCard(2, "c2", "选项C", null, null, null, 3, 0.1, 0.2),
        ], [], Engine: "alphaark_bloodwolf");

        // Manual mode MUST return null for every single action type.
        foreach (var adv in new[] { buyAdvice, offerAdvice, sellAdvice, equipAdvice, refreshAdvice, upgradeAdvice, freezeAdvice, fieldAdvice, benchAdvice, endAdvice })
            Assert.Null(HostApi.PlanAutoAction(adv, placement, "final", field, state, manual, "rest", true, false));
        Assert.Null(HostApi.PlanAutoAdapt(adaptAdvice, manual, "adapt", false));

        // Buy
        var buyPlan = HostApi.PlanAutoAction(buyAdvice, null, null, field, state, auto, "rest", true, false, remainingDeploy: 1);
        Assert.Equal(new GameAction[] { new BuyAction(0, "星极") }, buyPlan!.Value.Actions);
        // Unaffordable buy skipped
        Assert.Null(HostApi.PlanAutoAction(buyAdvice, null, null, field, MakeState(money: 1), auto, "rest", true, false));

        // Offer (promo free-pick)
        var offerState = MakeState(money: 0, slot0Price: 0, slot0Name: "赠送干员");
        var offerPlan = HostApi.PlanAutoAction(offerAdvice, null, null, field, offerState, auto, "rest", true, false);
        Assert.Equal(new GameAction[] { new BuyAction(0, "赠送干员") }, offerPlan!.Value.Actions);

        // Sell
        var sellPlan = HostApi.PlanAutoAction(sellAdvice, null, null, field, state, auto, "rest", true, false);
        Assert.Equal(new GameAction[] { new SellAction(benchCell, "慕斯") }, sellPlan!.Value.Actions);

        // Equip
        var equipPlan = HostApi.PlanAutoAction(equipAdvice, null, null, field, state, auto, "rest", true, false);
        Assert.Equal(new GameAction[] { new EquipAction(2, boardCell, "老旧护盾", "杰克") }, equipPlan!.Value.Actions);
        // Invalid bag slot rejected
        var badEquip = equipAdvice with { Action = equipAdvice.Action! with { BagSlot = EquipmentBagReader.SlotCount } };
        Assert.Null(HostApi.PlanAutoAction(badEquip, null, null, field, state, auto, "rest", true, false));

        // Refresh & Upgrade
        Assert.Equal(new GameAction[] { new RefreshAction() },
            HostApi.PlanAutoAction(refreshAdvice, null, null, field, state, auto, "rest", true, false)!.Value.Actions);
        Assert.Equal(new GameAction[] { new UpgradeAction() },
            HostApi.PlanAutoAction(upgradeAdvice, null, null, field, state, auto, "rest", true, false)!.Value.Actions);

        // Freeze (skipped when already frozen)
        Assert.Equal(new GameAction[] { new FreezeAction(true) },
            HostApi.PlanAutoAction(freezeAdvice, null, null, field, state, auto, "rest", true, false)!.Value.Actions);
        Assert.Null(HostApi.PlanAutoAction(freezeAdvice, null, null, field, MakeState(frozen: true), auto, "rest", true, false));

        // Field & Bench moves
        Assert.Single(HostApi.PlanAutoAction(fieldAdvice, placement, "midshop", field, state, auto, "rest", true, false)!.Value.Actions
            .OfType<MoveAction>());
        Assert.Single(HostApi.PlanAutoAction(benchAdvice, placement, "midshop", field, state, auto, "rest", true, false)!.Value.Actions
            .OfType<MoveAction>());

        // A valid final layout contains one target per board operator, including in-place targets.
        var target = new PlacementMove("杰克", boardCell, new("board", 3, 1), "right");
        var final = placement with { Moves = [target] };
        var solved = placement with { Moves = [target with { To = boardCell }] };
        GameAction[]? End(PlacementResult? plan, FieldState? observed, string phase = "final") =>
            HostApi.PlanAutoAction(endAdvice, plan, phase, observed, state, auto, "rest", true, false)?.Actions;
        Assert.IsType<MoveAction>(Assert.Single(End(final, field)!));
        Assert.Equal(new GameAction[] { new ReadyAction(true) }, End(solved, field));
        Assert.Null(End(null, field));
        Assert.Null(End(placement with { Moves = [] }, field));
        Assert.Null(End(solved, null));
        Assert.Null(End(solved, field with { Units = [field.Units[0]] }));
        Assert.Null(End(solved, field with { Units = [field.Units[1] with { Status = "pending" }] }));
        Assert.Null(End(solved, field with { Units = [field.Units[1] with { Operator = null }] }));
        Assert.Null(End(solved, field with { Units = [.. field.Units, field.Units[0] with { Zone = "board" }] }));
        Assert.Null(End(solved, field, "midshop"));
        Assert.Null(End(solved with { BasedOn = "stale" }, field));
        Assert.Null(End(placement, field));
        var parked = solved with { Moves = [.. solved.Moves, .. placement.Moves] };
        Assert.IsType<MoveAction>(Assert.Single(End(parked, field)!));
        Assert.Null(End(parked, field with { Units = [field.Units[1]] }));
        Assert.Null(End(final, field with { Summons = [new("board", 3, 1, "召唤物", null)] }));

        // Multi-signature dedupe + circuit breaker on unchanged AutoStateKey
        var attempted = new HashSet<string>(StringComparer.Ordinal) { buyPlan.Value.Signature };
        Assert.Null(HostApi.PlanAutoAction(buyAdvice, null, null, field, state, auto, "rest", true, false,
            remainingDeploy: 1, lastStateKey: buyPlan.Value.StateKey, attemptedSignatures: attempted, attemptsOnState: 1));
        var refreshOnSame = HostApi.PlanAutoAction(refreshAdvice, null, null, field, state, auto, "rest", true, false,
            remainingDeploy: 1, lastStateKey: buyPlan.Value.StateKey, attemptedSignatures: attempted, attemptsOnState: 1);
        Assert.NotNull(refreshOnSame);
        attempted.Add(refreshOnSame!.Value.Signature);
        Assert.Null(HostApi.PlanAutoAction(upgradeAdvice, null, null, field, state, auto, "rest", true, false,
            remainingDeploy: 1, lastStateKey: buyPlan.Value.StateKey, attemptedSignatures: attempted, attemptsOnState: 2));

        // Changing money, shop card, frozen, or bag slot produces a new AutoStateKey and resets circuit breaker cleanly.
        Assert.NotNull(HostApi.PlanAutoAction(upgradeAdvice, null, null, field, MakeState(money: 5), auto, "rest", true, false,
            remainingDeploy: 1, lastStateKey: buyPlan.Value.StateKey, attemptedSignatures: attempted, attemptsOnState: 2));
        Assert.NotNull(HostApi.PlanAutoAction(upgradeAdvice, null, null, field, MakeState(slot0Name: "新干员"), auto, "rest", true, false,
            remainingDeploy: 1, lastStateKey: buyPlan.Value.StateKey, attemptedSignatures: attempted, attemptsOnState: 2));
        Assert.NotNull(HostApi.PlanAutoAction(upgradeAdvice, null, null, field, MakeState(frozen: true), auto, "rest", true, false,
            remainingDeploy: 1, lastStateKey: buyPlan.Value.StateKey, attemptedSignatures: attempted, attemptsOnState: 2));
        Assert.NotNull(HostApi.PlanAutoAction(upgradeAdvice, null, null, field with { Bag = [] }, state, auto, "rest", true, false,
            remainingDeploy: 1, lastStateKey: buyPlan.Value.StateKey, attemptedSignatures: attempted, attemptsOnState: 2));

        // AdaptAdvice picks Rank == 1 card index and dedupes unchanged options.
        var adaptPlan = HostApi.PlanAutoAdapt(adaptAdvice, auto, "adapt", false);
        Assert.NotNull(adaptPlan);
        Assert.Equal(new GameAction[] { new PickAdaptAction(1) }, adaptPlan!.Value.Actions);
        var adaptAttempted = new HashSet<string>(StringComparer.Ordinal) { adaptPlan.Value.Signature };
        Assert.Null(HostApi.PlanAutoAdapt(adaptAdvice, auto, "adapt", false,
            lastStateKey: adaptPlan.Value.StateKey, attemptedSignatures: adaptAttempted, attemptsOnState: 1));
        Assert.NotNull(HostApi.PlanAutoAdapt(adaptAdvice with { Round = 9 }, auto, "adapt", false,
            lastStateKey: adaptPlan.Value.StateKey, attemptedSignatures: adaptAttempted, attemptsOnState: 1));
    }

    [Fact]
    public void ModelInputEnhancementsTrackEliteDirLevelPersistenceAndShopOnlyFastPath()
    {
        // 1. MAA DragInitialLevels / DragEliteLevels lookup across I..VI tiers.
        Assert.Equal(false, FieldReader.ResolveDetailEliteFromLevel(1, 55));
        Assert.Equal(true, FieldReader.ResolveDetailEliteFromLevel(1, 50));
        Assert.Equal(false, FieldReader.ResolveDetailEliteFromLevel(2, 60));
        Assert.Equal(true, FieldReader.ResolveDetailEliteFromLevel(2, 55));
        Assert.Equal(false, FieldReader.ResolveDetailEliteFromLevel(3, 1));
        Assert.Equal(true, FieldReader.ResolveDetailEliteFromLevel(3, 60));
        Assert.Equal(true, FieldReader.ResolveDetailEliteFromLevel(6, 60));
        Assert.Null(FieldReader.ResolveDetailEliteFromLevel(4, 30));
        Assert.Null(FieldReader.ResolveDetailEliteFromLevel(0, 1));

        // 2. FieldTracker preserves PanelElite (detail panel) and detects same-tier 3-to-1 Elite merge.
        var tracker = new FieldTracker();
        var t0 = DateTimeOffset.UtcNow;
        var boardCell = new FieldCell("board", 2, 1);
        var bench1 = new FieldCell("bench", 1, 0);
        var bench2 = new FieldCell("bench", 2, 0);
        tracker.Observe(new FieldObservation(t0, true, "m1", 5,
            new Dictionary<FieldCell, int> { [boardCell] = 3, [bench1] = 3, [bench2] = 3 }, Money: 10), force: true);
        tracker.SetOperator(boardCell, "维什戴尔", t0.AddMilliseconds(10));
        tracker.SetOperator(bench1, "维什戴尔", t0.AddMilliseconds(20));
        tracker.SetOperator(bench2, "维什戴尔", t0.AddMilliseconds(30));

        // 3 copies merge into 1 surviving board unit (no money gain => not sold).
        tracker.Observe(new FieldObservation(t0.AddSeconds(1), true, "m1", 5,
            new Dictionary<FieldCell, int> { [boardCell] = 3, [bench1] = 0, [bench2] = 0 }, Money: 10), force: true);
        var mergedUnit = Assert.Single(tracker.State!.Units, u => u.Cell == boardCell);
        Assert.True(mergedUnit.Elite);

        // Detail-panel PanelElite updates a unique non-elite unit cleanly.
        var otherCell = new FieldCell("bench", 5, 0);
        tracker.Observe(new FieldObservation(t0.AddSeconds(2), true, "m1", 5,
            new Dictionary<FieldCell, int> { [boardCell] = 3, [otherCell] = 2 }, Money: 10), force: true);
        tracker.SetOperator(otherCell, "芬", t0.AddSeconds(2.1));
        tracker.Observe(new FieldObservation(t0.AddSeconds(2.2), true, "m1", 5,
            new Dictionary<FieldCell, int>(), Money: 10, MainScreen: false)
        { PanelOperator = "芬", PanelElite = false });
        Assert.Equal(false, Assert.Single(tracker.State!.Units, u => u.Cell == otherCell).Elite);

        // 3. ProjectVerifiedMove sets Dir on board destination and clears Dir on bench/displaced.
        var beforeMove = new FieldState("m1", 5, t0.ToString("O"),
        [
            new FieldUnit("bench", 1, 0, 3, "维什戴尔", "manual") { Elite = true },
            new FieldUnit("board", 3, 2, 2, "芬", "manual") { Dir = "left" }
        ], []);
        var afterMove = HostApi.ProjectVerifiedMove(beforeMove,
            new MoveAction(new FieldCell("bench", 1, 0), new FieldCell("board", 3, 2), "up", "维什戴尔"),
            t0.AddSeconds(3));
        var deployed = Assert.Single(afterMove.Units, u => u.Cell == new FieldCell("board", 3, 2));
        Assert.Equal("up", deployed.Dir);
        Assert.True(deployed.Elite);
        var benched = Assert.Single(afterMove.Units, u => u.Cell == new FieldCell("bench", 1, 0));
        Assert.Null(benched.Dir);

        // 4. Shop-only auto actions unblock on fresh shop frame without waiting for field rescan.
        var auto = new ControlSettings { Enabled = true, Mode = "auto", AutoPlacement = true };
        var shopRefreshAdvice = new ShopAdvice(1, "alphaark_bloodwolf", "ready", [], new ShopAction("refresh", Label: "刷新"), null);
        var state = new MatchState
        {
            Round = MatchFact<int?>.Of(5),
            MapId = MatchFact<string?>.Of("m1"),
            Money = MatchFact<int?>.Of(8),
            Level = MatchFact<int?>.Of(3),
            Frozen = MatchFact<bool?>.Of(false)
        };
        var waitAfter = t0.AddSeconds(5);
        Assert.Null(HostApi.PlanAutoAction(shopRefreshAdvice, null, null, beforeMove, state, auto, "rest", true, false,
            lastRealFieldObservedAt: t0, waitAfterAt: waitAfter, lastRealShopObservedAt: t0.AddSeconds(4), waitRequiresFieldScan: false));
        Assert.Null(HostApi.PlanAutoAction(shopRefreshAdvice, null, null, beforeMove, state, auto, "rest", true, false,
            lastRealFieldObservedAt: t0.AddSeconds(6), waitAfterAt: waitAfter, lastRealShopObservedAt: waitAfter, waitRequiresFieldScan: false));
        Assert.Null(HostApi.PlanAutoAction(shopRefreshAdvice, null, null, beforeMove, state, auto, "rest", true, false,
            lastRealFieldObservedAt: waitAfter, waitAfterAt: waitAfter, lastRealShopObservedAt: t0.AddSeconds(6), waitRequiresFieldScan: true));
        var unblocked = HostApi.PlanAutoAction(shopRefreshAdvice, null, null, beforeMove, state, auto, "rest", true, false,
            lastRealFieldObservedAt: t0, waitAfterAt: waitAfter, lastRealShopObservedAt: t0.AddSeconds(6), waitRequiresFieldScan: false);
        Assert.NotNull(unblocked);
        Assert.Equal(new GameAction[] { new RefreshAction() }, unblocked!.Value.Actions);
    }

    [Fact]
    public async Task ShopLevelPersistsAcrossRoundsAndAlphaArkStrategyAdviceSupportsSoloCoopAndAutoPick()
    {
        var dataDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "data"));
        var userDir = Path.Combine(_root, "user-strategy-level");
        var api = await HostApi.CreateAsync(dataDir, userDir);

        // Round 10 observed at level 3 (confirmed with two frames).
        api.ObserveEconomy(new EconomyReading(10, 12, 3, 10, true));
        api.ObserveEconomy(new EconomyReading(10, 12, 3, 10, true));
        Assert.Equal(3, api.Match.Economy?.Level);
        Assert.Equal(3, api.GetMatchState().Level.Value);

        // Round 11 starts with shop collapsed (Level == null): level must persist as 3 instead of resetting to null!
        api.ObserveEconomy(new EconomyReading(11, 11, null, null, true));
        api.ObserveEconomy(new EconomyReading(11, 11, null, null, true));
        Assert.Equal(3, api.Match.Economy?.Level);
        Assert.Equal(3, api.GetMatchState().Level.Value);

        // Cover HUD (e.g. Round 11 Adapt screen): Level must still be available!
        api.CoverMatchHud(11, 11);
        Assert.Equal(3, api.GetMatchState().Level.Value);

        // AlphaArk strategy advice works for BOTH multi-player (mode_multi_abyss) and solo, never returning unavailable.
        var multiState = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Covenants = MatchFact<MatchCovenant[]?>.Of([])
        };
        var advice = api.BuildStrategyAdvice(multiState, "alphaark_bloodwolf", "");
        Assert.Equal("ok", advice.Status);
        Assert.Equal("alphaark_bloodwolf", advice.Engine);
        Assert.NotEmpty(advice.Items);
        Assert.Equal("band_bonus", advice.Items[0].StrategyId);
        Assert.Equal(1, advice.Items[0].Rank);

        // PlanAutoStrategy selects highest-ranked visible strategy, dedupes unchanged options, and respects manual mode.
        var visible = new MatchStrategyReader.Option[]
        {
            new("band_cannot", "坎诺特"),
            new("band_amiya", "阿米娅"),
            new("band_harold", "哈洛德")
        };
        var auto = new ControlSettings { Enabled = true, Mode = "auto", AutoPlacement = true };
        var manual = auto with { AutoPlacement = false };
        Assert.Null(HostApi.PlanAutoStrategy(visible, advice, "alphaark_bloodwolf", manual, "strategy", false));
        var picked = HostApi.PlanAutoStrategy(visible, advice, "alphaark_bloodwolf", auto, "strategy", false);
        Assert.NotNull(picked);
        Assert.Equal(new GameAction[] { new PickStrategyAction("band_amiya") }, picked!.Value.Actions);
        var attempted = new HashSet<string>(StringComparer.Ordinal) { picked.Value.Signature };
        Assert.Null(HostApi.PlanAutoStrategy(visible, advice, "alphaark_bloodwolf", auto, "strategy", false,
            lastStateKey: picked.Value.StateKey, attemptedSignatures: attempted, attemptsOnState: 1));
    }

    [Fact]
    public async Task NeverScansBoardUnitsWhileShopIsOpenAndAutoCollapsesOnRecognize()
    {
        var openFrame = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-expanded-r14.jpg"));
        var collapsedFrame = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-collapsed-r14.jpg"));
        var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        ShopItem[] shop = [new ShopItem { SlotIndex = 0, Name = "芬", Price = 2, PriceKnown = true }];
        var economy = new EconomyReading(Round: 1, Money: 6, Level: 1, UpgradeCost: 6, IsRest: true)
            { RefreshCost = 1, RemainingDeploy = 2, FreeRefreshCount = 0 };

        // Control requires a complete board; read-only recognition keeps its separate partial-view contract.
        {
            var dir = Path.Combine(_root, "forbid-open-scan-disabled");
            Directory.CreateDirectory(dir);
            var api = await HostApi.CreateAsync(dataDir, dir);
            try
            {
                api.CreateShopReader(new EmptyOcrEngine());
                api.InitializeField(dataDir, new EmptyOcrEngine());
                var ex = await Assert.ThrowsAsync<RecognitionException>(() =>
                    api.RecognizeFieldFrameAsync(openFrame, DateTimeOffset.UtcNow, economy, mainScreen: true,
                        shopVisible: true, shop: shop, allowShopToggleDuringControl: true));
                Assert.Contains("收起商店", ex.Message);
                Assert.Null(api.Field);
            }
            finally { api.CloseShopAdvice(); }
        }

        // 2. Control enabled (even in Manual AutoPlacement=false): explicit RecognizeFieldFrameAsync auto-collapses -> scans full board -> re-expands.
        {
            var dir = Path.Combine(_root, "auto-collapse-manual-recognize");
            Directory.CreateDirectory(dir);
            var api = await HostApi.CreateAsync(dataDir, dir);
            try
            {
                api.CreateShopReader(new EmptyOcrEngine());
                api.InitializeField(dataDir, new EmptyOcrEngine());
                api.UpdateConnection(new Connection("connected", Source: "pc"));
                api.SaveSettings(api.Settings with
                {
                    ShopAdvice = true,
                    ShopAdviceEngine = "alphaark_bloodwolf",
                    Control = new ControlSettings(Enabled: true, Consent: ControlSettings.ConsentVersion,
                        Mode: "auto", AutoPlacement: false, FastPlacement: true)
                });
                api.ObserveEconomy(economy);
                api.ObserveEconomy(economy);
                bool screenShopOpen = true;
                var sent = new List<InputStep>();
                api.AutoShopContextProvider = () => new HostApi.AutoShopToggleContext(
                    () => screenShopOpen ? openFrame : collapsedFrame,
                    () => Task.FromResult<IGameInput>(new RecordingInput(step =>
                    {
                        sent.Add(step);
                        screenShopOpen = !screenShopOpen;
                    })),
                    IsKeyboard: true,
                    CheckTarget: () => true);

                var field = await api.RecognizeFieldFrameAsync(openFrame, DateTimeOffset.UtcNow, economy, mainScreen: true, shopVisible: true, shop: shop);
                Assert.NotNull(field);
                Assert.Equal(new InputStep[] { new KeyStep("A"), new KeyStep("A") }, sent);
                Assert.True(screenShopOpen);
                Assert.NotNull(api.GetFreshFieldGeometry(1920, 1080, shopOpen: false, round: 1));
                Assert.Null(api.GetFreshFieldGeometry(1920, 1080, shopOpen: true, round: 1));
            }
            finally { api.CloseShopAdvice(); }
        }

        // 3. Auto background scan: if auto-collapse fails (shop stays open), MUST NOT fall back to scanning open-shop frame.
        {
            var dir = Path.Combine(_root, "collapse-fail-no-fallback");
            Directory.CreateDirectory(dir);
            var api = await HostApi.CreateAsync(dataDir, dir);
            try
            {
                api.CreateShopReader(new EmptyOcrEngine());
                api.InitializeField(dataDir, new EmptyOcrEngine());
                api.UpdateConnection(new Connection("connected", Source: "pc"));
                api.SaveSettings(api.Settings with
                {
                    ShopAdvice = true,
                    ShopAdviceEngine = "alphaark_bloodwolf",
                    Control = new ControlSettings(Enabled: true, Consent: ControlSettings.ConsentVersion,
                        Mode: "auto", AutoPlacement: true, FastPlacement: true)
                });
                api.AutoShopContextProvider = () => new HostApi.AutoShopToggleContext(
                    () => openFrame, // Always open -> collapse fails verification
                    () => Task.FromResult<IGameInput>(new RecordingInput(_ => { })),
                    IsKeyboard: true,
                    CheckTarget: () => true);

                await api.ObserveFieldAsync(openFrame, DateTimeOffset.UtcNow, economy, mainScreen: true, shopVisible: true, shop: shop);
                await api.PendingAlphaArkFieldScan;

                Assert.Null(api.Field);
                Assert.Null(api.GetFreshFieldGeometry(1920, 1080, shopOpen: true, round: 1));
            }
            finally { api.CloseShopAdvice(); }
        }
    }

    [Fact]
    public void CompileActionFastUsesConfirmedUiScaleForRefreshBuyUpgradeFreezeWithoutOcr()
    {
        var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        using var compiler = new ActionCompiler(new ThrowingOcrEngine(), dataDir);
        var frame = new ControlFrame([], 1920, 1080, null, new MatchState(), Keyboard: false);
        double k = 1.105;

        // RefreshAction at k=1.105 (shopOpen=true): single exact tap at (1920 - 120*1.105, 1080 - 352*1.105) = (1787, 691), zero OCR, no ShopToggle!
        var refreshRes = compiler.CompileActionFast(new RefreshAction(), frame, k, GameShopTheme.Terminal, shopOpen: true, geometry: null);
        Assert.NotNull(refreshRes.Plan);
        var refreshTap = Assert.IsType<TapStep>(Assert.Single(refreshRes.Plan!.Steps));
        var refreshPt = ControlGesture.Pixel(refreshTap.X, refreshTap.Y, 1920, 1080);
        Assert.InRange(refreshPt.X, 1785, 1789);
        Assert.InRange(refreshPt.Y, 689, 693);

        // RefreshAction when shopOpen=false: prepends ShopToggleStep + WaitStep(320) + Refresh tap.
        var closedRefresh = compiler.CompileActionFast(new RefreshAction(), frame, k, GameShopTheme.Terminal, shopOpen: false, geometry: null);
        Assert.NotNull(closedRefresh.Plan);
        Assert.Equal(3, closedRefresh.Plan!.Steps.Count);
        Assert.IsType<WaitStep>(closedRefresh.Plan.Steps[1]);

        // BuyAction at slot 2 with confirmed k=1.105: double tap at exact ShopLayout.Card(2), zero OCR!
        var buyRes = compiler.CompileActionFast(new BuyAction(2, "海沫"), frame, k, GameShopTheme.Terminal, shopOpen: true, geometry: null);
        Assert.NotNull(buyRes.Plan);
        Assert.Equal(3, buyRes.Plan!.Steps.Count);
        var buyTap1 = Assert.IsType<TapStep>(buyRes.Plan.Steps[0]);
        var buyTap2 = Assert.IsType<TapStep>(buyRes.Plan.Steps[2]);
        Assert.Equal(buyTap1, buyTap2);

        // FreezeAction on PC keyboard uses KeyStep("S"), zero OCR!
        var pcFrame = frame with { Keyboard = true };
        var freezeRes = compiler.CompileActionFast(new FreezeAction(true), pcFrame, k, GameShopTheme.Terminal, shopOpen: true, geometry: null);
        Assert.NotNull(freezeRes.Plan);
        Assert.Equal(new KeyStep("S"), Assert.Single(freezeRes.Plan!.Steps));

        // UpgradeAction with cached UpgradeButton uses double tap on button center, zero OCR!
        var upBtn = new System.Drawing.RectangleF(0.10f, 0.78f, 0.08f, 0.20f);
        var upgradeRes = compiler.CompileActionFast(new UpgradeAction(), frame, k, GameShopTheme.Terminal, shopOpen: true, geometry: null, upgradeButton: upBtn);
        Assert.NotNull(upgradeRes.Plan);
        Assert.Equal(3, upgradeRes.Plan!.Steps.Count);
        var upTap = Assert.IsType<TapStep>(upgradeRes.Plan.Steps[0]);
        Assert.InRange(upTap.X, 0.139, 0.141);
        Assert.InRange(upTap.Y, 0.879, 0.881);
    }

    [Fact]
    public async Task SingleFrameDeployJitterAndRefreshCostOcrNeverTriggerAutoShopToggleLoop()
    {
        // 1. EconomyReader must NOT concatenate a lower-row refresh cost digit ("2") onto "剩余可放置角色："!
        using var dummyBmp = new System.Drawing.Bitmap(1920, 1080);
        using var ms = new MemoryStream();
        dummyBmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        byte[] blankPng = ms.ToArray();
        var ocr = new StubRegionOcrEngine((x, y, w, h) =>
        {
            if (y < 120) return [new("回合 12", (630, 10, 120, 36)), new("休息一下", (780, 10, 120, 36))];
            if (x > 1300 && y > 480 && y < 700 && w > 300)
                return
                [
                    new("冻结", (1480, 660, 80, 36)),
                    new("剩余可放置角色：", (1650, 565, 210, 36)),
                    new("2", (1780, 640, 24, 28)), // Lower-row refresh cost badge — must NOT be read as remainingDeploy!
                    new("刷新", (1750, 668, 80, 36))
                ];
            return [];
        });
        var reader = new EconomyReader(ocr, GameShopTheme.Terminal);
        var eco = await reader.ReadAsync(blankPng, 1920, 1080, 1.105);
        Assert.True(eco.IsRest);
        Assert.Null(eco.RemainingDeploy);

        // 2. AutoShop must not ping-pong when a single frame reports a spurious remainingDeploy spike (0 -> 2 -> 0).
        var openFrame = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-expanded-r14.jpg"));
        var collapsedFrame = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-collapsed-r14.jpg"));
        var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        ShopItem[] shop = [new ShopItem { SlotIndex = 0, Name = "芬", Price = 2, PriceKnown = true }];
        var dir = Path.Combine(_root, "deploy-jitter-no-loop");
        Directory.CreateDirectory(dir);
        var api = await HostApi.CreateAsync(dataDir, dir);
        try
        {
            api.CreateShopReader(new EmptyOcrEngine());
            api.InitializeField(dataDir, new EmptyOcrEngine());
            api.UpdateConnection(new Connection("connected", Source: "pc"));
            api.SaveSettings(api.Settings with
            {
                ShopAdvice = true,
                ShopAdviceEngine = "alphaark_bloodwolf",
                Control = new ControlSettings(Enabled: true, Consent: ControlSettings.ConsentVersion,
                    Mode: "auto", AutoPlacement: true, FastPlacement: true)
            });
            bool screenShopOpen = true;
            var sent = new List<InputStep>();
            api.AutoShopContextProvider = () => new HostApi.AutoShopToggleContext(
                () => screenShopOpen ? openFrame : collapsedFrame,
                () => Task.FromResult<IGameInput>(new RecordingInput(step =>
                {
                    sent.Add(step);
                    screenShopOpen = !screenShopOpen;
                })),
                IsKeyboard: true,
                CheckTarget: () => true);

            var t0 = DateTimeOffset.UtcNow;
            var eco0 = new EconomyReading(Round: 12, Money: 8, Level: 3, UpgradeCost: 7, IsRest: true)
                { RefreshCost = 1, RemainingDeploy = 0, FreeRefreshCount = 0 };
            await api.ObserveFieldAsync(openFrame, t0, eco0, mainScreen: true, shopVisible: true, shop: shop);
            await api.PendingAlphaArkFieldScan;
            Assert.Equal(2, sent.Count); // Initial collapse + re-expand only.

            // Single-frame OCR glitch: RemainingDeploy jumps 0 -> 2, then next frame back to 0.
            var ecoGlitch = eco0 with { RemainingDeploy = 2 };
            await api.ObserveFieldAsync(openFrame, t0.AddMilliseconds(400), ecoGlitch, mainScreen: true, shopVisible: true, shop: shop);
            await api.PendingAlphaArkFieldScan;
            await api.ObserveFieldAsync(openFrame, t0.AddMilliseconds(800), eco0, mainScreen: true, shopVisible: true, shop: shop);
            await api.PendingAlphaArkFieldScan;

            Assert.Equal(2, sent.Count); // Zero extra shop toggles!
        }
        finally { api.CloseShopAdvice(); }
    }

    [Fact]
    public async Task ShopRefreshSkipsBoardScanAndDeterministicBuyHandlesTwoAndThreeMerges()
    {
        // 1. Refresh / spending money never triggers redundant board scan; manual sell (money increase) still does.
        var throttle = new AlphaArkFieldThrottle();
        throttle.RecordScan("0:芬|1:海沫", remainingDeploy: 1, nowTicks: 1000, money: 8);
        Assert.False(throttle.ShouldScan(12, 12, "0:角峰|1:霜叶", remainingDeploy: 1, nowTicks: 1500, money: 7, ignoreShopKeyAndSpend: true));
        Assert.True(throttle.ShouldScan(12, 12, "0:角峰|1:霜叶", remainingDeploy: 1, nowTicks: 1600, money: 10, ignoreShopKeyAndSpend: true));
        Assert.True(throttle.ShouldScan(12, 13, "0:角峰|1:霜叶", remainingDeploy: 1, nowTicks: 1700, money: 7, ignoreShopKeyAndSpend: true));

        // 2. HostApi resolves real merge thresholds from data/operators.json (星极=2, 普通=3) and on-buy/on-sell traits.
        var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        var dir = Path.Combine(_root, "deterministic-shop-mem");
        Directory.CreateDirectory(dir);
        var api = await HostApi.CreateAsync(dataDir, dir);
        Assert.Equal(2, api.ResolveOperatorMergeThreshold("星极"));
        Assert.Equal(3, api.ResolveOperatorMergeThreshold("芬"));
        Assert.True(api.OperatorGrantsEquipmentOnBuy("车尔尼"));
        Assert.False(api.OperatorGrantsEquipmentOnBuy("芬"));
        Assert.True(api.OperatorSpawnsUnitOnSell("伊桑"));
        Assert.False(api.OperatorSpawnsUnitOnSell("芬"));

        static MatchState ShopStateWith(int slot, string name, string kind, int tier, int price, int money)
        {
            var shop = new MatchState().Shop;
            shop[slot] = new MatchCard
            {
                Card = MatchFact<MatchEntity?>.Of(new MatchEntity { Name = MatchFact<string?>.Of(name) }),
                Kind = MatchFact<string?>.Of(kind),
                Tier = MatchFact<int?>.Of(tier),
                Price = MatchFact<int?>.Of(price),
                Bought = MatchFact<bool?>.Of(false)
            };
            return new MatchState { Round = MatchFact<int?>.Of(6), Money = MatchFact<int?>.Of(money), Shop = shop };
        }

        var t0 = DateTimeOffset.UtcNow;
        var initialField = new FieldState("m05", 6, t0.ToString("O"),
        [
            new FieldUnit("board", 2, 1, 2, "星极", "manual") { Elite = false },
            new FieldUnit("board", 3, 1, 1, "芬", "manual") { Elite = false }
        ], []);

        // 2-merge operator (星极): 1 existing on board + buying 2nd -> deterministic Elite=true on board!
        Assert.True(HostApi.TryProjectDeterministicShopMutation(
            initialField, ShopStateWith(1, "星极", "operator", 2, 3, 8), new BuyAction(1, "星极"), t0.AddSeconds(1),
            api.ResolveOperatorMergeThreshold, api.OperatorGrantsEquipmentOnBuy, api.OperatorSpawnsUnitOnSell,
            out var astesiaMerged, out int d1));
        Assert.Equal(0, d1);
        var eliteAstesia = Assert.Single(astesiaMerged!.Units, u => u.Operator == "星极");
        Assert.Equal(new FieldCell("board", 2, 1), eliteAstesia.Cell);
        Assert.True(eliteAstesia.Elite);

        // 3-merge operator (芬): 1 existing + buying 2nd -> placed in bench (not yet merged); buying 3rd -> Elite=true on board!
        Assert.True(HostApi.TryProjectDeterministicShopMutation(
            initialField, ShopStateWith(2, "芬", "operator", 1, 2, 8), new BuyAction(2, "芬"), t0.AddSeconds(2),
            api.ResolveOperatorMergeThreshold, api.OperatorGrantsEquipmentOnBuy, api.OperatorSpawnsUnitOnSell,
            out var fangTwo, out _));
        Assert.Equal(2, fangTwo!.Units.Count(u => u.Operator == "芬"));
        var boughtFang = Assert.Single(fangTwo.Units, u => u.Operator == "芬" && u.Zone == "bench");
        Assert.Equal("buy", boughtFang.Source);
        Assert.Equal(false, boughtFang.Elite);

        Assert.True(HostApi.TryProjectDeterministicShopMutation(
            fangTwo, ShopStateWith(2, "芬", "operator", 1, 2, 6), new BuyAction(2, "芬"), t0.AddSeconds(3),
            api.ResolveOperatorMergeThreshold, api.OperatorGrantsEquipmentOnBuy, api.OperatorSpawnsUnitOnSell,
            out var fangMerged, out _));
        var eliteFang = Assert.Single(fangMerged!.Units, u => u.Operator == "芬");
        Assert.Equal(new FieldCell("board", 3, 1), eliteFang.Cell);
        Assert.True(eliteFang.Elite);

        // Equipment-granting operator (车尔尼) or equipment card must NOT skip rescan.
        Assert.False(HostApi.TryProjectDeterministicShopMutation(
            initialField, ShopStateWith(3, "车尔尼", "operator", 3, 3, 8), new BuyAction(3, "车尔尼"), t0.AddSeconds(4),
            api.ResolveOperatorMergeThreshold, api.OperatorGrantsEquipmentOnBuy, api.OperatorSpawnsUnitOnSell,
            out _, out _));
        Assert.False(HostApi.TryProjectDeterministicShopMutation(
            initialField, ShopStateWith(0, "盟约之币", "equipment", 1, 2, 8), new BuyAction(0, "盟约之币"), t0.AddSeconds(4),
            api.ResolveOperatorMergeThreshold, api.OperatorGrantsEquipmentOnBuy, api.OperatorSpawnsUnitOnSell,
            out _, out _));

        // Deterministic sell removes board unit and restores +1 deploy slot; selling Ethan (spawns unit) falls back to rescan.
        Assert.True(HostApi.TryProjectDeterministicShopMutation(
            initialField, ShopStateWith(0, "芬", "operator", 1, 2, 8), new SellAction(new FieldCell("board", 3, 1), "芬"), t0.AddSeconds(5),
            api.ResolveOperatorMergeThreshold, api.OperatorGrantsEquipmentOnBuy, api.OperatorSpawnsUnitOnSell,
            out var afterSell, out int sellDelta));
        Assert.Equal(1, sellDelta);
        Assert.DoesNotContain(afterSell!.Units, u => u.Cell == new FieldCell("board", 3, 1));

        // 3. Battle HUD detector distinguishes synthetic battle HUD (cyan top-right countdown + gold top-center badge) from real rest frames.
        using var restExpanded = new System.Drawing.Bitmap(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-expanded-r14.jpg"));
        using var restCollapsed = new System.Drawing.Bitmap(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-collapsed-r14.jpg"));
        Assert.False(ScanHudPixels.HasCombatCountdown(restExpanded));
        Assert.False(ScanHudPixels.HasCombatCountdown(restCollapsed));

        using var battleBmp = new System.Drawing.Bitmap(1920, 1080);
        using (var g = System.Drawing.Graphics.FromImage(battleBmp))
        {
            g.Clear(System.Drawing.Color.Black);
            // Draw top-right cyan countdown digits + bars & top-center gold enemy emblem.
            using var cyanBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(40, 220, 195));
            using var goldBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(225, 165, 50));
            g.FillRectangle(cyanBrush, 1650, 40, 160, 100);
            g.FillRectangle(goldBrush, 860, 15, 70, 55);
        }
        Assert.True(ScanHudPixels.HasCombatCountdown(battleBmp));
    }

    [Fact]
    public async Task BossRoundUnlocksExtraTilesOnM05AndAllowsFastDeploymentToCol5()
    {
        var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        var maps = await GarrisonBoardStore.LoadAsync(dataDir);
        Assert.NotNull(maps);
        var m05 = maps!.Find("m05");
        Assert.NotNull(m05);

        // Normal round: (5,0), (5,1), (5,2) are Blocked; Boss round (R14/15): unlocked as Ground.
        Assert.Equal(BoardCellType.Blocked, m05!.At(new(5, 1), bossRound: false));
        Assert.Equal(BoardCellType.Ground, m05.At(new(5, 0), bossRound: true));
        Assert.Equal(BoardCellType.Ground, m05.At(new(5, 1), bossRound: true));
        Assert.Equal(BoardCellType.Ground, m05.At(new(5, 2), bossRound: true));

        // FieldTracker keeps a unit at (5,1) on BossRound instead of pruning it as Blocked.
        var tracker = new FieldTracker();
        tracker.ConfigureMaps(maps);
        var t0 = DateTimeOffset.UtcNow;
        var bossCell = new FieldCell("board", 5, 1);
        var bossGeo = new FieldFrameGeometry(BoardCamera.Collapsed, "left", BossRound: true, BoardMatched: true, [], new Dictionary<FieldCell, FieldScreenPoint>());
        tracker.Observe(new FieldObservation(t0, true, "m05", 14,
            new Dictionary<FieldCell, int> { [bossCell] = 5 }) { Geometry = bossGeo }, force: true);
        Assert.Contains(tracker.State!.Units, u => u.Cell == bossCell);

        // CompileMoveFast deploys Mon3tr from bench(10) to board(5,1) even if (5,1) is projected directly.
        using var compiler = new ActionCompiler(new ThrowingOcrEngine(), dataDir);
        var projection = new BoardProjection([((0, 0), (0.2, 0.2)), ((6, 0), (0.8, 0.2)), ((0, 3), (0.2, 0.7)), ((6, 3), (0.8, 0.7))]);
        var overlayGeo = new FieldOverlayGeometry(
            projection,
            new Dictionary<FieldCell, (double X, double Y)> { [new("bench", 10, 0)] = (0.72, 0.80) },
            new Dictionary<FieldCell, FieldBadge>(),
            BoardCamera.Collapsed,
            BossRound: true);
        var res = compiler.CompileMoveFast(
            new MoveAction(new FieldCell("bench", 10, 0), bossCell, "right", "Mon3tr"),
            overlayGeo, 1920, 1080, "Mon3tr");
        Assert.NotNull(res.Plan);
        Assert.Contains("Mon3tr", res.Plan!.Text);
        Assert.Contains("朝右", res.Plan!.Text);

        // Round-gated RecognizeBossWithoutMap must never guess a wrong map on ambiguous densely occupied boss boards.
        var recognizer = new BoardRecognizer(dataDir);
        var bossCollapsed = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", "board-boss-right-collapsed-r14.jpg"));
        var bossRec = recognizer.RecognizeBossWithoutMap(bossCollapsed, BoardCamera.Collapsed);
        Assert.True(bossRec.Match is null || bossRec.Match.MapId == "m05",
            $"Must never misidentify m05 boss board as another map: got {bossRec.Match?.MapId}");
    }

    private sealed class StubRegionOcrEngine(Func<int, int, int, int, IReadOnlyList<OcrTextResult>> onRegion) : IOcrEngine
    {
        public Task<IReadOnlyList<OcrTextResult>> RecognizeRegionAsync(byte[] pngBytes, int x, int y, int width, int height) =>
            Task.FromResult(onRegion(x, y, width, height));

        public Task<IReadOnlyList<OcrTextResult>> RecognizeLineAsync(byte[] pngBytes, int x, int y, int width, int height) =>
            Task.FromResult<IReadOnlyList<OcrTextResult>>([]);

        public Task<string?> FindCandidateInRegionAsync(byte[] pngBytes, int x, int y, int width, int height, IReadOnlyList<string> candidates) =>
            Task.FromResult<string?>(null);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class FailingStandardCompiler : IActionCompiler
    {
        public CompileResult Compile(GameAction action, ControlFrame now) =>
            throw new InvalidOperationException("Standard slow Compile should not be called in fast batch mode.");

        public VerifyResult Verify(GameAction action, ControlFrame before, ControlFrame after) =>
            throw new InvalidOperationException("Standard per-step Verify should not be called in fast batch mode.");
    }

    private sealed class FastStubInput(Action onStep) : IGameInput
    {
        public Task RunAsync(InputStep step, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            onStep();
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingInput(Action<InputStep> onStep) : IGameInput
    {
        public Task RunAsync(InputStep step, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            onStep(step);
            return Task.CompletedTask;
        }
    }

    private sealed class EmptyOcrEngine : IOcrEngine
    {
        public Task<IReadOnlyList<OcrTextResult>> RecognizeRegionAsync(byte[] pngBytes, int x, int y, int width, int height) =>
            Task.FromResult<IReadOnlyList<OcrTextResult>>([]);

        public Task<IReadOnlyList<OcrTextResult>> RecognizeLineAsync(byte[] pngBytes, int x, int y, int width, int height) =>
            Task.FromResult<IReadOnlyList<OcrTextResult>>([]);

        public Task<string?> FindCandidateInRegionAsync(byte[] pngBytes, int x, int y, int width, int height, IReadOnlyList<string> candidates) =>
            Task.FromResult<string?>(null);
    }

    private sealed class ReadyBoardOcrStub : IOcrEngine
    {
        private static readonly IReadOnlyList<OcrTextResult> ReadyLines =
            [new("就绪", (0, 0, 10, 10))];

        public Task<IReadOnlyList<OcrTextResult>> RecognizeRegionAsync(byte[] pngBytes, int x, int y, int width, int height) =>
            Task.FromResult(ReadyLines);

        public Task<IReadOnlyList<OcrTextResult>> RecognizeLineAsync(byte[] pngBytes, int x, int y, int width, int height) =>
            Task.FromResult<IReadOnlyList<OcrTextResult>>([]);

        public Task<string?> FindCandidateInRegionAsync(byte[] pngBytes, int x, int y, int width, int height, IReadOnlyList<string> candidates) =>
            Task.FromResult<string?>(null);
    }

    private sealed class ThrowingOcrEngine : IOcrEngine
    {
        public Task<IReadOnlyList<OcrTextResult>> RecognizeRegionAsync(byte[] pngBytes, int x, int y, int width, int height) =>
            throw new InvalidOperationException("OCR must not be invoked during CompileMoveFast.");

        public Task<IReadOnlyList<OcrTextResult>> RecognizeLineAsync(byte[] pngBytes, int x, int y, int width, int height) =>
            throw new InvalidOperationException("OCR must not be invoked during CompileMoveFast.");

        public Task<string?> FindCandidateInRegionAsync(byte[] pngBytes, int x, int y, int width, int height, IReadOnlyList<string> candidates) =>
            throw new InvalidOperationException("OCR must not be invoked during CompileMoveFast.");
    }
}
