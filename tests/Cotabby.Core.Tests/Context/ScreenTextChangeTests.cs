using Cotabby.Core.Context;

namespace Cotabby.Core.Tests.Context;

public class ScreenTextChangeTests
{
    private const string Conversation = "明日の打ち合わせは10時からでお願いします。資料は共有フォルダーに置いてあります。確認したら連絡をください。";

    [Fact]
    public void TheWritersOwnTyping_IsSmall() =>
        Assert.True(ScreenTextChange.IsSmall(Conversation, Conversation + "了解です、資料を見てから午前中に返事をします", "了解です、資料を見てから午前中に返事をします"));

    // What recognition made of Notepad and the sentence just accepted into it.
    private const string AcceptedText = "今月の売上を振り返ると、新規の問い合わせは増えたものの成約率が落ちているので、まずはLPのCVRを計測して、どの導線で離脱しているかを特定したいです。";
    private const string Misread = "今 月 の 売 上 を り 返 る と 新 規 の 間 い 合 せ は に え た モ の の 約 翠 が 第 ち て い る の で ま す は し の を 測 し て ど の 壕 で 新 説 し て い る か を 特 定 し に い で す";
    private const string Window = "ー タ イ ト ル\n万 イ ル 編 第 表 示\nテ ス ト";

    [Fact]
    public void TheWritersOwnTextReadWithMistakes_IsSmall() =>
        Assert.True(ScreenTextChange.IsSmall(Window, $"{Window}\n{Misread}\n行 列 新", AcceptedText));

    [Fact]
    public void AnotherConversationAboveTheWritersOwnText_IsNotSmall() =>
        Assert.False(ScreenTextChange.IsSmall(
            Window, $"{Window}\n週末の旅行、宿はもう予約した?まだなら駅の近くで探しておくね。\n{Misread}", AcceptedText));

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
