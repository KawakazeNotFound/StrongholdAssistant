using ASPAssistant.Core.Services;

namespace ASPAssistant.Tests.Services;

public sealed class CardNameMatcherTests
{
    private static readonly string[] SampleCatalog =
    [
        "山",
        "夕",
        "砾",
        "蓝毒",
        "锡人",
        "慕斯",
        "星极",
        "野鬃",
        "云迹",
        "复奏",
        "斯卡蒂",
        "杰克",
        "奥斯塔",
        "罗比菈塔",
        "拉普兰德",
        "不退者之盾",
        "卫戍推荐信",
        "维式重锤",
        "终极维式重锤",
        "Miss.Christine",
        "M3茧甲",
        "萨卡兹穿刺手",
        "异格能天使",
        "甲乙丙",
        "甲乙丁",
    ];

    private readonly CardNameMatcher _matcher = new(SampleCatalog);

    [Theory]
    [InlineData("山", "山")]
    [InlineData("拉普兰德", "拉普兰德")]
    [InlineData("M3茧甲", "M3茧甲")]
    [InlineData("Miss.Christine", "Miss.Christine")]
    [InlineData("  终极维式重锤  ", "终极维式重锤")]
    public void ExactMatches_ReturnCanonicalName(string input, string expected)
    {
        Assert.Equal(expected, _matcher.MatchSingleSlot(input));
    }

    [Theory]
    [InlineData("野繫", "野鬃")]
    [InlineData("野紫", "野鬃")]
    [InlineData("卫成推荐信", "卫戍推荐信")]
    [InlineData("斯卡菜", "斯卡蒂")]
    [InlineData("复泰", "复奏")]
    [InlineData("傑克", "杰克")]
    [InlineData("奧斯塔", "奥斯塔")]
    [InlineData("云边", "云迹")]
    [InlineData("薩卡兹穿刺手", "萨卡兹穿刺手")]
    [InlineData("異格能天使", "异格能天使")]
    public void OcrConfusables_NormalizeToCanonicalName(string input, string expected)
    {
        Assert.Equal(expected, _matcher.MatchSingleSlot(input));
    }

    [Theory]
    [InlineData("入蓝毒", "蓝毒")]
    [InlineData("△锡人", "锡人")]
    [InlineData("4夕5", "夕")]
    [InlineData("M砾X", "砾")]
    public void SlotNoiseArtifacts_AreStrippedBeforeMatching(string input, string expected)
    {
        Assert.Equal(expected, _matcher.MatchSingleSlot(input));
    }

    [Fact]
    public void LongestSubstring_PrefersLongerCatalogEntryAndRejectsLongSentences()
    {
        Assert.Equal("终极维式重锤", _matcher.MatchSingleSlot("品终极维式重锤"));
        Assert.Null(_matcher.MatchSingleSlot("请选购拉普兰德参加本次战斗"));
    }

    [Theory]
    [InlineData("罗比拉塔", "罗比菈塔")]
    [InlineData("拉普兰特", "拉普兰德")]
    [InlineData("不退者之看", "不退者之盾")]
    [InlineData("斯卡帝", "斯卡蒂")]
    public void FuzzyMatch_RecoversSingleCharOcrTypoOnThreePlusCharNames(string input, string expected)
    {
        Assert.Equal(expected, _matcher.MatchSingleSlot(input));
    }

    [Theory]
    [InlineData("砂砾")]
    [InlineData("星熊")]
    [InlineData("幕斯")]
    [InlineData("雪")]
    [InlineData("")]
    public void FuzzyMatch_RejectsOneAndTwoCharGuesses(string input)
    {
        Assert.Null(_matcher.MatchSingleSlot(input));
    }

    [Fact]
    public void FuzzyMatch_RejectsAmbiguousTie()
    {
        Assert.Null(_matcher.MatchSingleSlot("甲乙戊"));
    }

    [Fact]
    public void Normalize_StripsMiddleDotsQuotesAndWhitespace()
    {
        Assert.Equal("打字机", CardNameMatcher.Normalize(" “打 · 字•机・” "));
    }
}
