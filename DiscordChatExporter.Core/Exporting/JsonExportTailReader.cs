using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiscordChatExporter.Core.Discord;
using DiscordChatExporter.Core.Exceptions;

namespace DiscordChatExporter.Core.Exporting;

internal readonly record struct ExistingJsonExport(
    long InsertOffset,
    long ExistingMessageCount,
    Snowflake? LastMessageId,
    bool IsEmpty,
    string NewLine
);

internal static partial class JsonExportTailReader
{
    private const int InitialPreambleReadSize = 16 * 1024;
    private const int MaxPreambleReadSize = 4 * 1024 * 1024;
    private const int FooterReadSize = 4 * 1024;
    private const int InitialTailReadSize = 64 * 1024;

    public static ExistingJsonExport Read(string filePath, Snowflake expectedChannelId)
    {
        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite
        );

        if (stream.Length == 0)
        {
            throw new DiscordChatExporterException(
                $"Cannot update '{filePath}' because the file is empty."
            );
        }

        ValidateChannelId(stream, filePath, expectedChannelId);

        var (closeBracketOffset, existingMessageCount, newLine) = ReadFooter(stream, filePath);

        if (existingMessageCount == 0)
        {
            var openBracketOffset = FindPreviousNonWhitespaceOffset(stream, closeBracketOffset - 1);

            if (openBracketOffset < 0 || ReadByteAt(stream, openBracketOffset) != (byte)'[')
            {
                throw new DiscordChatExporterException(
                    $"Cannot update '{filePath}' because its 'messages' array is malformed."
                );
            }

            return new ExistingJsonExport(
                InsertOffset: openBracketOffset + 1,
                ExistingMessageCount: 0,
                LastMessageId: null,
                IsEmpty: true,
                NewLine: newLine
            );
        }

        var lastMessageEndOffset = FindPreviousNonWhitespaceOffset(stream, closeBracketOffset - 1);
        if (lastMessageEndOffset < 0 || ReadByteAt(stream, lastMessageEndOffset) != (byte)'}')
        {
            throw new DiscordChatExporterException(
                $"Cannot update '{filePath}' because the last message object could not be located."
            );
        }

        var lastMessageId = ReadLastMessageId(stream, filePath, lastMessageEndOffset);

        return new ExistingJsonExport(
            InsertOffset: lastMessageEndOffset + 1,
            ExistingMessageCount: existingMessageCount,
            LastMessageId: lastMessageId,
            IsEmpty: false,
            NewLine: newLine
        );
    }

    private static void ValidateChannelId(
        FileStream stream,
        string filePath,
        Snowflake expectedChannelId
    )
    {
        var readSize = (int)Math.Min(InitialPreambleReadSize, stream.Length);

        while (true)
        {
            stream.Seek(0, SeekOrigin.Begin);
            var buffer = new byte[readSize];
            var bytesRead = ReadExactlyUpTo(stream, buffer);

            var messagesKeyIndex = FindMessagesArrayStart(buffer.AsSpan(0, bytesRead));
            if (messagesKeyIndex >= 0)
            {
                var headerLength = messagesKeyIndex + 1;
                var syntheticJson = new byte[headerLength + 2];
                buffer.AsSpan(0, headerLength).CopyTo(syntheticJson);
                syntheticJson[headerLength] = (byte)']';
                syntheticJson[headerLength + 1] = (byte)'}';

                try
                {
                    using var doc = JsonDocument.Parse(syntheticJson);
                    var channelIdRaw = doc
                        .RootElement.GetProperty("channel")
                        .GetProperty("id")
                        .GetString();

                    if (
                        channelIdRaw is null
                        || Snowflake.TryParse(channelIdRaw) != expectedChannelId
                    )
                    {
                        throw new DiscordChatExporterException(
                            $"Cannot update '{filePath}' because it belongs to channel '{channelIdRaw ?? "unknown"}', "
                                + $"not '{expectedChannelId}'."
                        );
                    }

                    return;
                }
                catch (JsonException ex)
                {
                    throw new DiscordChatExporterException(
                        $"Cannot update '{filePath}' because its JSON header could not be parsed.",
                        false,
                        ex
                    );
                }
                catch (KeyNotFoundException ex)
                {
                    throw new DiscordChatExporterException(
                        $"Cannot update '{filePath}' because its JSON header is missing channel metadata.",
                        false,
                        ex
                    );
                }
            }

            if (readSize >= stream.Length || readSize >= MaxPreambleReadSize)
            {
                throw new DiscordChatExporterException(
                    $"Cannot update '{filePath}' because it does not look like a DiscordChatExporter JSON file."
                );
            }

            readSize = (int)
                Math.Min(Math.Min((long)readSize * 4, MaxPreambleReadSize), stream.Length);
        }
    }

    private static int FindMessagesArrayStart(ReadOnlySpan<byte> utf8)
    {
        var depth = 0;
        var inString = false;

        for (var i = 0; i < utf8.Length; i++)
        {
            var b = utf8[i];

            if (inString)
            {
                if (b == (byte)'\\')
                {
                    i++;
                    continue;
                }

                if (b == (byte)'"')
                    inString = false;

                continue;
            }

            if (b == (byte)'"')
            {
                // Top-level property key check (depth == 1)
                if (depth == 1)
                {
                    var marker = "\"messages\""u8;
                    if (utf8[i..].StartsWith(marker))
                    {
                        var cursor = i + marker.Length;
                        while (cursor < utf8.Length && IsJsonWhitespace(utf8[cursor]))
                            cursor++;

                        if (cursor < utf8.Length && utf8[cursor] == (byte)':')
                        {
                            cursor++;
                            while (cursor < utf8.Length && IsJsonWhitespace(utf8[cursor]))
                                cursor++;

                            if (cursor < utf8.Length && utf8[cursor] == (byte)'[')
                                return cursor;
                        }
                    }
                }

                inString = true;
            }
            else if (b == (byte)'{')
            {
                depth++;
            }
            else if (b == (byte)'}')
            {
                depth--;
            }
        }

        return -1;
    }

    private static (long CloseBracketOffset, long MessageCount, string NewLine) ReadFooter(
        FileStream stream,
        string filePath
    )
    {
        var readSize = (int)Math.Min(FooterReadSize, stream.Length);
        var startOffset = stream.Length - readSize;

        stream.Seek(startOffset, SeekOrigin.Begin);
        var buffer = new byte[readSize];
        var bytesRead = ReadExactlyUpTo(stream, buffer);

        var footerText = Encoding.Latin1.GetString(buffer, 0, bytesRead);
        var match = FooterRegex().Match(footerText);

        if (!match.Success)
        {
            throw new DiscordChatExporterException(
                $"Cannot update '{filePath}' because its JSON footer does not match the expected DiscordChatExporter format."
            );
        }

        if (!long.TryParse(match.Groups["count"].Value, out var messageCount) || messageCount < 0)
        {
            throw new DiscordChatExporterException(
                $"Cannot update '{filePath}' because its 'messageCount' value is invalid."
            );
        }

        var closeBracketOffset = startOffset + match.Index;

        var newLine = match.Value.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        return (closeBracketOffset, messageCount, newLine);
    }

    private static Snowflake ReadLastMessageId(
        FileStream stream,
        string filePath,
        long lastMessageEndOffset
    )
    {
        var availableLength = lastMessageEndOffset + 1;
        var windowSize = (int)Math.Min(InitialTailReadSize, availableLength);

        while (true)
        {
            var windowStart = availableLength - windowSize;
            stream.Seek(windowStart, SeekOrigin.Begin);
            var buffer = new byte[windowSize];
            var bytesRead = ReadExactlyUpTo(stream, buffer);

            var objectStartIndex = FindMatchingOpeningBrace(buffer.AsSpan(0, bytesRead));
            if (objectStartIndex >= 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(
                        buffer.AsMemory(objectStartIndex, bytesRead - objectStartIndex)
                    );

                    var idRaw = doc.RootElement.GetProperty("id").GetString();
                    if (idRaw is not null && Snowflake.TryParse(idRaw) is { } id)
                        return id;

                    throw new DiscordChatExporterException(
                        $"Cannot update '{filePath}' because the last message is missing a valid 'id'."
                    );
                }
                catch (JsonException ex)
                {
                    throw new DiscordChatExporterException(
                        $"Cannot update '{filePath}' because the last message object could not be parsed.",
                        false,
                        ex
                    );
                }
                catch (KeyNotFoundException ex)
                {
                    throw new DiscordChatExporterException(
                        $"Cannot update '{filePath}' because the last message object is missing its 'id' property.",
                        false,
                        ex
                    );
                }
            }

            if (windowSize >= availableLength)
            {
                throw new DiscordChatExporterException(
                    $"Cannot update '{filePath}' because the start of the last message object could not be found."
                );
            }

            windowSize = (int)Math.Min((long)windowSize * 4, availableLength);
        }
    }

    private static int FindMatchingOpeningBrace(ReadOnlySpan<byte> utf8)
    {
        var depth = 0;
        var inString = false;

        for (var i = utf8.Length - 1; i >= 0; i--)
        {
            var b = utf8[i];

            if (inString)
            {
                if (b == (byte)'"')
                {
                    var backslashCount = 0;
                    var j = i - 1;
                    for (; j >= 0 && utf8[j] == (byte)'\\'; j--)
                        backslashCount++;

                    if (j < 0)
                        return -1;

                    if (backslashCount % 2 == 0)
                        inString = false;
                }

                continue;
            }

            if (b == (byte)'"')
            {
                inString = true;
            }
            else if (b == (byte)'}')
            {
                depth++;
            }
            else if (b == (byte)'{')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }

        return -1;
    }

    private static long FindPreviousNonWhitespaceOffset(FileStream stream, long offset)
    {
        var cursor = offset;
        var buffer = new byte[Math.Min(1024, Math.Max(0, offset + 1))];

        while (cursor >= 0)
        {
            var readStart = Math.Max(0, cursor - buffer.Length + 1);
            var toRead = (int)(cursor - readStart + 1);

            stream.Seek(readStart, SeekOrigin.Begin);
            var bytesRead = ReadExactlyUpTo(stream, buffer.AsSpan(0, toRead));

            for (var i = bytesRead - 1; i >= 0; i--)
            {
                if (!IsJsonWhitespace(buffer[i]))
                    return readStart + i;
            }

            cursor = readStart - 1;
        }

        return -1;
    }

    private static byte ReadByteAt(FileStream stream, long offset)
    {
        stream.Seek(offset, SeekOrigin.Begin);
        var value = stream.ReadByte();
        if (value < 0)
            throw new EndOfStreamException();

        return (byte)value;
    }

    private static int ReadExactlyUpTo(FileStream stream, Span<byte> buffer)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = stream.Read(buffer[totalRead..]);
            if (read == 0)
                break;

            totalRead += read;
        }

        return totalRead;
    }

    private static bool IsJsonWhitespace(byte b) =>
        b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    [GeneratedRegex(
        @"\][ \t\r\n]*,[ \t\r\n]*""messageCount""[ \t\r\n]*:[ \t\r\n]*(?<count>[0-9]+)[ \t\r\n]*\}[ \t\r\n]*$"
    )]
    private static partial Regex FooterRegex();
}
