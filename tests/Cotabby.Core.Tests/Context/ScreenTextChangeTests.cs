using Cotabby.Core.Context;

namespace Cotabby.Core.Tests.Context;

public class ScreenTextChangeTests
{
    private const string Conversation = "明日の打ち合わせは10時からでお願いします。資料は共有フォルダーに置いてあります。確認したら連絡をください。";

    [Fact]
    public void TheWritersOwnTyping_IsSmall() =>
        Assert.True(ScreenTextChange.IsSmall(Conversation, Conversation + "了解です、資料を見てから午前中に返事をします", "了解です、資料を見てから午前中に返事をします"));

    [Fact]
    public void AMovedCaretPositionOrLineBreak_IsSmall() =>
        Assert.True(ScreenTextChange.IsSmall("行 1, 列 1 0 文字 " + Conversation, "行 1,\n列 9 9 文字 " + Conversation, ""));

    [Fact]
    public void TextThatOnlyWentAway_IsSmall() =>
        Assert.True(ScreenTextChange.IsSmall(Conversation, Conversation[..20], ""));

    [Fact]
    public void AnotherConversation_IsNotSmall() =>
        Assert.False(ScreenTextChange.IsSmall(Conversation, "週末の旅行、宿はもう予約した?まだなら駅の近くで探しておくね。食べたい物があったら教えて。", ""));

    [Fact]
    public void AReplyAsLongAsTheRest_IsNotSmall() =>
        Assert.False(ScreenTextChange.IsSmall(
            Conversation, Conversation + "申し訳ない、午前は別件が入ったので午後3時に変えてもらえると助かる。会議室はこちらで押さえ直して、参加者全員へ案内を送る予定。", ""));
}
