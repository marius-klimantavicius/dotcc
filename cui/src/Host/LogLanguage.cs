using System;
using static Managed.Forms.Cui;

namespace Managed.Forms;

// The standard selector/lexer remain translated C, emitted from the guarded
// preamble unit in scripts/log_language.py under the two alternate names below.
internal static unsafe class LogLanguage
{
    // The enum anchor in config/log-language.json guards these upstream kinds.
    // cui__syntax_colors supplies the existing palette in both themes.
    private const byte TextToken = 0;
    private const byte CriticalToken = 1; // TK_KEYWORD: purple
    private const byte WarningToken = 4; // TK_NUMBER: amber
    private const byte MutedToken = 5; // TK_COMMENT: muted
    private const byte InfoToken = 6; // TK_FUNC: blue
    private const byte ErrorToken = 7; // TK_PREPROC: red/pink

    public static cui__lang LangFor(byte* name)
    {
        if (name != null && name[0] == (byte)'l' && name[1] == (byte)'o' &&
            name[2] == (byte)'g' && name[3] == (byte)'s' && name[4] == 0)
        {
            // Upstream never combines these flags. A local selector fingerprint
            // guards that invariant. No pointer lifetime, allocation or new ABI.
            return new cui__lang { plain = true, no_caps_types = true };
        }
        return cui__logs_upstream_lang_for(name);
    }

    public static int Tokenize(cui__lang* language, CBool json, byte* text, int length,
        CBool* inBlock, cui__tok* output, int capacity)
    {
        if (language->plain == 0 || language->no_caps_types == 0)
            return cui__logs_upstream_tokenize(language, json, text, length, inBlock, output, capacity);

        if (length <= 0 || capacity <= 0) return 0;

        // Recognize only a complete prefix at byte zero, never an indented
        // continuation or a timestamp/level mentioned later in the message.
        if (TrySeverity(text, length, out int levelStart, out int levelEnd, out byte kind))
        {
            output[0] = new cui__tok { start = 0, len = levelStart, kind = TextToken };
            if (capacity == 1) return 1;
            output[1] = new cui__tok { start = levelStart, len = levelEnd - levelStart, kind = kind };
            int matched = 2;
            if (levelEnd < length && matched < capacity)
            {
                int messageStart = levelEnd;
                while (messageStart < length && IsSpace(text[messageStart])) messageStart++;
                // Painters skip whitespace-leading TK_TEXT runs. Keep the
                // separator separate so the visible message is still drawn.
                output[matched++] = new cui__tok { start = levelEnd, len = messageStart - levelEnd, kind = TextToken };
                if (messageStart < length && matched < capacity)
                    output[matched++] = new cui__tok { start = messageStart, len = length - messageStart, kind = TextToken };
            }
            return matched;
        }

        int indent = 0;
        while (indent < length && (text[indent] == (byte)' ' || text[indent] == (byte)'\t')) indent++;

        // The upstream painters skip whitespace-leading text tokens. Split only
        // that prefix; keep interior whitespace and UTF-8 byte offsets intact.
        // Logs carry no lexer state, so leave the caller's inBlock untouched.
        int count = 0;
        if (indent > 0)
            output[count++] = new cui__tok { start = 0, len = indent, kind = TextToken };
        if (indent < length && count < capacity)
            output[count++] = new cui__tok { start = indent, len = length - indent, kind = TextToken };
        return count;
    }

    private static bool TrySeverity(byte* text, int length, out int levelStart,
        out int levelEnd, out byte kind)
    {
        levelStart = levelEnd = 0;
        kind = TextToken;
        // Eight timestamp bytes plus at least one delimiter. Check length before
        // reading fixed fields; input need not have a terminating NUL byte.
        if (length < 9 || text[2] != (byte)':' || text[5] != (byte)':' ||
            !IsTimePart(text, 23) || !IsTimePart(text + 3, 59) || !IsTimePart(text + 6, 59))
            return false;

        int end = 8;
        if (text[end] == (byte)'.')
        {
            int fractionStart = ++end;
            while (end < length && end - fractionStart < 7 && IsDigit(text[end])) end++;
            if (end == fractionStart) return false;
        }
        // This also rejects an eighth fraction digit, suffixes and date strings.
        if (end >= length || !IsSpace(text[end])) return false;
        do { end++; } while (end < length && IsSpace(text[end]));
        levelStart = end;

        // "information" is the longest accepted level. A longer word or any
        // non-space/tab suffix must not turn a recognized prefix into a level.
        while (end < length && end - levelStart < 11 && !IsSpace(text[end])) end++;
        if (end < length && !IsSpace(text[end])) return false;
        levelEnd = end;
        byte* level = text + levelStart;
        kind = (levelEnd - levelStart) switch
        {
            4 when EqualsLevel(level, "info"u8) => InfoToken,
            4 when EqualsLevel(level, "warn"u8) => WarningToken,
            5 when EqualsLevel(level, "trace"u8) || EqualsLevel(level, "debug"u8) => MutedToken,
            5 when EqualsLevel(level, "error"u8) => ErrorToken,
            5 when EqualsLevel(level, "fatal"u8) => CriticalToken,
            7 when EqualsLevel(level, "warning"u8) => WarningToken,
            8 when EqualsLevel(level, "critical"u8) => CriticalToken,
            11 when EqualsLevel(level, "information"u8) => InfoToken,
            _ => TextToken
        };
        return kind != TextToken;
    }

    private static bool IsSpace(byte value) => value == (byte)' ' || value == (byte)'\t';

    private static bool IsDigit(byte value) => value >= (byte)'0' && value <= (byte)'9';

    private static bool IsTimePart(byte* text, int maximum) =>
        IsDigit(text[0]) && IsDigit(text[1]) &&
        (text[0] - (byte)'0') * 10 + text[1] - (byte)'0' <= maximum;

    private static bool EqualsLevel(byte* level, ReadOnlySpan<byte> expected)
    {
        // Lowercase ASCII literals are static UTF-8 data, not per-call strings
        // or arrays. Only ASCII upper/lowercase bytes can match this fold.
        for (int i = 0; i < expected.Length; i++)
            if ((level[i] | 0x20) != expected[i]) return false;
        return true;
    }
}
