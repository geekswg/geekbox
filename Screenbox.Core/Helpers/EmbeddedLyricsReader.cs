using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Screenbox.Core.Helpers;

/// <summary>
/// Reads lyrics embedded in common audio container tags:
/// ID3v2 (MP3/WAV), Vorbis comments (FLAC/OGG/Opus) and MP4/M4A <c>©lyr</c> atoms.
/// Returns the raw lyrics text (LRC or plain text) or <see langword="null"/> when absent.
/// </summary>
public static class EmbeddedLyricsReader
{
    private const int MaxTagBytes = 16 * 1024 * 1024;
    private const int MaxOggScanBytes = 4 * 1024 * 1024;

    private static readonly HashSet<string> LyricsCommentKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "LYRICS", "LYRIC", "UNSYNCEDLYRICS", "UNSYNCED LYRICS", "SYNCEDLYRICS", "SYNCED LYRICS"
    };

    private static readonly HashSet<string> LyricsDescriptionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "LYRICS", "LYRIC", "UNSYNCEDLYRICS", "UNSYNCED LYRICS", "SYNCEDLYRICS", "SYNCED LYRICS", "LRC"
    };

    /// <summary>
    /// Attempts to read embedded lyrics from <paramref name="stream"/>.
    /// The stream must be readable and seekable.
    /// </summary>
    public static string? TryReadLyrics(Stream stream, CancellationToken cancellationToken = default)
    {
        if (stream is null || !stream.CanRead || !stream.CanSeek) return null;

        try
        {
            stream.Position = 0;
            byte[] header = new byte[12];
            int read = ReadFully(stream, header, 0, header.Length);
            if (read < 4) return null;

            if (header[0] == 'I' && header[1] == 'D' && header[2] == '3')
            {
                stream.Position = 0;
                string? id3Lyrics = ReadId3v2(stream, cancellationToken, out long tagEnd);
                if (!string.IsNullOrWhiteSpace(id3Lyrics)) return id3Lyrics;

                // Some FLAC files carry a leading ID3v2 tag before the native stream marker.
                if (tagEnd > 0 && tagEnd < stream.Length)
                {
                    stream.Position = tagEnd;
                    byte[] flacMagic = new byte[4];
                    if (ReadFully(stream, flacMagic, 0, 4) == 4 &&
                        flacMagic[0] == 'f' && flacMagic[1] == 'L' && flacMagic[2] == 'a' && flacMagic[3] == 'C')
                    {
                        return ReadFlac(stream, cancellationToken);
                    }
                }

                return null;
            }

            stream.Position = 0;
            if (header[0] == 'f' && header[1] == 'L' && header[2] == 'a' && header[3] == 'C')
            {
                return ReadFlac(stream, cancellationToken);
            }

            if (header[0] == 'O' && header[1] == 'g' && header[2] == 'g' && header[3] == 'S')
            {
                return ReadOgg(stream, cancellationToken);
            }

            if (header[4] == 'f' && header[5] == 't' && header[6] == 'y' && header[7] == 'p')
            {
                return ReadMp4(stream, cancellationToken);
            }

            if (header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F')
            {
                return ReadRiff(stream, cancellationToken);
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or InvalidDataException or DecoderFallbackException)
        {
            return null;
        }
    }

    #region ID3v2

    private static string? ReadId3v2(Stream stream, CancellationToken cancellationToken, out long tagEnd)
    {
        tagEnd = 0;
        long start = stream.Position;
        byte[] header = new byte[10];
        if (ReadFully(stream, header, 0, header.Length) != header.Length) return null;
        if (header[0] != 'I' || header[1] != 'D' || header[2] != '3') return null;

        int major = header[3];
        if (major < 2 || major > 4) return null;

        byte flags = header[5];
        int size = ReadSynchsafe(header, 6);
        tagEnd = start + 10 + size;
        if (size <= 0 || size > MaxTagBytes) return null;

        cancellationToken.ThrowIfCancellationRequested();
        byte[] tag = new byte[size];
        if (ReadFully(stream, tag, 0, size) != size) return null;

        if ((flags & 0x80) != 0)
        {
            tag = Deunsynchronize(tag);
        }

        return ParseId3Frames(tag, major, flags);
    }

    private static string? ParseId3Frames(byte[] tag, int major, byte flags)
    {
        int pos = 0;
        if ((flags & 0x40) != 0 && tag.Length >= 4)
        {
            // Extended header.
            if (major == 3)
            {
                int extSize = (int)ReadBE32(tag, 0);
                pos = 4 + extSize;
            }
            else if (major == 4)
            {
                int extSize = ReadSynchsafe(tag, 0);
                pos = extSize >= 6 ? extSize : Math.Min(tag.Length, 4 + extSize);
            }
        }

        int headerSize = major == 2 ? 6 : 10;
        string? synced = null;
        string? unsynced = null;
        string? user = null;

        while (pos + headerSize <= tag.Length)
        {
            if (tag[pos] == 0) break;

            string id;
            int frameSize;
            int formatFlags = 0;

            if (major == 2)
            {
                id = Encoding.ASCII.GetString(tag, pos, 3);
                frameSize = (tag[pos + 3] << 16) | (tag[pos + 4] << 8) | tag[pos + 5];
            }
            else
            {
                id = Encoding.ASCII.GetString(tag, pos, 4);
                frameSize = major == 4 ? ReadSynchsafe(tag, pos + 4) : (int)ReadBE32(tag, pos + 4);
                formatFlags = tag[pos + 9];
            }

            if (!IsValidFrameId(id)) break;
            int dataStart = pos + headerSize;
            if (frameSize <= 0 || dataStart + frameSize > tag.Length) break;

            int payloadStart = dataStart;
            int payloadLength = frameSize;
            bool skip = false;

            if (major == 4)
            {
                // Grouping identity, compression, encryption, unsynchronisation, data length indicator.
                if ((formatFlags & 0x40) != 0) { payloadStart++; payloadLength--; }
                if ((formatFlags & 0x08) != 0 || (formatFlags & 0x04) != 0) skip = true;
                if ((formatFlags & 0x01) != 0) { payloadStart += 4; payloadLength -= 4; }
            }
            else if (major == 3)
            {
                // Compression, encryption, grouping identity.
                if ((formatFlags & 0x80) != 0 || (formatFlags & 0x40) != 0) skip = true;
                if ((formatFlags & 0x20) != 0) { payloadStart++; payloadLength--; }
            }

            if (!skip && payloadLength > 0 && payloadStart >= 0 && payloadStart + payloadLength <= tag.Length)
            {
                byte[] payload = new byte[payloadLength];
                Array.Copy(tag, payloadStart, payload, 0, payloadLength);

                if (major == 4 && (formatFlags & 0x02) != 0)
                {
                    payload = Deunsynchronize(payload);
                }

                switch (id)
                {
                    case "USLT":
                    case "ULT":
                        if (unsynced is null)
                        {
                            unsynced = NormalizeLyricsText(ParseUnsynchronizedLyrics(payload));
                        }
                        break;
                    case "SYLT":
                    case "SLT":
                        if (synced is null)
                        {
                            synced = NormalizeLyricsText(ParseSynchronizedLyrics(payload));
                        }
                        break;
                    case "TXXX":
                    case "TXX":
                        if (user is null)
                        {
                            user = NormalizeLyricsText(ParseUserTextLyrics(payload));
                        }
                        break;
                }
            }

            pos = dataStart + frameSize;
        }

        return synced ?? unsynced ?? user;
    }

    private static bool IsValidFrameId(string id)
    {
        foreach (char c in id)
        {
            if (!((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))) return false;
        }

        return id.Length > 0;
    }

    private static string? ParseUnsynchronizedLyrics(byte[] data)
    {
        if (data.Length < 5) return null;
        int encoding = data[0] is >= 0 and <= 3 ? data[0] : 0;
        int textStart = FindTerminatedEnd(data, 4, encoding, data.Length);
        if (textStart < 0 || textStart > data.Length) return null;
        return DecodeBytes(data.AsSpan(textStart), encoding);
    }

    private static string? ParseUserTextLyrics(byte[] data)
    {
        if (data.Length < 2) return null;
        int encoding = data[0] is >= 0 and <= 3 ? data[0] : 0;
        int valueStart = FindTerminatedEnd(data, 1, encoding, data.Length);
        if (valueStart < 0 || valueStart > data.Length) return null;
        string description = DecodeBytes(data.AsSpan(1, Math.Max(0, valueStart - 1 - NullTerminatorLength(data, 1, encoding))), encoding);
        if (!LyricsDescriptionKeys.Contains(description.Trim('\0', ' ', '\t'))) return null;
        return DecodeBytes(data.AsSpan(valueStart), encoding);
    }

    private static string? ParseSynchronizedLyrics(byte[] data)
    {
        if (data.Length < 7) return null;
        int encoding = data[0] is >= 0 and <= 3 ? data[0] : 0;
        byte timestampFormat = data[4];
        // 1 = MPEG frames, 2 = milliseconds. Only millisecond timestamps map cleanly to LRC.
        if (timestampFormat != 2) return null;

        int pos = FindTerminatedEnd(data, 6, encoding, data.Length);
        if (pos < 0 || pos > data.Length) return null;

        StringBuilder builder = new();
        while (pos < data.Length)
        {
            int textEnd = FindTerminatedEnd(data, pos, encoding, data.Length);
            if (textEnd < 0 || textEnd + 4 > data.Length) break;
            int timestampMs = (int)ReadBE32(data, textEnd);
            string text = DecodeBytes(data.AsSpan(pos, textEnd - NullTerminatorLength(data, pos, encoding) - pos), encoding);
            if (!string.IsNullOrWhiteSpace(text))
            {
                TimeSpan time = TimeSpan.FromMilliseconds(Math.Max(0, timestampMs));
                builder.Append('[')
                    .Append((int)time.TotalMinutes)
                    .Append(':')
                    .Append(time.Seconds.ToString("00"))
                    .Append('.')
                    .Append(time.Milliseconds.ToString("000"))
                    .Append(']')
                    .AppendLine(text.Trim('\0', '\r', '\n'));
            }

            pos = textEnd + 4;
        }

        return builder.Length > 0 ? builder.ToString() : null;
    }

    private static int FindTerminatedEnd(byte[] data, int start, int encoding, int limit)
    {
        if (start >= limit) return -1;

        if (encoding == 1 || encoding == 2)
        {
            for (int i = start; i + 1 < limit; i += 2)
            {
                if (data[i] == 0 && data[i + 1] == 0) return i + 2;
            }
        }
        else
        {
            for (int i = start; i < limit; i++)
            {
                if (data[i] == 0) return i + 1;
            }
        }

        return -1;
    }

    private static int NullTerminatorLength(byte[] data, int start, int encoding)
    {
        if (encoding != 1 && encoding != 2) return 1;
        // A BOM at the very start is part of the string, not the terminator.
        return start >= 0 && start < data.Length ? 2 : 0;
    }

    private static string DecodeBytes(ReadOnlySpan<byte> data, int encoding)
    {
        if (data.IsEmpty) return string.Empty;

        switch (encoding)
        {
            case 3:
                return CleanText(Encoding.UTF8.GetString(data));
            case 1:
                if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
                    return CleanText(Encoding.Unicode.GetString(data[2..]));
                if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
                    return CleanText(Encoding.BigEndianUnicode.GetString(data[2..]));
                return CleanText(Encoding.Unicode.GetString(data));
            case 2:
                return CleanText(Encoding.BigEndianUnicode.GetString(data));
            default:
                return CleanText(DecodeLegacyText(data));
        }
    }

    private static string DecodeLegacyText(ReadOnlySpan<byte> data)
    {
        bool allAscii = true;
        foreach (byte b in data)
        {
            if (b >= 0x80)
            {
                allAscii = false;
                break;
            }
        }

        if (allAscii) return Encoding.ASCII.GetString(data);

        try
        {
            return new UTF8Encoding(false, true).GetString(data);
        }
        catch (DecoderFallbackException)
        {
            // Not UTF-8; continue with legacy encodings.
        }

        // Chinese ID3 tags are frequently encoded as GBK while declaring ISO-8859-1.
        try
        {
            string gb = Encoding.GetEncoding(936).GetString(data);
            if (ContainsCjk(gb)) return gb;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            // Code page provider unavailable.
        }

        return Encoding.Latin1.GetString(data);
    }

    private static bool ContainsCjk(string text)
    {
        foreach (char c in text)
        {
            if (c is >= '\u3400' and <= '\u9FFF') return true;
        }

        return false;
    }

    private static byte[] Deunsynchronize(byte[] data)
    {
        using MemoryStream output = new(data.Length);
        for (int i = 0; i < data.Length; i++)
        {
            output.WriteByte(data[i]);
            if (data[i] == 0xFF && i + 1 < data.Length && data[i + 1] == 0x00)
            {
                i++;
            }
        }

        return output.ToArray();
    }

    #endregion

    #region FLAC / Ogg

    private static string? ReadFlac(Stream stream, CancellationToken cancellationToken)
    {
        byte[] magic = new byte[4];
        if (ReadFully(stream, magic, 0, 4) != 4 ||
            magic[0] != 'f' || magic[1] != 'L' || magic[2] != 'a' || magic[3] != 'C')
        {
            return null;
        }

        while (stream.Position + 4 <= stream.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] header = new byte[4];
            if (ReadFully(stream, header, 0, 4) != 4) break;
            bool last = (header[0] & 0x80) != 0;
            int type = header[0] & 0x7F;
            int length = (header[1] << 16) | (header[2] << 8) | header[3];

            if (length < 0 || stream.Position + length > stream.Length) break;

            if (type == 4 && length > 0 && length <= MaxTagBytes)
            {
                byte[] block = new byte[length];
                if (ReadFully(stream, block, 0, length) != length) break;
                string? lyrics = ParseVorbisComment(block);
                if (!string.IsNullOrWhiteSpace(lyrics)) return NormalizeLyricsText(lyrics);
            }
            else
            {
                stream.Position += length;
            }

            if (last) break;
        }

        return null;
    }

    private static string? ReadOgg(Stream stream, CancellationToken cancellationToken)
    {
        stream.Position = 0;
        long limit = Math.Min(stream.Length, MaxOggScanBytes);
        using MemoryStream packet = new();
        int packetsSeen = 0;

        while (stream.Position + 27 <= limit && packetsSeen < 4)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long pageStart = stream.Position;
            byte[] header = new byte[27];
            if (ReadFully(stream, header, 0, 27) != 27) break;
            if (header[0] != 'O' || header[1] != 'g' || header[2] != 'g' || header[3] != 'S') break;

            int segmentCount = header[26];
            byte[] lacing = new byte[segmentCount];
            if (ReadFully(stream, lacing, 0, segmentCount) != segmentCount) break;

            int payloadSize = 0;
            foreach (byte b in lacing) payloadSize += b;
            if (payloadSize <= 0 || stream.Position + payloadSize > stream.Length) break;

            byte[] payload = new byte[payloadSize];
            if (ReadFully(stream, payload, 0, payloadSize) != payloadSize) break;

            int offset = 0;
            foreach (byte b in lacing)
            {
                int length = b;
                if (length > 0)
                {
                    packet.Write(payload, offset, length);
                }

                offset += length;
                if (length < 255)
                {
                    byte[] completed = packet.ToArray();
                    packet.SetLength(0);
                    packetsSeen++;

                    string? lyrics = ParseOggPacket(completed);
                    if (!string.IsNullOrWhiteSpace(lyrics)) return NormalizeLyricsText(lyrics);

                    if (packetsSeen >= 4) break;
                }
            }

            // Guard against malformed pages that do not advance the stream.
            if (stream.Position <= pageStart) break;
            if (stream.Position > limit) break;
        }

        return null;
    }

    private static string? ParseOggPacket(byte[] packet)
    {
        if (packet.Length >= 7 &&
            packet[0] == 0x03 && packet[1] == 'v' && packet[2] == 'o' && packet[3] == 'r' &&
            packet[4] == 'b' && packet[5] == 'i' && packet[6] == 's')
        {
            return ParseVorbisComment(packet, 7);
        }

        if (packet.Length >= 8 &&
            packet[0] == 'O' && packet[1] == 'p' && packet[2] == 'u' && packet[3] == 's' &&
            packet[4] == 'T' && packet[5] == 'a' && packet[6] == 'g' && packet[7] == 's')
        {
            return ParseVorbisComment(packet, 8);
        }

        return null;
    }

    private static string? ParseVorbisComment(byte[] data, int offset = 0)
    {
        if (data.Length < offset + 8) return null;
        int pos = offset;

        uint vendorLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        if (vendorLength > (uint)(data.Length - pos)) return null;
        pos += (int)vendorLength;

        if (pos + 4 > data.Length) return null;
        uint commentCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        if (commentCount > 10000) return null;

        for (uint i = 0; i < commentCount; i++)
        {
            if (pos + 4 > data.Length) break;
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (length > (uint)(data.Length - pos)) break;

            string entry = Encoding.UTF8.GetString(data, pos, (int)length);
            pos += (int)length;

            int equals = entry.IndexOf('=');
            if (equals <= 0) continue;
            string key = entry.Substring(0, equals).Trim();
            if (!LyricsCommentKeys.Contains(key)) continue;

            string value = entry.Substring(equals + 1).Replace("\0", string.Empty);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }

        return null;
    }

    #endregion

    #region MP4 / M4A

    private static string? ReadMp4(Stream stream, CancellationToken cancellationToken)
    {
        return SearchMp4Atoms(stream, 0, stream.Length, 0, cancellationToken);
    }

    private static string? SearchMp4Atoms(Stream stream, long start, long end, int depth, CancellationToken cancellationToken)
    {
        if (depth > 6) return null;

        long pos = start;
        while (pos + 8 <= end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            stream.Position = pos;
            byte[] header = new byte[8];
            if (ReadFully(stream, header, 0, 8) != 8) return null;

            long size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            int headerSize = 8;
            if (size == 1)
            {
                byte[] large = new byte[8];
                if (ReadFully(stream, large, 0, 8) != 8) return null;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(large);
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - pos;
            }

            if (size < headerSize || pos + size > end) return null;
            long contentStart = pos + headerSize;
            long contentEnd = pos + size;

            string? result = null;
            if (IsFourCC(header, "moov") || IsFourCC(header, "udta") || IsFourCC(header, "ilst"))
            {
                result = SearchMp4Atoms(stream, contentStart, contentEnd, depth + 1, cancellationToken);
            }
            else if (IsFourCC(header, "meta"))
            {
                // meta is a FullBox: 4 bytes of version/flags before its child atoms.
                if (contentStart + 4 <= contentEnd)
                {
                    result = SearchMp4Atoms(stream, contentStart + 4, contentEnd, depth + 1, cancellationToken);
                }
            }
            else if (header[4] == 0xA9 && header[5] == 'l' && header[6] == 'y' && header[7] == 'r')
            {
                result = ReadMp4LyricsItem(stream, contentStart, contentEnd, cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(result)) return NormalizeLyricsText(result);
            pos = contentEnd;
        }

        return null;
    }

    private static string? ReadMp4LyricsItem(Stream stream, long start, long end, CancellationToken cancellationToken)
    {
        long pos = start;
        while (pos + 8 <= end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            stream.Position = pos;
            byte[] header = new byte[8];
            if (ReadFully(stream, header, 0, 8) != 8) return null;

            long size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            int headerSize = 8;
            if (size == 1)
            {
                byte[] large = new byte[8];
                if (ReadFully(stream, large, 0, 8) != 8) return null;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(large);
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - pos;
            }

            if (size < headerSize || pos + size > end) return null;
            long contentStart = pos + headerSize;
            long contentEnd = pos + size;

            if (IsFourCC(header, "data") && contentEnd - contentStart > 8 && contentEnd - contentStart <= MaxTagBytes)
            {
                int length = (int)(contentEnd - contentStart);
                byte[] payload = new byte[length];
                if (ReadFully(stream, payload, 0, length) != length) return null;

                int dataType = (int)ReadBE32(payload, 0);
                ReadOnlySpan<byte> textBytes = payload.AsSpan(8);
                string text = dataType switch
                {
                    2 => Encoding.BigEndianUnicode.GetString(textBytes),
                    1 => Encoding.UTF8.GetString(textBytes),
                    _ => DecodeBytes(textBytes, 0)
                };

                text = CleanText(text);
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }

            pos = contentEnd;
        }

        return null;
    }

    #endregion

    #region RIFF / WAV

    private static string? ReadRiff(Stream stream, CancellationToken cancellationToken)
    {
        stream.Position = 0;
        byte[] header = new byte[12];
        if (ReadFully(stream, header, 0, 12) != 12) return null;
        if (header[0] != 'R' || header[1] != 'I' || header[2] != 'F' || header[3] != 'F' ||
            header[8] != 'W' || header[9] != 'A' || header[10] != 'V' || header[11] != 'E')
        {
            return null;
        }

        long pos = 12;
        while (pos + 8 <= stream.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            stream.Position = pos;
            byte[] chunk = new byte[8];
            if (ReadFully(stream, chunk, 0, 8) != 8) break;

            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(4, 4));
            long dataStart = pos + 8;
            if (dataStart + size > stream.Length)
            {
                size = (uint)Math.Max(0, stream.Length - dataStart);
            }

            string id = Encoding.ASCII.GetString(chunk, 0, 4);
            if ((id == "ID3 " || id == "id3 ") && size > 0 && size <= MaxTagBytes)
            {
                byte[] tag = new byte[size];
                if (ReadFully(stream, tag, 0, (int)size) == (int)size)
                {
                    using MemoryStream memory = new(tag);
                    string? lyrics = ReadId3v2(memory, cancellationToken, out _);
                    if (!string.IsNullOrWhiteSpace(lyrics)) return NormalizeLyricsText(lyrics);
                }
            }

            pos = dataStart + size + (size & 1);
        }

        return null;
    }

    #endregion

    #region Helpers

    private static string? NormalizeLyricsText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string normalized = CleanText(text.Replace("\r\n", "\n").Replace('\r', '\n'));
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string CleanText(string text)
    {
        return text.Trim('\0', ' ', '\t', '\r', '\n');
    }

    private static bool IsFourCC(byte[] header, string fourCC)
    {
        return header[4] == fourCC[0] && header[5] == fourCC[1] &&
               header[6] == fourCC[2] && header[7] == fourCC[3];
    }

    private static int ReadSynchsafe(byte[] data, int offset)
    {
        return ((data[offset] & 0x7F) << 21) |
               ((data[offset + 1] & 0x7F) << 14) |
               ((data[offset + 2] & 0x7F) << 7) |
               (data[offset + 3] & 0x7F);
    }

    private static uint ReadBE32(byte[] data, int offset)
    {
        return BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
    }

    private static int ReadFully(Stream stream, byte[] buffer, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int read = stream.Read(buffer, offset + total, count - total);
            if (read <= 0) break;
            total += read;
        }

        return total;
    }

    #endregion
}
