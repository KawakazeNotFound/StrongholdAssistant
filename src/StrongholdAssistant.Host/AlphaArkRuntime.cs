using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ASPAssistant.Core;

namespace StrongholdAssistant.Host;

internal sealed record AlphaArkEngineDescriptor(
    string Id,
    string Label,
    string? ManifestVariant,
    IReadOnlyDictionary<string, string> EnvVars);

internal sealed record AlphaArkCatalog(HashSet<string> Operators, HashSet<string> Items);

internal sealed record AlphaArkBountyMeta(string Id, int Tier, int Coin, string Payout, string? EnemyKey);
internal sealed record AlphaArkTacticMeta(string Id, int? Tier, string TacticKind);
internal sealed record AlphaArkBandMeta(string Id, string[] BondIds, string[] InactiveModes);

internal sealed class AlphaArkModelMetadata
{
    public required HashSet<string> ValidMaps { get; init; }
    public required Dictionary<string, string> BossByEnemyKey { get; init; }
    public required Dictionary<string, string> HiddenBossByEnemyKey { get; init; }
    public required Dictionary<string, AlphaArkBountyMeta> BountiesById { get; init; }
    public required Dictionary<string, AlphaArkTacticMeta> TacticsById { get; init; }
    public required Dictionary<string, int> ItemsById { get; init; }
    public required Dictionary<string, Dictionary<int, int>> ShopWidthByMode { get; init; }
    public Dictionary<(string Name, bool Elite), int> SellPricesByOperator { get; init; } = [];
    public Dictionary<string, AlphaArkBandMeta> BandsById { get; init; } = [];

    public int? ResolveSellPrice(string? name, bool? elite)
    {
        if (string.IsNullOrEmpty(name) || SellPricesByOperator.Count == 0)
            return null;
        if (elite is bool isElite)
            return SellPricesByOperator.TryGetValue((name, isElite), out int exact) ? exact : null;
        if (SellPricesByOperator.TryGetValue((name, false), out int normal)
            && SellPricesByOperator.TryGetValue((name, true), out int golden)
            && normal == golden)
            return normal;
        return null;
    }

    public int? ResolveShopWidth(string? modeId, int level)
    {
        if (!string.IsNullOrEmpty(modeId)
            && ShopWidthByMode.TryGetValue(modeId, out var byLevel)
            && byLevel.TryGetValue(level, out int w))
            return w;
        return null;
    }

    public string? ResolveBossId(string? enemyId, int? round)
    {
        if (string.IsNullOrEmpty(enemyId)) return null;
        if (round == 15 && HiddenBossByEnemyKey.TryGetValue(enemyId, out var hiddenId))
            return hiddenId;
        return BossByEnemyKey.TryGetValue(enemyId, out var bossId) ? bossId : null;
    }

    private const int MaxMetadataCacheEntries = 32;
    private static readonly BoundedLruCache<AlphaArkModelMetadata> Cache = new(MaxMetadataCacheEntries, StringComparer.OrdinalIgnoreCase);

    public static AlphaArkModelMetadata Load(string variantDir)
    {
        string key = Path.GetFullPath(variantDir);
        if (Cache.TryGet(key, out var cached))
            return cached;
        var loaded = LoadUncached(key);
        Cache.Set(key, loaded);
        return loaded;
    }

    private static AlphaArkModelMetadata LoadUncached(string variantDir)
    {
        string dataDir = Path.Combine(variantDir, "data");
        var validMaps = new HashSet<string>(StringComparer.Ordinal);
        string stagesPath = Path.Combine(dataDir, "stages.json");
        if (File.Exists(stagesPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(stagesPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                const string prefix = "act3autochess_";
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.StartsWith(prefix, StringComparison.Ordinal) && prop.Name.Length > prefix.Length)
                    {
                        string shortId = prop.Name[prefix.Length..];
                        if (shortId.StartsWith('m'))
                            validMaps.Add(shortId);
                    }
                }
            }
        }

        var bossByEnemyKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var hiddenBossByEnemyKey = new Dictionary<string, string>(StringComparer.Ordinal);
        string bossesPath = Path.Combine(dataDir, "bosses.json");
        if (File.Exists(bossesPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(bossesPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    var obj = prop.Value;
                    if (obj.ValueKind != JsonValueKind.Object) continue;
                    string bossId = obj.TryGetProperty("bossId", out var bidEl) && bidEl.ValueKind == JsonValueKind.String
                        ? bidEl.GetString() ?? prop.Name
                        : prop.Name;
                    if (!obj.TryGetProperty("enemyKey", out var ekEl) || ekEl.ValueKind != JsonValueKind.String)
                        continue;
                    string enemyKey = ekEl.GetString()!;
                    bool hidden = obj.TryGetProperty("hidden", out var hEl) && hEl.ValueKind == JsonValueKind.True;
                    if (hidden)
                    {
                        hiddenBossByEnemyKey[enemyKey] = bossId;
                        if (enemyKey.EndsWith("_2", StringComparison.Ordinal))
                            hiddenBossByEnemyKey.TryAdd(enemyKey[..^2], bossId);
                    }
                    else
                    {
                        bossByEnemyKey[enemyKey] = bossId;
                    }
                }
            }
        }

        var bountiesById = new Dictionary<string, AlphaArkBountyMeta>(StringComparer.Ordinal);
        var tacticsById = new Dictionary<string, AlphaArkTacticMeta>(StringComparer.Ordinal);
        string choicesPath = Path.Combine(dataDir, "choices.json");
        if (File.Exists(choicesPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(choicesPath, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("cards", out var cardsEl) && cardsEl.ValueKind == JsonValueKind.Object)
            {
                if (cardsEl.TryGetProperty("bounty", out var bArr) && bArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in bArr.EnumerateArray())
                    {
                        if (!row.TryGetProperty("effectId", out var idEl) || idEl.ValueKind != JsonValueKind.String) continue;
                        string id = idEl.GetString()!;
                        int tier = row.TryGetProperty("tier", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt32() : 1;
                        int coin = row.TryGetProperty("coin", out var cEl) && cEl.ValueKind == JsonValueKind.Number ? cEl.GetInt32() : 0;
                        string payout = row.TryGetProperty("payout", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() ?? "" : "";
                        string? enemyKey = row.TryGetProperty("enemyKey", out var ekEl) && ekEl.ValueKind == JsonValueKind.String ? ekEl.GetString() : null;
                        bountiesById[id] = new(id, tier, coin, payout, enemyKey);
                    }
                }

                if (cardsEl.TryGetProperty("tactic", out var tArr) && tArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in tArr.EnumerateArray())
                    {
                        if (!row.TryGetProperty("effectId", out var idEl) || idEl.ValueKind != JsonValueKind.String) continue;
                        string id = idEl.GetString()!;
                        int? tier = row.TryGetProperty("tier", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt32() : null;
                        string kind = row.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() ?? "" : "";
                        tacticsById[id] = new(id, tier, kind);
                    }
                }
            }
        }

        var itemsById = new Dictionary<string, int>(StringComparer.Ordinal);
        string itemsPath = Path.Combine(dataDir, "items.json");
        if (File.Exists(itemsPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(itemsPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    if (prop.Value.TryGetProperty("tier", out var tEl) && tEl.ValueKind == JsonValueKind.Number)
                        itemsById[prop.Name] = tEl.GetInt32();
                }
            }
        }

        var shopWidthByMode = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
        string configPath = Path.Combine(dataDir, "config.json");
        if (File.Exists(configPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("modes", out var modesEl) && modesEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var modeProp in modesEl.EnumerateObject())
                {
                    if (!modeProp.Value.TryGetProperty("shopSlots", out var ssEl) || ssEl.ValueKind != JsonValueKind.Object)
                        continue;
                    var byLevel = new Dictionary<int, int>();
                    foreach (var lvProp in ssEl.EnumerateObject())
                    {
                        if (!int.TryParse(lvProp.Name, out int lv) || lvProp.Value.ValueKind != JsonValueKind.Object)
                            continue;
                        int chess = lvProp.Value.TryGetProperty("chess", out var chEl) && chEl.ValueKind == JsonValueKind.Number ? chEl.GetInt32() : 0;
                        int item = lvProp.Value.TryGetProperty("item", out var itEl) && itEl.ValueKind == JsonValueKind.Number ? itEl.GetInt32() : 0;
                        if (chess + item > 0)
                            byLevel[lv] = chess + item;
                    }
                    if (byLevel.Count > 0)
                        shopWidthByMode[modeProp.Name] = byLevel;
                }
            }
        }

        var sellPricesByOperator = new Dictionary<(string Name, bool Elite), int>();
        string chessPath = Path.Combine(dataDir, "chess.json");
        if (File.Exists(chessPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(chessPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    var obj = prop.Value;
                    if (obj.ValueKind != JsonValueKind.Object) continue;
                    if (obj.TryGetProperty("isDiy", out var diyEl) && diyEl.ValueKind == JsonValueKind.True) continue;
                    if (!obj.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) continue;
                    string? opName = nameEl.GetString();
                    if (string.IsNullOrEmpty(opName)) continue;
                    if (!obj.TryGetProperty("sellPrice", out var spEl) || spEl.ValueKind != JsonValueKind.Number
                        || !spEl.TryGetInt32(out int sellPrice) || sellPrice < 0)
                        continue;
                    bool isGolden = obj.TryGetProperty("isGolden", out var gEl) && gEl.ValueKind == JsonValueKind.True;
                    sellPricesByOperator.TryAdd((opName, isGolden), sellPrice);
                }
            }
        }

        var bandsById = new Dictionary<string, AlphaArkBandMeta>(StringComparer.Ordinal);
        string bandsPath = Path.Combine(dataDir, "bands.json");
        if (File.Exists(bandsPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(bandsPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    var obj = prop.Value;
                    if (obj.ValueKind != JsonValueKind.Object) continue;
                    string[] bondIds = obj.TryGetProperty("bondIds", out var bEl) && bEl.ValueKind == JsonValueKind.Array
                        ? bEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString()!).Where(s => s.Length > 0).ToArray()
                        : [];
                    string[] inactiveModes = obj.TryGetProperty("inactiveModeIds", out var imEl) && imEl.ValueKind == JsonValueKind.Array
                        ? imEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString()!).Where(s => s.Length > 0).ToArray()
                        : [];
                    bandsById[prop.Name] = new(prop.Name, bondIds, inactiveModes);
                }
            }
        }

        return new AlphaArkModelMetadata
        {
            ValidMaps = validMaps,
            BossByEnemyKey = bossByEnemyKey,
            HiddenBossByEnemyKey = hiddenBossByEnemyKey,
            BountiesById = bountiesById,
            TacticsById = tacticsById,
            ItemsById = itemsById,
            ShopWidthByMode = shopWidthByMode,
            SellPricesByOperator = sellPricesByOperator,
            BandsById = bandsById
        };
    }
}

internal static class AlphaArkRuntime
{
    internal const string ExecutableName = "alphaark_cpu.exe";
    internal const string ManifestName = "manifest.json";
    internal const string ModelsDirEnvVar = "ALPHAARK_MODELS_DIR";
    internal const int ExpectedApiVersion = 1;

    private const int MaxSha256CacheEntries = 256;
    private static readonly BoundedLruCache<(long Length, long LastWriteTicks, string Hash)> Sha256Cache = new(MaxSha256CacheEntries, StringComparer.OrdinalIgnoreCase);

    internal static readonly AlphaArkEngineDescriptor[] Descriptors =
    [
        new("alphaark_alldiy", "AlphaArk 全自选联机绝境版", "alldiy", new Dictionary<string, string>()),
        // Verified against the bloodwolf alphaark_cpu.exe binary: SH_LAYERS_CAP999=1 is active,
        // ECON_NO_LINK / ECON_EQUIP_REPLACE are not active, and band column 13 embedding is all zeros.
        // The binary also strips parent SH_*/ECON_* env vars in main(), so passing them via EnvVars has no effect.
        new("alphaark_bloodwolf", "AlphaArk 血狼P2超叠版", "bloodwolf", new Dictionary<string, string>()),
        new("alphaark", "AlphaArk 原版", null, new Dictionary<string, string>())
    ];

    internal static AlphaArkEngineDescriptor? GetDescriptor(string? variant) =>
        Descriptors.FirstOrDefault(d => string.Equals(d.Id, variant, StringComparison.Ordinal));

    // 对齐上游 stronghold_maa/agent/coop_support.py（COOP_ALPHAARK_DEFAULT_FALLBACKS / COOP_BLOODWOLF_DEFAULT_FALLBACKS）。
    internal static readonly string[] DefaultStrategyPriority =
    [
        "band_bonus", "band_amiya", "band_ioleta", "band_sarkazb", "band_weakness",
        "band_cannot", "band_smith", "band_lmlee", "band_harold", "band_damaztic",
        "band_jesica", "band_kjerag", "band_mlynar", "band_pepe", "band_bond"
    ];

    internal static readonly string[] BloodwolfStrategyPriority =
    [
        "band_bonus", "band_amiya", "band_ioleta", "band_sarkazb", "band_weakness",
        "band_harold", "band_damaztic", "band_cannot", "band_smith", "band_lmlee",
        "band_jesica", "band_kjerag", "band_mlynar", "band_pepe", "band_bond"
    ];

    internal static IReadOnlyList<string> GetDefaultStrategyPriority(string? variant) =>
        string.Equals(variant, "alphaark_bloodwolf", StringComparison.Ordinal)
            ? BloodwolfStrategyPriority
            : DefaultStrategyPriority;

    internal static bool IsAlphaArkEngine(string? engineId) => GetDescriptor(engineId) is not null;

    internal static string ResolveModelsRoot(string? configuredDir)
    {
        if (!string.IsNullOrWhiteSpace(configuredDir))
            return Path.GetFullPath(configuredDir.Trim());
        var env = Environment.GetEnvironmentVariable(ModelsDirEnvVar);
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());
        return Path.GetFullPath(Path.Combine(PackageLayout.Root, "data", "models"));
    }

    internal static string ResolveVariantDirectory(string variant, string? configuredDir) =>
        Path.Combine(ResolveModelsRoot(configuredDir), variant);

    internal static ShopAdviceEngineStatus CheckStatus(string variant, string? configuredDir)
    {
        var descriptor = GetDescriptor(variant);
        if (descriptor is null)
            return new(variant, variant, false, Reason: $"未知的 AlphaArk 引擎：{variant}");

        string variantDir;
        try { variantDir = ResolveVariantDirectory(variant, configuredDir); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new(descriptor.Id, descriptor.Label, false, Reason: $"模型目录路径无效：{ex.Message}");
        }

        if (!Directory.Exists(variantDir))
            return new(descriptor.Id, descriptor.Label, false, Reason: "未找到模型目录", Directory: variantDir);

        string exePath = Path.Combine(variantDir, ExecutableName);
        if (!File.Exists(exePath))
            return new(descriptor.Id, descriptor.Label, false, Reason: $"缺少 {ExecutableName}", Directory: variantDir);

        string manifestPath = Path.Combine(variantDir, ManifestName);
        if (!File.Exists(manifestPath))
            return new(descriptor.Id, descriptor.Label, false, Reason: $"缺少 {ManifestName}", Directory: variantDir);

        JsonDocument manifestDoc;
        try
        {
            manifestDoc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new(descriptor.Id, descriptor.Label, false, Reason: $"读取 {ManifestName} 失败：{ex.Message}", Directory: variantDir);
        }

        using (manifestDoc)
        {
            var root = manifestDoc.RootElement;
            if (!root.TryGetProperty("api", out var apiEl) || apiEl.ValueKind != JsonValueKind.Number || apiEl.GetInt32() != ExpectedApiVersion)
                return new(descriptor.Id, descriptor.Label, false, Reason: $"引擎接口版本不匹配（需要 api={ExpectedApiVersion}）", Directory: variantDir);

            string? manifestVariant = root.TryGetProperty("variant", out var varEl) && varEl.ValueKind == JsonValueKind.String
                ? varEl.GetString()
                : null;

            bool variantMatches = descriptor.ManifestVariant is null
                ? string.IsNullOrEmpty(manifestVariant) || manifestVariant is "alphaark" or "base"
                : string.Equals(manifestVariant, descriptor.ManifestVariant, StringComparison.Ordinal);

            if (!variantMatches)
                return new(descriptor.Id, descriptor.Label, false, Reason: $"模型变体不匹配（清单：{manifestVariant ?? "base"}）", Directory: variantDir);

            if (!root.TryGetProperty("sha256", out var shaEl) || shaEl.ValueKind != JsonValueKind.Object)
                return new(descriptor.Id, descriptor.Label, false, Reason: $"{ManifestName} 缺少 sha256 校验表", Directory: variantDir);

            string rootPrefix = Path.GetFullPath(variantDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            foreach (var prop in shaEl.EnumerateObject())
            {
                string rel = prop.Name;
                string? expectedHash = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
                if (string.IsNullOrWhiteSpace(expectedHash))
                    return new(descriptor.Id, descriptor.Label, false, Reason: $"校验项无效：{rel}", Directory: variantDir);

                if (!TryResolveSafePath(rootPrefix, variantDir, rel, out string fullPath))
                    return new(descriptor.Id, descriptor.Label, false, Reason: $"校验路径越界：{rel}", Directory: variantDir);

                if (!File.Exists(fullPath))
                    return new(descriptor.Id, descriptor.Label, false, Reason: $"缺少文件：{rel}", Directory: variantDir);

                string actualHash;
                try { actualHash = GetCachedSha256(fullPath); }
                catch (IOException ex)
                {
                    return new(descriptor.Id, descriptor.Label, false, Reason: $"无法校验 {rel}：{ex.Message}", Directory: variantDir);
                }

                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    return new(descriptor.Id, descriptor.Label, false, Reason: $"文件校验失败：{rel}", Directory: variantDir);
            }

            string? version = ExtractVersion(root);
            return new(descriptor.Id, descriptor.Label, true, Version: version, Directory: variantDir);
        }
    }

    private static string? ExtractVersion(JsonElement root)
    {
        if (root.TryGetProperty("version", out var versionEl)
            && versionEl.ValueKind == JsonValueKind.Object
            && versionEl.TryGetProperty("econ", out var econEl)
            && econEl.ValueKind == JsonValueKind.String
            && econEl.GetString() is { Length: > 0 } econVer)
            return econVer;

        if (root.TryGetProperty("commit", out var commitEl)
            && commitEl.ValueKind == JsonValueKind.String
            && commitEl.GetString() is { Length: >= 7 } commit)
            return commit[..7];

        return null;
    }

    private static bool TryResolveSafePath(string rootPrefix, string variantDir, string relativePath, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Contains('\0') || relativePath.Contains(':'))
            return false;

        string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized))
            return false;

        string[] segments = normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
            return false;

        try
        {
            string candidate = Path.GetFullPath(Path.Combine(variantDir, normalized));
            if (!candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                return false;
            fullPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string GetCachedSha256(string fullPath)
    {
        var info = new FileInfo(fullPath);
        long length = info.Length;
        long ticks = info.LastWriteTimeUtc.Ticks;

        if (Sha256Cache.TryGet(fullPath, out var cached) && cached.Length == length && cached.LastWriteTicks == ticks)
            return cached.Hash;

        using var stream = File.OpenRead(fullPath);
        string hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        Sha256Cache.Set(fullPath, (length, ticks, hash));
        return hash;
    }
}

internal sealed class AlphaArkProcess : IDisposable
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly AlphaArkEngineDescriptor _descriptor;
    private readonly string _variantDir;
    private readonly object _ioLock = new();
    private readonly object _stderrLock = new();
    private readonly Queue<string> _stderrTail = new();
    private const int MaxStderrLines = 16;

    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private bool _disposed;

    public string? EconVersion { get; private set; }
    public AlphaArkCatalog? Catalog { get; private set; }

    public AlphaArkProcess(AlphaArkEngineDescriptor descriptor, string variantDir)
    {
        _descriptor = descriptor;
        _variantDir = variantDir;
    }

    public JsonElement Call(JsonObject request, TimeSpan? timeout = null)
    {
        lock (_ioLock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(AlphaArkProcess));

            EnsureStartedLocked();
            return SendAndReceiveLocked(request, timeout ?? DefaultTimeout);
        }
    }

    public AlphaArkCatalog EnsureCatalog()
    {
        lock (_ioLock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(AlphaArkProcess));

            EnsureStartedLocked();
            return Catalog ?? throw new InvalidOperationException("AlphaArk 目录未初始化。");
        }
    }

    private void EnsureStartedLocked()
    {
        if (_process is { HasExited: false } && _stdin is not null && _stdout is not null && Catalog is not null)
            return;

        StopProcessLocked();
        lock (_stderrLock) _stderrTail.Clear();

        string exePath = Path.Combine(_variantDir, AlphaArkRuntime.ExecutableName);
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = _variantDir,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        foreach (var (key, value) in _descriptor.EnvVars)
            psi.EnvironmentVariables[key] = value;

        var process = new Process { StartInfo = psi };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_stderrLock)
            {
                if (_stderrTail.Count >= MaxStderrLines) _stderrTail.Dequeue();
                _stderrTail.Enqueue(e.Data);
            }
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new IOException($"无法启动 {_descriptor.Id} 的 {AlphaArkRuntime.ExecutableName}。");
        }

        process.BeginErrorReadLine();
        _process = process;
        _stdin = new StreamWriter(process.StandardInput.BaseStream, Utf8NoBom) { AutoFlush = true, NewLine = "\n" };
        _stdout = process.StandardOutput;

        try
        {
            var status = SendAndReceiveLocked(new JsonObject { ["api"] = AlphaArkRuntime.ExpectedApiVersion, ["op"] = "status" }, DefaultTimeout);
            EconVersion = status.TryGetProperty("econ", out var econEl) && econEl.ValueKind == JsonValueKind.String
                ? econEl.GetString()
                : null;

            var catalogJson = SendAndReceiveLocked(new JsonObject { ["api"] = AlphaArkRuntime.ExpectedApiVersion, ["op"] = "catalog" }, DefaultTimeout);
            var ops = catalogJson.GetProperty("operators").EnumerateArray()
                .Select(x => x.GetString()).Where(s => !string.IsNullOrEmpty(s)).Cast<string>().ToHashSet(StringComparer.Ordinal);
            var items = catalogJson.GetProperty("items").EnumerateArray()
                .Select(x => x.GetString()).Where(s => !string.IsNullOrEmpty(s)).Cast<string>().ToHashSet(StringComparer.Ordinal);
            Catalog = new AlphaArkCatalog(ops, items);
        }
        catch
        {
            StopProcessLocked();
            throw;
        }
    }

    private JsonElement SendAndReceiveLocked(JsonObject request, TimeSpan timeout)
    {
        if (_stdin is null || _stdout is null || _process is null)
            throw new InvalidOperationException("AlphaArk 进程未就绪。");

        request["api"] = AlphaArkRuntime.ExpectedApiVersion;
        string payload = request.ToJsonString(HostApi.JsonOptions);

        try
        {
            _stdin.WriteLine(payload);
            var readTask = _stdout.ReadLineAsync();
            if (!readTask.Wait(timeout))
            {
                StopProcessLocked();
                throw new TimeoutException($"AlphaArk（{_descriptor.Id}）响应超时（{timeout.TotalSeconds:0.#}s）。{FormatStderr()}");
            }

            string? line = readTask.GetAwaiter().GetResult();
            if (string.IsNullOrEmpty(line))
            {
                int? exitCode = TryGetExitCode(_process);
                StopProcessLocked();
                throw new IOException($"AlphaArk（{_descriptor.Id}）意外退出（exit={exitCode?.ToString() ?? "unknown"}）。{FormatStderr()}");
            }

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("api", out var apiEl) || apiEl.ValueKind != JsonValueKind.Number || apiEl.GetInt32() != AlphaArkRuntime.ExpectedApiVersion)
                throw new InvalidOperationException($"AlphaArk（{_descriptor.Id}）返回了不兼容的 api 版本。");

            if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                throw new InvalidOperationException($"AlphaArk（{_descriptor.Id}）返回错误：{errEl.GetString()}");

            if (!root.TryGetProperty("result", out var resultEl))
                throw new InvalidOperationException($"AlphaArk（{_descriptor.Id}）返回缺少 result 字段。");

            return resultEl.Clone();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or AggregateException)
        {
            StopProcessLocked();
            if (ex is AggregateException agg && agg.InnerException is not null)
                throw new IOException($"AlphaArk（{_descriptor.Id}）通信失败：{agg.InnerException.Message}{FormatStderr()}", agg.InnerException);
            throw new IOException($"AlphaArk（{_descriptor.Id}）通信失败：{ex.Message}{FormatStderr()}", ex);
        }
    }

    private string FormatStderr()
    {
        lock (_stderrLock)
        {
            if (_stderrTail.Count == 0) return "";
            return " stderr: " + string.Join(" | ", _stderrTail);
        }
    }

    private static int? TryGetExitCode(Process process)
    {
        try { return process.HasExited ? process.ExitCode : null; }
        catch { return null; }
    }

    private void StopProcessLocked()
    {
        var stdin = _stdin;
        var process = _process;
        _stdin = null;
        _stdout = null;
        _process = null;
        Catalog = null;

        try { stdin?.Dispose(); } catch { }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    if (!process.WaitForExit(1000))
                        process.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally
            {
                process.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (_ioLock)
        {
            if (_disposed) return;
            _disposed = true;
            StopProcessLocked();
        }
    }
}
