namespace StrongholdAssistant.Host;

internal sealed class AlphaArkFieldThrottle
{
    private string? _lastShopKey;
    private int _lastRemainingDeploy = int.MinValue;
    private long _lastScanTicks;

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

    public bool ShouldScan(int? fieldRound, int? economyRound, string shopKey, int? remainingDeploy, long nowTicks) =>
        ShouldRun(
            fieldRound,
            economyRound,
            Volatile.Read(ref _lastShopKey),
            shopKey,
            Volatile.Read(ref _lastRemainingDeploy),
            remainingDeploy,
            Volatile.Read(ref _lastScanTicks),
            nowTicks);

    public bool IsDeployChanged(int? remainingDeploy) =>
        remainingDeploy.HasValue
        && Volatile.Read(ref _lastRemainingDeploy) is int last
        && last != int.MinValue
        && remainingDeploy.Value != last;

    public void RecordScan(string shopKey, int? remainingDeploy, long nowTicks)
    {
        if (shopKey != "collapsed")
            Volatile.Write(ref _lastShopKey, shopKey);
        if (remainingDeploy is int rd)
            Volatile.Write(ref _lastRemainingDeploy, rd);
        Volatile.Write(ref _lastScanTicks, nowTicks);
    }

    public void InvalidateScan() => Volatile.Write(ref _lastScanTicks, 0);

    public void Reset()
    {
        Volatile.Write(ref _lastShopKey, null);
        Volatile.Write(ref _lastRemainingDeploy, int.MinValue);
        Volatile.Write(ref _lastScanTicks, 0);
    }
}
