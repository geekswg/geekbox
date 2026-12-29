using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using Screenbox.Core.Helpers;
using Screenbox.Core.Services;

namespace Screenbox.Core.Tests.Services;

public class EmbeddedLyricsReaderTests
{
    private readonly LyricsService _service = new(null!);

    [Test]
    public async Task Id3v23_UsltUtf8_ReturnsLrcText()
    {
        byte[] tag = BuildId3v23Uslt("eng", "[00:01.00]Hello\n[00:02.00]World", 3);
        using MemoryStream stream = new(tag);

        string? lyrics = EmbeddedLyricsReader.TryReadLyrics(stream);

        await Assert.That(lyrics).IsEqualTo("[00:01.00]Hello\n[00:02.00]World");
        var doc = _service.Parse(lyrics!, "song.mp3");
        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Lines.Count).IsEqualTo(2);
        await Assert.That(doc.Lines[1].Text).IsEqualTo("World");
    }

    [Test]
    public async Task Id3v23_UsltUtf16WithBom_DecodesChinese()
    {
        byte[] lyricsBytes = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("第一句")];
        byte[] payload = [1, .. Encoding.ASCII.GetBytes("chi"), 0xFF, 0xFE, 0x00, 0x00, .. lyricsBytes];
        byte[] tag = BuildId3FrameTag(3, "USLT", payload);
        using MemoryStream stream = new(tag);

        string? lyrics = EmbeddedLyricsReader.TryReadLyrics(stream);

        await Assert.That(lyrics).IsEqualTo("第一句");
    }

    [Test]
    public async Task Id3v24_SyltMilliseconds_ConvertsToTimedLrc()
    {
        using MemoryStream payload = new();
        payload.WriteByte(3); // UTF-8
        payload.Write(Encoding.ASCII.GetBytes("eng"));
        payload.WriteByte(2); // milliseconds
        payload.WriteByte(1); // lyrics
        payload.WriteByte(0); // empty descriptor terminator
        WriteTerminated(payload, "First line", 3);
        payload.Write([0, 0, 0x05, 0xDC]); // 1500 ms
        WriteTerminated(payload, "Second line", 3);
        payload.Write([0, 0, 0x0B, 0xB8]); // 3000 ms

        byte[] tag = BuildId3FrameTag(4, "SYLT", payload.ToArray());
        using MemoryStream stream = new(tag);

        string? lyrics = EmbeddedLyricsReader.TryReadLyrics(stream);

        await Assert.That(lyrics).IsEqualTo("[0:01.500]First line\n[0:03.000]Second line");
        var doc = _service.Parse(lyrics!, "song.mp3");
        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.FindLineIndex(TimeSpan.FromSeconds(1.6))).IsEqualTo(0);
        await Assert.That(doc.FindLineIndex(TimeSpan.FromSeconds(3.1))).IsEqualTo(1);
    }

    [Test]
    public async Task Flac_VorbisCommentLyrics_ReturnsText()
    {
        byte[] block = BuildVorbisComment("LYRICS=[00:02.00]Flac line");
        using MemoryStream flac = new();
        flac.Write(Encoding.ASCII.GetBytes("fLaC"));
        flac.WriteByte(0x84); // last metadata block, type 4 (VORBIS_COMMENT)
        flac.WriteByte((byte)(block.Length >> 16));
        flac.WriteByte((byte)(block.Length >> 8));
        flac.WriteByte((byte)block.Length);
        flac.Write(block);

        string? lyrics = EmbeddedLyricsReader.TryReadLyrics(flac);

        await Assert.That(lyrics).IsEqualTo("[00:02.00]Flac line");
    }

    [Test]
    public async Task OggOpus_OpusTagsLyrics_ReturnsText()
    {
        byte[] head = [.. Encoding.ASCII.GetBytes("OpusHead"), 1, 2, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 0];
        byte[] comment = [.. Encoding.ASCII.GetBytes("OpusTags"), .. BuildVorbisComment("LYRICS=[00:03.00]Opus line")];
        using MemoryStream ogg = new();
        WriteOggPage(ogg, [head, comment]);

        string? lyrics = EmbeddedLyricsReader.TryReadLyrics(ogg);

        await Assert.That(lyrics).IsEqualTo("[00:03.00]Opus line");
    }

    [Test]
    public async Task Mp4_LyricsAtom_ReturnsText()
    {
        byte[] text = Encoding.UTF8.GetBytes("[00:04.00]M4A line");
        using MemoryStream dataPayload = new();
        dataPayload.Write([0, 0, 0, 1]); // UTF-8
        dataPayload.Write([0, 0, 0, 0]); // locale
        dataPayload.Write(text);
        byte[] dataAtom = BuildAtom("data", dataPayload.ToArray());
        byte[] lyrAtom = BuildAtom([0xA9, (byte)'l', (byte)'y', (byte)'r'], dataAtom);
        byte[] ilst = BuildAtom("ilst", lyrAtom);
        byte[] metaPayload = [0, 0, 0, 0, .. ilst];
        byte[] meta = BuildAtom("meta", metaPayload);
        byte[] udta = BuildAtom("udta", meta);
        byte[] moov = BuildAtom("moov", udta);
        byte[] ftyp = BuildAtom("ftyp", Encoding.ASCII.GetBytes("M4A \0\0\0\0"));
        using MemoryStream mp4 = new();
        mp4.Write(ftyp);
        mp4.Write(moov);

        string? lyrics = EmbeddedLyricsReader.TryReadLyrics(mp4);

        await Assert.That(lyrics).IsEqualTo("[00:04.00]M4A line");
    }

    [Test]
    public async Task EmbeddedPlainText_AllowedByParse_ReturnsStaticLine()
    {
        using MemoryStream stream = new(BuildId3v23Uslt("eng", "Just plain lyrics\nSecond line", 3));

        string? lyrics = EmbeddedLyricsReader.TryReadLyrics(stream);
        var doc = _service.Parse(lyrics!, "song.mp3", allowPlainText: true);

        await Assert.That(lyrics).IsEqualTo("Just plain lyrics\nSecond line");
        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Lines.Count).IsEqualTo(1);
        await Assert.That(doc.Lines[0].Timestamp).IsEqualTo(TimeSpan.Zero);
        await Assert.That(doc.Lines[0].Text).IsEqualTo("Just plain lyrics\nSecond line");
        await Assert.That(_service.Parse(lyrics!, "song.mp3")).IsNull();
    }

    private static byte[] BuildId3v23Uslt(string language, string lyrics, int encoding)
    {
        using MemoryStream payload = new();
        payload.WriteByte((byte)encoding);
        payload.Write(Encoding.ASCII.GetBytes(language));
        payload.WriteByte(0); // empty descriptor terminator (single-byte encodings)
        payload.Write(Encoding.UTF8.GetBytes(lyrics));
        return BuildId3FrameTag(3, "USLT", payload.ToArray());
    }

    private static byte[] BuildId3FrameTag(int major, string id, byte[] payload)
    {
        using MemoryStream frames = new();
        frames.Write(Encoding.ASCII.GetBytes(id));
        if (major == 4)
        {
            frames.Write(EncodeSynchsafe(payload.Length));
        }
        else
        {
            frames.Write(ToBigEndian(payload.Length));
        }

        frames.Write([0, 0]);
        frames.Write(payload);

        byte[] frameData = frames.ToArray();
        int size = frameData.Length;
        byte[] header = [
            (byte)'I', (byte)'D', (byte)'3', (byte)major, 0, 0,
            (byte)((size >> 21) & 0x7F), (byte)((size >> 14) & 0x7F),
            (byte)((size >> 7) & 0x7F), (byte)(size & 0x7F)
        ];

        byte[] result = new byte[header.Length + frameData.Length];
        header.CopyTo(result, 0);
        frameData.CopyTo(result, header.Length);
        return result;
    }

    private static byte[] BuildVorbisComment(string comment)
    {
        byte[] vendor = Encoding.ASCII.GetBytes("GeekBox");
        byte[] value = Encoding.UTF8.GetBytes(comment);
        using MemoryStream block = new();
        block.Write(ToLittleEndian((uint)vendor.Length));
        block.Write(vendor);
        block.Write(ToLittleEndian(1));
        block.Write(ToLittleEndian((uint)value.Length));
        block.Write(value);
        return block.ToArray();
    }

    private static void WriteOggPage(Stream stream, byte[][] packets)
    {
        using MemoryStream lacing = new();
        using MemoryStream payload = new();
        foreach (byte[] packet in packets)
        {
            int remaining = packet.Length;
            while (remaining >= 255)
            {
                lacing.WriteByte(255);
                remaining -= 255;
            }

            lacing.WriteByte((byte)remaining);
            payload.Write(packet);
        }

        byte[] header = new byte[27];
        Encoding.ASCII.GetBytes("OggS").CopyTo(header, 0);
        header[26] = (byte)lacing.Length;
        stream.Write(header);
        stream.Write(lacing.ToArray());
        stream.Write(payload.ToArray());
    }

    private static byte[] BuildAtom(string type, byte[] payload)
    {
        return BuildAtom(Encoding.ASCII.GetBytes(type), payload);
    }

    private static byte[] BuildAtom(byte[] type, byte[] payload)
    {
        using MemoryStream atom = new();
        atom.Write(ToBigEndian(8 + payload.Length));
        atom.Write(type);
        atom.Write(payload);
        return atom.ToArray();
    }

    private static void WriteTerminated(MemoryStream stream, string text, int encoding)
    {
        if (encoding == 3)
        {
            stream.Write(Encoding.UTF8.GetBytes(text));
            stream.WriteByte(0);
        }
        else
        {
            stream.Write(Encoding.Unicode.GetBytes(text));
            stream.Write([0, 0]);
        }
    }

    private static byte[] ToBigEndian(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] ToLittleEndian(uint value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] EncodeSynchsafe(int value)
    {
        return [
            (byte)((value >> 21) & 0x7F),
            (byte)((value >> 14) & 0x7F),
            (byte)((value >> 7) & 0x7F),
            (byte)(value & 0x7F)
        ];
    }
}
