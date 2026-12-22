namespace StrongholdAssistant.Host;

internal sealed class AlphaArkFieldThrottle
{
    private readonly object _lock = new();
    private string? _lastShopKey;
    private int _lastRemainingDeploy = int.MinValue;
    private long _lastScanTicks;
    private string? _prevShopKey;
    private int _prevRemainingDeploy = int.MinValue;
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
        fieldRound != economyRound
        || lastScanTicks == 0
        || (shopKey != "collapsed" && !string.Equals(lastShopKey, shopKey, StringComparison.Ordinal))
        || (remainingDeploy.HasValue && remainingDeploy.Value != lastRemainingDeploy);

    public bool ShouldScan(int? fieldRound, int? economyRound, string shopKey, int? remainingDeploy, long nowTicks)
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
                _lastScanTicks,
                nowTicks);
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

    public void RecordScan(string shopKey, int? remainingDeploy, long nowTicks)
    {
        lock (_lock)
        {
            _prevShopKey = _lastShopKey;
            _prevRemainingDeploy = _lastRemainingDeploy;
            _hasPendingScan = true;
            if (shopKey != "collapsed")
                _lastShopKey = shopKey;
            if (remainingDeploy is int rd)
                _lastRemainingDeploy = rd;
            _lastScanTicks = nowTicks;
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
            _lastScanTicks = 0;
            _prevShopKey = null;
            _prevRemainingDeploy = int.MinValue;
            _hasPendingScan = false;
        }
    }
}
