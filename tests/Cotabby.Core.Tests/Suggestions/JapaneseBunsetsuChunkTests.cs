using Cotabby.Core.Suggestions;

namespace Cotabby.Core.Tests.Suggestions;

/// <summary>
/// Word-granularity accepts over Japanese take a bunsetsu. The segments below are what the
/// ICU that ships with Windows returns for each sentence, joined with '|'.
/// </summary>
[Collection(SpacelessSegmenter.Collection)]
public sealed class JapaneseBunsetsuChunkTests
{
    [Theory]
    [InlineData(
        "昨日|の|打ち合わせ|の|件|ですが|、|来週|の|月曜日|まで|に|資料|を|まとめ|て|共有|い|た|だけ|ます|で|しょう|か|。",
        "昨日の/打ち合わせの/件ですが、/来週の/月曜日までに/資料を/まとめて/共有いただけますでしょうか。")]
    [InlineData(
        "近所|の|公園|まで|散歩|に|出|かけ|た|。|桜|は|もう|散|り|始め|てい|た|けれど|、|若葉|の|緑|が|ま|ぶ|しく|て|、|ベンチ|に|座|って",
        "近所の/公園まで/散歩に/出かけた。/桜は/もう/散り/始めていたけれど、/若葉の/緑が/まぶしくて、/ベンチに/座って")]
    [InlineData(
        "これ|は|とても|いい|アイデア|だ|と|思い|ます|。|メール|を|送|って|おき|ます|ね|。",
        "これは/とても/いい/アイデアだと/思います。/メールを/送っておきますね。")]
    public void NextChunk_TakesOneBunsetsuPerAccept(string icuSegments, string expectedChunks)
    {
        var text = icuSegments.Replace("|", "");
        var boundaries = new SortedSet<int>();
        int position = 0;
        foreach (var segment in icuSegments.Split('|'))
        {
            position += segment.Length;
            boundaries.Add(position);
        }

        int consumed = 0;
        var previous = AcceptanceChunker.SpacelessWordEnd;
        AcceptanceChunker.SpacelessWordEnd = (tail, start, limit) =>
            boundaries.GetViewBetween(consumed + start + 1, consumed + limit) is { Count: > 0 } view
                ? view.Min - consumed
                : null;
        try
        {
            var chunks = new List<string>();
            while (consumed < text.Length)
            {
                var chunk = AcceptanceChunker.NextChunk(text[consumed..]);
                Assert.NotEmpty(chunk);
                chunks.Add(chunk);
                consumed += chunk.Length;
            }

            Assert.Equal(expectedChunks, string.Join("/", chunks));
        }
        finally
        {
            AcceptanceChunker.SpacelessWordEnd = previous;
        }
    }

    [Fact]
    public void NextChunk_LeavesChineseAtOneWord()
    {
        using var segmenter = new SpacelessSegmenter("你好", "世界");

        Assert.Equal("你好", AcceptanceChunker.NextChunk("你好世界"));
    }

    [Fact]
    public void NextChunk_CapsAnAllHiraganaRun()
    {
        var text = new string('あ', 40);
        using var segmenter = new SpacelessSegmenter("あ");

        Assert.True(AcceptanceChunker.NextChunk(text).Length <= 16);
    }
}
