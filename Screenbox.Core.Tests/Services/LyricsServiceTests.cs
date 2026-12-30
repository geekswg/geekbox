using System;
using System.Threading.Tasks;
using Screenbox.Core.Services;

namespace Screenbox.Core.Tests.Services;

public class LyricsServiceTests
{
    private readonly LyricsService _service = new(null!);

    [Test]
    public async Task Parse_StandardLrc_ReturnsTimedLines()
    {
        const string lrc = """
            [ti:Song]
            [ar:Artist]
            [00:01.00]First line
            [00:02.50]Second line
            [00:05.00]
            """;

        var doc = _service.Parse(lrc, "song.lrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Title).IsEqualTo("Song");
        await Assert.That(doc.Artist).IsEqualTo("Artist");
        await Assert.That(doc.Lines.Count).IsEqualTo(3);
        await Assert.That(doc.Lines[0].Timestamp).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(doc.Lines[0].Text).IsEqualTo("First line");
        await Assert.That(doc.Lines[1].Timestamp).IsEqualTo(TimeSpan.FromMilliseconds(2500));
        await Assert.That(doc.Lines[2].Text).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task Parse_MultipleTimestampsAndOffset_CreatesLinePerTimestamp()
    {
        const string lrc = """
            [offset:500]
            [00:10.00][00:20.00]Repeated line
            """;

        var doc = _service.Parse(lrc, "song.lrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Offset).IsEqualTo(TimeSpan.FromMilliseconds(500));
        await Assert.That(doc.Lines.Count).IsEqualTo(2);
        await Assert.That(doc.Lines[0].Timestamp).IsEqualTo(TimeSpan.FromMilliseconds(10500));
        await Assert.That(doc.Lines[1].Timestamp).IsEqualTo(TimeSpan.FromMilliseconds(20500));
        await Assert.That(doc.Lines[1].Text).IsEqualTo("Repeated line");
    }

    [Test]
    public async Task FindLineIndex_ReturnsActiveLine()
    {
        var doc = _service.Parse("[00:01.00]A\n[00:03.00]B\n[00:06.00]C", "song.lrc");
        await Assert.That(doc).IsNotNull();

        await Assert.That(doc!.FindLineIndex(TimeSpan.Zero)).IsEqualTo(-1);
        await Assert.That(doc.FindLineIndex(TimeSpan.FromSeconds(1))).IsEqualTo(0);
        await Assert.That(doc.FindLineIndex(TimeSpan.FromSeconds(2.9))).IsEqualTo(0);
        await Assert.That(doc.FindLineIndex(TimeSpan.FromSeconds(3))).IsEqualTo(1);
        await Assert.That(doc.FindLineIndex(TimeSpan.FromSeconds(10))).IsEqualTo(2);
    }

    [Test]
    public async Task Parse_NoTimestamps_ReturnsNull()
    {
        await Assert.That(_service.Parse("Just plain text", "song.lrc")).IsNull();
    }

    [Test]
    public async Task Parse_StandardLrc_HasNoWordTiming()
    {
        var doc = _service.Parse("[00:01.00]Hello\n[00:02.00]World", "song.lrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.HasWordTiming).IsFalse();
        await Assert.That(doc.Lines[0].HasWordTiming).IsFalse();
        await Assert.That(doc.Lines[0].Words).IsNull();
    }

    [Test]
    public async Task Parse_EnhancedLrc_BuildsWordTimeline()
    {
        const string lrc = """
            [00:01.00]<00:01.00>Hello <00:01.50>bright <00:02.00>world<00:02.60>
            [00:03.00]Plain next line
            """;

        var doc = _service.Parse(lrc, "song.lrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.HasWordTiming).IsTrue();
        await Assert.That(doc.Lines.Count).IsEqualTo(2);

        var first = doc.Lines[0];
        await Assert.That(first.Text).IsEqualTo("Hello bright world");
        await Assert.That(first.HasWordTiming).IsTrue();
        await Assert.That(first.Words!.Count).IsEqualTo(3);
        await Assert.That(first.Words[0].Text).IsEqualTo("Hello ");
        await Assert.That(first.Words[0].Start).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(first.Words[0].End).IsEqualTo(TimeSpan.FromMilliseconds(1500));
        await Assert.That(first.Words[1].Text).IsEqualTo("bright ");
        await Assert.That(first.Words[1].Start).IsEqualTo(TimeSpan.FromMilliseconds(1500));
        await Assert.That(first.Words[1].End).IsEqualTo(TimeSpan.FromSeconds(2));
        await Assert.That(first.Words[2].Text).IsEqualTo("world");
        await Assert.That(first.Words[2].End).IsEqualTo(TimeSpan.FromMilliseconds(2600));

        // Plain lines in the same document keep line-level timing (auto switch per line).
        await Assert.That(doc.Lines[1].HasWordTiming).IsFalse();
        await Assert.That(doc.Lines[1].Text).IsEqualTo("Plain next line");
    }

    [Test]
    public async Task Parse_Yrc_BuildsWordTimelineFromMilliseconds()
    {
        const string yrc = """
            [1000,2400](1000,500,0)Hel(1500,500,0)lo (2000,400,0)world
            [4000,1000](4000,1000,0)Next
            """;

        var doc = _service.Parse(yrc, "song.yrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.HasWordTiming).IsTrue();
        await Assert.That(doc.Lines.Count).IsEqualTo(2);

        var first = doc.Lines[0];
        await Assert.That(first.Timestamp).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(first.Text).IsEqualTo("Hello world");
        await Assert.That(first.Words!.Count).IsEqualTo(3);
        await Assert.That(first.Words[0].Text).IsEqualTo("Hel");
        await Assert.That(first.Words[0].End).IsEqualTo(TimeSpan.FromMilliseconds(1500));
        await Assert.That(first.Words[1].Text).IsEqualTo("lo ");
        await Assert.That(first.Words[2].Text).IsEqualTo("world");
        await Assert.That(first.Words[2].End).IsEqualTo(TimeSpan.FromMilliseconds(2400));

        await Assert.That(doc.Lines[1].Timestamp).IsEqualTo(TimeSpan.FromSeconds(4));
        await Assert.That(doc.Lines[1].Words!.Count).IsEqualTo(1);
        await Assert.That(doc.Lines[1].Words![0].End).IsEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Parse_BilingualLrc_FoldsTranslationIntoLine()
    {
        const string lrc = """
            [00:01.00]Hiding from the rain and snow
            [00:01.00]藏身于雨雪之中
            [00:05.00]Trying to forget but I won't let go
            [00:05.00]努力忘记 但我怎能就这样离去
            """;

        var doc = _service.Parse(lrc, "song.lrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Lines.Count).IsEqualTo(2);
        await Assert.That(doc.Lines[0].Text).IsEqualTo("Hiding from the rain and snow");
        await Assert.That(doc.Lines[0].Translation).IsEqualTo("藏身于雨雪之中");
        await Assert.That(doc.Lines[0].HasTranslation).IsTrue();
        await Assert.That(doc.Lines[1].Text).IsEqualTo("Trying to forget but I won't let go");
        await Assert.That(doc.Lines[1].Translation).IsEqualTo("努力忘记 但我怎能就这样离去");
        await Assert.That(doc.Lines[0].Timestamp).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(doc.Lines[1].Timestamp).IsEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Parse_PlainLrc_HasNoTranslation()
    {
        var doc = _service.Parse("[00:01.00]Hello\n[00:03.00]World", "song.lrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Lines[0].Translation).IsNull();
        await Assert.That(doc.Lines[0].HasTranslation).IsFalse();
    }

    [Test]
    public async Task Parse_BilingualEnhancedLrc_KeepsWordTimingOnMainLine()
    {
        const string lrc = """
            [00:01.00]<00:01.00>Hello <00:01.50>world<00:02.00>
            [00:01.00]你好世界
            [00:04.00]<00:04.00>Next <00:04.40>line
            [00:04.00]下一句
            """;

        var doc = _service.Parse(lrc, "song.lrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Lines.Count).IsEqualTo(2);

        var first = doc.Lines[0];
        await Assert.That(first.HasWordTiming).IsTrue();
        await Assert.That(first.Text).IsEqualTo("Hello world");
        await Assert.That(first.Translation).IsEqualTo("你好世界");
        await Assert.That(first.Words!.Count).IsEqualTo(2);
        await Assert.That(first.Words[1].End).IsEqualTo(TimeSpan.FromSeconds(2));
        await Assert.That(doc.Lines[1].HasWordTiming).IsTrue();
        await Assert.That(doc.Lines[1].Translation).IsEqualTo("下一句");
    }

    [Test]
    public async Task Parse_BilingualYrc_FoldsTranslationLine()
    {
        const string yrc = """
            [1000,2400](1000,500,0)Hel(1500,500,0)lo (2000,400,0)world
            [1000,2400]你好世界
            """;

        var doc = _service.Parse(yrc, "song.yrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Lines.Count).IsEqualTo(1);
        await Assert.That(doc.Lines[0].HasWordTiming).IsTrue();
        await Assert.That(doc.Lines[0].Text).IsEqualTo("Hello world");
        await Assert.That(doc.Lines[0].Translation).IsEqualTo("你好世界");
    }

    [Test]
    public async Task Parse_BilingualWithSmallOffset_MergesAndDropsDuplicateText()
    {
        const string lrc = """
            [00:01.00]Original line
            [00:01.08]Translation line
            [00:01.09]Original line
            """;

        var doc = _service.Parse(lrc, "song.lrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Lines.Count).IsEqualTo(1);
        await Assert.That(doc.Lines[0].Text).IsEqualTo("Original line");
        await Assert.That(doc.Lines[0].Translation).IsEqualTo("Translation line");
    }

    [Test]
    public async Task Parse_EnhancedLrc_WithLongInstrumentalGap_DoesNotStretchLastWord()
    {
        const string lrc = """
            [00:01.00]<00:01.00>First <00:01.40>line<00:01.90>
            [00:10.00]<00:10.00>Next <00:10.40>line<00:10.90>
            """;

        var doc = _service.Parse(lrc, "song.lrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Lines[0].Words![^1].End).IsEqualTo(TimeSpan.FromMilliseconds(1900));
        await Assert.That(doc.Lines[0].End).IsEqualTo(TimeSpan.FromMilliseconds(1900));
        await Assert.That(doc.GetSungEndMs(0)).IsEqualTo(1900);
        await Assert.That(doc.IsInstrumentalGap(TimeSpan.FromSeconds(6), out int completed)).IsTrue();
        await Assert.That(completed).IsEqualTo(0);
        await Assert.That(doc.IsInstrumentalGap(TimeSpan.FromSeconds(10.5), out _)).IsFalse();
    }

    [Test]
    public async Task Parse_EnhancedLrc_WithoutClosingTag_CapsLastWordBeforeGap()
    {
        const string lrc = """
            [00:01.00]<00:01.00>First <00:01.40>line
            [00:12.00]<00:12.00>After <00:12.40>interlude
            """;

        var doc = _service.Parse(lrc, "song.lrc");

        await Assert.That(doc).IsNotNull();
        // Earlier word pace is 400ms, so the last word must end around 1.8s, not 12s.
        await Assert.That(doc!.Lines[0].Words![^1].End).IsEqualTo(TimeSpan.FromMilliseconds(1800));
        await Assert.That(doc.GetSungEndMs(0)).IsEqualTo(1800);
        await Assert.That(doc.IsInstrumentalGap(TimeSpan.FromSeconds(5), out int completed)).IsTrue();
        await Assert.That(completed).IsEqualTo(0);
    }

    [Test]
    public async Task Parse_Yrc_WithMissingLastDuration_CapsLastWordBeforeGap()
    {
        const string yrc = """
            [1000,1800](1000,400,0)Hel(1400,0,0)lo
            [10000,1800](10000,400,0)Next
            """;

        var doc = _service.Parse(yrc, "song.yrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Lines[0].Words![^1].End).IsEqualTo(TimeSpan.FromMilliseconds(1800));
        await Assert.That(doc.GetSungEndMs(0)).IsEqualTo(1800);
        await Assert.That(doc.IsInstrumentalGap(TimeSpan.FromSeconds(5), out int completed)).IsTrue();
        await Assert.That(completed).IsEqualTo(0);
    }

    [Test]
    public async Task Parse_PlainLrc_WithLongInstrumentalGap_BoundsLineDuration()
    {
        const string lrc = """
            [00:01.00]唱完这一句
            [00:12.00]间奏之后下一句
            """;

        var doc = _service.Parse(lrc, "song.lrc");

        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Lines[0].HasWordTiming).IsFalse();
        await Assert.That(doc.Lines[0].End).IsNotNull();
        await Assert.That(doc.Lines[0].End!.Value.TotalMilliseconds).IsLessThan(4000);
        await Assert.That(doc.GetSungEndMs(0)).IsEqualTo((long)doc.Lines[0].End!.Value.TotalMilliseconds);
        await Assert.That(doc.IsInstrumentalGap(TimeSpan.FromSeconds(6), out int completed)).IsTrue();
        await Assert.That(completed).IsEqualTo(0);
    }
}
