namespace StrongholdAssistant.Host;

internal sealed class AlphaArkFieldThrottle
{
    private readonly object _lock = new();
    private string? _lastShopKey;
    private int _lastRemainingDeploy = int.MinValue;
    private int _lastMoney = int.MinValue;
    private long _lastScanTicks;
    private string? _prevShopKey;
    private int _prevRemainingDeploy = int.MinValue;
    private int _prevMoney = int.MinValue;
    private bool _hasPendingScan;

    internal static bool ShouldRun(
        int? fieldRound,
        int? economyRound,
        string? lastShopKey,
        string shopKey,
        int lastRemainingDeploy,
        int? remainingDeploy,
        long lastScanTicks,
        long nowTicks) =>
        ShouldRun(fieldRound, economyRound, lastShopKey, shopKey,
            lastRemainingDeploy, remainingDeploy, int.MinValue, null, lastScanTicks, nowTicks);

    internal static bool ShouldRun(
        int? fieldRound,
        int? economyRound,
        string? lastShopKey,
        string shopKey,
        int lastRemainingDeploy,
        int? remainingDeploy,
        int lastMoney,
        int? money,
        long lastScanTicks,
        long nowTicks,
        bool ignoreShopKeyAndSpend = false) =>
        fieldRound != economyRound
        || lastScanTicks == 0
        || (!ignoreShopKeyAndSpend && shopKey != "collapsed" && !string.Equals(lastShopKey, shopKey, StringComparison.Ordinal))
        || (remainingDeploy.HasValue && remainingDeploy.Value != lastRemainingDeploy)
        || (money.HasValue && lastMoney != int.MinValue && (ignoreShopKeyAndSpend ? money.Value > lastMoney : money.Value != lastMoney));

    public bool ShouldScan(int? fieldRound, int? economyRound, string shopKey, int? remainingDeploy, long nowTicks, int? money = null, bool ignoreShopKeyAndSpend = false)
    {
        lock (_lock)
        {
            return ShouldRun(
                fieldRound,
                economyRound,
                _lastShopKey,
                shopKey,
                _lastRemainingDeploy,
                remainingDeploy,
                _lastMoney,
                money,
                _lastScanTicks,
                nowTicks,
                ignoreShopKeyAndSpend);
        }
    }

    public bool IsDeployChanged(int? remainingDeploy)
    {
        lock (_lock)
        {
            return remainingDeploy.HasValue
                && _lastRemainingDeploy != int.MinValue
                && remainingDeploy.Value != _lastRemainingDeploy;
        }
    }

    public void RecordScan(string shopKey, int? remainingDeploy, long nowTicks, int? money = null)
    {
        lock (_lock)
        {
            _prevShopKey = _lastShopKey;
            _prevRemainingDeploy = _lastRemainingDeploy;
            _prevMoney = _lastMoney;
            _hasPendingScan = true;
            if (shopKey != "collapsed")
                _lastShopKey = shopKey;
            if (remainingDeploy is int rd)
                _lastRemainingDeploy = rd;
            _lastMoney = money ?? int.MinValue;
            _lastScanTicks = nowTicks;
        }
    }

    /// <summary>轻量实屏回执核验通过或确定性内存提交后，同步最新的可放置名额与资金基线，避免重复触发 5 秒全盘重扫。</summary>
    public void SyncVerifiedDeploy(int? remainingDeploy, long nowTicks, int? money = null)
    {
        lock (_lock)
        {
            if (remainingDeploy is int rd)
                _lastRemainingDeploy = rd;
            _lastMoney = money ?? int.MinValue;
            if (_lastScanTicks == 0)
                _lastScanTicks = nowTicks;
            _hasPendingScan = false;
        }
    }

    public void CommitScan()
    {
        lock (_lock) _hasPendingScan = false;
    }

    public void ObserveShop(string shopKey, int? money, int? confirmedRefreshFrom)
    {
        lock (_lock)
        {
            if (_hasPendingScan || _lastScanTicks == 0) return;
            // 仅已核对的纯刷新能替换货架基线；部署变化和显式失效始终保留。
            if (confirmedRefreshFrom == _lastMoney && shopKey != "collapsed" && money is int balance && balance <= _lastMoney)
            {
                _lastShopKey = shopKey;
                _lastMoney = balance;
            }
            else if (_lastMoney == int.MinValue && money is int observed)
                _lastMoney = observed;
        }
    }

    public void InvalidateScan()
    {
        lock (_lock)
        {
            _lastScanTicks = 0;
            if (_hasPendingScan)
            {
                _lastShopKey = _prevShopKey;
                _lastRemainingDeploy = _prevRemainingDeploy;
                _lastMoney = _prevMoney;
                _hasPendingScan = false;
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _lastShopKey = null;
            _lastRemainingDeploy = int.MinValue;
            _lastMoney = int.MinValue;
            _lastScanTicks = 0;
            _prevShopKey = null;
            _prevRemainingDeploy = int.MinValue;
            _prevMoney = int.MinValue;
            _hasPendingScan = false;
        }
    }
}
