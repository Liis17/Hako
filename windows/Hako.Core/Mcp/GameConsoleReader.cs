using System.Text;
using System.Text.RegularExpressions;
using Hako.Core.Minecraft;

namespace Hako.Core.Mcp;

public sealed record GameConsoleChunk(string Text, long NextOffset, long TotalBytes, bool Reset);

/// <summary>Reads a bounded part of the game log by byte offset and hides access tokens in it.</summary>
public static partial class GameConsoleReader
{
    public const int DefaultBytes = 64 * 1024;
    public const int MaximumBytes = 256 * 1024;
    /// <summary>One UTF-8 character can take four bytes, so a smaller limit could never advance.</summary>
    public const int MinimumBytes = 4;
    private const string Redacted = "[REDACTED]";
    // Tokens are searched for around the requested range too, so a range border cannot expose part of one.
    private const int RedactionContext = 8 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    public static GameConsoleChunk Read(string path, long? offset, int maximumBytes, string? secret = null)
    {
        maximumBytes = Math.Clamp(maximumBytes, MinimumBytes, MaximumBytes);
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new GameConsoleChunk("", 0, 0, offset > 0);
        }

        using (stream)
        {
            var total = stream.Length;
            var reset = offset > total;
            var start = reset ? 0 : offset ?? Math.Max(0, total - maximumBytes);
            var windowStart = Math.Max(0, start - RedactionContext);
            var window = new byte[Math.Min(total, start + maximumBytes + RedactionContext) - windowStart];
            stream.Position = windowStart;
            var length = stream.ReadAtLeast(window, window.Length, throwOnEndOfStream: false);
            var bytes = window.AsSpan(0, length);

            var from = Math.Min((int)(start - windowStart), length);
            var to = Math.Min(from + maximumBytes, length);
            if (SplitCharacter(bytes, from) is { } first && first.End <= length) from = first.End;
            if (SplitCharacter(bytes, to) is { } last) to = last.Start;
            to = Math.Max(from, to);
            return new GameConsoleChunk(Decode(bytes, from, to, secret), windowStart + to, total, reset);
        }
    }

    /// <summary>Returns the UTF-8 character that the position cuts in two, or null when it is a character border.</summary>
    private static (int Start, int End)? SplitCharacter(ReadOnlySpan<byte> bytes, int position)
    {
        for (var start = position - 1; start >= Math.Max(0, position - 3); start--)
        {
            var value = bytes[start];
            if ((value & 0xC0) == 0x80) continue;
            var end = start + (value switch { >= 0xF0 and <= 0xF4 => 4, >= 0xE0 and <= 0xEF => 3, >= 0xC2 and <= 0xDF => 2, _ => 1 });
            if (end <= position) return null;
            // Logs in an ANSI code page also contain these byte values; the rest of the character must match.
            for (var index = position; index < Math.Min(end, bytes.Length); index++)
            {
                if ((bytes[index] & 0xC0) != 0x80) return null;
            }

            return (start, end);
        }

        return null;
    }

    private static string Decode(ReadOnlySpan<byte> bytes, int from, int to, string? secret)
    {
        // Latin-1 maps every byte to one character, so match positions are byte positions.
        var ascii = Encoding.Latin1.GetString(bytes);
        var hidden = TokenPattern().Matches(ascii).Select(match => (Start: match.Index, End: match.Index + match.Length)).ToList();
        if (!string.IsNullOrEmpty(secret))
        {
            for (var index = ascii.IndexOf(secret, StringComparison.Ordinal); index >= 0;
                 index = ascii.IndexOf(secret, index + secret.Length, StringComparison.Ordinal))
            {
                hidden.Add((index, index + secret.Length));
            }
        }

        var text = new StringBuilder();
        var position = from;
        foreach (var (start, end) in hidden.OrderBy(range => range.Start))
        {
            if (end <= position || start >= to) continue;
            if (start >= position)
            {
                text.Append(DecodeText(bytes[position..start])).Append(Redacted);
            }

            position = Math.Min(end, to);
        }

        return text.Append(DecodeText(bytes[position..to])).ToString();
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Java writes redirected output in the ANSI code page of Windows.
            var ansi = CodePagesEncodingProvider.Instance.GetEncoding((int)JavaAnsiEncoding.CurrentCodePage) ?? Encoding.UTF8;
            return ansi.GetString(bytes);
        }
    }

    // JSON Web Tokens (including one still being written) and values that Minecraft prints as access tokens.
    [GeneratedRegex("""eyJ[A-Za-z0-9_-]{10,}(?:\.[A-Za-z0-9_-]*){0,2}|(?<=--accessToken[\s,"]{1,4}|accessToken["']?\s{0,4}[:=]\s{0,4}["']?|\btoken:|\bBearer[ \t]{1,4})[^\s,"':\]\}]{8,}""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
}
