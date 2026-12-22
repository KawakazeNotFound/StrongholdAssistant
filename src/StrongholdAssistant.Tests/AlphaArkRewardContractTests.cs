using ASPAssistant.Core.Models;
using ASPAssistant.Core.Services;
using StrongholdAssistant.Host;

namespace StrongholdAssistant.Tests;

public sealed class AlphaArkRewardContractTests
{
    private static readonly AdaptChoice Choice = new("chess_item_5_05_e_a", "", "", 5);
    private static readonly AlphaArkModelMetadata Metadata = new()
    {
        ValidMaps = [], BossByEnemyKey = [], HiddenBossByEnemyKey = [],
        BountiesById = [], TacticsById = [], ItemsById = new() { [Choice.Id] = Choice.Tier!.Value },
        ShopWidthByMode = []
    };

    private static readonly MatchState Economy = new()
    {
        Round = MatchFact<int?>.Of(3), Level = MatchFact<int?>.Of(2),
        Hp = MatchFact<int?>.Of(30), Money = MatchFact<int?>.Of(6)
    };

    [Fact]
    public void OnlyConfirmedUnavailableSlotsAreSkipped()
    {
        var page = new AdaptReading("supply", [null, Choice, Choice], true, [false, false, true]);
        var result = AlphaArkShopPolicy.BuildCardRequest(Economy, page, Metadata);
        Assert.NotNull(result.Request);
        Assert.Equal(2, Assert.Single(result.Slots));
        Assert.Single(result.Request["cards"]!.AsArray());
        Assert.False(result.Request.ContainsKey("board"));
        Assert.False(result.Request.ContainsKey("steps"));
        Assert.Equal("availability", AlphaArkShopPolicy.BuildCardRequest(Economy,
            page with { Availability = [null, false, true] }, Metadata).FatalReason);
        Assert.Equal("noReadableCards", AlphaArkShopPolicy.BuildCardRequest(Economy,
            page with { Availability = [true, false, true] }, Metadata).FatalReason);
        Assert.Equal("noReadableCards", AlphaArkShopPolicy.BuildCardRequest(Economy,
            page with { IsCoop = false }, Metadata).FatalReason);
        Assert.Equal("economy", AlphaArkShopPolicy.BuildCardRequest(Economy with { Hp = MatchFact<int?>.Unknown },
            page, Metadata).FatalReason);
    }

    [Fact]
    public void CardRequestClonesLastSeatWithoutChangingObservedRoundOrCounters()
    {
        var state = Economy with { Units = MatchFact<MatchUnit[]?>.Of([]) };
        var observed = AlphaArkShopPolicy.BuildRankRequest(state, new(30, null, null, Actions: 3, Buys: 1),
            new([], []), new Dictionary<string, string>(), Metadata, "alphaark");
        Assert.NotNull(observed.Request);
        string original = observed.Request.ToJsonString();
        var page = new AdaptReading("supply", [Choice], true, [true]);
        var result = AlphaArkShopPolicy.BuildCardRequest(new MatchState(), page, Metadata, observed);
        Assert.NotNull(result.Request);
        Assert.Equal(3, result.Request["round"]!.GetValue<int>());
        Assert.Equal(3, result.Request["steps"]!.GetValue<int>());
        Assert.Equal(1, result.Request["buys"]!.GetValue<int>());
        Assert.Equal(observed.Request["seed"]!.GetValue<int>(), result.Request["seed"]!.GetValue<int>());
        Assert.Equal(original, observed.Request.ToJsonString());
    }
}
