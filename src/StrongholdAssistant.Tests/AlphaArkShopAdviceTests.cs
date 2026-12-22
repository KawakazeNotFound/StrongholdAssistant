using System.Text.Json;
using System.Text.Json.Nodes;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Placement;
using ASPAssistant.Core.Services;
using Moq;
using StrongholdAssistant.Host;
using Xunit.Abstractions;

namespace StrongholdAssistant.Tests;

public sealed class AlphaArkShopAdviceTests(ITestOutputHelper output)
{
    private static string Data => Path.Combine(AppContext.BaseDirectory, "data");

    private sealed class LiveAlphaArkFactAttribute : FactAttribute
    {
        public LiveAlphaArkFactAttribute(string variant = "alphaark_alldiy")
        {
            var modelsDir = Environment.GetEnvironmentVariable(AlphaArkRuntime.ModelsDirEnvVar);
            if (string.IsNullOrWhiteSpace(modelsDir) || !Directory.Exists(Path.Combine(modelsDir, variant)))
                Skip = $"未配置 {AlphaArkRuntime.ModelsDirEnvVar} 或缺少 {variant} 模型目录";
        }
    }

    private static Dictionary<string, string> LoadCovenantIdToName()
    {
        var ids = JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(Path.Combine(Data, "covenant_ids.json")), HostApi.JsonOptions)!;
        return ids.ToDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);
    }

    private static AlphaArkCatalog SampleCatalog() => new(
        Operators: new(StringComparer.Ordinal) { "杰克", "卡达", "烈夏", "慕斯", "霜叶", "摆渡人", "克洛丝" },
        Items: new(StringComparer.Ordinal) { "维式重锤", "虹彩活血饮料" });

    private static AlphaArkModelMetadata SampleMetadata() => new()
    {
        ValidMaps = new(StringComparer.Ordinal) { "m01", "m02", "m03", "m04", "m05", "m06", "m09", "m10", "m11", "m12" },
        BossByEnemyKey = new(StringComparer.Ordinal)
        {
            ["enemy_9013_acstmk"] = "boss_1",
            ["enemy_9017_achunt"] = "boss_2"
        },
        HiddenBossByEnemyKey = new(StringComparer.Ordinal)
        {
            ["enemy_9013_acstmk"] = "boss_8",
            ["enemy_9013_acstmk_2"] = "boss_8"
        },
        BountiesById = new(StringComparer.Ordinal)
        {
            ["enemyeffect_1"] = new("enemyeffect_1", 2, 2, "perfect", "enemy_1355_mrfly_2")
        },
        TacticsById = new(StringComparer.Ordinal)
        {
            ["allybuff_select_1"] = new("allybuff_select_1", null, "ally")
        },
        ItemsById = new(StringComparer.Ordinal)
        {
            ["chess_item_5_05_e_a"] = 5
        },
        ShopWidthByMode = new(StringComparer.Ordinal)
        {
            ["mode_multi_abyss"] = new() { [1] = 4, [2] = 5, [3] = 5, [4] = 6, [5] = 6, [6] = 6 },
            ["mode_multi_hard"] = new() { [1] = 4, [2] = 5, [3] = 5, [4] = 6, [5] = 6, [6] = 6 }
        }
    };

    private static MatchCard OpCard(string name, int price = 2, bool bought = false) => new()
    {
        Kind = MatchFact<string?>.Of("operator"),
        Card = MatchFact<MatchEntity?>.Of(new() { Id = MatchFact<string?>.Of(name), Name = MatchFact<string?>.Of(name) }),
        Price = MatchFact<int?>.Of(price),
        Bought = MatchFact<bool?>.Of(bought)
    };

    private static MatchCard ItemCard(string name, int price = 2, bool bought = false) => new()
    {
        Kind = MatchFact<string?>.Of("equipment"),
        Card = MatchFact<MatchEntity?>.Of(new() { Id = MatchFact<string?>.Of(name), Name = MatchFact<string?>.Of(name) }),
        Price = MatchFact<int?>.Of(price),
        Bought = MatchFact<bool?>.Of(bought)
    };

    [Theory]
    [InlineData(1, 4, 2)]
    [InlineData(2, 5, 1)]
    [InlineData(4, 6, 0)]
    public void ShopEquipmentRelocatesToEndAndMapsBackToPhysicalSlot(int level, int expectedWidth, int equipCol)
    {
        var shop = Enumerable.Range(0, 6).Select(_ => new MatchCard { Bought = MatchFact<bool?>.Of(true) }).ToArray();
        shop[equipCol] = ItemCard("维式重锤", price: 3);
        string[] opNames = ["卡达", "烈夏", "慕斯", "霜叶", "杰克"];
        int opCursor = 0;
        for (int col = equipCol + 1; col < 6; col++)
            shop[col] = OpCard(opNames[opCursor++], price: 2);

        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(4),
            Level = MatchFact<int?>.Of(level),
            Money = MatchFact<int?>.Of(10),
            MapId = MatchFact<string?>.Of("m01"),
            Units = MatchFact<MatchUnit[]?>.Of([]),
            Shop = shop
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);
        // "width" is omitted so alphaark_cpu derives it from data/config.json single source of truth.
        Assert.Null(built.Request!["width"]);

        var encodedShop = built.Request["shop"]!.AsArray();
        Assert.Equal(expectedWidth, encodedShop.Count);

        // Equipment must be placed at the LAST AlphaArk index (width - 1).
        var last = encodedShop[^1]!.AsObject();
        Assert.Equal(expectedWidth - 1, last["idx"]!.GetValue<int>());
        Assert.Equal("equipment", last["kind"]!.GetValue<string>());
        Assert.Equal("维式重锤", last["name"]!.GetValue<string>());
        Assert.Equal(equipCol, built.AlphaIdxToPhysicalSlot[expectedWidth - 1]);

        // Operators must occupy 0..(width - 2) in ascending physical column order.
        for (int i = 0; i < expectedWidth - 1; i++)
        {
            var entry = encodedShop[i]!.AsObject();
            Assert.Equal(i, entry["idx"]!.GetValue<int>());
            Assert.Equal("operator", entry["kind"]!.GetValue<string>());
            Assert.Equal(equipCol + 1 + i, built.AlphaIdxToPhysicalSlot[i]);
        }
    }

    [Fact]
    public void ShopUsesContextEquipmentSlotWhenEquipmentAlreadyBought()
    {
        var shop = Enumerable.Range(0, 6).Select(_ => new MatchCard { Bought = MatchFact<bool?>.Of(true) }).ToArray();
        // Level 2 -> width 5, active cols 1..5. Equipment at col 1 is bought; operators at cols 2..5.
        shop[2] = OpCard("卡达");
        shop[3] = OpCard("烈夏");
        shop[4] = OpCard("慕斯");
        shop[5] = OpCard("霜叶");

        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_hard"),
            Round = MatchFact<int?>.Of(3),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(8),
            Units = MatchFact<MatchUnit[]?>.Of([]),
            Shop = shop
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null, EquipmentSlot: 1), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);
        Assert.Equal(1, built.AlphaIdxToPhysicalSlot[4]);
        Assert.Equal(2, built.AlphaIdxToPhysicalSlot[0]);
        Assert.Equal(5, built.AlphaIdxToPhysicalSlot[3]);
    }

    [Fact]
    public void BenchUsesZeroIndexedSlotAndRecordsUnknownBenchWithoutFabrication()
    {
        var units = new MatchUnit[]
        {
            new()
            {
                Zone = MatchFact<string?>.Of("bench"),
                Col = MatchFact<int?>.Of(1),
                Row = MatchFact<int?>.Of(0),
                Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("卡达") }),
                Elite = MatchFact<bool?>.Of(true)
            },
            new()
            {
                Zone = MatchFact<string?>.Of("bench"),
                Col = MatchFact<int?>.Of(10),
                Row = MatchFact<int?>.Of(0),
                Operator = MatchFact<MatchEntity?>.Unknown
            },
            new()
            {
                Zone = MatchFact<string?>.Of("bench"),
                Col = MatchFact<int?>.Of(4),
                Row = MatchFact<int?>.Of(0),
                Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("不存在的干员") })
            }
        };

        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(5),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(6),
            Units = MatchFact<MatchUnit[]?>.Of(units),
            Shop = [new() { Bought = MatchFact<bool?>.Of(true) }, ItemCard("维式重锤"), OpCard("烈夏"), OpCard("慕斯"), OpCard("霜叶"), OpCard("杰克")]
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);

        var bench = built.Request!["bench"]!.AsArray();
        var known = Assert.Single(bench)!.AsObject();
        Assert.Equal(0, known["slot"]!.GetValue<int>());
        Assert.Equal(100, known["uid"]!.GetValue<int>());
        Assert.Equal("卡达", known["name"]!.GetValue<string>());
        Assert.True(known["elite"]!.GetValue<bool>());

        var unknownBench = built.Request["unknown_bench"]!.AsArray().Select(n => n!.GetValue<int>()).Order().ToArray();
        Assert.Equal([3, 9], unknownBench);
        Assert.Contains("unitIdentity", built.MissingInputs);
        Assert.Contains("unsupportedOperator", built.MissingInputs);
    }

    [Fact]
    public void BoardPreservesCoordinatesAndEnforcesCap()
    {
        var units = new MatchUnit[]
        {
            new()
            {
                Zone = MatchFact<string?>.Of("board"),
                Col = MatchFact<int?>.Of(3),
                Row = MatchFact<int?>.Of(2),
                Dir = MatchFact<string?>.Of("LEFT"),
                Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("杰克") }),
                Elite = MatchFact<bool?>.Of(true),
                Equipment = MatchFact<MatchEquipment[]?>.Of([
                    new() { Name = MatchFact<string?>.Of("维式重锤"), Elite = MatchFact<bool?>.Of(true) },
                    new() { Name = MatchFact<string?>.Of("未知装备") }
                ])
            }
        };

        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(6),
            Level = MatchFact<int?>.Of(3),
            Money = MatchFact<int?>.Of(12),
            MapId = MatchFact<string?>.Of("m03"),
            Units = MatchFact<MatchUnit[]?>.Of(units),
            Shop = [new() { Bought = MatchFact<bool?>.Of(true) }, ItemCard("维式重锤"), OpCard("烈夏"), OpCard("慕斯"), OpCard("霜叶"), OpCard("卡达")]
        };

        // Pass DeployCap = 0 to prove cap invariant clamps to >= board.Count (1).
        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null, DeployCap: 0), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);
        Assert.Equal("m03", built.Request!["map"]!.GetValue<string>());
        Assert.Equal(1, built.Request["cap"]!.GetValue<int>());

        var board = built.Request["board"]!.AsArray();
        var unit = Assert.Single(board)!.AsObject();
        Assert.Equal(200 + 2 * 7 + 3, unit["uid"]!.GetValue<int>());
        Assert.Equal("left", unit["dir"]!.GetValue<string>());
        Assert.True(unit["elite"]!.GetValue<bool>());
        Assert.Equal([3, 2], unit["cell"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray());
        var item = Assert.Single(unit["items"]!.AsArray())!.AsObject();
        Assert.Equal("维式重锤", item["name"]!.GetValue<string>());
        Assert.True(item["elite"]!.GetValue<bool>());
    }

    [Fact]
    public void BoardWithUnknownUnitFailsFastWithUnitIdentity()
    {
        var units = new MatchUnit[]
        {
            new()
            {
                Zone = MatchFact<string?>.Of("board"),
                Col = MatchFact<int?>.Of(3),
                Row = MatchFact<int?>.Of(2),
                Dir = MatchFact<string?>.Of("LEFT"),
                Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("杰克") }),
                Elite = MatchFact<bool?>.Of(false)
            },
            new()
            {
                Zone = MatchFact<string?>.Of("board"),
                Col = MatchFact<int?>.Of(1),
                Row = MatchFact<int?>.Of(1),
                Operator = MatchFact<MatchEntity?>.Unknown
            }
        };

        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(6),
            Level = MatchFact<int?>.Of(3),
            Money = MatchFact<int?>.Of(12),
            MapId = MatchFact<string?>.Of("m03"),
            Units = MatchFact<MatchUnit[]?>.Of(units),
            Shop = [new() { Bought = MatchFact<bool?>.Of(true) }, ItemCard("维式重锤"), OpCard("烈夏"), OpCard("慕斯"), OpCard("霜叶"), OpCard("卡达")]
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.Null(built.Request);
        Assert.Equal("unitIdentity", built.FatalReason);
        Assert.Equal("unitIdentity", built.MissingInputs[0]);
    }

    [Fact]
    public void MapsCovenantIdsToChineseNamesForBansAndLayers()
    {
        var map = LoadCovenantIdToName();
        Assert.Equal("炎", map["yan"]);

        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(3),
            Level = MatchFact<int?>.Of(1),
            Money = MatchFact<int?>.Of(5),
            Units = MatchFact<MatchUnit[]?>.Of([]),
            Covenants = MatchFact<MatchCovenant[]?>.Of([
                new() { Id = MatchFact<string?>.Of("yan"), Incomplete = MatchFact<bool?>.Of(true), Layers = MatchFact<int?>.Of(0) },
                new() { Id = MatchFact<string?>.Of("victoria"), Incomplete = MatchFact<bool?>.Of(false), Layers = MatchFact<int?>.Of(12) }
            ]),
            Shop = [new(), new(), ItemCard("维式重锤"), OpCard("烈夏"), OpCard("慕斯"), OpCard("霜叶")]
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null), SampleCatalog(), map, SampleMetadata());
        Assert.NotNull(built.Request);
        Assert.Equal(["炎"], built.Request!["bans"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal(12, built.Request["layers"]!.AsObject()["维多利亚"]!.GetValue<int>());
    }

    [Fact]
    public void RejectsAllUnreadableShopCardsWithShopCardReason()
    {
        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(1),
            Level = MatchFact<int?>.Of(1),
            Money = MatchFact<int?>.Of(5),
            Units = MatchFact<MatchUnit[]?>.Of([]),
            Shop = [new(), new(), new() { Bought = MatchFact<bool?>.Of(false) }, new() { Bought = MatchFact<bool?>.Of(false) }, new() { Bought = MatchFact<bool?>.Of(false) }, new() { Bought = MatchFact<bool?>.Of(false) }]
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.Null(built.Request);
        Assert.Equal("shopCard", built.MissingInputs[0]);
    }

    [Fact]
    public void RejectsUnknownUnitsWithoutFabricatingEmptyBoard()
    {
        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Unknown,
            Round = MatchFact<int?>.Of(3),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(6),
            Units = MatchFact<MatchUnit[]?>.Unknown,
            Shop = [new(), ItemCard("维式重锤"), OpCard("烈夏"), OpCard("慕斯"), OpCard("霜叶"), OpCard("杰克")]
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.Null(built.Request);
        Assert.Equal("units", built.MissingInputs[0]);
        Assert.Contains("mode", built.MissingInputs);
    }

    [Fact]
    public void EnforcesEquipmentSlotKindInvariantAndReportsShopLayout()
    {
        // Case A: level 2 (width 5, active cols 1..5), no equipment card and no EquipmentSlot -> itemCol falls back to col 1,
        // which actually holds an operator. That card is relocated to alphaIdx = 4 and must be rejected as shopLayout.
        var partialMisaligned = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(4),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(8),
            Units = MatchFact<MatchUnit[]?>.Of([]),
            Shop = [new() { Bought = MatchFact<bool?>.Of(true) }, OpCard("杰克"), OpCard("卡达"), OpCard("烈夏"), OpCard("慕斯"), OpCard("霜叶")]
        };

        var builtA = AlphaArkShopPolicy.BuildRankRequest(partialMisaligned, new(30, null, null), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(builtA.Request);
        Assert.Contains("shopLayout", builtA.MissingInputs);
        var encoded = builtA.Request!["shop"]!.AsArray();
        Assert.Equal(4, encoded.Count);
        Assert.All(encoded, el =>
        {
            var obj = el!.AsObject();
            Assert.Equal("operator", obj["kind"]!.GetValue<string>());
            Assert.InRange(obj["idx"]!.GetValue<int>(), 0, 3);
        });

        // Case B: only non-bought card is an operator placed into the equipment slot -> fatal shopLayout.
        var onlyMisaligned = partialMisaligned with
        {
            Shop =
            [
                new() { Bought = MatchFact<bool?>.Of(true) },
                OpCard("杰克"),
                new() { Bought = MatchFact<bool?>.Of(true) },
                new() { Bought = MatchFact<bool?>.Of(true) },
                new() { Bought = MatchFact<bool?>.Of(true) },
                new() { Bought = MatchFact<bool?>.Of(true) }
            ]
        };
        var builtB = AlphaArkShopPolicy.BuildRankRequest(onlyMisaligned, new(30, null, null), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.Null(builtB.Request);
        Assert.Equal("shopLayout", builtB.MissingInputs[0]);
    }

    [Fact]
    public void SettingsRoundTripValidationAndBackwardCompatibility()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var settingsPath = Path.Combine(dir.FullName, "settings.json");
            // Simulate older settings.json without shopAdviceEngine / alphaArkModelsDir.
            File.WriteAllText(settingsPath, """{"gameTheme":"terminal","shopMarkers":true,"autoCheckUpdate":true,"shopAdvice":true}""");
            var store = new HostSettingsStore(settingsPath);
            var legacy = store.LoadSettings();
            Assert.Equal("garrison-sp3", legacy.ShopAdviceEngine);
            Assert.Equal("", legacy.AlphaArkModelsDir);

            var updated = legacy with { ShopAdviceEngine = "alphaark_alldiy", AlphaArkModelsDir = "relative/models" };
            store.SaveSettings(updated);
            var loaded = store.LoadSettings();
            Assert.Equal("alphaark_alldiy", loaded.ShopAdviceEngine);
            Assert.Equal("relative/models", loaded.AlphaArkModelsDir);

            Assert.Throws<ArgumentException>(() => store.SaveSettings(loaded with { ShopAdviceEngine = "unknown_engine" }));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ModeGatingDiffersBetweenGarrisonSp3AndAlphaArk()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            var adviceModeProp = typeof(HostApi).GetProperty("AdviceMode",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "garrison-sp3" });
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            Assert.False((bool)adviceModeProp.GetValue(api)!);

            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy" });
            Assert.True((bool)adviceModeProp.GetValue(api)!);

            // Null mode is also permitted for AlphaArk (advisory missingInput "mode" only).
            api.ApplyRecognizedMatch(api.Match with { Mode = null }, []);
            Assert.True((bool)adviceModeProp.GetValue(api)!);
            var built = AlphaArkShopPolicy.BuildRankRequest(
                new()
                {
                    ModeId = MatchFact<string?>.Unknown,
                    Round = MatchFact<int?>.Of(1),
                    Level = MatchFact<int?>.Of(1),
                    Money = MatchFact<int?>.Of(5),
                    Units = MatchFact<MatchUnit[]?>.Of([]),
                    Shop = [new(), new(), ItemCard("维式重锤"), OpCard("烈夏"), OpCard("慕斯"), OpCard("霜叶")]
                },
                new(30, null, null),
                SampleCatalog(),
                LoadCovenantIdToName(),
                SampleMetadata());
            Assert.NotNull(built.Request);
            Assert.Contains("mode", built.MissingInputs);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [LiveAlphaArkFact("alphaark_alldiy")]
    public async Task LiveAlphaArkAlldiyPredictsOnMultiplayerAbyss()
    {
        var modelsDir = Environment.GetEnvironmentVariable(AlphaArkRuntime.ModelsDirEnvVar)!;

        var status = AlphaArkRuntime.CheckStatus("alphaark_alldiy", modelsDir);
        Assert.True(status.Available, status.Reason);
        Assert.Equal("0.3.1-alldiy", status.Version);

        var bloodwolfStatus = AlphaArkRuntime.CheckStatus("alphaark_bloodwolf", modelsDir);
        Assert.True(bloodwolfStatus.Available, bloodwolfStatus.Reason);

        var baseStatus = AlphaArkRuntime.CheckStatus("alphaark", modelsDir);
        Assert.True(baseStatus.Available, baseStatus.Reason);

        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(4),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(8),
            MapId = MatchFact<string?>.Of("m01"),
            StrategyId = MatchFact<string?>.Of("band_bonus"),
            Hp = MatchFact<int?>.Of(30),
            UpgradeCost = MatchFact<int?>.Of(5),
            RefreshCost = MatchFact<int?>.Of(1),
            Frozen = MatchFact<bool?>.Of(false),
            Units = MatchFact<MatchUnit[]?>.Of([
                new()
                {
                    Zone = MatchFact<string?>.Of("board"),
                    Col = MatchFact<int?>.Of(0),
                    Row = MatchFact<int?>.Of(0),
                    Dir = MatchFact<string?>.Of("right"),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("杰克") }),
                    Elite = MatchFact<bool?>.Of(false),
                    Equipment = MatchFact<MatchEquipment[]?>.Of([])
                }
            ]),
            Shop =
            [
                new() { Bought = MatchFact<bool?>.Of(true) },
                ItemCard("维式重锤", price: 2),
                OpCard("卡达", price: 2),
                OpCard("烈夏", price: 2),
                OpCard("慕斯", price: 2),
                OpCard("霜叶", price: 2)
            ]
        };

        using (var policy = new AlphaArkShopPolicy())
        {
            var advice = policy.Predict(42, "alphaark_alldiy", modelsDir, state, new(30, null, null), LoadCovenantIdToName());
            Assert.Equal("ready", advice.Status);
            Assert.Equal(42, advice.StateRevision);
            Assert.Equal("alphaark_alldiy", advice.ModelId);
            Assert.NotNull(advice.Action);
            Assert.False(string.IsNullOrWhiteSpace(advice.Action!.Label));
            Assert.NotNull(advice.Preference);
            Assert.InRange(advice.Preference!.TopShare, 0.0, 1.0);
            Assert.True(advice.Preference.TopShare > 0);
            Assert.True(advice.Preference.LegalCount >= 1);
            Assert.NotNull(advice.Candidates);
            Assert.InRange(advice.Candidates!.Length, 1, 3);
            // BoardCount == 1 and valid map -> AlphaArk must always return board layout moves even for buy/refresh/upgrade.
            Assert.NotNull(advice.Moves);
            Assert.NotEmpty(advice.Moves!);
            Assert.Equal("杰克", advice.Moves![0].Operator);

            output.WriteLine($"Live alphaark_alldiy advice: action={advice.Action.Kind} label='{advice.Action.Label}' slot={advice.Action.ShopSlot} share={advice.Preference.TopShare:P1} candidates={advice.Candidates.Length} moves={advice.Moves.Length}");

            // With empty board (BoardCount == 0) and non-field top action, Moves must remain null.
            var emptyBoardState = state with
            {
                Round = MatchFact<int?>.Of(1),
                Level = MatchFact<int?>.Of(1),
                Units = MatchFact<MatchUnit[]?>.Of([]),
                Shop = [new(), new(), ItemCard("维式重锤", price: 2), OpCard("卡达", price: 2), OpCard("烈夏", price: 2), OpCard("慕斯", price: 2)]
            };
            var emptyAdvice = policy.Predict(43, "alphaark_alldiy", modelsDir, emptyBoardState, new(30, null, null), LoadCovenantIdToName());
            Assert.Equal("ready", emptyAdvice.Status);
            if (emptyAdvice.Action?.Kind is not ("field" or "bench"))
                Assert.Null(emptyAdvice.Moves);
        }

        // Verify HostApi.GetShopAdviceEngines reports all 4 engines cleanly.
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            api.SaveSettings(api.Settings with { AlphaArkModelsDir = modelsDir });
            var engines = api.GetShopAdviceEngines();
            Assert.Equal(4, engines.Length);
            Assert.All(engines.Where(e => e.Id != "garrison-sp3"), e => Assert.True(e.Available, $"{e.Id}: {e.Reason}"));
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public async Task AlphaArkTriggersWithoutRefreshCostOrFrozenWhileGarrisonSp3StaysBlocked()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            List<ShopAdvice> messages = [];
            api.Changed += (name, value) => { if (name == "shopAdvice") messages.Add((ShopAdvice)value); };
            var cards = new[] { "维式重锤", "杰克", "卡达", "烈夏", "慕斯", "霜叶" }.Select((s, i) =>
                new ShopItem { SlotIndex = i, Id = $"{i}:{s}", Name = s, Price = 2, PriceKnown = true }).ToArray();
            var noRefreshOrFrozen = new EconomyReading(4, 8, 2, 5, true) { RefreshCost = null, Frozen = null };

            // garrison-sp3 must remain blocked when RefreshCost / Frozen are null.
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_single_12", "规程12") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "garrison-sp3" });
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, noRefreshOrFrozen, true, true, cards);
            await api.UpdateShopAdviceAsync();
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, noRefreshOrFrozen, true, true, cards);
            await api.UpdateShopAdviceAsync();
            Assert.Empty(messages);

            // AlphaArk must trigger immediately on Frame 1 when all non-empty cards have Price > 0,
            // even with RefreshCost == null and Frozen == null.
            var modelsDir = Environment.GetEnvironmentVariable(AlphaArkRuntime.ModelsDirEnvVar) ?? "";
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy", AlphaArkModelsDir = modelsDir });
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, noRefreshOrFrozen, true, true, cards);
            await api.UpdateShopAdviceAsync();
            var first = messages[^1];
            Assert.Equal("alphaark_alldiy", first.ModelId);
            Assert.Equal("unavailable", first.Status);
            if (!string.IsNullOrWhiteSpace(modelsDir) && Directory.Exists(Path.Combine(modelsDir, "alphaark_alldiy")))
                Assert.Equal("units", first.MissingInputs[0]);
            else
                Assert.Equal("alphaArkUnavailable", first.MissingInputs[0]);

            // When any non-empty card has Price <= 0, AlphaArk must still wait 2 consistent frames (shopWaiting on frame 1).
            var unpricedCards = cards.Select((c, i) => i == 2 ? new ShopItem { SlotIndex = c.SlotIndex, Id = c.Id, Name = c.Name, Price = 0 } : c).ToArray();
            var nextEco = noRefreshOrFrozen with { Round = 5 };
            messages.Clear();
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, nextEco, true, true, unpricedCards);
            await api.UpdateShopAdviceAsync();
            Assert.Contains(messages, m => m.ModelId == "alphaark_alldiy" && m.MissingInputs.SequenceEqual(["shopWaiting"]));

            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, nextEco, true, true, unpricedCards);
            await api.UpdateShopAdviceAsync();
            var last = messages[^1];
            Assert.Equal("alphaark_alldiy", last.ModelId);
            Assert.Equal("unavailable", last.Status);
            if (!string.IsNullOrWhiteSpace(modelsDir) && Directory.Exists(Path.Combine(modelsDir, "alphaark_alldiy")))
                Assert.Equal("units", last.MissingInputs[0]);
            else
                Assert.Equal("alphaArkUnavailable", last.MissingInputs[0]);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public async Task AlphaArkPublishesShopClosedAndEconomyStatusDuringRestAndClearsOnBattle()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            List<ShopAdvice> messages = [];
            api.Changed += (name, value) => { if (name == "shopAdvice") messages.Add((ShopAdvice)value); };
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy" });

            var restEco = new EconomyReading(4, null, null, null, true) { RefreshCost = null, Frozen = null };
            await api.ObserveFieldAsync([], DateTimeOffset.UtcNow, restEco, true, false, [], true);
            Assert.Single(messages);
            Assert.Equal(["shopClosed"], messages[0].MissingInputs);

            // Deduplicated on repeated collapsed-shop frame.
            await api.ObserveFieldAsync([], DateTimeOffset.UtcNow, restEco, true, false, [], true);
            Assert.Single(messages);

            // Open shop with unreadable Money publishes transparent ["economy"] status.
            var missingMoney = new EconomyReading(4, null, 2, 5, true) { RefreshCost = null, Frozen = null };
            var cards = new[] { "维式重锤", "杰克", "卡达", "烈夏", "慕斯", "霜叶" }.Select((s, i) =>
                new ShopItem { SlotIndex = i, Id = $"{i}:{s}", Name = s, Price = 2, PriceKnown = true }).ToArray();
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, missingMoney, true, true, cards);
            await api.UpdateShopAdviceAsync();
            Assert.Equal(["economy"], messages[^1].MissingInputs);

            // Leaving rest phase (battle) clears cleanly with empty MissingInputs so the bar hides.
            var battleEco = new EconomyReading(4, 8, 2, 5, false);
            await api.ObserveFieldAsync([], DateTimeOffset.UtcNow, battleEco, true, false, [], true);
            Assert.Empty(messages[^1].MissingInputs);
            Assert.Null(messages[^1].Action);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public async Task AlphaArkLevel2FiveCardShopWithoutEmptySlotsTriggersOnFrame1()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            List<ShopAdvice> messages = [];
            api.Changed += (name, value) => { if (name == "shopAdvice") messages.Add((ShopAdvice)value); };
            var modelsDir = Environment.GetEnvironmentVariable(AlphaArkRuntime.ModelsDirEnvVar) ?? "";
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy", AlphaArkModelsDir = modelsDir });

            // LEVEL II (5 active slots 1..5, slot 0 occupied by button -> total 5 != 6).
            var fiveCards = new[] { "维式重锤", "杰克", "卡达", "烈夏", "慕斯" }.Select((s, i) =>
                new ShopItem { SlotIndex = i + 1, Id = $"{i + 1}:{s}", Name = s, Price = 2, PriceKnown = true }).ToArray();
            var eco = new EconomyReading(3, 9, 2, 7, true) { RefreshCost = null, Frozen = null };

            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, eco, true, true, fiveCards);
            await api.UpdateShopAdviceAsync();

            var last = messages[^1];
            Assert.Equal("alphaark_alldiy", last.ModelId);
            Assert.DoesNotContain("shopWaiting", last.MissingInputs);
            Assert.DoesNotContain("shopClosed", last.MissingInputs);
            if (!string.IsNullOrWhiteSpace(modelsDir) && Directory.Exists(Path.Combine(modelsDir, "alphaark_alldiy")))
                Assert.Equal("units", last.MissingInputs[0]);
            else
                Assert.Equal("alphaArkUnavailable", last.MissingInputs[0]);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public async Task AlphaArkZeroGoldSoldOutShopDoesNotReportShopClosedAndSkipsUnmarkedSlots()
    {
        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(3),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(0),
            Units = MatchFact<MatchUnit[]?>.Of([]),
            Shop = Enumerable.Range(0, 6).Select(_ => new MatchCard()).ToArray()
        };
        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);
        Assert.Empty(built.Request!["shop"]!.AsArray());

        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            List<ShopAdvice> messages = [];
            var firstAdvice = new TaskCompletionSource<ShopAdvice>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Changed += (name, value) =>
            {
                if (name != "shopAdvice") return;
                var msg = (ShopAdvice)value;
                messages.Add(msg);
                firstAdvice.TrySetResult(msg);
            };
            var modelsDir = Environment.GetEnvironmentVariable(AlphaArkRuntime.ModelsDirEnvVar) ?? "";
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy", AlphaArkModelsDir = modelsDir });

            var zeroGoldRest = new EconomyReading(3, 0, 2, 7, true) { FreeRefreshCount = 0, RefreshCost = null, Frozen = null };
            await api.ObserveFieldAsync([], DateTimeOffset.UtcNow, zeroGoldRest, true, false, [], true);
            await firstAdvice.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotEmpty(messages);
            Assert.DoesNotContain(messages, m => m.MissingInputs.Contains("shopClosed"));
            Assert.DoesNotContain("shopWaiting", messages[^1].MissingInputs);

            // When both FreeRefreshCount and RefreshCost are unknown at 0 gold with no board units, fail closed as shopClosed.
            var zeroGoldUnknownRefresh = new EconomyReading(3, 0, 2, 7, true) { FreeRefreshCount = null, RefreshCost = null, Frozen = null };
            await api.ObserveFieldAsync([], DateTimeOffset.UtcNow, zeroGoldUnknownRefresh, true, false, [], true);
            Assert.Equal(["shopClosed"], messages[^1].MissingInputs);

            // Truly collapsed shop (Level == null, Money == null, no cards/empty) also emits shopClosed.
            var collapsedRest = new EconomyReading(3, null, null, null, true);
            await api.ObserveFieldAsync([], DateTimeOffset.UtcNow, collapsedRest, true, false, [], true);
            Assert.Equal(["shopClosed"], messages[^1].MissingInputs);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Theory]
    [InlineData("⑦", 7)]
    [InlineData("⓪", 0)]
    [InlineData("①", 1)]
    [InlineData("⑨", 9)]
    [InlineData("⑩", 10)]
    [InlineData("⑳", 20)]
    [InlineData("12", 12)]
    [InlineData("abc", null)]
    public void EconomyReaderNormalizesCircledDigits(string input, int? expected)
    {
        Assert.Equal(expected, EconomyReader.Number(input));
    }

    private static System.Drawing.Bitmap CreateSyntheticShopBitmap(double k, IEnumerable<int> filledSlots, GameShopTheme theme = GameShopTheme.Terminal)
    {
        var bmp = new System.Drawing.Bitmap(1920, 1080, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.Clear(System.Drawing.Color.FromArgb(18, 22, 26));
        using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(110, 120, 130));
        foreach (int slot in filledSlots)
        {
            var r = ShopLayout.Card(slot, 1920, 1080, k, theme);
            g.FillRectangle(brush, r);
        }
        return bmp;
    }

    private static byte[] ToPngBytes(System.Drawing.Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        return ms.ToArray();
    }

    [Fact]
    public void GameUiScaleShop_Slot2EmptyOnLive398AndSynthetic_DoesNotDropScale()
    {
        const double targetK = 1.105;
        using var synthetic = CreateSyntheticShopBitmap(targetK, [0, 1, 3, 4, 5]);
        double syntheticK = GameUiScale.Shop(synthetic);
        output.WriteLine($"Synthetic 6-slot k={targetK:F3} with slot 2 empty -> measured k={syntheticK:F5}");
        Assert.InRange(syntheticK, 1.095, 1.115);

        string livePath = Path.Combine(AppContext.BaseDirectory, "TestData", "live398", "05.jpg");
        using var liveOrig = new System.Drawing.Bitmap(livePath);
        double origK = GameUiScale.Shop(liveOrig);
        using var liveMasked = (System.Drawing.Bitmap)liveOrig.Clone();
        using (var g = System.Drawing.Graphics.FromImage(liveMasked))
        {
            var slot2 = ShopLayout.Card(2, liveMasked.Width, liveMasked.Height, origK, GameShopTheme.Closure);
            slot2.Inflate(6, 6);
            g.FillRectangle(System.Drawing.Brushes.Black, slot2);
        }
        double maskedK = GameUiScale.Shop(liveMasked);
        output.WriteLine($"live398/05.jpg orig k={origK:F5}, slot-2-masked k={maskedK:F5}");
        Assert.InRange(origK, 1.095, 1.115);
        Assert.InRange(maskedK, 1.095, 1.115);
    }

    [Fact]
    public async Task ShopReader_PreservesConfirmedUiScale_OnClosedAndSoldOutFrames()
    {
        const double targetK = 1.105;
        var closedOcr = new Moq.Mock<IOcrEngine>();
        closedOcr.Setup(o => o.RecognizeRegionAsync(Moq.It.IsAny<byte[]>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>()))
            .ReturnsAsync([]);
        closedOcr.Setup(o => o.RecognizeLineAsync(Moq.It.IsAny<byte[]>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>()))
            .ReturnsAsync([]);

        var reader = new ShopReader(closedOcr.Object, ["杰克"]) { Theme = GameShopTheme.Terminal, ReadUntracked = true };

        // Frame 1: open shop confirms k ≈ 1.105.
        using var openBmp = CreateSyntheticShopBitmap(targetK, [0, 1, 2, 3, 4, 5]);
        await reader.ReadAsync(ToPngBytes(openBmp), 1920, 1080, [], openBmp);
        Assert.True(reader.HasVisibleCards);
        Assert.NotNull(reader.UiScale);
        double confirmedK = reader.UiScale!.Value;
        Assert.InRange(confirmedK, 1.095, 1.115);

        // Frame 2: closed shop (blank frame, no "收起") preserves confirmedK while HasVisibleCards == false.
        using var blankBmp = new System.Drawing.Bitmap(1920, 1080, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        await reader.ReadAsync(ToPngBytes(blankBmp), 1920, 1080, [], blankBmp);
        Assert.False(reader.HasVisibleCards);
        Assert.Equal(confirmedK, reader.UiScale);

        // Frame 3: sold-out shop ("收起" visible, 0 cards) preserves confirmedK while HasVisibleCards == false.
        var soldOutOcr = new Moq.Mock<IOcrEngine>();
        soldOutOcr.Setup(o => o.RecognizeRegionAsync(Moq.It.IsAny<byte[]>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>()))
            .ReturnsAsync([new OcrTextResult("收起", (3400, 360, 160, 60))]);
        soldOutOcr.Setup(o => o.RecognizeLineAsync(Moq.It.IsAny<byte[]>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>()))
            .ReturnsAsync([]);
        var soldOutReader = new ShopReader(soldOutOcr.Object, ["杰克"]) { Theme = GameShopTheme.Terminal, ReadUntracked = true };
        await soldOutReader.ReadAsync(ToPngBytes(openBmp), 1920, 1080, [], openBmp);
        double soldConfirmedK = soldOutReader.UiScale!.Value;
        await soldOutReader.ReadAsync(ToPngBytes(blankBmp), 1920, 1080, [], blankBmp);
        Assert.False(soldOutReader.HasVisibleCards);
        Assert.Empty(soldOutReader.AllItems);
        Assert.Equal(soldConfirmedK, soldOutReader.UiScale);
    }

    [Fact]
    public async Task ShopReader_FallsBackToConfirmedUiScale_WhenMeasuredScaleFailsHasCards()
    {
        const double targetK = 1.105;
        var ocr = new Moq.Mock<IOcrEngine>();
        ocr.Setup(o => o.RecognizeRegionAsync(Moq.It.IsAny<byte[]>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>()))
            .ReturnsAsync([]);
        ocr.Setup(o => o.RecognizeLineAsync(Moq.It.IsAny<byte[]>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>(), Moq.It.IsAny<int>()))
            .ReturnsAsync([]);

        var reader = new ShopReader(ocr.Object, ["杰克"]) { Theme = GameShopTheme.Terminal, ReadUntracked = true };

        // Frame 1: confirm k ≈ 1.105.
        using var openBmp = CreateSyntheticShopBitmap(targetK, [0, 1, 2, 3, 4, 5]);
        await reader.ReadAsync(ToPngBytes(openBmp), 1920, 1080, [], openBmp);
        double confirmedK = reader.UiScale!.Value;
        Assert.InRange(confirmedK, 1.095, 1.115);

        // Frame 2: only slots 0, 1, 5 remain at targetK, while intense bright/dark stripes at pitch 220px
        // inside [0.35W, 0.86W] mislead GameUiScale.Shop away from targetK (so HasCards(measuredK) is false)
        // while HasCards(confirmedK) is still true on slots 0/1/5.
        using var noisyBmp = CreateSyntheticShopBitmap(targetK, [0, 1, 5]);
        using (var g = System.Drawing.Graphics.FromImage(noisyBmp))
        {
            for (int x = 700; x <= 1360; x += 220)
                g.FillRectangle(System.Drawing.Brushes.White, x, 805, 8, 140);
        }
        double rawK = GameUiScale.Shop(noisyBmp);
        output.WriteLine($"Noisy frame rawK={rawK:F5}, hasCards(rawK)={ShopLayout.HasCards(noisyBmp, rawK, GameShopTheme.Terminal)}, hasCards(confirmedK)={ShopLayout.HasCards(noisyBmp, confirmedK, GameShopTheme.Terminal)}");
        Assert.False(ShopLayout.HasCards(noisyBmp, rawK, GameShopTheme.Terminal));
        Assert.True(ShopLayout.HasCards(noisyBmp, confirmedK, GameShopTheme.Terminal));

        await reader.ReadAsync(ToPngBytes(noisyBmp), 1920, 1080, [], noisyBmp);
        Assert.True(reader.HasVisibleCards);
        Assert.Equal(confirmedK, reader.UiScale);
    }

    [Fact]
    public void ShouldRunAlphaArkFieldScan_RespectsAllTriggersAndThrottle()
    {
        const long t0 = 10_000;
        const string shop = "1:杰克|2:卡达";

        // Initial scan (lastScanTicks == 0).
        Assert.True(HostApi.ShouldRunAlphaArkFieldScan(3, 3, shop, shop, 2, 2, 0, t0));

        // Unchanged -> skip (even long after initial scan).
        Assert.False(HostApi.ShouldRunAlphaArkFieldScan(3, 3, shop, shop, 2, 2, t0, t0 + 10_000));

        // Round change -> trigger.
        Assert.True(HostApi.ShouldRunAlphaArkFieldScan(2, 3, shop, shop, 2, 2, t0, t0 + 100));

        // Expanded shop key change -> trigger.
        Assert.True(HostApi.ShouldRunAlphaArkFieldScan(3, 3, shop, "1:杰克|2:烈夏", 2, 2, t0, t0 + 100));

        // Collapsed shop key -> must NOT trigger merely because shop collapsed.
        Assert.False(HostApi.ShouldRunAlphaArkFieldScan(3, 3, shop, "collapsed", 2, 2, t0, t0 + 100));

        // Real non-null RemainingDeploy change (same round + same shop) -> trigger.
        Assert.True(HostApi.ShouldRunAlphaArkFieldScan(3, 3, shop, shop, 2, 1, t0, t0 + 100));
        Assert.True(HostApi.ShouldRunAlphaArkFieldScan(3, 3, shop, shop, int.MinValue, 2, t0, t0 + 100));

        // Transient null RemainingDeploy -> ignore (do not thrash).
        Assert.False(HostApi.ShouldRunAlphaArkFieldScan(3, 3, shop, shop, 2, null, t0, t0 + 100));
        Assert.False(HostApi.ShouldRunAlphaArkFieldScan(3, 3, shop, shop, int.MinValue, null, t0, t0 + 100));
    }

    [Fact]
    public void ShouldRunAlphaArkFieldScan_EventDrivenOnly_DoesNotPollOnTimer()
    {
        const long t0 = 50_000;
        const string shop = "0:维式重锤|1:杰克";
        Assert.False(HostApi.ShouldRunAlphaArkFieldScan(4, 4, shop, shop, 2, 2, t0, t0 + 60_000));
        Assert.False(HostApi.ShouldRunAlphaArkFieldScan(4, 4, shop, "collapsed", 2, null, t0, t0 + 60_000));
        Assert.True(HostApi.ShouldRunAlphaArkFieldScan(4, 4, shop, "0:维式重锤|1:烈夏", 2, 2, t0, t0 + 10));
        Assert.True(HostApi.ShouldRunAlphaArkFieldScan(4, 4, shop, shop, 2, 3, t0, t0 + 10));
        Assert.True(HostApi.ShouldRunAlphaArkFieldScan(3, 4, shop, shop, 2, 2, t0, t0 + 10));
        Assert.True(HostApi.ShouldRunAlphaArkFieldScan(4, 4, shop, shop, 2, 2, 0, t0));
    }

    [Fact]
    public void FieldActionLayout_KeepsTargetMoveFirstPlusAllBoardMoves()
    {
        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(3),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(8),
            MapId = MatchFact<string?>.Of("m01"),
            Units = MatchFact<MatchUnit[]?>.Of([
                new()
                {
                    Zone = MatchFact<string?>.Of("board"),
                    Col = MatchFact<int?>.Of(0),
                    Row = MatchFact<int?>.Of(0),
                    Dir = MatchFact<string?>.Of("right"),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("杰克") })
                },
                new()
                {
                    Zone = MatchFact<string?>.Of("bench"),
                    Col = MatchFact<int?>.Of(3),
                    Row = MatchFact<int?>.Of(0),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("烈夏") })
                }
            ]),
            Shop = [new() { Bought = MatchFact<bool?>.Of(true) }, ItemCard("维式重锤"), OpCard("卡达"), OpCard("慕斯"), OpCard("霜叶"), OpCard("摆渡人")]
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);
        Assert.Equal(1, built.BoardCount);
        using var layoutDoc = JsonDocument.Parse("""{"plan":[{"uid":200,"cell":[5,1],"dir":"down"},{"uid":102,"cell":[1,2],"dir":"right"}]}""");
        var layoutMoves = AlphaArkShopPolicy.ParseLayoutPlan(layoutDoc.RootElement, built);
        Assert.NotNull(layoutMoves);
        Assert.Equal(2, layoutMoves!.Length);
        var target = layoutMoves.First(m => m.From == built.UidToCell[102]);
        ASPAssistant.Core.Placement.PlacementMove[] ordered = [target, .. layoutMoves.Where(m => m != target)];
        Assert.Equal("烈夏", ordered[0].Operator);
        Assert.Equal("杰克", ordered[1].Operator);
        Assert.Equal(new FieldCell("board", 5, 1), ordered[1].To);
        Assert.Equal("down", ordered[1].Facing);
    }

    [Fact]
    public async Task FieldActionProducesStructuredMoveAndPublishesAlphaArkPlacementWithEmptyBoard()
    {
        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(1),
            Level = MatchFact<int?>.Of(1),
            Money = MatchFact<int?>.Of(5),
            MapId = MatchFact<string?>.Of("m01"),
            Units = MatchFact<MatchUnit[]?>.Of([
                new()
                {
                    Zone = MatchFact<string?>.Of("bench"),
                    Col = MatchFact<int?>.Of(3),
                    Row = MatchFact<int?>.Of(0),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("烈夏") }),
                    Elite = MatchFact<bool?>.Of(false)
                }
            ]),
            Shop = [new(), new(), ItemCard("维式重锤"), OpCard("卡达"), OpCard("慕斯"), OpCard("霜叶")]
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);
        Assert.Equal(0, built.BoardCount);
        using var layoutDoc = JsonDocument.Parse("""{"plan":[{"uid":102,"cell":[1,2],"dir":"right"}]}""");
        var moves = AlphaArkShopPolicy.ParseLayoutPlan(layoutDoc.RootElement, built);
        Assert.NotNull(moves);
        var move = Assert.Single(moves!);
        Assert.Equal("烈夏", move.Operator);
        Assert.Equal(new FieldCell("bench", 3, 0), move.From);
        Assert.Equal(new FieldCell("board", 1, 2), move.To);
        Assert.Equal("right", move.Facing);

        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            var tracker = (FieldTracker)typeof(HostApi).GetField("_fieldTracker",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(api)!;
            tracker.ConfigureIdentity([new() { Name = "烈夏", Tier = 1 }], (_, _, _) => new([new("烈夏", .9)], .9));
            api.SetFieldOperator(new("bench", 3, 0), "烈夏");
            Assert.NotNull(api.Field);
            Assert.DoesNotContain(api.Field!.Units, u => u.Zone == "board");

            OverlayPlacementPlan? overlayPlan = null;
            int overlayEvents = 0;
            api.PlacementOverlayChanged += p => { overlayPlan = p; overlayEvents++; };

            api.PublishAlphaArkPlacement(moves!, "上场 烈夏（朝右 · 2列3行）");
            Assert.NotNull(api.Placement);
            Assert.Equal("alphaark", api.Placement!.Goal);
            Assert.Equal(move, Assert.Single(api.Placement.Moves));
            Assert.Equal(1, overlayEvents);
            Assert.NotNull(overlayPlan);
            Assert.Equal(move.To, Assert.Single(overlayPlan!.Moves).To);

            api.ClearAlphaArkPlacement();
            Assert.Null(api.Placement);
            Assert.Null(overlayPlan);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public async Task UpdateShopTrackingMarksOnlyRecommendedBuySlotAndClearsWhenAdviceClears()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy" });
            var lastField = typeof(HostApi).GetField("_lastShopAdvice",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var keyField = typeof(HostApi).GetField("_shopAdviceKey",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            var items = Enumerable.Range(0, 6).Select(i =>
                new ShopItem { SlotIndex = i, Id = $"{i}:op", Name = $"干员{i}", Price = 2, PriceKnown = true }).ToArray();

            keyField.SetValue(api, "test-buy-key");
            lastField.SetValue(api, new ShopAdvice(1, "alphaark_alldiy", "ready", [],
                new("buy", 3, "char_test", "买第 4 格 干员3"), new(0.75, 1.2, 5)));

            api.UpdateShopTracking(items);
            Assert.True(items[3].IsAdvice);
            Assert.All(items.Where(i => i.SlotIndex != 3), i => Assert.False(i.IsAdvice));

            // "offer" free-pick action must also highlight its ShopSlot.
            lastField.SetValue(api, new ShopAdvice(2, "alphaark_alldiy", "ready", [],
                new("offer", 2, "char_offer", "免费选第 3 格 干员2"), new(0.80, 1.5, 3)));
            api.UpdateShopTracking(items);
            Assert.True(items[2].IsAdvice);
            Assert.All(items.Where(i => i.SlotIndex != 2), i => Assert.False(i.IsAdvice));

            api.ClearShopAdvice();
            api.UpdateShopTracking(items);
            Assert.All(items, i => Assert.False(i.IsAdvice));
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public void BuildRankRequest_MapsBossSellsFreeRefreshAndOmitsFabricatedDefaults()
    {
        var unknownState = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(5),
            Level = MatchFact<int?>.Of(3),
            Money = MatchFact<int?>.Of(10),
            Units = MatchFact<MatchUnit[]?>.Of([
                new()
                {
                    Zone = MatchFact<string?>.Of("board"),
                    Col = MatchFact<int?>.Of(2),
                    Row = MatchFact<int?>.Of(1),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("杰克") })
                }
            ]),
            Shop = [new() { Bought = MatchFact<bool?>.Of(true) }, ItemCard("维式重锤"), OpCard("卡达"), OpCard("烈夏"), OpCard("慕斯"), OpCard("霜叶")]
        };

        var unknownBuilt = AlphaArkShopPolicy.BuildRankRequest(
            unknownState, new(null, null, null, Sells: 2, FreeRefreshCount: null), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(unknownBuilt.Request);
        var req = unknownBuilt.Request!;
        Assert.Null(req["boss"]);
        Assert.Null(req["band"]);
        Assert.Null(req["hp"]);
        Assert.Null(req["upgrade"]);
        Assert.Null(req["free"]);
        Assert.Null(req["frozen"]);
        Assert.Null(req["froze"]);
        Assert.Null(req["cap"]);
        Assert.Null(req["width"]);
        Assert.Equal(2, req["sells"]!.GetValue<int>());
        var boardUnit = Assert.Single(req["board"]!.AsArray())!.AsObject();
        Assert.Null(boardUnit["dir"]);
        Assert.Null(boardUnit["elite"]);
        foreach (var k in new[] { "boss", "strategy", "hp", "upgradeCost", "refreshCost", "frozen", "bans", "deployCap", "unitDir", "unitElite" })
            Assert.Contains(k, unknownBuilt.MissingInputs);

        // Known boss (normal + R15 hidden core) and explicit FreeRefreshCount.
        var knownState = unknownState with
        {
            BossId = MatchFact<string?>.Of("enemy_9013_acstmk"),
            StrategyId = MatchFact<string?>.Of("band_weakness"),
            Hp = MatchFact<int?>.Of(24),
            UpgradeCost = MatchFact<int?>.Of(7),
            RefreshCost = MatchFact<int?>.Of(0),
            Frozen = MatchFact<bool?>.Of(true)
        };
        var normalBuilt = AlphaArkShopPolicy.BuildRankRequest(
            knownState, new(30, null, null, DeployCap: 6, Sells: 1, FreeRefreshCount: 3), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.Equal("boss_1", normalBuilt.Request!["boss"]!.GetValue<string>());
        Assert.Equal(3, normalBuilt.Request["free"]!.GetValue<int>());
        Assert.Equal(1, normalBuilt.Request["sells"]!.GetValue<int>());
        Assert.Equal(6, normalBuilt.Request["cap"]!.GetValue<int>());
        Assert.Equal("band_weakness", normalBuilt.Request["band"]!.GetValue<string>());

        var r15Built = AlphaArkShopPolicy.BuildRankRequest(
            knownState with { Round = MatchFact<int?>.Of(15) }, new(30, null, null, DeployCap: 6), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.Equal("boss_8", r15Built.Request!["boss"]!.GetValue<string>());
    }

    [LiveAlphaArkFact("alphaark_alldiy")]
    public void LiveAlphaArkAlldiyPredictCards_BountyTacticAndSupply()
    {
        var modelsDir = Environment.GetEnvironmentVariable(AlphaArkRuntime.ModelsDirEnvVar)!;

        var variantDir = Path.Combine(modelsDir, "alphaark_alldiy");
        var meta = AlphaArkModelMetadata.Load(variantDir);
        Assert.Contains("m01", meta.ValidMaps);
        Assert.Equal("boss_1", meta.ResolveBossId("enemy_9013_acstmk", 9));
        Assert.Equal("boss_8", meta.ResolveBossId("enemy_9013_acstmk_2", 15));
        Assert.NotEmpty(meta.BountiesById);
        Assert.NotEmpty(meta.TacticsById);
        Assert.NotEmpty(meta.ItemsById);

        var state = new MatchState
        {
            Hp = MatchFact<int?>.Of(30),
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(3),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(6),
            MapId = MatchFact<string?>.Of("m01"),
            BossId = MatchFact<string?>.Of("enemy_9013_acstmk"),
            Units = MatchFact<MatchUnit[]?>.Of([
                new()
                {
                    Zone = MatchFact<string?>.Of("board"),
                    Col = MatchFact<int?>.Of(0),
                    Row = MatchFact<int?>.Of(0),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("杰克") }),
                    Elite = MatchFact<bool?>.Of(false)
                }
            ])
        };

        var bountyIds = meta.BountiesById.Keys.Take(6).ToArray();
        var tacticIds = meta.TacticsById.Keys.Take(3).ToArray();
        var itemIds = meta.ItemsById.Keys.Take(3).ToArray();

        using var policy = new AlphaArkShopPolicy();
        void CheckAdvice(AdaptAdvice adv, int expectedRanked)
        {
            Assert.Equal("ok", adv.Status);
            Assert.Equal("alphaark_alldiy", adv.Engine);
            var ranked = adv.Cards.Where(c => c.Rank is not null).ToArray();
            Assert.Equal(expectedRanked, ranked.Length);
            Assert.All(adv.Cards, c => { Assert.Null(c.ClearRate); Assert.Null(c.ReachedRound); });
            Assert.InRange(ranked.Sum(c => c.Share ?? 0), 0.99, 1.01);
            Assert.Equal(Enumerable.Range(1, expectedRanked), ranked.Select(c => c.Rank!.Value).Order());
        }

        // 3-card solo bounty
        var bounty3 = policy.PredictCards("alphaark_alldiy", modelsDir, state,
            new("bounty", bountyIds.Take(3).Select(id => new AdaptChoice(id, id, "", meta.BountiesById[id].Tier)).ToArray()), 3);
        CheckAdvice(bounty3, 3);

        // 5-card multi bounty (all readable; null-slot rejection per alphaark_policy.py:396-402 is covered offline)
        var bounty5Cards = bountyIds.Take(5).Select(id => (AdaptChoice?)new AdaptChoice(id, id, "", meta.BountiesById[id].Tier)).ToArray();
        var bounty5 = policy.PredictCards("alphaark_alldiy", modelsDir, state,
            new("bounty", bounty5Cards, IsCoop: true, Availability: [true, true, true, true, true]), 3);
        CheckAdvice(bounty5, 5);

        // 3-card tactic
        var tactic3 = policy.PredictCards("alphaark_alldiy", modelsDir, state,
            new("tactic", tacticIds.Select(id => new AdaptChoice(id, id, "", meta.TacticsById[id].Tier)).ToArray()), 9);
        CheckAdvice(tactic3, 3);

        // 3-card supply/item
        var supply3 = policy.PredictCards("alphaark_alldiy", modelsDir, state,
            new("supply", itemIds.Select(id => new AdaptChoice(id, id, "", meta.ItemsById[id])).ToArray()), 11);
        CheckAdvice(supply3, 3);

        output.WriteLine($"Live PredictCards OK: bounty3 top={bounty3.Cards.First(c => c.Rank == 1).Id} ({bounty3.Cards.First(c => c.Rank == 1).Share:P1}), tactic top={tactic3.Cards.First(c => c.Rank == 1).Id}, supply top={supply3.Cards.First(c => c.Rank == 1).Id}");
    }

    private static MatchState CreatePromoOfferState()
    {
        var promoShop = Enumerable.Range(0, 6).Select(_ => new MatchCard()).ToArray();
        promoShop[1] = OpCard("蓝毒", price: 0);
        promoShop[2] = OpCard("波登可", price: 0);
        promoShop[3] = OpCard("星极", price: 0);
        return new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(4),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(0),
            MapId = MatchFact<string?>.Of("m01"),
            Units = MatchFact<MatchUnit[]?>.Of([]),
            Shop = promoShop
        };
    }

    [Fact]
    public void PromoOffer_BuildsSequentialPayload()
    {
        var catalog = new AlphaArkCatalog(
            Operators: new(StringComparer.Ordinal) { "蓝毒", "波登可", "星极", "杰克" },
            Items: new(StringComparer.Ordinal) { "维式重锤" });
        var state = CreatePromoOfferState();

        var built = AlphaArkShopPolicy.BuildRankRequest(
            state, new(30, null, null, IsPromoOffer: true), catalog, LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);
        Assert.True(built.Request!["promo"]!.GetValue<bool>());
        Assert.Equal(3, built.Request["width"]!.GetValue<int>());
        var encodedShop = built.Request["shop"]!.AsArray();
        Assert.Equal(3, encodedShop.Count);
        Assert.Equal([0, 1, 2], encodedShop.Select(x => x!["idx"]!.GetValue<int>()).ToArray());
        Assert.Equal(1, built.AlphaIdxToPhysicalSlot[0]);
        Assert.Equal(2, built.AlphaIdxToPhysicalSlot[1]);
        Assert.Equal(3, built.AlphaIdxToPhysicalSlot[2]);
    }

    [LiveAlphaArkFact("alphaark_alldiy")]
    public void LivePromoOffer_PredictsOfferNotFreeze()
    {
        var modelsDir = Environment.GetEnvironmentVariable(AlphaArkRuntime.ModelsDirEnvVar)!;
        var state = CreatePromoOfferState();

        using var policy = new AlphaArkShopPolicy();
        var covs = LoadCovenantIdToName();
        foreach (var variant in new[] { "alphaark_alldiy", "alphaark_bloodwolf" })
        {
            if (!Directory.Exists(Path.Combine(modelsDir, variant))) continue;
            var advice = policy.Predict(99, variant, modelsDir, state, new(30, null, null, IsPromoOffer: true), covs);
            Assert.Equal("ready", advice.Status);
            Assert.NotNull(advice.Action);
            Assert.Equal("offer", advice.Action!.Kind);
            Assert.NotNull(advice.Action.ShopSlot);
            Assert.InRange(advice.Action.ShopSlot!.Value, 1, 3);
            Assert.StartsWith("免费选第 ", advice.Action.Label);
            output.WriteLine($"Live promo {variant}: kind={advice.Action.Kind} slot={advice.Action.ShopSlot} label='{advice.Action.Label}' share={advice.Preference?.TopShare:P1}");
        }
    }

    [Fact]
    public async Task AntiFlicker_AbsorbsTwoTransientUnstableFramesAndPublishesOnThird()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            List<ShopAdvice> messages = [];
            api.Changed += (name, value) => { if (name == "shopAdvice") messages.Add((ShopAdvice)value); };
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy" });

            var cards = new[] { "维式重锤", "杰克", "卡达", "烈夏", "慕斯", "霜叶" }.Select((s, i) =>
                new ShopItem { SlotIndex = i, Id = $"{i}:{s}", Name = s, Price = 2, PriceKnown = true }).ToArray();
            var stableEco = new EconomyReading(4, 8, 2, 5, true);
            var glitchEco = new EconomyReading(4, 8, null, 5, true);

            // Seed a published "ready" advice matching the current rest signature.
            var lastField = typeof(HostApi).GetField("_lastShopAdvice",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var keyField = typeof(HostApi).GetField("_shopAdviceKey",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var sigField = typeof(HostApi).GetField("_lastReadyShopSignature",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var roundField = typeof(HostApi).GetField("_lastReadyRound",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            string expectedSig = $"4|{string.Join(",", cards.Select(c => $"{c.SlotIndex}:{c.Name}:{c.Price}"))}";

            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, stableEco, true, true, cards);
            lastField.SetValue(api, new ShopAdvice(1, "alphaark_alldiy", "ready", [],
                new("buy", 2, "char_test", "买第 3 格 卡达"), new(0.8, 1.0, 4)));
            keyField.SetValue(api, "ready-key");
            sigField.SetValue(api, expectedSig);
            roundField.SetValue(api, 4);
            messages.Clear();

            // Frames 1 & 2 with transient Level=null glitch must be absorbed (0 status messages emitted).
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, glitchEco, true, true, cards);
            await api.UpdateShopAdviceAsync();
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, glitchEco, true, true, cards);
            await api.UpdateShopAdviceAsync();
            Assert.Empty(messages);

            // Frame 3 still unstable -> publishes honest ["economy"] status.
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, glitchEco, true, true, cards);
            await api.UpdateShopAdviceAsync();
            var status = Assert.Single(messages);
            Assert.Equal("unavailable", status.Status);
            Assert.Equal(["economy"], status.MissingInputs);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public void FoldPlacementPlan_MultiStepSwapAndField_PreservesOriginalCellsAndSkipsUnknownBench()
    {
        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(4),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(0),
            MapId = MatchFact<string?>.Of("m01"),
            Units = MatchFact<MatchUnit[]?>.Of([
                new()
                {
                    Zone = MatchFact<string?>.Of("board"),
                    Col = MatchFact<int?>.Of(2),
                    Row = MatchFact<int?>.Of(1),
                    Dir = MatchFact<string?>.Of("left"),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("杰克") }),
                    Elite = MatchFact<bool?>.Of(false)
                },
                // Unknown unit occupying bench slot 0 (1-based col 1) -> must be skipped by bench rollout!
                new()
                {
                    Zone = MatchFact<string?>.Of("bench"),
                    Col = MatchFact<int?>.Of(1),
                    Row = MatchFact<int?>.Of(0),
                    Operator = MatchFact<MatchEntity?>.Unknown
                },
                new()
                {
                    Zone = MatchFact<string?>.Of("bench"),
                    Col = MatchFact<int?>.Of(2), // slot 1, uid 101
                    Row = MatchFact<int?>.Of(0),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("烈夏") }),
                    Elite = MatchFact<bool?>.Of(false)
                },
                new()
                {
                    Zone = MatchFact<string?>.Of("bench"),
                    Col = MatchFact<int?>.Of(4), // slot 3, uid 103
                    Row = MatchFact<int?>.Of(0),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("慕斯") }),
                    Elite = MatchFact<bool?>.Of(false)
                }
            ]),
            Shop = Enumerable.Range(0, 6).Select(_ => new MatchCard()).ToArray()
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(
            state, new(30, null, null, DeployCap: 2, FreeRefreshCount: 0), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);

        int boardUid = 200 + 1 * 7 + 2; // 209 (杰克)
        var calls = new List<JsonObject>();
        int rankStep = 0;

        JsonElement FakeEngine(JsonObject req)
        {
            calls.Add(req.DeepClone().AsObject());
            string op = req["op"]!.GetValue<string>();
            if (op == "rank")
            {
                rankStep++;
                if (rankStep == 1)
                {
                    // After benching 209, verify unknown slot 0 was skipped and 209 went to slot 2 (first free).
                    var benchedPiece = req["bench"]!.AsArray().First(x => x!["uid"]!.GetValue<int>() == boardUid)!;
                    Assert.Equal(2, benchedPiece["slot"]!.GetValue<int>());
                    Assert.Contains(boardUid, req["benched"]!.AsArray().Select(x => x!.GetValue<int>()));
                    return JsonDocument.Parse("""{"ranked":[{"kind":"field","uid":101,"logit":2.0}]}""").RootElement.Clone();
                }
                if (rankStep == 2)
                {
                    // First free cell must match Act::Field scan order: row=3, col=0.
                    var fielded101 = req["board"]!.AsArray().First(x => x!["uid"]!.GetValue<int>() == 101)!;
                    Assert.Equal([0, 3], fielded101["cell"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray());
                    Assert.Equal("right", fielded101["dir"]!.GetValue<string>());
                    Assert.Contains(101, req["fielded"]!.AsArray().Select(x => x!.GetValue<int>()));
                    return JsonDocument.Parse("""{"ranked":[{"kind":"field","uid":103,"logit":1.8}]}""").RootElement.Clone();
                }
                // After fielding 103 (row=3, col=1), rollout stops on "end".
                var fielded103 = req["board"]!.AsArray().First(x => x!["uid"]!.GetValue<int>() == 103)!;
                Assert.Equal([1, 3], fielded103["cell"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray());
                return JsonDocument.Parse("""{"ranked":[{"kind":"end","logit":1.5}]}""").RootElement.Clone();
            }

            Assert.Equal("layout", op);
            Assert.Null(req["field_uid"]);
            Assert.Equal(2, req["board"]!.AsArray().Count);
            return JsonDocument.Parse("""{"plan":[{"uid":101,"cell":[4,2],"dir":"down"},{"uid":103,"cell":[5,1],"dir":"left"}]}""").RootElement.Clone();
        }

        using var initialDoc = JsonDocument.Parse($$"""{"kind":"bench","uid":{{boardUid}},"logit":2.5}""");
        var folded = AlphaArkShopPolicy.FoldPlacementPlan(initialDoc.RootElement, built, FakeEngine);

        Assert.Equal(3, folded.FoldedSteps);
        Assert.Equal("end", folded.StopKind);
        Assert.Equal("最终布阵：下场 杰克 · 上场 烈夏、慕斯", folded.Label);
        Assert.NotNull(folded.Moves);
        Assert.Equal(3, folded.Moves!.Length);
        // Initial action unit (杰克) must come first.
        Assert.Equal(new PlacementMove("杰克", new("board", 2, 1), new("bench", 3, 0), null), folded.Moves[0]);
        Assert.Contains(folded.Moves, m => m == new PlacementMove("烈夏", new("bench", 2, 0), new("board", 4, 2), "down"));
        Assert.Contains(folded.Moves, m => m == new PlacementMove("慕斯", new("bench", 4, 0), new("board", 5, 1), "left"));
        Assert.Equal(4, calls.Count); // 3 rollout ranks + 1 final layout
    }

    [Fact]
    public void FoldPlacementPlan_StopsImmediatelyOnNonPlacementAction_NeverAppliesBuyOrSell()
    {
        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(3),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(6),
            MapId = MatchFact<string?>.Of("m01"),
            Units = MatchFact<MatchUnit[]?>.Of([
                new()
                {
                    Zone = MatchFact<string?>.Of("bench"),
                    Col = MatchFact<int?>.Of(3), // slot 2, uid 102
                    Row = MatchFact<int?>.Of(0),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("烈夏") }),
                    Elite = MatchFact<bool?>.Of(false)
                }
            ]),
            Shop = [new() { Bought = MatchFact<bool?>.Of(true) }, ItemCard("维式重锤"), OpCard("卡达"), OpCard("慕斯"), OpCard("霜叶"), OpCard("杰克")]
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(
            state, new(30, null, null, DeployCap: 3, FreeRefreshCount: 0), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);

        int rankCalls = 0;
        int layoutCalls = 0;
        JsonElement FakeEngine(JsonObject req)
        {
            if (req["op"]!.GetValue<string>() == "rank")
            {
                rankCalls++;
                // Money & shop must remain untouched.
                Assert.Equal(6, req["money"]!.GetValue<int>());
                return JsonDocument.Parse("""{"ranked":[{"kind":"buy","idx":0,"logit":3.0},{"kind":"field","uid":102,"logit":1.0}]}""").RootElement.Clone();
            }
            layoutCalls++;
            return JsonDocument.Parse("""{"plan":[{"uid":102,"cell":[1,2],"dir":"right"}]}""").RootElement.Clone();
        }

        using var initialDoc = JsonDocument.Parse("""{"kind":"field","uid":102,"logit":2.2}""");
        var folded = AlphaArkShopPolicy.FoldPlacementPlan(initialDoc.RootElement, built, FakeEngine);

        Assert.Equal(1, folded.FoldedSteps);
        Assert.Equal("buy", folded.StopKind);
        Assert.Equal(1, rankCalls);
        Assert.Equal(1, layoutCalls);
        Assert.Equal("上场 烈夏（朝右 · 2列3行）", folded.Label);
        var move = Assert.Single(folded.Moves!);
        Assert.Equal(new PlacementMove("烈夏", new("bench", 3, 0), new("board", 1, 2), "right"), move);
    }

    [LiveAlphaArkFact("alphaark_alldiy")]
    public void LiveCollapsedPlacement_ZeroGoldRollsOutAndPositiveGoldReturnsLayoutOnly()
    {
        var modelsDir = Environment.GetEnvironmentVariable(AlphaArkRuntime.ModelsDirEnvVar)!;

        var variants = new[] { "alphaark_alldiy", "alphaark_bloodwolf" }
            .Where(v => Directory.Exists(Path.Combine(modelsDir, v)))
            .ToArray();
        Assert.NotEmpty(variants);

        var zeroGoldState = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(3),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(0),
            MapId = MatchFact<string?>.Of("m01"),
            Hp = MatchFact<int?>.Of(30),
            UpgradeCost = MatchFact<int?>.Of(7),
            RefreshCost = MatchFact<int?>.Of(1),
            Frozen = MatchFact<bool?>.Of(false),
            Units = MatchFact<MatchUnit[]?>.Of([
                new()
                {
                    Zone = MatchFact<string?>.Of("bench"),
                    Col = MatchFact<int?>.Of(1),
                    Row = MatchFact<int?>.Of(0),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("杰克") }),
                    Elite = MatchFact<bool?>.Of(false)
                },
                new()
                {
                    Zone = MatchFact<string?>.Of("bench"),
                    Col = MatchFact<int?>.Of(2),
                    Row = MatchFact<int?>.Of(0),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("卡达") }),
                    Elite = MatchFact<bool?>.Of(false)
                }
            ]),
            Shop = Enumerable.Range(0, 6).Select(_ => new MatchCard()).ToArray()
        };

        var positiveGoldState = zeroGoldState with
        {
            Money = MatchFact<int?>.Of(5),
            Units = MatchFact<MatchUnit[]?>.Of([
                new()
                {
                    Zone = MatchFact<string?>.Of("board"),
                    Col = MatchFact<int?>.Of(0),
                    Row = MatchFact<int?>.Of(0),
                    Dir = MatchFact<string?>.Of("right"),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("杰克") }),
                    Elite = MatchFact<bool?>.Of(false)
                }
            ])
        };

        var covs = LoadCovenantIdToName();
        using var policy = new AlphaArkShopPolicy();
        foreach (var variant in variants)
        {
            var zeroAdvice = policy.PredictCollapsedPlacement(
                101, variant, modelsDir, zeroGoldState, new(30, null, null, DeployCap: 3, FreeRefreshCount: 0), covs);
            Assert.Equal("ready", zeroAdvice.Status);
            Assert.NotNull(zeroAdvice.Action);
            Assert.NotNull(zeroAdvice.Moves);
            Assert.NotEmpty(zeroAdvice.Moves!);
            Assert.All(zeroAdvice.Moves!, m => Assert.Equal("bench", m.From.Zone));
            Assert.All(zeroAdvice.Moves!, m => Assert.Equal("board", m.To.Zone));
            output.WriteLine($"Live collapsed zero-gold {variant}: kind={zeroAdvice.Action!.Kind} label='{zeroAdvice.Action.Label}' moves={zeroAdvice.Moves!.Length}");

            var posAdvice = policy.PredictCollapsedPlacement(
                102, variant, modelsDir, positiveGoldState, new(30, null, null, DeployCap: 3, FreeRefreshCount: 0), covs);
            Assert.Equal("unavailable", posAdvice.Status);
            Assert.Contains("shopClosed", posAdvice.MissingInputs);
            Assert.Null(posAdvice.Action);
            Assert.NotNull(posAdvice.Moves);
            var posMove = Assert.Single(posAdvice.Moves!);
            Assert.Equal("杰克", posMove.Operator);
            Assert.Equal("board", posMove.To.Zone);
            output.WriteLine($"Live collapsed positive-gold {variant}: status={posAdvice.Status} missing=[{string.Join(",", posAdvice.MissingInputs)}] layoutTo=({posMove.To.Col},{posMove.To.Row}) dir={posMove.Facing}");
        }
    }

    [Fact]
    public void CanonicalLayoutCache_LocksFormationAcrossUnitMoveAndActionChange_InvalidatesOnTeamChange()
    {
        var cache = new AlphaArkLayoutCache();
        int layoutCalls = 0;

        MatchState MakeState(params MatchUnit[] units) => new()
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(5),
            Level = MatchFact<int?>.Of(3),
            Money = MatchFact<int?>.Of(0),
            MapId = MatchFact<string?>.Of("m01"),
            Units = MatchFact<MatchUnit[]?>.Of(units),
            Shop = Enumerable.Range(0, 6).Select(_ => new MatchCard()).ToArray()
        };

        MatchUnit BoardUnit(string name, int col, int row, string dir = "right") => new()
        {
            Zone = MatchFact<string?>.Of("board"),
            Col = MatchFact<int?>.Of(col),
            Row = MatchFact<int?>.Of(row),
            Dir = MatchFact<string?>.Of(dir),
            Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of(name) }),
            Elite = MatchFact<bool?>.Of(false)
        };

        JsonElement FakeEngine(JsonObject req)
        {
            layoutCalls++;
            Assert.Equal("layout", req["op"]!.GetValue<string>());
            // Verify seed is stabilized per round (1009 * 5 = 5045), independent of context.Actions.
            Assert.Equal(1009 * 5, req["seed"]!.GetValue<int>());
            var board = req["board"]!.AsArray().OfType<JsonObject>().ToArray();
            var plan = new JsonArray();
            if (layoutCalls == 1)
            {
                // First call returns target formation: 杰克@(0,1) down, 卡达@(2,2) right, 烈夏@(5,0) left.
                foreach (var u in board)
                {
                    int uid = u["uid"]!.GetValue<int>();
                    string n = u["name"]!.GetValue<string>();
                    var (c, r, d) = n switch { "杰克" => (0, 1, "down"), "卡达" => (2, 2, "right"), _ => (5, 0, "left") };
                    plan.Add(new JsonObject { ["uid"] = uid, ["cell"] = new JsonArray(c, r), ["dir"] = d });
                }
            }
            else
            {
                // Simulate stochastic re-roll returning completely different coordinates on cache miss.
                foreach (var u in board)
                {
                    int uid = u["uid"]!.GetValue<int>();
                    plan.Add(new JsonObject { ["uid"] = uid, ["cell"] = new JsonArray(uid % 7, 3), ["dir"] = "up" });
                }
            }
            return JsonDocument.Parse(new JsonObject { ["plan"] = plan }.ToJsonString()).RootElement.Clone();
        }

        // 1. Initial call computes formation T.
        var state1 = MakeState(BoardUnit("杰克", 4, 1), BoardUnit("卡达", 4, 2), BoardUnit("烈夏", 1, 3));
        var built1 = AlphaArkShopPolicy.BuildRankRequest(
            state1, new(30, null, null, Actions: 1, DeployCap: 4), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        var moves1 = AlphaArkShopPolicy.ResolveLayoutMoves(built1.Request!, built1, FakeEngine, "alphaark_bloodwolf", null, cache);
        Assert.Equal(1, layoutCalls);
        Assert.NotNull(moves1);
        Assert.Contains(moves1!, m => m.Operator == "杰克" && m.To == new FieldCell("board", 0, 1) && m.Facing == "down");

        // 2. Move 杰克 to its exact target tile (0,1) and bump Actions=9 -> MUST hit cache (layoutCalls stays 1!) and pin 杰克 (From == To)!
        var state2 = MakeState(BoardUnit("烈夏", 1, 3), BoardUnit("杰克", 0, 1, "down"), BoardUnit("卡达", 4, 2));
        var built2 = AlphaArkShopPolicy.BuildRankRequest(
            state2, new(30, null, null, Actions: 9, DeployCap: 4), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        var moves2 = AlphaArkShopPolicy.ResolveLayoutMoves(built2.Request!, built2, FakeEngine, "alphaark_bloodwolf", null, cache);
        Assert.Equal(1, layoutCalls);
        Assert.NotNull(moves2);
        var jackMove = Assert.Single(moves2!, m => m.Operator == "杰克");
        Assert.Equal(new FieldCell("board", 0, 1), jackMove.From);
        Assert.Equal(new FieldCell("board", 0, 1), jackMove.To);
        Assert.Equal("down", jackMove.Facing);
        Assert.Contains(moves2!, m => m.Operator == "卡达" && m.To == new FieldCell("board", 2, 2) && m.Facing == "right");
        Assert.Contains(moves2!, m => m.Operator == "烈夏" && m.To == new FieldCell("board", 5, 0) && m.Facing == "left");

        // 3. Add a new unit 慕斯 -> team composition changed -> MUST miss cache and call layout again!
        var state3 = MakeState(BoardUnit("杰克", 0, 1), BoardUnit("卡达", 2, 2), BoardUnit("烈夏", 5, 0), BoardUnit("慕斯", 3, 1));
        var built3 = AlphaArkShopPolicy.BuildRankRequest(
            state3, new(30, null, null, Actions: 10, DeployCap: 5), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        var moves3 = AlphaArkShopPolicy.ResolveLayoutMoves(built3.Request!, built3, FakeEngine, "alphaark_bloodwolf", null, cache);
        Assert.Equal(2, layoutCalls);
        Assert.Equal(4, moves3!.Length);
    }

    [LiveAlphaArkFact("alphaark_bloodwolf")]
    public void LiveCanonicalLayoutCache_MovingUnitPreservesExactTargetFormation()
    {
        var modelsDir = Environment.GetEnvironmentVariable(AlphaArkRuntime.ModelsDirEnvVar)!;

        MatchState MakeState(int jackCol, int jackRow, int actions) => new()
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(5),
            Level = MatchFact<int?>.Of(3),
            Money = MatchFact<int?>.Of(5),
            MapId = MatchFact<string?>.Of("m01"),
            Units = MatchFact<MatchUnit[]?>.Of([
                new()
                {
                    Zone = MatchFact<string?>.Of("board"),
                    Col = MatchFact<int?>.Of(jackCol),
                    Row = MatchFact<int?>.Of(jackRow),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("杰克") }),
                    Elite = MatchFact<bool?>.Of(false)
                },
                new()
                {
                    Zone = MatchFact<string?>.Of("board"),
                    Col = MatchFact<int?>.Of(4),
                    Row = MatchFact<int?>.Of(2),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("卡达") }),
                    Elite = MatchFact<bool?>.Of(false)
                },
                new()
                {
                    Zone = MatchFact<string?>.Of("board"),
                    Col = MatchFact<int?>.Of(1),
                    Row = MatchFact<int?>.Of(3),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("烈夏") }),
                    Elite = MatchFact<bool?>.Of(false)
                }
            ]),
            Shop = Enumerable.Range(0, 6).Select(_ => new MatchCard()).ToArray()
        };

        using var policy = new AlphaArkShopPolicy();
        var covs = LoadCovenantIdToName();
        var first = policy.PredictCollapsedPlacement(
            1, "alphaark_bloodwolf", modelsDir, MakeState(4, 1, 1), new(30, null, null, Actions: 1, DeployCap: 4), covs);
        Assert.NotNull(first.Moves);
        var jackTarget = Assert.Single(first.Moves!, m => m.Operator == "杰克");

        var second = policy.PredictCollapsedPlacement(
            2, "alphaark_bloodwolf", modelsDir, MakeState(jackTarget.To.Col, jackTarget.To.Row, 7),
            new(30, null, null, Actions: 7, DeployCap: 4), covs);
        Assert.NotNull(second.Moves);
        Assert.Equal(first.Moves!.Length, second.Moves!.Length);
        foreach (var orig in first.Moves!)
        {
            var after = Assert.Single(second.Moves!, m => m.Operator == orig.Operator);
            Assert.Equal(orig.To, after.To);
            Assert.Equal(orig.Facing, after.Facing);
        }
        var jackAfter = Assert.Single(second.Moves!, m => m.Operator == "杰克");
        Assert.Equal(jackAfter.To, jackAfter.From);
        output.WriteLine($"Live canonical layout lock OK: 杰克 pinned at ({jackAfter.To.Col},{jackAfter.To.Row}) {jackAfter.Facing}, all {second.Moves.Length} slots identical.");
    }

    [Fact]
    public async Task AlphaArkDragDetailPanel_FreezesAdviceAndPlacementUntilBattleClears()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy" });

            var tracker = (FieldTracker)typeof(HostApi).GetField("_fieldTracker",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(api)!;
            tracker.ConfigureIdentity([new() { Name = "烈夏", Tier = 1 }], (_, _, _) => new([new("烈夏", .9)], .9));
            api.SetFieldOperator(new("bench", 3, 0), "烈夏");

            var lastField = typeof(HostApi).GetField("_lastShopAdvice",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var keyField = typeof(HostApi).GetField("_shopAdviceKey",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var revField = typeof(HostApi).GetField("_shopRevision",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var fieldGate = typeof(HostApi).GetField("_fieldGate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(api)!;
            var versionField = typeof(HostApi).GetField("_shopStateVersion",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            var cards = new[] { "维式重锤", "杰克", "卡达", "烈夏", "慕斯", "霜叶" }.Select((s, i) =>
                new ShopItem { SlotIndex = i, Id = $"{i}:{s}", Name = s, Price = 2, PriceKnown = true }).ToArray();
            var restEco = new EconomyReading(4, 8, 2, 5, true);
            await api.ObserveFieldAsync([], DateTimeOffset.UtcNow, restEco, mainScreen: true, shopVisible: true, cards, adviceSurface: true);

            var seeded = new ShopAdvice(10, "alphaark_alldiy", "ready", [],
                new("field", null, "烈夏", "上场 烈夏"), new(0.9, 1.5, 3));
            lock (fieldGate)
            {
                revField.SetValue(api, 10L);
                lastField.SetValue(api, seeded);
                keyField.SetValue(api, "drag-freeze-key");
            }
            api.PublishAlphaArkPlacement([new PlacementMove("烈夏", new("bench", 3, 0), new("board", 1, 2), "right")], "上场 烈夏", adviceRevision: 10L);

            long versionBeforeDrag = (long)versionField.GetValue(api)!;

            // User clicks/drags operator -> mainScreen becomes false while economy.IsRest is still true!
            await api.ObserveFieldAsync([], DateTimeOffset.UtcNow, restEco, mainScreen: false, shopVisible: false, [], adviceSurface: true);
            Assert.Equal(seeded, lastField.GetValue(api));
            Assert.NotNull(api.Placement);
            Assert.Equal("alphaark", api.Placement!.Goal);
            Assert.Equal(versionBeforeDrag, (long)versionField.GetValue(api)!);

            // Battle starts -> economy.IsRest == false -> MUST clear cleanly!
            var battleEco = new EconomyReading(4, 8, 2, 5, false);
            await api.ObserveFieldAsync([], DateTimeOffset.UtcNow, battleEco, mainScreen: false, shopVisible: false, [], adviceSurface: true);
            Assert.Null(lastField.GetValue(api));
            Assert.Null(api.Placement);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public async Task CollapsedShop_RetainsSameRoundEconomyLevelAndUpgradeCost()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy" });

            // Confirm Round 4 with Level=1, Money=0, UpgradeCost=5.
            var fullEco = new EconomyReading(4, 0, 1, 5, true);
            api.ObserveEconomy(fullEco);
            api.ObserveEconomy(fullEco);
            Assert.Equal(1, api.Match.Economy?.Level);

            // Collapsed shop on Round 4 reads Money=0 but Level=null, UpgradeCost=null.
            var collapsedEco = new EconomyReading(4, 0, null, null, true);
            api.ObserveEconomy(collapsedEco);
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, collapsedEco, main: true, visible: false, []);

            var state = api.GetMatchState();
            Assert.Equal(4, state.Round.Value);
            Assert.Equal(0, state.Money.Value);
            Assert.Equal(1, state.Level.Value);
            Assert.Equal(5, state.UpgradeCost.Value);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public async Task CollapsedShop_UpdateShopAdviceRoutesToCollapsedWithoutEconomyFlash()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            List<ShopAdvice> messages = [];
            api.Changed += (name, value) => { if (name == "shopAdvice") messages.Add((ShopAdvice)value); };
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy" });

            var collapsedEco = new EconomyReading(4, 0, null, null, true);
            await api.ObserveFieldAsync([], DateTimeOffset.UtcNow, collapsedEco, mainScreen: true, shopVisible: false, [], adviceSurface: true);
            messages.Clear();

            // Calling UpdateShopAdviceAsync while shop is collapsed (Level == null) must delegate to collapsed flow, never flash "economy".
            await api.UpdateShopAdviceAsync();
            Assert.DoesNotContain(messages, m => m.MissingInputs.Contains("economy"));
            Assert.DoesNotContain(messages, m => m.MissingInputs.Contains("shopWaiting"));
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public async Task PublishAlphaArkPlacement_DeduplicatesIdenticalMovesAndSummary()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            var tracker = (FieldTracker)typeof(HostApi).GetField("_fieldTracker",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(api)!;
            tracker.ConfigureIdentity([new() { Name = "烈夏", Tier = 1 }], (_, _, _) => new([new("烈夏", .9)], .9));
            api.SetFieldOperator(new("bench", 3, 0), "烈夏");

            int placementEvents = 0;
            int overlayEvents = 0;
            api.Changed += (name, _) => { if (name == "placement") placementEvents++; };
            api.PlacementOverlayChanged += _ => overlayEvents++;

            PlacementMove[] moves1 = [new("烈夏", new("bench", 3, 0), new("board", 1, 2), "right")];
            api.PublishAlphaArkPlacement(moves1, "上场 烈夏（朝右 · 2列3行）");
            Assert.Equal(1, placementEvents);
            Assert.Equal(1, overlayEvents);

            // Identical moves and label -> MUST NOT re-emit!
            PlacementMove[] movesSame = [new("烈夏", new("bench", 3, 0), new("board", 1, 2), "right")];
            api.PublishAlphaArkPlacement(movesSame, "上场 烈夏（朝右 · 2列3行）");
            Assert.Equal(1, placementEvents);
            Assert.Equal(1, overlayEvents);

            // Different label -> MUST emit!
            api.PublishAlphaArkPlacement(movesSame, "当前场上推荐站位");
            Assert.Equal(2, placementEvents);
            Assert.Equal(2, overlayEvents);

            // Different move -> MUST emit!
            PlacementMove[] movesChanged = [new("烈夏", new("bench", 3, 0), new("board", 2, 2), "down")];
            api.PublishAlphaArkPlacement(movesChanged, "当前场上推荐站位");
            Assert.Equal(3, placementEvents);
            Assert.Equal(3, overlayEvents);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public async Task CollapsedShop_WithEconomyLevelAndMoney_DoesNotTreatAsStableEmptyShop()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            List<ShopAdvice> messages = [];
            api.Changed += (name, value) => { if (name == "shopAdvice") messages.Add((ShopAdvice)value); };
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy" });

            var stableField = typeof(HostApi).GetField("_alphaArkShopStable",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var openField = typeof(HostApi).GetField("_alphaArkShopCurrentlyOpen",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            var positiveGoldCollapsedEco = new EconomyReading(4, 8, 2, 5, true);
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, positiveGoldCollapsedEco, main: true, visible: false, []);
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, positiveGoldCollapsedEco, main: true, visible: false, []);

            Assert.False((bool)stableField.GetValue(api)!);
            Assert.False((bool)openField.GetValue(api)!);

            await api.UpdateShopAdviceAsync();
            Assert.DoesNotContain(messages, m => m.MissingInputs.Contains("shopWaiting"));
            Assert.DoesNotContain(messages, m => m.MissingInputs.Contains("economy"));
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Theory]
    [InlineData("alphaark_bloodwolf", "band_kjerag", true, true)]
    [InlineData("alphaark_bloodwolf", "band_kjerag", false, true)]
    [InlineData("alphaark_bloodwolf", "band_bonus", false, false)]
    [InlineData("alphaark_alldiy", "band_kjerag", true, false)]
    [InlineData("alphaark", "band_kjerag", false, false)]
    public void BuildRankRequest_OnlyOverridesBloodwolfKjeragOperatorPrices(string variant, string band, bool promo, bool sendPrice)
    {
        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(4),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(5),
            MapId = MatchFact<string?>.Of("m01"),
            Units = MatchFact<MatchUnit[]?>.Of([]),
            Shop =
            [
                new() { Bought = MatchFact<bool?>.Of(true) },
                ItemCard("维式重锤", price: 2),
                OpCard("卡达", price: 0),
                OpCard("烈夏", price: 2),
                OpCard("慕斯", price: 2),
                OpCard("霜叶", price: 2)
            ]
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(
            state with { StrategyId = MatchFact<string?>.Of(band) }, new(30, null, null, IsPromoOffer: promo),
            SampleCatalog(), LoadCovenantIdToName(), SampleMetadata(), variant);
        Assert.NotNull(built.Request);
        var freeCard = built.Request!["shop"]!.AsArray()
            .OfType<JsonObject>()
            .Single(c => c["name"]?.GetValue<string>() == "卡达");
        Assert.Equal(sendPrice, freeCard.ContainsKey("price"));
        if (sendPrice)
            Assert.Equal(0, freeCard["price"]!.GetValue<int>());
        int index = freeCard["idx"]!.GetValue<int>();
        Assert.Equal(2, built.AlphaIdxToPhysicalSlot[index]);
        Assert.Equal(0, built.ObservedPrices[index]);
        var equipment = built.Request["shop"]!.AsArray().OfType<JsonObject>()
            .Single(card => card["kind"]!.GetValue<string>() == "equipment");
        Assert.False(equipment.ContainsKey("price"));
        if (promo)
        {
            var offer = JsonSerializer.SerializeToElement(new { kind = "offer", idx = index });
            Assert.Equal(0, AlphaArkShopPolicy.ResolveAuthoritativeCardPrice(offer, built));
            return;
        }
        var matching = JsonSerializer.SerializeToElement(new { kind = "buy", idx = index, price = 0 });
        var mismatch = JsonSerializer.SerializeToElement(new { kind = "buy", idx = index, price = 1 });
        var missing = JsonSerializer.SerializeToElement(new { kind = "buy", idx = index });
        Assert.Equal(0, AlphaArkShopPolicy.ResolveAuthoritativeCardPrice(matching, built));
        Assert.Null(AlphaArkShopPolicy.ResolveAuthoritativeCardPrice(mismatch, built));
        Assert.Null(AlphaArkShopPolicy.ResolveAuthoritativeCardPrice(missing, built));
        Assert.Null(AlphaArkShopPolicy.BuildStopPlanSteps(mismatch, "buy", built));
    }

    [Fact]
    public async Task PublishAlphaArkPlacement_StaleRevisionDoesNotOverwriteOrClearNewerPlacement()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            var tracker = (FieldTracker)typeof(HostApi).GetField("_fieldTracker",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(api)!;
            tracker.ConfigureIdentity([new() { Name = "烈夏", Tier = 1 }], (_, _, _) => new([new("烈夏", .9)], .9));
            api.SetFieldOperator(new("bench", 3, 0), "烈夏");

            var revField = typeof(HostApi).GetField("_shopRevision",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            revField.SetValue(api, 10L);

            PlacementMove[] currentMoves = [new("烈夏", new("bench", 3, 0), new("board", 1, 2), "right")];
            PlacementMove[] staleMoves = [new("烈夏", new("bench", 3, 0), new("board", 4, 1), "left")];

            api.PublishAlphaArkPlacement(currentMoves, "当前决策", adviceRevision: 10L);
            Assert.Equal(currentMoves, api.Placement!.Moves);

            api.PublishAlphaArkPlacement(staleMoves, "过期决策", adviceRevision: 9L);
            Assert.Equal(currentMoves, api.Placement!.Moves);

            api.ClearAlphaArkPlacement(adviceRevision: 9L);
            Assert.NotNull(api.Placement);
            Assert.Equal(currentMoves, api.Placement!.Moves);

            api.ClearAlphaArkPlacement(adviceRevision: 10L);
            Assert.Null(api.Placement);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public async Task PublishPlacement_DoesNotTamperBasedOnWithNewerFieldTimestamp()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            var tracker = (FieldTracker)typeof(HostApi).GetField("_fieldTracker",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(api)!;
            tracker.ConfigureIdentity([new() { Name = "烈夏", Tier = 1 }], (_, _, _) => new([new("烈夏", .9)], .9));
            api.SetFieldOperator(new("bench", 3, 0), "烈夏");

            const string staleBasedOn = "2020-01-01T00:00:00.0000000+00:00";
            Assert.NotEqual(staleBasedOn, api.Field!.UpdatedAt);

            var genField = typeof(HostApi).GetField("_placementGeneration",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            int currentGen = (int)genField.GetValue(api)!;
            var publishMethod = typeof(HostApi).GetMethod("PublishPlacement",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            var result = new PlacementResult(staleBasedOn, DateTimeOffset.UtcNow.ToString("O"),
                "balanced", [new("烈夏", new("bench", 3, 0), new("board", 1, 2), "right")], 0, [], null, null, []);
            publishMethod.Invoke(api, [result, currentGen, null]);

            Assert.NotNull(api.Placement);
            Assert.Equal(staleBasedOn, api.Placement!.BasedOn);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public void BuildRankRequest_PopulatesBagAndUnknownBag_AndMapsEquipActionLabel()
    {
        var catalog = new AlphaArkCatalog(
            Operators: new(StringComparer.Ordinal) { "镜匠", "霜叶" },
            Items: new(StringComparer.Ordinal) { "随身身份牌", "维式重锤" });

        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(4),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(5),
            MapId = MatchFact<string?>.Of("m05"),
            Units = MatchFact<MatchUnit[]?>.Of(
            [
                new()
                {
                    Zone = MatchFact<string?>.Of("board"),
                    Col = MatchFact<int?>.Of(4),
                    Row = MatchFact<int?>.Of(2),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("镜匠") }),
                    Elite = MatchFact<bool?>.Of(false),
                    Dir = MatchFact<string?>.Of("right")
                }
            ]),
            Bag = MatchFact<MatchBagSlot[]?>.Of(
            [
                new()
                {
                    Slot = MatchFact<int?>.Of(3),
                    Item = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("随身身份牌") }),
                    Elite = MatchFact<bool?>.Of(false),
                    Occluded = MatchFact<bool?>.Of(false)
                },
                new()
                {
                    Slot = MatchFact<int?>.Of(1),
                    Item = MatchFact<MatchEntity?>.Unknown,
                    Occluded = MatchFact<bool?>.Of(true)
                },
                new()
                {
                    Slot = MatchFact<int?>.Of(2),
                    Item = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("不在目录中的道具") }),
                    Occluded = MatchFact<bool?>.Of(false)
                }
            ]),
            Shop = [new() { Bought = MatchFact<bool?>.Of(true) }, ItemCard("维式重锤"), OpCard("霜叶"), OpCard("镜匠"), new() { Bought = MatchFact<bool?>.Of(true) }, new() { Bought = MatchFact<bool?>.Of(true) }]
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null), catalog, LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);

        var bag = built.Request!["bag"]!.AsArray();
        var bagItem = Assert.Single(bag)!.AsObject();
        Assert.Equal(303, bagItem["uid"]!.GetValue<int>());
        Assert.Equal("随身身份牌", bagItem["name"]!.GetValue<string>());
        Assert.Equal(3, bagItem["slot"]!.GetValue<int>());
        Assert.False(bagItem["elite"]!.GetValue<bool>());

        var unknownBag = built.Request["unknown_bag"]!.AsArray().Select(n => n!.GetValue<int>()).OrderBy(x => x).ToArray();
        Assert.Equal([1, 2], unknownBag);

        // target uid for board(4,2) = 200 + 2 * 7 + 4 = 218
        using var equipDoc = JsonDocument.Parse("""{"kind":"equip","item":303,"target":218}""");
        var (action, _) = AlphaArkShopPolicy.MapAction(equipDoc.RootElement, built, null, null!, enrichLayout: false);
        Assert.Equal("equip", action.Kind);
        Assert.Equal("镜匠", action.TargetId);
        Assert.Equal("装备 随身身份牌 → 镜匠", action.Label);
    }

    [LiveAlphaArkFact("alphaark_bloodwolf")]
    public void LiveAlphaArkBloodwolf_AcceptsBagAndUnknownBag()
    {
        var modelsDir = Environment.GetEnvironmentVariable(AlphaArkRuntime.ModelsDirEnvVar)!;
        var status = AlphaArkRuntime.CheckStatus("alphaark_bloodwolf", modelsDir);
        Assert.True(status.Available, status.Reason);

        using var proc = new AlphaArkProcess(AlphaArkRuntime.GetDescriptor("alphaark_bloodwolf")!, status.Directory!);
        var catalog = proc.EnsureCatalog();
        var metadata = AlphaArkModelMetadata.Load(status.Directory!);

        string op = catalog.Operators.First();
        string item = catalog.Items.Contains("随身身份牌") ? "随身身份牌" : catalog.Items.First();

        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(4),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(4),
            MapId = MatchFact<string?>.Of("m05"),
            Hp = MatchFact<int?>.Of(30),
            UpgradeCost = MatchFact<int?>.Of(6),
            RefreshCost = MatchFact<int?>.Of(2),
            Frozen = MatchFact<bool?>.Of(false),
            Units = MatchFact<MatchUnit[]?>.Of(
            [
                new()
                {
                    Zone = MatchFact<string?>.Of("board"),
                    Col = MatchFact<int?>.Of(3),
                    Row = MatchFact<int?>.Of(1),
                    Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of(op) }),
                    Elite = MatchFact<bool?>.Of(false),
                    Dir = MatchFact<string?>.Of("right")
                }
            ]),
            Bag = MatchFact<MatchBagSlot[]?>.Of(
            [
                new()
                {
                    Slot = MatchFact<int?>.Of(3),
                    Item = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of(item) }),
                    Occluded = MatchFact<bool?>.Of(false)
                },
                new()
                {
                    Slot = MatchFact<int?>.Of(0),
                    Item = MatchFact<MatchEntity?>.Unknown,
                    Occluded = MatchFact<bool?>.Of(true)
                }
            ]),
            Shop = Enumerable.Range(0, 6).Select(_ => new MatchCard { Bought = MatchFact<bool?>.Of(true) }).ToArray()
        };

        var built = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null, DeployCap: 4), catalog, LoadCovenantIdToName(), metadata);
        Assert.NotNull(built.Request);
        Assert.Single(built.Request!["bag"]!.AsArray());
        Assert.Single(built.Request["unknown_bag"]!.AsArray());

        var result = proc.Call(built.Request);
        Assert.True(result.TryGetProperty("ranked", out var ranked) && ranked.ValueKind == JsonValueKind.Array && ranked.GetArrayLength() > 0);
        output.WriteLine($"alphaark_bloodwolf ranked count={ranked.GetArrayLength()} top={ranked[0]}");
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static FieldUnit KnownFieldUnit(string zone, int col, int row, string name, bool? elite = false) =>
        new(zone, col, row, 1, name, "auto") { Status = "sure", Elite = elite };

    private static MatchUnit BoardMatchUnit(int col, int row, string name, bool? elite = false, string dir = "right") => new()
    {
        Zone = MatchFact<string?>.Of("board"),
        Col = MatchFact<int?>.Of(col),
        Row = MatchFact<int?>.Of(row),
        Dir = MatchFact<string?>.Of(dir),
        Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of(name) }),
        Elite = elite is bool e ? MatchFact<bool?>.Of(e) : MatchFact<bool?>.Unknown,
        Equipment = MatchFact<MatchEquipment[]?>.Of([])
    };

    private static MatchUnit BenchMatchUnit(int col, string name, bool? elite = false) => new()
    {
        Zone = MatchFact<string?>.Of("bench"),
        Col = MatchFact<int?>.Of(col),
        Row = MatchFact<int?>.Of(0),
        Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of(name) }),
        Elite = elite is bool e ? MatchFact<bool?>.Of(e) : MatchFact<bool?>.Unknown,
        Equipment = MatchFact<MatchEquipment[]?>.Of([])
    };

    private static MatchState SimpleOpenShopState(MatchUnit[] units, MatchCard[]? shop = null, int round = 4, int level = 2, int money = 8) => new()
    {
        ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
        Round = MatchFact<int?>.Of(round),
        Level = MatchFact<int?>.Of(level),
        Money = MatchFact<int?>.Of(money),
        MapId = MatchFact<string?>.Of("m01"),
        Hp = MatchFact<int?>.Of(30),
        UpgradeCost = MatchFact<int?>.Of(5),
        RefreshCost = MatchFact<int?>.Of(1),
        Frozen = MatchFact<bool?>.Of(false),
        Units = MatchFact<MatchUnit[]?>.Of(units),
        Shop = shop ??
        [
            new() { Bought = MatchFact<bool?>.Of(true) },
            ItemCard("维式重锤", price: 2),
            OpCard("卡达", price: 2),
            OpCard("烈夏", price: 2),
            OpCard("慕斯", price: 2),
            OpCard("霜叶", price: 2)
        ]
    };

    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void AlphaArkRoundMemory_MoveLogTracksFieldedBenchedCancelsRelocatesAndResetsOnNewRound()
    {
        var memory = new AlphaArkRoundMemory();
        var bench1 = new FieldCell("bench", 1, 0);
        var bench2 = new FieldCell("bench", 2, 0);
        var boardA = new FieldCell("board", 1, 1);
        var boardB = new FieldCell("board", 2, 1);
        var boardC = new FieldCell("board", 3, 2);

        // Initial observation establishes round 4 baseline.
        memory.Observe(new("m01", 4, "t0",
            [KnownFieldUnit("bench", 1, 0, "卡达", false), KnownFieldUnit("board", 2, 1, "杰克", true)],
            []));
        var initSnap = memory.Snapshot(4);
        Assert.Empty(initSnap.Fielded);
        Assert.Empty(initSnap.Benched);

        // Same-round bench -> board and board -> bench moves populate Fielded and Benched.
        var evField = new FieldEvent("t1", "move", "卡达", bench1, boardA);
        var evBench = new FieldEvent("t2", "move", "杰克", boardB, bench2);
        memory.Observe(new("m01", 4, "t2",
            [KnownFieldUnit("board", 1, 1, "卡达", false), KnownFieldUnit("bench", 2, 0, "杰克", true)],
            [evBench, evField]));
        var afterMoves = memory.Snapshot(4);
        Assert.Equal([new AlphaArkUnitMoveRecord("卡达", false, boardA)], afterMoves.Fielded);
        Assert.Equal([new AlphaArkUnitMoveRecord("杰克", true, bench2)], afterMoves.Benched);

        // Relocating a fielded unit on board (board -> board) updates LastCell without duplicating.
        var evRelocate = new FieldEvent("t3", "move", "卡达", boardA, boardC);
        memory.Observe(new("m01", 4, "t3",
            [KnownFieldUnit("board", 3, 2, "卡达", false), KnownFieldUnit("bench", 2, 0, "杰克", true)],
            [evRelocate, evBench, evField]));
        Assert.Equal([new AlphaArkUnitMoveRecord("卡达", false, boardC)], memory.Snapshot(4).Fielded);

        // Moving back cancels opposite mask (卡达 board -> bench removes from Fielded, adds to Benched; 杰克 bench -> board vice versa).
        var evFieldBack = new FieldEvent("t4", "move", "杰克", bench2, boardB);
        var evBenchBack = new FieldEvent("t5", "move", "卡达", boardC, bench1);
        memory.Observe(new("m01", 4, "t5",
            [KnownFieldUnit("bench", 1, 0, "卡达", false), KnownFieldUnit("board", 2, 1, "杰克", true)],
            [evBenchBack, evFieldBack, evRelocate, evBench, evField]));
        var afterCancel = memory.Snapshot(4);
        Assert.Equal([new AlphaArkUnitMoveRecord("杰克", true, boardB)], afterCancel.Fielded);
        Assert.Equal([new AlphaArkUnitMoveRecord("卡达", false, bench1)], afterCancel.Benched);

        // New round resets memory cleanly.
        memory.Observe(new("m01", 5, "t6",
            [KnownFieldUnit("bench", 1, 0, "卡达", false), KnownFieldUnit("board", 2, 1, "杰克", true)],
            [evBenchBack, evFieldBack]));
        Assert.Empty(memory.Snapshot(4).Fielded);
        Assert.Empty(memory.Snapshot(4).Benched);
        Assert.Empty(memory.Snapshot(5).Fielded);
        Assert.Empty(memory.Snapshot(5).Benched);
    }

    [Fact]
    public void AlphaArkRoundMemory_SnapshotDiffDetectsMovesSkipsMergeAndIgnoresUnknownBoard()
    {
        var memory = new AlphaArkRoundMemory();

        // Establish baseline on round 4: 杰克(normal) on board, 卡达(normal) on bench, 慕斯(normal) on board.
        memory.Observe(new("m01", 4, "t0",
            [
                KnownFieldUnit("board", 0, 0, "杰克", false),
                KnownFieldUnit("board", 1, 0, "慕斯", false),
                KnownFieldUnit("bench", 1, 0, "卡达", false)
            ],
            []));

        // Frame with unknown board unit must be ignored without polluting masks or baseline.
        memory.Observe(new("m01", 4, "t1",
            [
                new FieldUnit("board", 0, 0, 1, null, "auto") { Status = "unknown" },
                KnownFieldUnit("bench", 2, 0, "慕斯", false),
                KnownFieldUnit("board", 2, 1, "卡达", false)
            ],
            []));
        Assert.Empty(memory.Snapshot(4).Fielded);
        Assert.Empty(memory.Snapshot(4).Benched);

        // Snapshot diff without move logs detects 卡达 bench -> board and 慕斯 board -> bench.
        memory.Observe(new("m01", 4, "t2",
            [
                KnownFieldUnit("board", 0, 0, "杰克", false),
                KnownFieldUnit("bench", 2, 0, "慕斯", false),
                KnownFieldUnit("board", 2, 1, "卡达", false)
            ],
            []));
        var diffSnap = memory.Snapshot(4);
        Assert.Equal([new AlphaArkUnitMoveRecord("卡达", false, new("board", 2, 1))], diffSnap.Fielded);
        Assert.Equal([new AlphaArkUnitMoveRecord("慕斯", false, new("bench", 2, 0))], diffSnap.Benched);

        // Reset and test in-place 3-to-1 merge on board: must NOT misclassify as bench -> board field.
        memory.Reset();
        memory.Observe(new("m01", 5, "m0",
            [
                KnownFieldUnit("board", 1, 1, "杰克", false),
                KnownFieldUnit("bench", 1, 0, "杰克", false),
                KnownFieldUnit("bench", 2, 0, "杰克", false)
            ],
            []));
        memory.Observe(new("m01", 5, "m1",
            [KnownFieldUnit("board", 1, 1, "杰克", true)],
            []));
        Assert.Empty(memory.Snapshot(5).Fielded);
        Assert.Empty(memory.Snapshot(5).Benched);
    }

    [Fact]
    public void BuildRankRequest_MapsRoundMemoryWithThreePassMatchingWithoutDuplicates()
    {
        var units = new MatchUnit[]
        {
            BoardMatchUnit(1, 1, "杰克", elite: false), // uid 208 (matches Pass 1 LastCell)
            BoardMatchUnit(3, 2, "杰克", elite: true),  // uid 217 (matches Pass 2 exact (Name, Elite))
            BoardMatchUnit(5, 0, "卡达", elite: true),  // uid 205 (matches Pass 3 Name when Elite is null)
            BenchMatchUnit(2, "慕斯", elite: false)     // uid 101 (benched)
        };

        var context = new ShopContext(30, null, null, DeployCap: 4,
            RoundFielded:
            [
                new("杰克", true, new("board", 0, 0)),  // stale LastCell -> falls to Pass 2 -> uid 217
                new("杰克", false, new("board", 1, 1)), // exact LastCell -> Pass 1 -> uid 208
                new("杰克", false, new("board", 1, 1)), // duplicate record -> must NOT emit duplicate uid
                new("卡达", null, null)                 // null Elite -> Pass 3 -> uid 205
            ],
            RoundBenched:
            [
                new("慕斯", false, new("bench", 2, 0)), // Pass 1 -> uid 101
                new("慕斯", false, null)                // duplicate -> must NOT duplicate uid 101
            ]);

        var built = AlphaArkShopPolicy.BuildRankRequest(
            SimpleOpenShopState(units), context, SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);

        var fielded = built.Request!["fielded"]!.AsArray().Select(n => n!.GetValue<int>()).ToArray();
        var benched = built.Request["benched"]!.AsArray().Select(n => n!.GetValue<int>()).ToArray();
        Assert.Equal([208, 217, 205], fielded);
        Assert.Equal(fielded.Distinct().Count(), fielded.Length);
        Assert.Equal([101], benched);
    }

    [Fact]
    public void FoldPlacementPlanWithStop_MidShopSingleFieldAtBuyUsesFieldUidAndDeltaOnly()
    {
        var units = new MatchUnit[]
        {
            BoardMatchUnit(0, 0, "杰克", elite: false), // uid 200 (stays on board)
            BenchMatchUnit(1, "卡达", elite: false)     // uid 100 (fielded)
        };
        var built = AlphaArkShopPolicy.BuildRankRequest(
            SimpleOpenShopState(units), new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);

        int? capturedFieldUid = null;
        int layoutCalls = 0;
        var initialTop = ParseJson("""{"kind":"field","uid":100,"logit":2.0}""");
        var (folded, stopAction) = AlphaArkShopPolicy.FoldPlacementPlanWithStop(initialTop, built, req =>
        {
            string op = req["op"]!.GetValue<string>();
            if (op == "rank")
                return ParseJson("""{"ranked":[{"kind":"buy","idx":1,"price":2,"logit":1.5}]}""");
            Assert.Equal("layout", op);
            layoutCalls++;
            capturedFieldUid = req["field_uid"]?.GetValue<int>();
            return ParseJson("""
                {"plan":[
                    {"uid":200,"cell":[4,2],"dir":"down"},
                    {"uid":100,"cell":[2,1],"dir":"left"}
                ]}
                """);
        });

        Assert.Equal(1, layoutCalls);
        Assert.Equal(100, capturedFieldUid);
        Assert.Equal("buy", folded.StopKind);
        Assert.Equal(1, folded.FoldedSteps);
        Assert.StartsWith("上场 卡达", folded.Label);
        var move = Assert.Single(folded.Moves!);
        Assert.Equal("卡达", move.Operator);
        Assert.Equal(new FieldCell("bench", 1, 0), move.From);
        Assert.Equal(new FieldCell("board", 2, 1), move.To);
        Assert.Equal("left", move.Facing);

        var nextSteps = AlphaArkShopPolicy.BuildStopPlanSteps(stopAction, folded.StopKind, built);
        var next = Assert.Single(nextSteps!);
        Assert.Equal("buy", next.Kind);
    }

    [Fact]
    public void FoldPlacementPlanWithStop_MidShopMultiStepAtRefreshEmitsDeltaOnly()
    {
        var units = new MatchUnit[]
        {
            BoardMatchUnit(0, 0, "杰克", elite: false), // uid 200 (stays on board)
            BoardMatchUnit(1, 0, "慕斯", elite: false), // uid 201 (benched)
            BenchMatchUnit(1, "卡达", elite: false)     // uid 100 (fielded)
        };
        var built = AlphaArkShopPolicy.BuildRankRequest(
            SimpleOpenShopState(units), new(30, null, null, DeployCap: 2), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);

        int rankStep = 0;
        var initialTop = ParseJson("""{"kind":"bench","uid":201,"logit":2.0}""");
        var (folded, stopAction) = AlphaArkShopPolicy.FoldPlacementPlanWithStop(initialTop, built, req =>
        {
            string op = req["op"]!.GetValue<string>();
            if (op == "rank")
            {
                rankStep++;
                return rankStep == 1
                    ? ParseJson("""{"ranked":[{"kind":"field","uid":100,"logit":1.8}]}""")
                    : ParseJson("""{"ranked":[{"kind":"refresh","logit":1.2}]}""");
            }
            Assert.Equal("layout", op);
            Assert.Equal(100, req["field_uid"]!.GetValue<int>());
            return ParseJson("""
                {"plan":[
                    {"uid":200,"cell":[5,3],"dir":"down"},
                    {"uid":100,"cell":[3,1],"dir":"right"}
                ]}
                """);
        });

        Assert.Equal("refresh", folded.StopKind);
        Assert.Equal(2, folded.FoldedSteps);
        Assert.StartsWith("中途布阵：", folded.Label);
        Assert.NotNull(folded.Moves);
        Assert.Equal(2, folded.Moves!.Length);
        Assert.DoesNotContain(folded.Moves, m => m.Operator == "杰克");
        Assert.Contains(folded.Moves, m => m.Operator == "慕斯" && m.From == new FieldCell("board", 1, 0) && m.To.Zone == "bench");
        Assert.Contains(folded.Moves, m => m.Operator == "卡达" && m.From == new FieldCell("bench", 1, 0) && m.To == new FieldCell("board", 3, 1));

        var nextSteps = AlphaArkShopPolicy.BuildStopPlanSteps(stopAction, folded.StopKind, built);
        var next = Assert.Single(nextSteps!);
        Assert.Equal("refresh", next.Kind);
        Assert.Equal("刷新商店", next.Label);
    }

    [Fact]
    public void FoldPlacementPlanWithStop_FinalAtEndRunsFullLayoutWithoutFieldUid()
    {
        var units = new MatchUnit[]
        {
            BoardMatchUnit(0, 0, "杰克", elite: false), // uid 200 (stays on board)
            BoardMatchUnit(1, 0, "慕斯", elite: false), // uid 201 (benched)
            BenchMatchUnit(1, "卡达", elite: false)     // uid 100 (fielded)
        };
        var built = AlphaArkShopPolicy.BuildRankRequest(
            SimpleOpenShopState(units), new(30, null, null, DeployCap: 2), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);

        int rankStep = 0;
        bool layoutCalled = false;
        bool layoutHadFieldUid = true;
        var initialTop = ParseJson("""{"kind":"bench","uid":201,"logit":2.0}""");
        var (folded, stopAction) = AlphaArkShopPolicy.FoldPlacementPlanWithStop(initialTop, built, req =>
        {
            string op = req["op"]!.GetValue<string>();
            if (op == "rank")
            {
                rankStep++;
                return rankStep == 1
                    ? ParseJson("""{"ranked":[{"kind":"field","uid":100,"logit":1.8}]}""")
                    : ParseJson("""{"ranked":[{"kind":"end","logit":1.2}]}""");
            }
            Assert.Equal("layout", op);
            layoutCalled = true;
            layoutHadFieldUid = req.ContainsKey("field_uid");
            return ParseJson("""
                {"plan":[
                    {"uid":200,"cell":[4,2],"dir":"down"},
                    {"uid":100,"cell":[3,1],"dir":"left"}
                ]}
                """);
        });

        Assert.True(layoutCalled);
        Assert.False(layoutHadFieldUid);
        Assert.Equal("end", folded.StopKind);
        Assert.StartsWith("最终布阵：", folded.Label);
        Assert.NotNull(folded.Moves);
        Assert.Contains(folded.Moves!, m => m.Operator == "杰克" && m.To == new FieldCell("board", 4, 2));
        Assert.Contains(folded.Moves!, m => m.Operator == "卡达" && m.To == new FieldCell("board", 3, 1));
        Assert.Contains(folded.Moves!, m => m.Operator == "慕斯" && m.To.Zone == "bench");

        var nextSteps = AlphaArkShopPolicy.BuildStopPlanSteps(stopAction, folded.StopKind, built);
        var next = Assert.Single(nextSteps!);
        Assert.Equal("end", next.Kind);
    }

    [Fact]
    public void EnrichBuyIntentAndPlan_CoversFieldSwapMergeHoldSellEquipAndMissingPrice()
    {
        // Note: level 2 shop width=5, active cols 1..5 -> alphaIdx 0 = col 2 (卡达), alphaIdx 4 = col 1 (维式重锤).
        var buyOpTop = ParseJson("""{"kind":"buy","idx":0,"price":2,"logit":2.0}""");
        var buyEquipTop = ParseJson("""{"kind":"buy","idx":4,"price":2,"logit":2.0}""");

        // (a) Operator buy -> field(400) without mutating built.Request.
        var builtField = AlphaArkShopPolicy.BuildRankRequest(
            SimpleOpenShopState([BoardMatchUnit(0, 0, "杰克", false)]),
            new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        string snapshotBefore = builtField.Request!.ToJsonString();
        var (intentA, detailA, stepsA) = AlphaArkShopPolicy.EnrichBuyIntentAndPlan(buyOpTop, "buy", builtField, req =>
        {
            Assert.Equal(6, req["money"]!.GetValue<int>());
            return ParseJson("""{"ranked":[{"kind":"field","uid":400,"logit":1.5}]}""");
        });
        Assert.Equal("field", intentA);
        Assert.Equal("买后上场", detailA);
        Assert.StartsWith("上场 ", stepsA![0].Label);
        Assert.Equal(snapshotBefore, builtField.Request!.ToJsonString());

        // (b) Operator buy -> bench(200) + field(400).
        int swapStep = 0;
        var (intentB, detailB, _) = AlphaArkShopPolicy.EnrichBuyIntentAndPlan(buyOpTop, "buy", builtField, _ =>
        {
            swapStep++;
            return swapStep == 1
                ? ParseJson("""{"ranked":[{"kind":"bench","uid":200,"logit":1.5}]}""")
                : ParseJson("""{"ranked":[{"kind":"field","uid":400,"logit":1.4}]}""");
        });
        Assert.Equal("field", intentB);
        Assert.Equal("买后上场 · 换下 杰克", detailB);

        // (c1) Operator buy completing 3-to-1 merge on board.
        var builtBoardMerge = AlphaArkShopPolicy.BuildRankRequest(
            SimpleOpenShopState([BoardMatchUnit(0, 0, "卡达", false), BenchMatchUnit(1, "卡达", false)]),
            new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        var (intentC1, detailC1, _) = AlphaArkShopPolicy.EnrichBuyIntentAndPlan(buyOpTop, "buy", builtBoardMerge, _ =>
            ParseJson("""{"ranked":[{"kind":"refresh","logit":1.0}]}"""));
        Assert.Equal("merge", intentC1);
        Assert.Equal("场上合精锐", detailC1);

        // (c2) Operator buy completing 3-to-1 merge on bench + fielding upgraded unit (uid 100).
        var builtBenchMerge = AlphaArkShopPolicy.BuildRankRequest(
            SimpleOpenShopState([BenchMatchUnit(1, "卡达", false), BenchMatchUnit(2, "卡达", false)]),
            new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        var (intentC2, detailC2, _) = AlphaArkShopPolicy.EnrichBuyIntentAndPlan(buyOpTop, "buy", builtBenchMerge, _ =>
            ParseJson("""{"ranked":[{"kind":"field","uid":100,"logit":1.6}]}"""));
        Assert.Equal("mergeField", intentC2);
        Assert.Equal("合精锐并上场", detailC2);

        // (d1) Hold with 1 prior normal copy -> "存备战区 · 凑对子".
        var builtPair = AlphaArkShopPolicy.BuildRankRequest(
            SimpleOpenShopState([BenchMatchUnit(1, "卡达", false)]),
            new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        var (intentD1, detailD1, _) = AlphaArkShopPolicy.EnrichBuyIntentAndPlan(buyOpTop, "buy", builtPair, _ =>
            ParseJson("""{"ranked":[{"kind":"refresh","logit":1.0}]}"""));
        Assert.Equal("hold", intentD1);
        Assert.Equal("存备战区 · 凑对子", detailD1);

        // (d2) Hold with 0 prior normal copies -> "存备战区".
        var (intentD2, detailD2, _) = AlphaArkShopPolicy.EnrichBuyIntentAndPlan(buyOpTop, "buy", builtField, _ =>
            ParseJson("""{"ranked":[{"kind":"end","logit":1.0}]}"""));
        Assert.Equal("hold", intentD2);
        Assert.Equal("存备战区", detailD2);

        // (e) Operator buy -> sell(400).
        var (intentE, detailE, _) = AlphaArkShopPolicy.EnrichBuyIntentAndPlan(buyOpTop, "buy", builtField, _ =>
            ParseJson("""{"ranked":[{"kind":"sell","uid":400,"logit":1.2}]}"""));
        Assert.Equal("sell", intentE);
        Assert.Equal("买后卖出", detailE);

        // (f) Equipment buy -> equip(450, 200).
        var (intentF, detailF, _) = AlphaArkShopPolicy.EnrichBuyIntentAndPlan(buyEquipTop, "buy", builtField, _ =>
            ParseJson("""{"ranked":[{"kind":"equip","item":450,"target":200,"logit":1.3}]}"""));
        Assert.Equal("equip", intentF);
        Assert.Equal("买后装给 杰克", detailF);

        // (g) Missing authoritative price returns (null, null, null) without calling engine or fabricating money.
        var unpricedState = SimpleOpenShopState([BoardMatchUnit(0, 0, "杰克", false)],
            shop:
            [
                new() { Bought = MatchFact<bool?>.Of(true) },
                ItemCard("维式重锤", price: 2),
                new MatchCard
                {
                    Kind = MatchFact<string?>.Of("operator"),
                    Card = MatchFact<MatchEntity?>.Of(new() { Id = MatchFact<string?>.Of("卡达"), Name = MatchFact<string?>.Of("卡达") }),
                    Price = MatchFact<int?>.Unknown,
                    Bought = MatchFact<bool?>.Of(false)
                },
                OpCard("烈夏", price: 2),
                OpCard("慕斯", price: 2),
                OpCard("霜叶", price: 2)
            ]);
        var builtUnpriced = AlphaArkShopPolicy.BuildRankRequest(
            unpricedState, new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        bool engineCalled = false;
        var noModelPrice = ParseJson("""{"kind":"buy","idx":0,"logit":2.0}""");
        Assert.Equal(2, AlphaArkShopPolicy.ResolveAuthoritativeCardPrice(buyOpTop, builtUnpriced));
        var (intentG, detailG, stepsG) = AlphaArkShopPolicy.EnrichBuyIntentAndPlan(noModelPrice, "buy", builtUnpriced, _ =>
        {
            engineCalled = true;
            return ParseJson("""{"ranked":[]}""");
        });
        Assert.False(engineCalled);
        Assert.Null(intentG);
        Assert.Null(detailG);
        Assert.Null(stepsG);
    }

    [Fact]
    public void AlphaArkFieldThrottle_IsDeployChangedTracksTransitions()
    {
        var throttle = new AlphaArkFieldThrottle();
        Assert.False(throttle.IsDeployChanged(null));
        Assert.False(throttle.IsDeployChanged(3));

        throttle.RecordScan("0:杰克", remainingDeploy: 3, nowTicks: 100);
        Assert.False(throttle.IsDeployChanged(3));
        Assert.False(throttle.IsDeployChanged(null));
        Assert.True(throttle.IsDeployChanged(2));
        Assert.True(throttle.IsDeployChanged(4));

        throttle.Reset();
        Assert.False(throttle.IsDeployChanged(2));
    }

    [Theory]
    [InlineData("field", "上场")]
    [InlineData("hold", "存下")]
    [InlineData("merge", "合精锐")]
    [InlineData("mergeField", "合精上场")]
    [InlineData("sell", "卖出")]
    [InlineData("equip", "装备")]
    public async Task HostApi_UpdateShopTrackingSetsAdviceTagAndClearsOtherSlots(string intent, string expectedTag)
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_alldiy" });
            var lastField = typeof(HostApi).GetField("_lastShopAdvice",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var fieldGate = typeof(HostApi).GetField("_fieldGate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(api)!;

            var seeded = new ShopAdvice(1, "alphaark_alldiy", "ready", [],
                new("buy", 2, "卡达", "购买 卡达", Intent: intent), new(0.8, 1.0, 4));
            lock (fieldGate) lastField.SetValue(api, seeded);

            ShopItem[] items =
            [
                new() { SlotIndex = 1, Id = "1:杰克", Name = "杰克", Price = 2, PriceKnown = true },
                new() { SlotIndex = 2, Id = "2:卡达", Name = "卡达", Price = 2, PriceKnown = true },
                new() { SlotIndex = 3, Id = "3:烈夏", Name = "烈夏", Price = 2, PriceKnown = true }
            ];
            api.UpdateShopTracking(items);

            Assert.False(items[0].IsAdvice);
            Assert.Null(items[0].AdviceTag);
            Assert.True(items[1].IsAdvice);
            Assert.Equal(expectedTag, items[1].AdviceTag);
            Assert.False(items[2].IsAdvice);
            Assert.Null(items[2].AdviceTag);
        }
        finally { api.CloseShopAdvice(); dir.Delete(true); }
    }

    [Fact]
    public void OverlayPlacementPlan_PreviewPhaseSuppressesPlacementLayerAndToOverlayCarriesPhase() => RunOnSta(() =>
    {
        var result = new PlacementResult("t0", "t0", "alphaark",
            [new("卡达", new("bench", 1, 0), new("board", 2, 2), "right")], 0, [], null, null, []);
        var previewPlan = HostApi.ToOverlayPlacement(result, "preview");
        Assert.NotNull(previewPlan);
        Assert.Equal("preview", previewPlan!.Phase);

        var finalPlan = HostApi.ToOverlayPlacement(result, "final");
        Assert.NotNull(finalPlan);
        Assert.Equal("final", finalPlan!.Phase);

        var projection = new BoardProjection([((0, 0), (.2, .2)), ((7, 0), (.8, .2)), ((7, 5), (.8, .7)), ((0, 5), (.2, .7))]);
        var field = new FieldState("m01", 4, "t0", [], []);
        var layer = new StrongholdAssistant.Host.PlacementLayer();

        layer.Update(previewPlan, field, projection, true, 1920, 1080);
        Assert.Empty(layer.Children.Cast<System.Windows.UIElement>());

        layer.Update(finalPlan, field, projection, true, 1920, 1080);
        Assert.NotEmpty(layer.Children.Cast<System.Windows.UIElement>());
    });

    [Fact]
    public async Task CompleteShopAdvicePublish_UnavailableShopClosedMovesAreMarkedPreview()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_bloodwolf" });
            var fieldGate = typeof(HostApi).GetField("_fieldGate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(api)!;
            var revisionField = typeof(HostApi).GetField("_shopRevision",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var tracker = (FieldTracker)typeof(HostApi).GetField("_fieldTracker",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(api)!;
            var publishMethod = typeof(HostApi).GetMethod("CompleteShopAdvicePublish",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            var cell = new FieldCell("board", 1, 1);
            lock (fieldGate)
            {
                tracker.Observe(new FieldObservation(DateTimeOffset.UtcNow, true, "m01", 6,
                    new Dictionary<FieldCell, int> { [cell] = 2 }, MainScreen: true), recognize: true, force: true);
                tracker.SetOperator(cell, "卡达", DateTimeOffset.UtcNow);
                revisionField.SetValue(api, 7L);
            }

            ShopAdvice? emittedAdvice = null;
            OverlayPlacementPlan? emittedOverlay = null;
            api.Changed += (name, val) => { if (name == "shopAdvice") emittedAdvice = (ShopAdvice)val; };
            api.PlacementOverlayChanged += plan => emittedOverlay = plan;

            var shopClosedAdvice = new ShopAdvice(7L, "alphaark_bloodwolf", "unavailable", ["shopClosed"], null, null,
                Moves: [new PlacementMove("卡达", cell, new("board", 2, 1), "right")]);
            publishMethod.Invoke(api, [7L, shopClosedAdvice, true, null, 6, false, true, null, false]);

            Assert.NotNull(emittedAdvice);
            Assert.Equal("preview", emittedAdvice!.PlacementPhase);
            Assert.NotNull(emittedOverlay);
            Assert.Equal("preview", emittedOverlay!.Phase);
        }
        finally
        {
            api.CloseShopAdvice();
            dir.Delete(true);
        }
    }

    [LiveAlphaArkFact("alphaark_bloodwolf")]
    public void LiveBloodwolf_RoundFieldedMaskBlocksImmediateBenchReversal()
    {
        var modelsDir = Environment.GetEnvironmentVariable(AlphaArkRuntime.ModelsDirEnvVar)!;
        var status = AlphaArkRuntime.CheckStatus("alphaark_bloodwolf", modelsDir);
        Assert.True(status.Available, status.Reason);

        using var proc = new AlphaArkProcess(AlphaArkRuntime.GetDescriptor("alphaark_bloodwolf")!, status.Directory!);
        var catalog = proc.EnsureCatalog();
        var metadata = AlphaArkModelMetadata.Load(status.Directory!);

        string op = catalog.Operators.First();
        var boardCell = new FieldCell("board", 3, 1);
        int boardUid = 200 + boardCell.Row * 7 + boardCell.Col;

        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(4),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(4),
            MapId = MatchFact<string?>.Of("m05"),
            Hp = MatchFact<int?>.Of(30),
            UpgradeCost = MatchFact<int?>.Of(6),
            RefreshCost = MatchFact<int?>.Of(2),
            Frozen = MatchFact<bool?>.Of(false),
            Units = MatchFact<MatchUnit[]?>.Of([BoardMatchUnit(boardCell.Col, boardCell.Row, op, elite: false, dir: "right")]),
            Shop = Enumerable.Range(0, 6).Select(_ => new MatchCard { Bought = MatchFact<bool?>.Of(true) }).ToArray()
        };

        bool HasBenchCandidate(JsonElement response, int uid) =>
            response.TryGetProperty("ranked", out var ranked)
            && ranked.ValueKind == JsonValueKind.Array
            && ranked.EnumerateArray().Any(el =>
                el.TryGetProperty("kind", out var k) && k.GetString() == "bench"
                && el.TryGetProperty("uid", out var u) && u.ValueKind == JsonValueKind.Number && u.GetInt32() == uid);

        var builtUnmasked = AlphaArkShopPolicy.BuildRankRequest(
            state, new(30, null, null, DeployCap: 4), catalog, LoadCovenantIdToName(), metadata);
        Assert.NotNull(builtUnmasked.Request);
        var unmaskedResult = proc.Call(builtUnmasked.Request!);
        Assert.True(HasBenchCandidate(unmaskedResult, boardUid),
            $"Expected unmasked alphaark_bloodwolf ranked candidates to include bench({boardUid}).");

        var builtMasked = AlphaArkShopPolicy.BuildRankRequest(
            state,
            new(30, null, null, DeployCap: 4, RoundFielded: [new(op, false, boardCell)]),
            catalog, LoadCovenantIdToName(), metadata);
        Assert.NotNull(builtMasked.Request);
        Assert.Equal([boardUid], builtMasked.Request!["fielded"]!.AsArray().Select(n => n!.GetValue<int>()).ToArray());

        var maskedResult = proc.Call(builtMasked.Request);
        Assert.False(HasBenchCandidate(maskedResult, boardUid),
            $"Expected fielded mask for uid={boardUid} to block bench({boardUid}) in alphaark_bloodwolf.");
        output.WriteLine($"alphaark_bloodwolf fielded mask verified: uid={boardUid} bench unmasked=true, masked=false");
    }

    [Fact]
    public void EnrichSellPlan_SimulatesAuthoritativeSellPriceAndRollsOutNextSteps()
    {
        var meta = new AlphaArkModelMetadata
        {
            ValidMaps = ["m03"],
            BossByEnemyKey = [],
            HiddenBossByEnemyKey = [],
            BountiesById = [],
            TacticsById = [],
            ItemsById = [],
            ShopWidthByMode = new() { ["mode_multi_abyss"] = new() { [2] = 5 } },
            SellPricesByOperator = new()
            {
                [("杰克", false)] = 1,
                [("杰克", true)] = 1
            }
        };

        var state = SimpleOpenShopState(
            [BoardMatchUnit(0, 0, "杰克", elite: null), BenchMatchUnit(1, "慕斯", elite: false)],
            money: 1);
        var built = AlphaArkShopPolicy.BuildRankRequest(
            state, new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), meta);
        Assert.NotNull(built.Request);
        string beforeJson = built.Request!.ToJsonString();

        var sellTop = ParseJson("""{"kind":"sell","uid":200,"logit":2.0}""");
        int callCount = 0;
        var steps = AlphaArkShopPolicy.EnrichSellPlan(sellTop, built, meta, req =>
        {
            callCount++;
            if (callCount == 1)
            {
                Assert.Equal(2, req["money"]!.GetValue<int>());
                Assert.Equal(1, req["sells"]!.GetValue<int>());
                Assert.Empty(req["board"]!.AsArray());
                return ParseJson("""{"ranked":[{"kind":"buy","idx":0,"price":2,"logit":1.8}]}""");
            }
            if (callCount == 2)
            {
                Assert.Equal(0, req["money"]!.GetValue<int>());
                return ParseJson("""{"ranked":[{"kind":"field","uid":100,"logit":1.6}]}""");
            }
            return ParseJson("""{"ranked":[{"kind":"end","logit":1.0}]}""");
        });

        Assert.Equal(beforeJson, built.Request!.ToJsonString());
        Assert.NotNull(steps);
        Assert.Equal(3, steps!.Length);
        Assert.Equal("buy", steps[0].Kind);
        Assert.Contains("卡达", steps[0].Label);
        Assert.Equal("field", steps[1].Kind);
        Assert.Equal("上场 慕斯", steps[1].Label);
        Assert.Equal("end", steps[2].Kind);

        // Missing authoritative sell price must return null without calling engine or fabricating money.
        var emptyMeta = SampleMetadata();
        bool called = false;
        var unpriced = AlphaArkShopPolicy.EnrichSellPlan(sellTop, built, emptyMeta, _ =>
        {
            called = true;
            return ParseJson("""{"ranked":[{"kind":"refresh","logit":1.0}]}""");
        });
        Assert.Null(unpriced);
        Assert.False(called);
    }

    [Fact]
    public async Task ShopInputs_RetainsSameRoundRemainingDeployAcrossTransientOcrDrop()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = "alphaark_bloodwolf" });

            var cards = new List<ShopItem>
            {
                new() { SlotIndex = 1, Name = "维式重锤", Price = 1, PriceKnown = true },
                new() { SlotIndex = 2, Name = "卡达", Price = 2, PriceKnown = true },
                new() { SlotIndex = 3, Name = "烈夏", Price = 2, PriceKnown = true },
                new() { SlotIndex = 4, Name = "慕斯", Price = 2, PriceKnown = true },
                new() { SlotIndex = 5, Name = "杰克", Price = 2, PriceKnown = true }
            };

            var ecoWithDeploy = new EconomyReading(5, 1, 2, 8, true) { RemainingDeploy = 4, RefreshCost = 1, Frozen = false };
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, ecoWithDeploy, main: true, visible: true, cards);
            var state = new MatchState
            {
                Round = MatchFact<int?>.Of(5),
                Level = MatchFact<int?>.Of(2),
                Money = MatchFact<int?>.Of(1),
                Units = MatchFact<MatchUnit[]?>.Of([BoardMatchUnit(1, 1, "卡达", false), BoardMatchUnit(2, 1, "杰克", false)])
            };
            var ctx1 = api.ShopInputs(state);
            Assert.Equal(6, ctx1.DeployCap);

            // Transient single-frame drop of RemainingDeploy on same round must retain DeployCap = 6.
            var ecoDroppedDeploy = new EconomyReading(5, 1, 2, 8, true) { RemainingDeploy = null, RefreshCost = 1, Frozen = false };
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, ecoDroppedDeploy, main: true, visible: true, cards);
            var ctx2 = api.ShopInputs(state);
            Assert.Equal(6, ctx2.DeployCap);

            // Next round with null RemainingDeploy must NOT carry over prior round's value.
            var ecoNextRound = new EconomyReading(6, 5, 2, 8, true) { RemainingDeploy = null, RefreshCost = 1, Frozen = false };
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, ecoNextRound, main: true, visible: true, cards);
            var nextRoundState = state with { Round = MatchFact<int?>.Of(6), Money = MatchFact<int?>.Of(5) };
            var ctx3 = api.ShopInputs(nextRoundState);
            Assert.Null(ctx3.DeployCap);
        }
        finally
        {
            api.CloseShopAdvice();
            dir.Delete(true);
        }
    }

    private static MatchUnit MatchUnitAt(string zone, int col, int row, string name, bool? elite = false) => new()
    {
        Zone = MatchFact<string?>.Of(zone),
        Col = MatchFact<int?>.Of(col),
        Row = MatchFact<int?>.Of(row),
        Operator = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of(name) }),
        Elite = MatchFact<bool?>.Of(elite)
    };

    private static FieldUnit FieldUnitAt(string zone, int col, int row, string name, bool? elite = false) =>
        new(zone, col, row, Tier: 1, Operator: name, Source: "manual") { Status = "sure", Elite = elite };

    [Fact]
    public void RebaseLockedMoves_HandlesInPlaceSwapBenchParkDuplicateOcrMissAndLabels()
    {
        var targets = new PlacementMove[]
        {
            new("杰克", new("board", 0, 0), new("board", 4, 2), "right"),
            new("卡达", new("board", 4, 2), new("board", 2, 1), "left"),
            new("慕斯", new("board", 1, 1), new("board", 3, 2), "up"),
            new("霜叶", new("board", 2, 0), new("board", 5, 1), "down")
        };
        var baseAdvice = new ShopAdvice(
            StateRevision: 10,
            ModelId: "alphaark_alldiy",
            Status: "ready",
            MissingInputs: [],
            Action: new("end", Label: "结束回合"),
            Preference: new(0.95, 2.5, 3),
            Moves: targets,
            PlacementPhase: "final");
        var locked = new HostApi.AlphaArkFinalLock(
            "alphaark_alldiy", "models", 4, "m01", baseAdvice, targets, TotalUnits: 4, CapturedWhileShopOpen: false, RosterSignature: "");

        // 杰克 already in place, 卡达 swapped onto (0,0), 慕斯 temporarily parked on bench(2,0),
        // 霜叶 missing due to transient OCR glitch. Also add a second 卡达 on bench to ensure board is preferred.
        var live = new MatchUnit[]
        {
            MatchUnitAt("board", 4, 2, "杰克"),
            MatchUnitAt("board", 0, 0, "卡达"),
            MatchUnitAt("bench", 1, 0, "卡达"),
            MatchUnitAt("bench", 2, 0, "慕斯")
        };

        var partialAdvice = HostApi.BuildLockedFinalAdvice(11, locked, live);
        Assert.Equal(11, partialAdvice.StateRevision);
        Assert.Equal("final", partialAdvice.PlacementPhase);
        Assert.Equal("结束回合（已锁定最终站位）", partialAdvice.Action!.Label);
        Assert.Equal(4, partialAdvice.Moves!.Length);
        // Pass 1: exact in-place match.
        Assert.Equal(new PlacementMove("杰克", new("board", 4, 2), new("board", 4, 2), "right"), partialAdvice.Moves[0]);
        // Pass 2: board copy preferred over bench copy for 卡达; bench park preserved for 慕斯.
        Assert.Equal(new PlacementMove("卡达", new("board", 0, 0), new("board", 2, 1), "left"), partialAdvice.Moves[1]);
        Assert.Equal(new PlacementMove("慕斯", new("bench", 2, 0), new("board", 3, 2), "up"), partialAdvice.Moves[2]);
        // Pass 3: transient OCR miss preserves original target move unchanged.
        Assert.Equal(targets[3], partialAdvice.Moves[3]);

        // Duplicate board copies pick smallest Manhattan distance to target.To.
        var dupTargets = new PlacementMove[]
        {
            new("卡达", new("board", 0, 0), new("board", 4, 2), "right")
        };
        var dupLive = new MatchUnit[]
        {
            MatchUnitAt("board", 0, 0, "卡达"),
            MatchUnitAt("board", 3, 2, "卡达")
        };
        var dupRebased = HostApi.RebaseLockedMoves(dupTargets, dupLive);
        Assert.Equal(new FieldCell("board", 3, 2), dupRebased[0].From);

        // When all targets match their destination tiles, label flips to ready-to-start prompt.
        var allInPlace = new MatchUnit[]
        {
            MatchUnitAt("board", 4, 2, "杰克"),
            MatchUnitAt("board", 2, 1, "卡达"),
            MatchUnitAt("board", 3, 2, "慕斯"),
            MatchUnitAt("board", 5, 1, "霜叶")
        };
        var doneAdvice = HostApi.BuildLockedFinalAdvice(12, locked, allInPlace);
        Assert.Equal("已按最终站位摆好，可点击准备", doneAdvice.Action!.Label);
        Assert.All(doneAdvice.Moves!, m => Assert.Equal(m.To, m.From));
    }

    [Fact]
    public void AlphaArkRoundMemory_SuppressMaskRecordingPreventsBenchPollutionAndLeakage()
    {
        var memory = new AlphaArkRoundMemory();

        // Initial round 5 snapshot: 杰克 and 卡达 on board.
        var s0 = new FieldState("m01", 5, "t0",
            [FieldUnitAt("board", 1, 1, "杰克"), FieldUnitAt("board", 2, 1, "卡达")], []);
        memory.Observe(s0);

        // Suppressed swap: 杰克 temporarily parked on bench (both via FieldEvent log and snapshot diff).
        var moveToBench = new FieldEvent("t1", "move", "杰克", new("board", 1, 1), new("bench", 1, 0));
        var s1Parked = new FieldState("m01", 5, "t1",
            [FieldUnitAt("bench", 1, 0, "杰克"), FieldUnitAt("board", 2, 1, "卡达")],
            [moveToBench]);
        memory.Observe(s1Parked, suppressMaskRecording: true);

        var snapAfterPark = memory.Snapshot(5);
        Assert.Empty(snapAfterPark.Fielded);
        Assert.Empty(snapAfterPark.Benched);

        // Subsequent non-suppressed frame carrying the same log event must NOT leak the suppressed benching.
        var s2StillParked = new FieldState("m01", 5, "t2",
            [FieldUnitAt("bench", 1, 0, "杰克"), FieldUnitAt("board", 2, 1, "卡达")],
            [moveToBench]);
        memory.Observe(s2StillParked, suppressMaskRecording: false);
        var snapAfterUnsuppress = memory.Snapshot(5);
        Assert.Empty(snapAfterUnsuppress.Fielded);
        Assert.Empty(snapAfterUnsuppress.Benched);

        // A genuinely new non-suppressed bench move after unlocking IS recorded normally.
        var newBenchEvent = new FieldEvent("t3", "move", "卡达", new("board", 2, 1), new("bench", 2, 0));
        var s3RealBench = new FieldState("m01", 5, "t3",
            [FieldUnitAt("bench", 1, 0, "杰克"), FieldUnitAt("bench", 2, 0, "卡达")],
            [newBenchEvent, moveToBench]);
        memory.Observe(s3RealBench, suppressMaskRecording: false);
        var snapAfterRealBench = memory.Snapshot(5);
        Assert.Single(snapAfterRealBench.Benched);
        Assert.Equal("卡达", snapAfterRealBench.Benched[0].Name);

        // Advancing round still clears masks even when suppressMaskRecording is true.
        var sNextRound = new FieldState("m01", 6, "t4",
            [FieldUnitAt("board", 1, 1, "杰克")], []);
        memory.Observe(sNextRound, suppressMaskRecording: true);
        var snapNextRound = memory.Snapshot(6);
        Assert.Empty(snapNextRound.Fielded);
        Assert.Empty(snapNextRound.Benched);
    }

    [Fact]
    public async Task AlphaArkFinalLock_AcquiresHoldsOnBenchParkAndUnlocksOnTriggerChanges()
    {
        var dir = Directory.CreateTempSubdirectory();
        var api = await HostApi.CreateAsync(Data, dir.FullName);
        try
        {
            const string engine = "alphaark_alldiy";
            const string modelsDir = "test-models";
            api.ApplyRecognizedMatch(api.Match with { Mode = new("mode_multi_abyss", "终极模拟") }, []);
            api.SaveSettings(api.Settings with { ShopAdvice = true, ShopAdviceEngine = engine, AlphaArkModelsDir = modelsDir });

            var lockField = typeof(HostApi).GetField("_alphaArkFinalLock",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var revisionField = typeof(HostApi).GetField("_shopRevision",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var matchRestField = typeof(HostApi).GetField("_matchRest",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var fieldTrackerField = typeof(HostApi).GetField("_fieldTracker",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var fieldGate = typeof(HostApi).GetField("_fieldGate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(api)!;
            var publishMethod = typeof(HostApi).GetMethod("CompleteShopAdvicePublish",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var isLockActiveMethod = typeof(HostApi).GetMethod("IsAlphaArkFinalLockActiveLocked",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            var captureType = typeof(HostApi).GetNestedType("FinalLockCaptureContext",
                System.Reflection.BindingFlags.NonPublic)!;
            object MakeCapture(int? round, string? mapId, bool finishedSpending, bool isPromoOffer, int totalUnits, bool open, string rosterSignature) =>
                Activator.CreateInstance(captureType, engine, modelsDir, round, mapId, finishedSpending, isPromoOffer, totalUnits, open, rosterSignature)!;

            var tracker = (FieldTracker)fieldTrackerField.GetValue(api)!;
            var restReadingType = typeof(HostApi).GetNestedType("RestReading",
                System.Reflection.BindingFlags.NonPublic)!;
            object MakeRest(EconomyReading eco) =>
                Activator.CreateInstance(
                    restReadingType,
                    eco,
                    Array.Empty<(int Slot, string Name, int Price, bool PriceKnown)>(),
                    Array.Empty<int>(),
                    false)!;
            void SeedField(int round, string mapId, params FieldUnit[] units)
            {
                var cells = new Dictionary<FieldCell, int>();
                foreach (var u in units) cells[u.Cell] = u.Tier;
                var obs = new FieldObservation(DateTimeOffset.UtcNow, true, mapId, round, cells, MainScreen: true);
                lock (fieldGate)
                {
                    // Each seed describes a complete frame, not an occluded subset of the previous one.
                    tracker.Reset();
                    tracker.Observe(obs, recognize: true, force: true);
                    foreach (var u in units)
                        tracker.SetOperator(u.Cell, u.Operator, DateTimeOffset.UtcNow);
                }
            }

            List<ShopAdvice> published = [];
            api.Changed += (name, val) => { if (name == "shopAdvice") published.Add((ShopAdvice)val); };

            var moves = new PlacementMove[]
            {
                new("杰克", new("board", 0, 0), new("board", 4, 2), "right"),
                new("卡达", new("board", 1, 0), new("board", 2, 1), "left")
            };
            var finalAdvice = new ShopAdvice(1, engine, "ready", [],
                new("end", Label: "结束回合"), new(0.9, 2.0, 2), Moves: moves, PlacementPhase: "final");

            void SeedOriginalBoard() => SeedField(5, "m01",
                FieldUnitAt("board", 0, 0, "杰克"), FieldUnitAt("board", 1, 0, "卡达"));

            void SeedFinalLock(int totalUnits, bool open = false)
            {
                lock (fieldGate) revisionField.SetValue(api, 1L);
                var board = Assert.IsType<FieldState>(api.Field);
                Assert.Equal(totalUnits, board.Units.Length);
                var targets = board.Units.Select(unit =>
                    moves.SingleOrDefault(move => move.Operator == unit.Operator) is { } target
                        ? target with { From = unit.Cell }
                        : new PlacementMove(unit.Operator!, unit.Cell, unit.Cell, unit.Dir)).ToArray();
                var capture = MakeCapture(5, "m01", true, false, totalUnits, open, HostApi.BuildRosterSignature(api.GetMatchState()));
                publishMethod.Invoke(api, [1L, finalAdvice with { Moves = targets }, true, null, 5, false, !open, capture, false]);
                Assert.NotNull(lockField.GetValue(api));
            }

            // Missing board evidence must not acquire a lock even if the model returned targets.
            lock (fieldGate) revisionField.SetValue(api, 1L);
            publishMethod.Invoke(api, [1L, finalAdvice, true, null, 5, false, true, MakeCapture(5, "m01", true, false, 2, false, ""), false]);
            Assert.Null(lockField.GetValue(api));
            SeedOriginalBoard();
            SeedFinalLock(totalUnits: 2);
            var acquired = (HostApi.AlphaArkFinalLock?)lockField.GetValue(api);
            Assert.NotNull(acquired);
            Assert.Equal(5, acquired!.Round);
            Assert.Equal("m01", acquired.MapId);
            Assert.Equal(2, acquired.TotalUnits);

            // Non-qualifying capture (e.g. promo offer or unfinished spending) must not lock.
            lock (fieldGate) lockField.SetValue(api, null);
            publishMethod.Invoke(api, [1L, finalAdvice, true, null, 5, false, true, MakeCapture(5, "m01", false, false, 2, false, ""), false]);
            Assert.Null(lockField.GetValue(api));
            publishMethod.Invoke(api, [1L, finalAdvice, true, null, 5, false, true, MakeCapture(5, "m01", true, true, 2, false, ""), false]);
            Assert.Null(lockField.GetValue(api));

            // 2. Re-acquire lock matching live roster signature and verify collapsed update rebases bench-parked unit WITHOUT unlocking.
            SeedFinalLock(totalUnits: 2);
            SeedField(5, "m01", FieldUnitAt("bench", 1, 0, "杰克"), FieldUnitAt("board", 2, 1, "卡达"));
            api.ObserveEconomy(new EconomyReading(5, 0, 2, 6, true));
            api.ObserveEconomy(new EconomyReading(5, 0, 2, 6, true));
            Assert.Equal(0, api.Match.Economy?.Money);
            lock (fieldGate)
            {
                matchRestField.SetValue(api, MakeRest(new EconomyReading(5, 0, 2, 6, true) { FreeRefreshCount = 0 }));
                Assert.True((bool)isLockActiveMethod.Invoke(api, [5, new EconomyReading(5, 0, 2, 6, true) { FreeRefreshCount = 0 }, false])!);
                // Collapsed-shop frames often have Money == null in raw EconomyReading while Match.Economy retains 0.
                Assert.True((bool)isLockActiveMethod.Invoke(api, [5, new EconomyReading(5, null, null, null, true), false])!);
                // When both FreeRefreshCount and RefreshCost are null across economy and _matchRest, fail closed.
                matchRestField.SetValue(api, MakeRest(new EconomyReading(5, 0, 2, 6, true) { FreeRefreshCount = null, RefreshCost = null }));
                Assert.False((bool)isLockActiveMethod.Invoke(api, [5, new EconomyReading(5, 0, 2, 6, true) { FreeRefreshCount = null, RefreshCost = null }, false])!);
                // Restore known-zero free refresh for the subsequent rebase assertion.
                matchRestField.SetValue(api, MakeRest(new EconomyReading(5, 0, 2, 6, true) { FreeRefreshCount = 0 }));
            }
            published.Clear();
            await api.UpdateCollapsedAlphaArkPlacementAsync();

            var lockedNow = (HostApi.AlphaArkFinalLock?)lockField.GetValue(api);
            Assert.NotNull(lockedNow);
            Assert.Equal(moves, lockedNow!.TargetMoves);
            var emitted = Assert.Single(published);
            Assert.Equal("final", emitted.PlacementPhase);
            Assert.Equal("结束回合（已锁定最终站位）", emitted.Action!.Label);
            Assert.Equal(new FieldCell("bench", 1, 0), emitted.Moves![0].From);
            Assert.Equal(new FieldCell("board", 2, 1), emitted.Moves[1].From);

            // Repeating identical live board emits zero duplicate updates (no flicker, no revision bump).
            long revBefore = (long)revisionField.GetValue(api)!;
            published.Clear();
            await api.UpdateCollapsedAlphaArkPlacementAsync();
            Assert.Empty(published);
            Assert.Equal(revBefore, (long)revisionField.GetValue(api)!);

            // 3. Unlock when money > 0.
            lock (fieldGate)
            {
                matchRestField.SetValue(api, MakeRest(new EconomyReading(5, 3, 2, 6, true) { FreeRefreshCount = 0 }));
            }
            await api.UpdateCollapsedAlphaArkPlacementAsync();
            Assert.Null(lockField.GetValue(api));

            // 4. Unlock when TotalUnits/roster changes (e.g. 2 -> 3 newly un-occluded unit after shop collapse).
            SeedOriginalBoard();
            SeedFinalLock(totalUnits: 2);
            lock (fieldGate)
            {
                matchRestField.SetValue(api, MakeRest(new EconomyReading(5, 0, 2, 6, true) { FreeRefreshCount = 0 }));
            }
            SeedField(5, "m01",
                FieldUnitAt("board", 4, 2, "杰克"),
                FieldUnitAt("board", 2, 1, "卡达"),
                FieldUnitAt("board", 0, 0, "慕斯"));
            await api.UpdateCollapsedAlphaArkPlacementAsync();
            Assert.Null(lockField.GetValue(api));

            // 5. Unlock on SetFieldOperator when changed is true.
            SeedFinalLock(totalUnits: 3);
            api.SetFieldOperator(new("board", 0, 0), "烈夏");
            Assert.Null(lockField.GetValue(api));

            // 5b. Lock captured while shop was open unlocks once when shop collapses so full unobstructed board recomputes.
            SeedFinalLock(totalUnits: 3, open: true);
            Assert.NotNull(lockField.GetValue(api));
            lock (fieldGate)
            {
                matchRestField.SetValue(api, MakeRest(new EconomyReading(5, 0, 2, 6, true) { FreeRefreshCount = 0 }));
            }
            await api.UpdateCollapsedAlphaArkPlacementAsync();
            Assert.Null(lockField.GetValue(api));

            // 5c. Lock unlocks when both FreeRefreshCount and RefreshCost are unknown (null/null).
            SeedFinalLock(totalUnits: 3);
            lock (fieldGate)
            {
                matchRestField.SetValue(api, MakeRest(new EconomyReading(5, 0, 2, 6, true) { FreeRefreshCount = null, RefreshCost = null }));
            }
            await api.UpdateCollapsedAlphaArkPlacementAsync();
            Assert.Null(lockField.GetValue(api));

            // 5d. Lock captured while shop was collapsed unlocks when shop opens.
            SeedFinalLock(totalUnits: 3);
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, new EconomyReading(5, 0, 2, 6, true) { FreeRefreshCount = 0 }, main: true, visible: true, []);
            await api.UpdateShopAdviceAsync();
            Assert.Null(lockField.GetValue(api));

            // 6. Unlock on round change.
            SeedOriginalBoard();
            SeedFinalLock(totalUnits: 2);
            await api.ObserveBoardTurn([], DateTimeOffset.UtcNow, new EconomyReading(6, 0, 2, 6, true) { FreeRefreshCount = 0 }, main: true, visible: false, []);
            SeedField(6, "m01", FieldUnitAt("board", 4, 2, "杰克"), FieldUnitAt("board", 2, 1, "卡达"));
            await api.UpdateCollapsedAlphaArkPlacementAsync();
            Assert.Null(lockField.GetValue(api));
        }
        finally
        {
            api.CloseShopAdvice();
            dir.Delete(true);
        }
    }

    [Fact]
    public void AlphaArkRoundMemory_PreventsCrossMapUnknownBenchManualSellGainAndDuplicatePollution()
    {
        // 1. Same-round MapId switch resets fielded/benched masks.
        var mapMemory = new AlphaArkRoundMemory();
        mapMemory.Observe(new FieldState("m01", 5, "t0", [KnownFieldUnit("board", 0, 0, "杰克")], []));
        mapMemory.Observe(new FieldState("m01", 5, "t1",
            [KnownFieldUnit("bench", 1, 0, "杰克")],
            [new FieldEvent("t1", "move", "杰克", new("board", 0, 0), new("bench", 1, 0))]));
        Assert.Single(mapMemory.Snapshot(5).Benched);
        mapMemory.Observe(new FieldState("m02", 5, "t2", [KnownFieldUnit("bench", 1, 0, "杰克")], []));
        Assert.Empty(mapMemory.Snapshot(5).Fielded);
        Assert.Empty(mapMemory.Snapshot(5).Benched);

        // 2. Single-frame unrecognized bench unit must NOT wipe existing _benched mask.
        var unknownBenchMemory = new AlphaArkRoundMemory();
        unknownBenchMemory.Observe(new FieldState("m01", 5, "t0", [KnownFieldUnit("board", 0, 0, "杰克")], []));
        unknownBenchMemory.Observe(new FieldState("m01", 5, "t1",
            [KnownFieldUnit("bench", 1, 0, "杰克")],
            [new FieldEvent("t1", "move", "杰克", new("board", 0, 0), new("bench", 1, 0))]));
        Assert.Single(unknownBenchMemory.Snapshot(5).Benched);
        var unknownBenchUnit = new FieldUnit("bench", 1, 0, 1, Operator: null, Source: "auto") { Status = "unknown" };
        unknownBenchMemory.Observe(new FieldState("m01", 5, "t2", [unknownBenchUnit], []));
        var keptBenched = Assert.Single(unknownBenchMemory.Snapshot(5).Benched);
        Assert.Equal("杰克", keptBenched.Name);

        // 3. Manual board correction or board addition without benchDelta < 0 must NOT mark _fielded.
        var manualMemory = new AlphaArkRoundMemory();
        manualMemory.Observe(new FieldState("m01", 5, "t0", [KnownFieldUnit("bench", 1, 0, "卡达")], []));
        manualMemory.Observe(new FieldState("m01", 5, "t1", [FieldUnitAt("board", 0, 0, "卡达")], []));
        Assert.Empty(manualMemory.Snapshot(5).Fielded);
        manualMemory.Observe(new FieldState("m01", 5, "t2",
            [FieldUnitAt("board", 0, 0, "卡达"), KnownFieldUnit("board", 2, 0, "烈夏")], []));
        Assert.Empty(manualMemory.Snapshot(5).Fielded);

        // 4. Same-frame sell or gain log prevents snapshot diff from misclassifying board->bench.
        var sellGainMemory = new AlphaArkRoundMemory();
        sellGainMemory.Observe(new FieldState("m01", 5, "t0",
            [KnownFieldUnit("board", 0, 0, "杰克"), KnownFieldUnit("board", 1, 0, "慕斯")], []));
        sellGainMemory.Observe(new FieldState("m01", 5, "t1",
            [KnownFieldUnit("bench", 1, 0, "杰克"), KnownFieldUnit("board", 1, 0, "慕斯")],
            [new FieldEvent("t1", "sell", "杰克", new("board", 0, 0), null)]));
        Assert.Empty(sellGainMemory.Snapshot(5).Benched);
        sellGainMemory.Observe(new FieldState("m01", 5, "t2",
            [KnownFieldUnit("bench", 1, 0, "杰克"), KnownFieldUnit("bench", 2, 0, "慕斯")],
            [new FieldEvent("t2", "gain", "慕斯", null, new("bench", 2, 0))]));
        Assert.Empty(sellGainMemory.Snapshot(5).Benched);

        // 5. RemoveMatching preserves the non-matching elite/normal copy when both share the same operator name.
        var dupMemory = new AlphaArkRoundMemory();
        dupMemory.Observe(new FieldState("m01", 5, "t0",
            [KnownFieldUnit("bench", 1, 0, "杰克", elite: false), KnownFieldUnit("bench", 2, 0, "杰克", elite: true)], []));
        // Field normal first, elite second so name-only removal would delete the wrong record.
        dupMemory.Observe(new FieldState("m01", 5, "t1",
            [KnownFieldUnit("board", 1, 0, "杰克", elite: false), KnownFieldUnit("board", 0, 0, "杰克", elite: true)],
            [
                new FieldEvent("t1b", "move", "杰克", new("bench", 2, 0), new("board", 0, 0)),
                new FieldEvent("t1a", "move", "杰克", new("bench", 1, 0), new("board", 1, 0))
            ]));
        Assert.Equal(2, dupMemory.Snapshot(5).Fielded.Length);
        // Snapshot diff benches ONLY the elite copy; normal copy must stay in _fielded.
        dupMemory.Observe(new FieldState("m01", 5, "t2",
            [KnownFieldUnit("board", 1, 0, "杰克", elite: false), KnownFieldUnit("bench", 1, 0, "杰克", elite: true)], []));
        var remainingFielded = Assert.Single(dupMemory.Snapshot(5).Fielded);
        Assert.False(remainingFielded.Elite);
        Assert.Equal(new FieldCell("board", 1, 0), remainingFielded.LastCell);
        var newBenched = Assert.Single(dupMemory.Snapshot(5).Benched);
        Assert.True(newBenched.Elite);
        Assert.Equal(new FieldCell("bench", 1, 0), newBenched.LastCell);
    }

    [Fact]
    public void AlphaArkFieldThrottle_InvalidateScanRollsBackRemainingDeploy()
    {
        var throttle = new AlphaArkFieldThrottle();
        throttle.RecordScan("shopA", remainingDeploy: 3, nowTicks: 100);
        Assert.False(throttle.IsDeployChanged(3));
        Assert.True(throttle.IsDeployChanged(2));

        throttle.RecordScan("shopB", remainingDeploy: 2, nowTicks: 200);
        Assert.False(throttle.IsDeployChanged(2));

        throttle.InvalidateScan();
        Assert.True(throttle.IsDeployChanged(2));
        Assert.False(throttle.IsDeployChanged(3));
        Assert.True(throttle.ShouldScan(fieldRound: 5, economyRound: 5, shopKey: "shopB", remainingDeploy: 3, nowTicks: 250));

        // Rolling back the very first scan restores unset sentinel so no spurious deploy diff fires.
        var fresh = new AlphaArkFieldThrottle();
        fresh.RecordScan("shopFirst", remainingDeploy: 4, nowTicks: 10);
        Assert.True(fresh.IsDeployChanged(3));
        fresh.InvalidateScan();
        Assert.False(fresh.IsDeployChanged(3));
    }

    [Fact]
    public void AlphaArkFinalLock_RosterSignatureAndFreeRefreshZeroContracts()
    {
        MatchState MakeState(MatchUnit[] units, MatchCovenant[]? covenants = null, MatchBagSlot[]? bag = null) => new()
        {
            Units = MatchFact<MatchUnit[]?>.Of(units),
            Covenants = covenants is null ? MatchFact<MatchCovenant[]?>.Unknown : MatchFact<MatchCovenant[]?>.Of(covenants),
            Bag = bag is null ? MatchFact<MatchBagSlot[]?>.Unknown : MatchFact<MatchBagSlot[]?>.Of(bag)
        };

        var hammer = new MatchEquipment { Name = MatchFact<string?>.Of("维式重锤"), Elite = MatchFact<bool?>.Of(false) };
        var covLayers2 = new MatchCovenant { Id = MatchFact<string?>.Of("cov_a"), Layers = MatchFact<int?>.Of(2) };
        var covLayers3 = new MatchCovenant { Id = MatchFact<string?>.Of("cov_a"), Layers = MatchFact<int?>.Of(3) };
        var bagItem = new MatchBagSlot
        {
            Slot = MatchFact<int?>.Of(0),
            Item = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("维式重锤") }),
            Elite = MatchFact<bool?>.Of(false),
            Occluded = MatchFact<bool?>.Of(false)
        };

        string baseSig = HostApi.BuildRosterSignature(MakeState(
            [BoardMatchUnit(0, 0, "杰克", false), BenchMatchUnit(1, "卡达", false)],
            [covLayers2],
            []));

        // Repositioning the same roster keeps signature identical.
        string movedSig = HostApi.BuildRosterSignature(MakeState(
            [BoardMatchUnit(4, 2, "杰克", false), BoardMatchUnit(1, 1, "卡达", false)],
            [covLayers2],
            []));
        Assert.Equal(baseSig, movedSig);

        // Selling a unit changes signature.
        string soldSig = HostApi.BuildRosterSignature(MakeState(
            [BoardMatchUnit(0, 0, "杰克", false)],
            [covLayers2],
            []));
        Assert.NotEqual(baseSig, soldSig);

        // Equipping an item changes signature.
        var equippedJack = BoardMatchUnit(0, 0, "杰克", false) with { Equipment = MatchFact<MatchEquipment[]?>.Of([hammer]) };
        string equippedSig = HostApi.BuildRosterSignature(MakeState(
            [equippedJack, BenchMatchUnit(1, "卡达", false)],
            [covLayers2],
            []));
        Assert.NotEqual(baseSig, equippedSig);

        // Merging to elite changes signature.
        string eliteSig = HostApi.BuildRosterSignature(MakeState(
            [BoardMatchUnit(0, 0, "杰克", true), BenchMatchUnit(1, "卡达", false)],
            [covLayers2],
            []));
        Assert.NotEqual(baseSig, eliteSig);

        // Covenant layer count change changes signature.
        string layerSig = HostApi.BuildRosterSignature(MakeState(
            [BoardMatchUnit(0, 0, "杰克", false), BenchMatchUnit(1, "卡达", false)],
            [covLayers3],
            []));
        Assert.NotEqual(baseSig, layerSig);

        // Bag change changes signature.
        string bagSig = HostApi.BuildRosterSignature(MakeState(
            [BoardMatchUnit(0, 0, "杰克", false), BenchMatchUnit(1, "卡达", false)],
            [covLayers2],
            [bagItem]));
        Assert.NotEqual(baseSig, bagSig);

        Assert.True(HostApi.IsFreeRefreshKnownZero(0, null));
        Assert.True(HostApi.IsFreeRefreshKnownZero(0, 0));
        Assert.True(HostApi.IsFreeRefreshKnownZero(null, 2));
        Assert.False(HostApi.IsFreeRefreshKnownZero(1, 2));
        Assert.False(HostApi.IsFreeRefreshKnownZero(null, 0));
        Assert.False(HostApi.IsFreeRefreshKnownZero(null, null));
    }

    [Fact]
    public void FoldPlacementPlanWithStop_CircuitBreaksOnLayoutTimeout()
    {
        var state = SimpleOpenShopState([BenchMatchUnit(1, "杰克", false), BenchMatchUnit(2, "卡达", false)]);
        var built = AlphaArkShopPolicy.BuildRankRequest(
            state, new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(built.Request);

        var initialTop = ParseJson("""{"kind":"field","uid":100,"logit":2.0}""");
        int rankCalls = 0;
        int layoutCalls = 0;
        var (_, _) = AlphaArkShopPolicy.FoldPlacementPlanWithStop(
            initialTop,
            built,
            req =>
            {
                string op = req["op"]!.GetValue<string>();
                if (op == "layout")
                {
                    layoutCalls++;
                    throw new TimeoutException("simulated layout timeout");
                }
                rankCalls++;
                return rankCalls == 1
                    ? ParseJson("""{"ranked":[{"kind":"field","uid":101,"logit":1.8}]}""")
                    : ParseJson("""{"ranked":[{"kind":"refresh","logit":1.0}]}""");
            },
            maxSteps: 6,
            layoutCache: null,
            variant: "alphaark_alldiy",
            isStale: null,
            budget: null,
            out bool engineFaulted);

        Assert.True(engineFaulted);
        Assert.Equal(1, layoutCalls);
    }

    [Fact]
    public void EnrichBuyIntentAndPlan_AbortsOnInsufficientMoneyOrConsumedUnitWithItems()
    {
        var buyOpTop = ParseJson("""{"kind":"buy","idx":0,"price":2,"logit":1.8}""");

        // Insufficient money returns (null, null, null) without calling engine.
        var poorState = SimpleOpenShopState([BoardMatchUnit(0, 0, "杰克", false)], money: 1);
        var builtPoor = AlphaArkShopPolicy.BuildRankRequest(
            poorState, new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        bool poorEngineCalled = false;
        var (poorIntent, poorDetail, poorSteps) = AlphaArkShopPolicy.EnrichBuyIntentAndPlan(buyOpTop, "buy", builtPoor, _ =>
        {
            poorEngineCalled = true;
            return ParseJson("""{"ranked":[]}""");
        });
        Assert.False(poorEngineCalled);
        Assert.Null(poorIntent);
        Assert.Null(poorDetail);
        Assert.Null(poorSteps);

        // Merge that would consume a bench copy carrying equipment returns (null, null, null) without calling engine.
        var hammer = new MatchEquipment { Name = MatchFact<string?>.Of("维式重锤"), Elite = MatchFact<bool?>.Of(false) };
        var equippedBenchCopy = BenchMatchUnit(1, "卡达", false) with { Equipment = MatchFact<MatchEquipment[]?>.Of([hammer]) };
        var mergeState = SimpleOpenShopState([BoardMatchUnit(0, 0, "卡达", false), equippedBenchCopy], money: 8);
        var builtMerge = AlphaArkShopPolicy.BuildRankRequest(
            mergeState, new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), SampleMetadata());
        bool mergeEngineCalled = false;
        var (mergeIntent, mergeDetail, mergeSteps) = AlphaArkShopPolicy.EnrichBuyIntentAndPlan(buyOpTop, "buy", builtMerge, _ =>
        {
            mergeEngineCalled = true;
            return ParseJson("""{"ranked":[]}""");
        });
        Assert.False(mergeEngineCalled);
        Assert.Null(mergeIntent);
        Assert.Null(mergeDetail);
        Assert.Null(mergeSteps);
    }

    [Fact]
    public void EnrichSellPlan_ReturnsNullWhenSoldUnitHasItems()
    {
        var meta = new AlphaArkModelMetadata
        {
            ValidMaps = ["m03"],
            BossByEnemyKey = [],
            HiddenBossByEnemyKey = [],
            BountiesById = [],
            TacticsById = [],
            ItemsById = [],
            ShopWidthByMode = new() { ["mode_multi_abyss"] = new() { [2] = 5 } },
            SellPricesByOperator = new() { [("杰克", false)] = 1 }
        };
        var hammer = new MatchEquipment { Name = MatchFact<string?>.Of("维式重锤"), Elite = MatchFact<bool?>.Of(false) };
        var equippedBoardJack = BoardMatchUnit(0, 0, "杰克", elite: false) with { Equipment = MatchFact<MatchEquipment[]?>.Of([hammer]) };
        var state = SimpleOpenShopState([equippedBoardJack], money: 1);
        var built = AlphaArkShopPolicy.BuildRankRequest(
            state, new(30, null, null, DeployCap: 3), SampleCatalog(), LoadCovenantIdToName(), meta);
        var sellTop = ParseJson("""{"kind":"sell","uid":200,"logit":2.0}""");

        bool engineCalled = false;
        var steps = AlphaArkShopPolicy.EnrichSellPlan(sellTop, built, meta, _ =>
        {
            engineCalled = true;
            return ParseJson("""{"ranked":[{"kind":"refresh","logit":1.0}]}""");
        });
        Assert.False(engineCalled);
        Assert.Null(steps);
    }

    [Fact]
    public void BuildCardRequest_RejectsNullCardSlot()
    {
        var state = new MatchState
        {
            ModeId = MatchFact<string?>.Of("mode_multi_abyss"),
            Round = MatchFact<int?>.Of(3),
            Level = MatchFact<int?>.Of(2),
            Money = MatchFact<int?>.Of(6),
            MapId = MatchFact<string?>.Of("m01"),
            BossId = MatchFact<string?>.Of("enemy_9013_acstmk"),
            Units = MatchFact<MatchUnit[]?>.Of([BoardMatchUnit(0, 0, "杰克", false)])
        };
        var pageWithNull = new AdaptReading("bounty", [new AdaptChoice("enemyeffect_1", "enemyeffect_1", "", 2), null]);
        var (req, slots, _, fatalReason) = AlphaArkShopPolicy.BuildCardRequest(state, pageWithNull, SampleMetadata());
        Assert.Null(req);
        Assert.Empty(slots);
        Assert.Equal("noReadableCards", fatalReason);
    }

    [Fact]
    public void MapAction_DisambiguatesDuplicateOperatorsAndSetsTargetCell()
    {
        var catalog = new AlphaArkCatalog(
            Operators: new(StringComparer.Ordinal) { "陨星", "杰克", "慕斯" },
            Items: new(StringComparer.Ordinal) { "维式重锤", "随身身份牌" });
        var bag = MatchFact<MatchBagSlot[]?>.Of(
        [
            new()
            {
                Slot = MatchFact<int?>.Of(0),
                Item = MatchFact<MatchEntity?>.Of(new() { Name = MatchFact<string?>.Of("随身身份牌") }),
                Occluded = MatchFact<bool?>.Of(false)
            }
        ]);

        // Case 1: Mixed elite status across board and bench duplicates ("陨星").
        var mixedState = SimpleOpenShopState(
        [
            BoardMatchUnit(1, 1, "陨星", elite: true),  // uid 208 -> 2列2行
            BenchMatchUnit(3, "陨星", elite: false),    // uid 102 -> 整备第3格
            BoardMatchUnit(0, 0, "杰克", elite: false), // uid 200 (single copy)
            BenchMatchUnit(2, "慕斯", elite: false)     // uid 101 (single copy)
        ]) with { Bag = bag };
        var mixedBuilt = AlphaArkShopPolicy.BuildRankRequest(
            mixedState, new(30, null, null, DeployCap: 3), catalog, LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(mixedBuilt.Request);

        var (benchMixed, _) = AlphaArkShopPolicy.MapAction(
            ParseJson("""{"kind":"bench","uid":208}"""), mixedBuilt, null, null!, enrichLayout: false);
        Assert.Equal("下场 陨星（精锐·2列2行）", benchMixed.Label);
        Assert.Equal("陨星", benchMixed.TargetId);
        Assert.Equal(new FieldCell("board", 1, 1), benchMixed.TargetCell);

        var (fieldMixed, _) = AlphaArkShopPolicy.MapAction(
            ParseJson("""{"kind":"field","uid":102}"""), mixedBuilt, null, null!, enrichLayout: false);
        Assert.Equal("上场 陨星（普通·整备第3格）", fieldMixed.Label);
        Assert.Equal("陨星", fieldMixed.TargetId);
        Assert.Equal(new FieldCell("bench", 3, 0), fieldMixed.TargetCell);

        var (sellMixed, _) = AlphaArkShopPolicy.MapAction(
            ParseJson("""{"kind":"sell","uid":208}"""), mixedBuilt, null, null!, enrichLayout: false);
        Assert.Equal("卖出 陨星（精锐·2列2行）", sellMixed.Label);
        Assert.Equal("陨星", sellMixed.TargetId);
        Assert.Equal(new FieldCell("board", 1, 1), sellMixed.TargetCell);

        var (equipMixed, _) = AlphaArkShopPolicy.MapAction(
            ParseJson("""{"kind":"equip","item":300,"target":102}"""), mixedBuilt, null, null!, enrichLayout: false);
        Assert.Equal("装备 随身身份牌 → 陨星（普通·整备第3格）", equipMixed.Label);
        Assert.Equal("陨星", equipMixed.TargetId);
        Assert.Equal(new FieldCell("bench", 3, 0), equipMixed.TargetCell);

        var stopSteps = AlphaArkShopPolicy.BuildStopPlanSteps(
            ParseJson("""{"kind":"sell","uid":208}"""), "sell", mixedBuilt);
        var stopStep = Assert.Single(stopSteps!);
        Assert.Equal("sell", stopStep.Kind);
        Assert.Equal("卖出 陨星（精锐·2列2行）", stopStep.Label);

        // Single-copy operators keep concise labels while still populating TargetCell.
        var (sellSingle, _) = AlphaArkShopPolicy.MapAction(
            ParseJson("""{"kind":"sell","uid":200}"""), mixedBuilt, null, null!, enrichLayout: false);
        Assert.Equal("卖出 杰克", sellSingle.Label);
        Assert.Equal(new FieldCell("board", 0, 0), sellSingle.TargetCell);

        var (fieldSingle, _) = AlphaArkShopPolicy.MapAction(
            ParseJson("""{"kind":"field","uid":101}"""), mixedBuilt, null, null!, enrichLayout: false);
        Assert.Equal("上场 慕斯", fieldSingle.Label);
        Assert.Equal(new FieldCell("bench", 2, 0), fieldSingle.TargetCell);

        // Case 2: Same elite status duplicates omit elite prefix and disambiguate by position only.
        var sameEliteState = SimpleOpenShopState(
        [
            BoardMatchUnit(1, 1, "陨星", elite: false), // uid 208 -> 2列2行
            BoardMatchUnit(4, 2, "陨星", elite: false), // uid 218 -> 5列3行
            BenchMatchUnit(3, "陨星", elite: false)     // uid 102 -> 整备第3格
        ]) with { Bag = bag };
        var sameEliteBuilt = AlphaArkShopPolicy.BuildRankRequest(
            sameEliteState, new(30, null, null, DeployCap: 3), catalog, LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(sameEliteBuilt.Request);

        var (sellSame, _) = AlphaArkShopPolicy.MapAction(
            ParseJson("""{"kind":"sell","uid":208}"""), sameEliteBuilt, null, null!, enrichLayout: false);
        Assert.Equal("卖出 陨星（2列2行）", sellSame.Label);
        Assert.Equal(new FieldCell("board", 1, 1), sellSame.TargetCell);

        var (benchSame, _) = AlphaArkShopPolicy.MapAction(
            ParseJson("""{"kind":"bench","uid":218}"""), sameEliteBuilt, null, null!, enrichLayout: false);
        Assert.Equal("下场 陨星（5列3行）", benchSame.Label);
        Assert.Equal(new FieldCell("board", 4, 2), benchSame.TargetCell);

        var (equipSame, _) = AlphaArkShopPolicy.MapAction(
            ParseJson("""{"kind":"equip","item":300,"target":102}"""), sameEliteBuilt, null, null!, enrichLayout: false);
        Assert.Equal("装备 随身身份牌 → 陨星（整备第3格）", equipSame.Label);
        Assert.Equal(new FieldCell("bench", 3, 0), equipSame.TargetCell);

        // Case 3: Unknown elite on sibling copy must not fabricate an elite/normal prefix.
        var unknownEliteState = SimpleOpenShopState(
        [
            BoardMatchUnit(1, 1, "陨星", elite: true), // uid 208 -> 2列2行
            BenchMatchUnit(3, "陨星", elite: null)     // uid 102 -> unknown elite
        ]);
        var unknownEliteBuilt = AlphaArkShopPolicy.BuildRankRequest(
            unknownEliteState, new(30, null, null, DeployCap: 3), catalog, LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(unknownEliteBuilt.Request);

        var (sellUnknownElite, _) = AlphaArkShopPolicy.MapAction(
            ParseJson("""{"kind":"sell","uid":208}"""), unknownEliteBuilt, null, null!, enrichLayout: false);
        Assert.Equal("卖出 陨星（2列2行）", sellUnknownElite.Label);
        Assert.Equal(new FieldCell("board", 1, 1), sellUnknownElite.TargetCell);
    }

    [Fact]
    public void DescribeAction_DuplicateWithoutCellsUsesEliteQualifierOrPlainName()
    {
        var uidToOp = new Dictionary<int, string> { [208] = "陨星", [102] = "陨星" };
        var request = new JsonObject
        {
            ["board"] = new JsonArray(new JsonObject { ["uid"] = 208, ["name"] = "陨星", ["elite"] = true }),
            ["bench"] = new JsonArray(new JsonObject { ["uid"] = 102, ["name"] = "陨星", ["elite"] = false })
        };

        var (_, _, _, withEliteOnly) = AlphaArkShopPolicy.DescribeAction(
            ParseJson("""{"kind":"sell","uid":208}"""),
            new Dictionary<int, int>(),
            new Dictionary<int, string>(),
            uidToOp,
            new Dictionary<int, string>(),
            uidToCell: null,
            request: request);
        Assert.Equal("卖出 陨星（精锐）", withEliteOnly);

        var (_, _, _, plainNoCellNoReq) = AlphaArkShopPolicy.DescribeAction(
            ParseJson("""{"kind":"sell","uid":208}"""),
            new Dictionary<int, int>(),
            new Dictionary<int, string>(),
            uidToOp,
            new Dictionary<int, string>());
        Assert.Equal("卖出 陨星", plainNoCellNoReq);
    }

    [Theory]
    [InlineData(0, 0, "right", "右", "1列1行")]
    [InlineData(1, 1, "up", "上", "2列2行")]
    [InlineData(4, 2, "left", "左", "5列3行")]
    [InlineData(6, 3, "down", "下", "7列4行")]
    public void FormatFieldLabel_MatchesFormatOperatorRefCoordinateSystem(
        int col, int row, string dir, string expectedDirLabel, string expectedCoord)
    {
        var catalog = new AlphaArkCatalog(
            Operators: new(StringComparer.Ordinal) { "杰克", "陨星" },
            Items: new(StringComparer.Ordinal) { "维式重锤" });

        var fieldState = SimpleOpenShopState([BenchMatchUnit(3, "杰克", elite: false)]);
        var fieldBuilt = AlphaArkShopPolicy.BuildRankRequest(
            fieldState, new(30, null, null, DeployCap: 3, FreeRefreshCount: 0), catalog, LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(fieldBuilt.Request);

        JsonElement FakeEngine(JsonObject req) => req["op"]!.GetValue<string>() == "rank"
            ? ParseJson("""{"ranked":[{"kind":"buy","idx":0,"logit":3.0},{"kind":"field","uid":102,"logit":1.0}]}""")
            : ParseJson($$"""{"plan":[{"uid":102,"cell":[{{col}},{{row}}],"dir":"{{dir}}"}]}""");

        var folded = AlphaArkShopPolicy.FoldPlacementPlan(
            ParseJson("""{"kind":"field","uid":102,"logit":2.2}"""), fieldBuilt, FakeEngine);
        Assert.Equal($"上场 杰克（朝{expectedDirLabel} · {expectedCoord}）", folded.Label);

        int otherCol = col == 0 ? 1 : 0;
        var refState = SimpleOpenShopState(
        [
            BoardMatchUnit(col, row, "陨星", elite: false),
            BoardMatchUnit(otherCol, 0, "陨星", elite: false)
        ]);
        var refBuilt = AlphaArkShopPolicy.BuildRankRequest(
            refState, new(30, null, null, DeployCap: 3), catalog, LoadCovenantIdToName(), SampleMetadata());
        Assert.NotNull(refBuilt.Request);

        int targetUid = 200 + row * 7 + col;
        var (sellRef, _) = AlphaArkShopPolicy.MapAction(
            ParseJson($$"""{"kind":"sell","uid":{{targetUid}}}"""), refBuilt, null, null!, enrichLayout: false);
        Assert.Equal($"卖出 陨星（{expectedCoord}）", sellRef.Label);
    }
}
