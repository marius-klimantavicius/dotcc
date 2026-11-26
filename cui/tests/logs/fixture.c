/* Public product symbols, actual caller buffers, actual software rendering.
 * LOGS_NATIVE supplies only the native host query; the oracle is linked in the
 * private native library. The translated fixture references the delivered core.
 */
#include "cui_internal.h"
#include <cui/cui_render.h>
#include <stdio.h>
#include <stdlib.h>

#ifdef LOGS_NATIVE
int cui_host_is_windows(void) { return 0; }
#endif

#define W 480
#define H 240
#define PIXELS (W * H * 4)
#define BUFFER_CAP 131072
#define CHECK(x) do { checks++; if (!(x)) { failed++; printf("FAIL %d: %s\n", __LINE__, #x); } } while (0)
static int checks, failed, clipboard_calls;
static char clipboard[BUFFER_CAP];
static cui_ctx *ui;
static cui_sw_renderer *sw;
static char *buffer;
static unsigned char *pixels;
static bool editor, read_only = true;
static const char *language = "logs";
static size_t capacity = BUFFER_CAP;
static cui_code_editor_result result;

static void set_clipboard(void *unused, const char *text) {
    (void)unused;
    snprintf(clipboard, sizeof clipboard, "%s", text);
    clipboard_calls++;
}
static const char *get_clipboard(void *unused) { (void)unused; return "paste must not mutate read only"; }

static void start(bool use_editor, const char *lang, const char *text) {
    editor = use_editor; language = lang; read_only = true; capacity = BUFFER_CAP;
    sw = cui_sw_create(); CHECK(sw != NULL);
    cui_sw_set_threads(sw, 1);
    ui = cui_create(&(cui_ctx_desc){ .renderer = cui_sw_iface(sw) });
    CHECK(ui != NULL);
    cui_set_reduced_motion(ui, true);
    cui_platform_iface platform = { .set_clipboard = set_clipboard, .get_clipboard = get_clipboard };
    cui_set_platform(ui, &platform);
    snprintf(buffer, BUFFER_CAP, "%s", text);
}
static void finish(void) { cui_destroy(ui); cui_sw_destroy(sw); }
static void frame(void) {
    cui_set_viewport(ui, W, H, 1);
    cui_begin_frame(ui, 1.0f / 60);
    if (editor) {
        cui_code_editor_opts opts = { .lang = language, .height = 200, .size = 13,
            .read_only = read_only, .no_line_numbers = true, .tab_size = 4 };
        result = cui_code_editor_ex(ui, "subject", buffer, capacity, &opts);
    } else {
        cui_code_opts opts = { .lang = language, .max_height = 200, .size = 13, .no_header = true };
        cui_code_block_ex(ui, "subject", buffer, &opts);
    }
    cui_end_frame(ui);
}
static void settle(void) { for (int i = 0; i < 8; i++) frame(); }
static void render(void) { cui_sw_render(sw, cui_get_draw_data(ui), pixels, W, H, W * 4, CUI_SW_RGBA); }
static void snapshot(const char *name) {
    render();
    char path[96]; snprintf(path, sizeof path, "%s.rgba", name);
    FILE *file = fopen(path, "wb"); CHECK(file != NULL);
    if (file) { CHECK(fwrite(pixels, 1, PIXELS, file) == PIXELS); fclose(file); }
    printf("SNAP\t%s\n", name);
}
static void key(cui_key k, uint32_t mods) {
    cui_input_key(ui, k, true, mods); frame();
    cui_input_key(ui, k, false, 0); frame();
}
static cui_scroll_state *scroll(void) {
    cui_id id = cui_make_id(ui, "subject");
    return cui_state(ui, id ^ (editor ? 0xED15C011u : 0x5C0Du), sizeof(cui_scroll_state));
}
static void wheel(float x, float y) {
    cui_input_mouse_move(ui, 160, 70); frame();
    cui_input_scroll(ui, x, y); frame(); settle();
}

static void logs_tokens(const char *label, const char *text, int n) {
    cui__lang lang = cui__lang_for("logs");
    cui__lang copied = lang; /* ABI by value survives storage/copy; no marker assumptions. */
    int indent = 0;
    while (indent < n && (text[indent] == ' ' || text[indent] == '\t')) indent++;
    int total = (indent > 0) + (n > indent);
    int caps[] = { -1, 0, 1, 2, 3, 255, 256, 257 };
    for (int api = 0; api < 3; api++) for (int initial = 0; initial < 2; initial++)
        for (int c = 0; c < 8; c++) {
            /* Back the advertised capacity, then check EVERY unused slot. */
            cui__tok slots[260]; memset(slots, 0xa5, sizeof slots);
            unsigned char before[sizeof slots]; memcpy(before, slots, sizeof slots);
            bool block = initial != 0;
            int cap = caps[c], expected = cap < 0 ? 0 : CUI_MIN(cap, total);
            int count = api == 0 ? cui__tokenize_lang("logs", text, n, &block, slots + 1, cap)
                : cui__tokenize(&copied, api == 2, text, n, &block, slots + 1, cap);
            CHECK(count == expected);
            CHECK(block == (initial != 0));
            CHECK(!memcmp(slots, before, sizeof(cui__tok)));
            int at = 0;
            for (int t = 0; t < expected; t++) {
                int length = t == 0 && indent > 0 ? indent : n - indent;
                CHECK(slots[t + 1].start == at && slots[t + 1].len == length && slots[t + 1].kind == 0);
                at += length;
            }
            CHECK(!memcmp(slots + 1 + expected, before + (1 + expected) * sizeof(cui__tok),
                          (259 - expected) * sizeof(cui__tok)));
        }
    bool block = true;
    CHECK(cui__tokenize(&lang, false, text, n, &block, NULL, 0) == 0 && block);
    CHECK(cui__tokenize_lang("logs", text, n, &block, NULL, 0) == 0 && block);
    printf("TOKENS\t%s\tbytes=%d\ttokens=%d\n", label, n, total);
}

/* Expected byte spans are supplied by each case, never computed by a second
 * severity parser. Exact-sized writable copies expose overreads under ASan and
 * let every entry point prove that UTF-8/input bytes remain immutable. */
static void severity_tokens(const char *label, const char *source, int n,
                            const cui__tok *want, int total) {
    cui__lang copied = cui__lang_for("logs");
    char *text = malloc(n > 0 ? n : 1); CHECK(text != NULL);
    if (n > 0) memcpy(text, source, n);
    const int caps[] = { -1, 0, 1, 2, 3, 4, 5, 255, 256, 257 };
    for (int api = 0; api < 3; api++) for (int initial = 0; initial < 2; initial++)
        for (int c = 0; c < 10; c++) {
            cui__tok slots[260]; memset(slots, 0xa5, sizeof slots);
            unsigned char before[sizeof slots]; memcpy(before, slots, sizeof slots);
            bool block = initial != 0;
            int cap = caps[c], expected = cap <= 0 ? 0 : CUI_MIN(cap, total);
            int count = api == 0 ? cui__tokenize_lang("logs", text, n, &block, slots + 1, cap)
                : cui__tokenize(&copied, api == 2, text, n, &block, slots + 1, cap);
            CHECK(count == expected && block == (initial != 0));
            CHECK(!memcmp(slots, before, sizeof(cui__tok)));
            for (int t = 0; t < expected; t++)
                CHECK(slots[t + 1].start == want[t].start && slots[t + 1].len == want[t].len && slots[t + 1].kind == want[t].kind);
            CHECK(!memcmp(slots + 1 + expected, before + (1 + expected) * sizeof(cui__tok),
                          (259 - expected) * sizeof(cui__tok)));
            CHECK(n <= 0 || !memcmp(text, source, n));
        }
    bool block = true;
    CHECK(cui__tokenize(&copied, false, text, n, &block, NULL, 0) == 0 && block);
    CHECK(cui__tokenize_lang("logs", text, n, &block, NULL, 0) == 0 && block);
    printf("TOKENS\t%s\tbytes=%d\ttokens=%d\n", label, n, total);
    free(text);
}

#define LOG_CASE(label, text, ...) do { const cui__tok want[] = { __VA_ARGS__ }; \
    severity_tokens(label, text, (int)strlen(text), want, (int)(sizeof want / sizeof want[0])); } while (0)
#define PLAIN_CASE(label, text) LOG_CASE(label, text, { 0, (int)strlen(text), 0 })

static void severity_cases(void) {
    const struct { const char *word; int length, kind; } aliases[] = {
        {"trace",5,5}, {"debug",5,5}, {"info",4,6}, {"information",11,6},
        {"warn",4,4}, {"warning",7,4}, {"error",5,7}, {"critical",8,1}, {"fatal",5,1}
    };
    const char *forms[] = { "lower", "upper", "mixed" };
    for (int alias = 0; alias < 9; alias++) for (int form = 0; form < 3; form++) {
        char text[32], label[64];
        snprintf(text, sizeof text, "12:34:56 %s", aliases[alias].word);
        for (int i = 0; i < aliases[alias].length; i++)
            if (form == 1 || (form == 2 && i % 2 == 0)) text[9 + i] -= 'a' - 'A';
        snprintf(label, sizeof label, "alias-%s-%s", aliases[alias].word, forms[form]);
        const cui__tok expected[] = { {0,9,0}, {9,aliases[alias].length,(uint8_t)aliases[alias].kind} };
        severity_tokens(label, text, 9 + aliases[alias].length, expected, 2);
    }
    LOG_CASE("level-trace", "00:00:00 TRACE hello", {0,9,0}, {9,5,5}, {14,1,0}, {15,5,0});
    LOG_CASE("level-debug", "12:34:56 debug hello", {0,9,0}, {9,5,5}, {14,1,0}, {15,5,0});
    LOG_CASE("level-info", "12:34:56 INFO hello", {0,9,0}, {9,4,6}, {13,1,0}, {14,5,0});
    LOG_CASE("level-information", "12:34:56 InFoRmAtIoN hello", {0,9,0}, {9,11,6}, {20,1,0}, {21,5,0});
    LOG_CASE("level-warn", "12:34:56 WaRn hello", {0,9,0}, {9,4,4}, {13,1,0}, {14,5,0});
    LOG_CASE("level-warning", "12:34:56 WARNING hello", {0,9,0}, {9,7,4}, {16,1,0}, {17,5,0});
    LOG_CASE("level-error", "12:34:56 eRrOr hello", {0,9,0}, {9,5,7}, {14,1,0}, {15,5,0});
    LOG_CASE("level-critical", "12:34:56 Critical hello", {0,9,0}, {9,8,1}, {17,1,0}, {18,5,0});
    LOG_CASE("level-fatal", "23:59:59 fAtAl hello", {0,9,0}, {9,5,1}, {14,1,0}, {15,5,0});
    LOG_CASE("separator-spaces", "12:34:56   INFO   hello", {0,11,0}, {11,4,6}, {15,3,0}, {18,5,0});
    LOG_CASE("separator-tabs", "12:34:56\tINFO\t\thello", {0,9,0}, {9,4,6}, {13,2,0}, {15,5,0});
    LOG_CASE("separator-mixed", "12:34:56 \t INFO\t  hello", {0,11,0}, {11,4,6}, {15,3,0}, {18,5,0});
    LOG_CASE("level-end", "12:34:56 INFO", {0,9,0}, {9,4,6});
    LOG_CASE("level-trailing-space", "12:34:56 INFO \t ", {0,9,0}, {9,4,6}, {13,3,0});
    LOG_CASE("message-utf8", "12:34:56 INFO café žą λ", {0,9,0}, {9,4,6}, {13,1,0}, {14,13,0});
    LOG_CASE("message-plain-syntax", "12:34:56 ERROR int /* x */ 42", {0,9,0}, {9,5,7}, {14,1,0}, {15,14,0});
    LOG_CASE("fraction-one", "01:02:03.1 INFO x", {0,11,0}, {11,4,6}, {15,1,0}, {16,1,0});
    LOG_CASE("fraction-two", "01:02:03.12 INFO x", {0,12,0}, {12,4,6}, {16,1,0}, {17,1,0});
    LOG_CASE("fraction-three", "01:02:03.123 INFO x", {0,13,0}, {13,4,6}, {17,1,0}, {18,1,0});
    LOG_CASE("fraction-four", "01:02:03.1234 INFO x", {0,14,0}, {14,4,6}, {18,1,0}, {19,1,0});
    LOG_CASE("fraction-five", "01:02:03.12345 INFO x", {0,15,0}, {15,4,6}, {19,1,0}, {20,1,0});
    LOG_CASE("fraction-six", "01:02:03.123456 INFO x", {0,16,0}, {16,4,6}, {20,1,0}, {21,1,0});
    LOG_CASE("fraction-seven", "23:59:59.1234567 INFO x", {0,17,0}, {17,4,6}, {21,1,0}, {22,1,0});
    PLAIN_CASE("fraction-empty", "12:34:56. INFO x");
    PLAIN_CASE("fraction-eight", "12:34:56.12345678 INFO x");
    PLAIN_CASE("fraction-letter", "12:34:56.1a INFO x");
    PLAIN_CASE("fraction-double-dot", "12:34:56..1 INFO x");
    PLAIN_CASE("fraction-nonascii", "12:34:56.١ INFO x");
    PLAIN_CASE("time-hour24", "24:00:00 INFO x");
    PLAIN_CASE("time-minute60", "23:60:00 INFO x");
    PLAIN_CASE("time-second60", "23:59:60 INFO x");
    PLAIN_CASE("time-hour99", "99:00:00 INFO x");
    PLAIN_CASE("time-minute99", "00:99:00 INFO x");
    PLAIN_CASE("time-second99", "00:00:99 INFO x");
    PLAIN_CASE("time-short-hour", "1:02:03 INFO x");
    PLAIN_CASE("time-short-minute", "01:2:03 INFO x");
    PLAIN_CASE("time-short-second", "01:02:3 INFO x");
    PLAIN_CASE("time-bad-hour-digit", "0a:02:03 INFO x");
    PLAIN_CASE("time-bad-minute-digit", "01:a2:03 INFO x");
    PLAIN_CASE("time-bad-second-digit", "01:02:0a INFO x");
    PLAIN_CASE("time-wrong-colons", "01-02-03 INFO x");
    PLAIN_CASE("time-nonascii", "０1:02:03 INFO x");
    PLAIN_CASE("time-only", "12:34:56");
    PLAIN_CASE("time-only-separator", "12:34:56 \t");
    PLAIN_CASE("time-zone", "12:34:56Z INFO x");
    PLAIN_CASE("time-date", "2026-11-13 12:34:56 INFO x");
    PLAIN_CASE("time-bracketed", "[12:34:56] INFO x");
    PLAIN_CASE("time-later", "prefix 12:34:56 INFO x");
    PLAIN_CASE("time-newline-separator", "12:34:56\nINFO x");
    PLAIN_CASE("time-cr-separator", "12:34:56\rINFO x");
    PLAIN_CASE("time-vtab-separator", "12:34:56\vINFO x");
    PLAIN_CASE("time-nbsp-separator", "12:34:56 INFO x");
    PLAIN_CASE("level-unknown", "12:34:56 NOTICE x");
    PLAIN_CASE("level-prefix", "12:34:56 INF x");
    PLAIN_CASE("level-long-prefix", "12:34:56 INFORMATIONAL x");
    PLAIN_CASE("level-suffix", "12:34:56 INFOx x");
    PLAIN_CASE("level-punctuation", "12:34:56 ERROR: x");
    PLAIN_CASE("level-missing-delimiter", "12:34:56INFO x");
    PLAIN_CASE("level-nonascii-suffix", "12:34:56 INFOé x");
    PLAIN_CASE("level-newline-boundary", "12:34:56 INFO\nx");
    PLAIN_CASE("level-cr-boundary", "12:34:56 INFO\rx");
    PLAIN_CASE("level-vtab-boundary", "12:34:56 INFO\vx");
    PLAIN_CASE("level-later-recognized", "12:34:56 NOTICE INFO x");
    LOG_CASE("continuation-space", " 12:34:56 ERROR x", {0,1,0}, {1,16,0});
    LOG_CASE("continuation-tab", "\t12:34:56 ERROR x", {0,1,0}, {1,16,0});
    LOG_CASE("continuation-mixed", " \t 12:34:56 ERROR x", {0,3,0}, {3,16,0});
    PLAIN_CASE("continuation-stack", "at Frame.Method() 12:34:56 ERROR");
    /* Advertised lengths end inside timestamp, fraction, word, delimiter and
     * UTF-8 message; bytes past n must never complete a rejected prefix. */
    const cui__tok empty[] = { {0,0,0} };
    severity_tokens("bounded-empty", "12:34:56 INFO x", 0, empty, 0);
    severity_tokens("bounded-negative", "12:34:56 INFO x", -1, empty, 0);
    const cui__tok short_time[] = { {0,7,0} }, stamp[] = { {0,8,0} }, delimiter[] = { {0,9,0} };
    severity_tokens("bounded-time", "12:34:56 INFO x", 7, short_time, 1);
    severity_tokens("bounded-stamp", "12:34:56 INFO x", 8, stamp, 1);
    severity_tokens("bounded-delimiter", "12:34:56 INFO x", 9, delimiter, 1);
    const cui__tok fraction[] = { {0,10,0} }, word[] = { {0,12,0} };
    severity_tokens("bounded-fraction", "12:34:56.1 INFO x", 10, fraction, 1);
    severity_tokens("bounded-level", "12:34:56 INFO x", 12, word, 1);
    const cui__tok end[] = { {0,9,0}, {9,4,6} }, sep[] = { {0,9,0}, {9,4,6}, {13,1,0} };
    severity_tokens("bounded-level-end", "12:34:56 INFOx outside", 13, end, 2);
    severity_tokens("bounded-level-separator", "12:34:56 INFO x", 14, sep, 3);
    const cui__tok utf8[] = { {0,9,0}, {9,4,6}, {13,1,0}, {14,5,0} };
    severity_tokens("bounded-message-utf8", "12:34:56 INFO café outside", 19, utf8, 4);
    const char embedded_nul[] = { '1','2',':','3','4',':','5','6',' ','I','N','F','O',0,'x' };
    const cui__tok nul_plain[] = { {0,15,0} };
    severity_tokens("bounded-nul-not-delimiter", embedded_nul, 15, nul_plain, 1);
}

static void tokenizer_cases(void) {
    logs_tokens("empty", "", 0);
    logs_tokens("spaces", "    ", 4);
    logs_tokens("tabs", "\t\t", 2);
    logs_tokens("allwhite", " \t  \t ", 6);
    logs_tokens("visible", "hello world", 11);
    logs_tokens("indented", "    hello world", 15);
    logs_tokens("mixed", "\t  hello\tthere  tail\t", (int)strlen("\t  hello\tthere  tail\t"));
    logs_tokens("utf8", "  café žą λ", (int)strlen("  café žą λ"));
    const char *literal = "  [2026-11-13] ERROR int value=42; /* comment */ \"quoted\" #tag";
    logs_tokens("no-highlighting", literal, (int)strlen(literal));
    /* A bounded prefix, with visible bytes immediately outside n. */
    logs_tokens("bounded-indent", "   outside", 3);
    logs_tokens("bounded-visible", " aoutside", 2);
    char unterminated[] = { '\t', 'x', 'y' };
    logs_tokens("not-nul-terminated", unterminated, 3);
    char *longline = malloc(32769); CHECK(longline != NULL);
    memset(longline, 'x', 32768); memset(longline, ' ', 4096); longline[32768] = 0;
    logs_tokens("long-line", longline, 32768); free(longline);

    /* Existing tokenizers are compared to pristine upstream native behavior.
     * Include aliases, unknown/case-sensitive names, JSON and carried comments. */
    const char *langs[] = { NULL, "", "c", "cpp", "c++", "h", "js", "ts", "javascript", "typescript",
        "python", "py", "rust", "rs", "go", "shell", "sh", "bash", "json", "sql", "text", "plain", "unknown", "LOGS", "logsX" };
    const char *lines[] = { "  int n=42; // tail", "/* open", "close */ return true;", "\t\"key\": -2, null", "#tag `word` café" };
    for (size_t l = 0; l < sizeof langs / sizeof langs[0]; l++) {
        cui__lang lang = cui__lang_for(langs[l]);
        bool named_block = false, direct_block = false;
        for (int i = 0; i < 5; i++) {
            cui__tok named[300], direct[300];
            int n = (int)strlen(lines[i]);
            int a = cui__tokenize_lang(langs[l], lines[i], n, &named_block, named, 300);
            int b = cui__tokenize(&lang, langs[l] && !strcmp(langs[l], "json"), lines[i], n, &direct_block, direct, 256);
            CHECK(a == b && named_block == direct_block);
            printf("EXISTING\t%s\t%d\t%d", langs[l] ? langs[l] : "<null>", i, named_block);
            for (int t = 0; t < a; t++) {
                CHECK(named[t].start == direct[t].start && named[t].len == direct[t].len && named[t].kind == direct[t].kind);
                printf("\t%d:%d:%d", named[t].start, named[t].len, named[t].kind);
            }
            printf("\n");
        }
    }
    cui__lang plain = cui__lang_for("text"), c = cui__lang_for("c");
    CHECK(plain.plain && c.block_comments && c.hash_preproc && !c.plain);
    char many[601]; for (int i = 0; i < 600; i++) many[i] = ';'; many[600] = 0;
    cui__tok tokens[302]; bool block = false;
    CHECK(cui__tokenize_lang("sql", "sElEcT", 6, &block, tokens, 302) == 1);
    CHECK(tokens[0].start == 0 && tokens[0].len == 6 && tokens[0].kind == 1); /* TK_KEYWORD */
    CHECK(cui__tokenize_lang("c", many, 600, &block, tokens, 300) == 256);
    CHECK(cui__tokenize(&c, false, many, 600, &block, tokens, 300) == 300);
}

static int ink_difference(const unsigned char *blank, const unsigned char *image) {
    int count = 0;
    /* Exclude borders/scrollbars; no caret, line numbers, header or placeholder. */
    for (int y = 8; y < 75; y++) for (int x = 8; x < W - 30; x++) {
        int at = (y * W + x) * 4;
        if (memcmp(blank + at, image + at, 3)) count++;
    }
    return count;
}
static bool same_scroll_content(const unsigned char *a, const unsigned char *b) {
    /* Shared scroller activity changes scrollbar alpha even after returning to
     * the origin. Compare the content viewport, excluding scrollbar zones. */
    for (int y = 8; y < 180; y++)
        if (memcmp(a + (y * W + 8) * 4, b + (y * W + 8) * 4, (W - 38) * 4)) return false;
    return true;
}
static void pictures(void) {
    const char *names[] = { "empty", "allwhite", "visible", "spaces", "tabs", "mixed", "utf8", "interior-tabs" };
    const char *texts[] = { "", " \t  \t", "hello world", "    hello world", "\thello world",
        "\t  hello world", "  café žą λ", "  hello\tworld  tail" };
    unsigned char *blank = malloc(PIXELS), *logs = malloc(PIXELS); CHECK(blank && logs);
    char name[80];
    for (int kind = 0; kind < 2; kind++) {
        start(kind == 0, "logs", ""); settle(); render(); memcpy(blank, pixels, PIXELS); finish();
        for (int i = 0; i < 8; i++) {
            start(kind == 0, "logs", texts[i]); settle();
            CHECK(!strcmp(buffer, texts[i]));
            snprintf(name, sizeof name, "%s-%s", editor ? "editor" : "block", names[i]);
            snapshot(name); memcpy(logs, pixels, PIXELS);
            int ink = ink_difference(blank, logs);
            CHECK(i < 2 ? ink == 0 : ink > 10);
            printf("VISIBLE\t%s\tink=%d\n", name, ink);
            finish();
            /* The existing C tokenizer gives an independent picture for text
             * with only TK_TEXT runs. Editor tab stops are shared. Codeblock
             * interior tabs retain upstream's inconsistent token-run widths. */
            if (kind == 0 || i != 7) {
                start(kind == 0, "c", texts[i]); settle(); render();
                CHECK(!memcmp(logs, pixels, PIXELS)); finish();
            }
        }
        const char *oldlangs[] = { "c", "json", "text", "plain" };
        for (int i = 0; i < 4; i++) {
            start(kind == 0, oldlangs[i], "  int n=42;\n\t\"key\": true"); settle();
            snprintf(name, sizeof name, "%s-existing-%s", editor ? "editor" : "block", oldlangs[i]);
            snapshot(name); finish();
        }
    }
    free(blank); free(logs);
}

/* These are the existing palette branches, stated independently of the lexer.
 * A plain widget with its foreground set to this color supplies raster-level
 * expected severity glyphs, including antialiasing, in both themes. */
static cui_color severity_color(int kind, bool dark) {
    if (kind == 5) return cui_token_color(ui, CUI_TOKEN_TEXT_MUTED);
    if (kind == 6) return dark ? cui_oklch(.78f,.12f,250,1) : cui_oklch(.50f,.17f,255,1);
    if (kind == 4) return dark ? cui_oklch(.80f,.13f,60,1) : cui_oklch(.58f,.16f,50,1);
    if (kind == 7) return dark ? cui_oklch(.76f,.12f,350,1) : cui_oklch(.52f,.18f,355,1);
    return dark ? cui_oklch(.76f,.14f,305,1) : cui_oklch(.52f,.20f,305,1);
}

static void severity_picture(bool use_editor, bool dark, const char *label,
                             const char *level, int token_kind, int separator) {
    const char *prefix = "23:59:59.1234567 ", *message = "message tailEND";
    const char *gaps[] = { "   ", "\t", "\t  " };
    char text[128], plain_text[128], masked[128], name[96];
    int begin = (int)strlen(prefix), end = begin + (int)strlen(level);
    snprintf(text, sizeof text, "%s%s%s%s", prefix, level, gaps[separator], message);
    /* Preserve the block's existing tab-leading-token width behavior. The
     * editor uses real tab stops. Spaces-only plain text is an independent
     * comparison that cannot silently lose a whitespace-leading message. */
    int spaces = 3;
    if (separator) spaces = use_editor ? 4 - end % 4 + (separator == 2 ? 2 : 0)
                                      : 4 * (separator == 2 ? 3 : 1);
    snprintf(plain_text, sizeof plain_text, "%s%s", prefix, level);
    memset(plain_text + end, ' ', spaces);
    snprintf(plain_text + end + spaces, sizeof plain_text - end - spaces, "%s", message);
    unsigned char *plain = malloc(PIXELS), *without_level = malloc(PIXELS);
    unsigned char *colored = malloc(PIXELS), *without_message = malloc(PIXELS);
    CHECK(plain && without_level && colored && without_message);

    start(use_editor, "text", plain_text); cui_set_theme(ui, dark ? CUI_THEME_DARK : CUI_THEME_LIGHT);
    settle(); render(); memcpy(plain, pixels, PIXELS);
    cui_color expected_color = severity_color(token_kind, dark);
    cui_theme_get(ui)->colors[CUI_TOKEN_FOREGROUND] = expected_color;
    frame(); render(); memcpy(colored, pixels, PIXELS); finish();

    snprintf(masked, sizeof masked, "%s", plain_text); memset(masked + begin, ' ', end - begin);
    start(use_editor, "text", masked); cui_set_theme(ui, dark ? CUI_THEME_DARK : CUI_THEME_LIGHT);
    settle(); render(); memcpy(without_level, pixels, PIXELS); finish();
    snprintf(masked, sizeof masked, "%s", plain_text); memset(masked + end + spaces, ' ', strlen(message));
    start(use_editor, "text", masked); cui_set_theme(ui, dark ? CUI_THEME_DARK : CUI_THEME_LIGHT);
    settle(); render(); memcpy(without_message, pixels, PIXELS); finish();

    start(use_editor, "logs", text); cui_set_theme(ui, dark ? CUI_THEME_DARK : CUI_THEME_LIGHT);
    settle();
    CHECK(!strcmp(buffer, text));
    snprintf(name, sizeof name, "%s-severity-%s-%s", use_editor ? "editor" : "block", dark ? "dark" : "light", label);
    snapshot(name);
    int level_ink = 0, changed = 0, outside = 0, palette = 0, message_ink = 0;
    for (int p = 0; p < PIXELS; p += 4) {
        if (memcmp(plain + p, without_level + p, 4)) {
            level_ink++;
            if (memcmp(plain + p, pixels + p, 4)) changed++;
            if (memcmp(colored + p, pixels + p, 4)) palette++;
        } else if (memcmp(plain + p, pixels + p, 4)) outside++;
        if (memcmp(plain + p, without_message + p, 4)) message_ink++;
    }
    CHECK(level_ink > 10 && changed > 10);
    CHECK(outside == 0); /* Timestamp, separators, complete message and background. */
    CHECK(palette == 0);
    CHECK(message_ink > 10); /* Equality cannot pass with an invisible plain control. */
    printf("SEVERITY\t%s\tlevel-ink=%d\tmessage-ink=%d\toutside=%d\tpalette=%d\n",
           name, level_ink, message_ink, outside, palette);
    finish(); free(plain); free(without_level); free(colored); free(without_message);
}

static void severity_pictures(void) {
    const char *labels[] = { "trace", "debug", "info", "information", "warn", "warning", "error", "critical", "fatal" };
    const char *levels[] = { "TrAcE", "dEbUg", "iNfO", "InFoRmAtIoN", "WaRn", "wArNiNg", "eRrOr", "cRiTiCaL", "FaTaL" };
    const int kinds[] = { 5, 5, 6, 6, 4, 4, 7, 1, 1 };
    for (int widget = 0; widget < 2; widget++) for (int dark = 0; dark < 2; dark++) {
        for (int i = 0; i < 9; i++) severity_picture(widget == 0, dark != 0, labels[i], levels[i], kinds[i], 0);
        severity_picture(widget == 0, dark != 0, "info-tab", "INFO", 6, 1);
        severity_picture(widget == 0, dark != 0, "info-mixed", "INFO", 6, 2);
    }
}

static void scrolling(void) {
    char *text = malloc(BUFFER_CAP); CHECK(text != NULL);
    int at = 0;
    for (int row = 0; row < 80; row++) {
        at += snprintf(text + at, BUFFER_CAP - at, "    row%03d ", row);
        for (int i = 0; i < 600; i++) text[at++] = 'a' + row % 26;
        at += snprintf(text + at, BUFFER_CAP - at, " tail%03d\n", row);
    }
    text[at] = 0;
    for (int kind = 0; kind < 2; kind++) {
        char name[80]; const char *prefix = kind == 0 ? "editor" : "block";
        start(kind == 0, "logs", text); settle();
        wheel(0, 0); /* Normalize hover before exact origin/reset comparison. */
        if (!editor) CHECK(scroll()->x == 0 && scroll()->y == 0);
        snprintf(name, sizeof name, "%s-scroll-top", prefix); snapshot(name);
        unsigned char *top = malloc(PIXELS); CHECK(top != NULL); memcpy(top, pixels, PIXELS);
        unsigned char *previous = malloc(PIXELS); CHECK(previous != NULL);
        wheel(0, -8); if (!editor) CHECK(scroll()->y > 50);
        snprintf(name, sizeof name, "%s-scroll-y", prefix); snapshot(name);
        CHECK(memcmp(top, pixels, PIXELS) != 0);
        memcpy(previous, pixels, PIXELS);
        wheel(-12, 0); if (!editor) CHECK(scroll()->x > 100);
        snprintf(name, sizeof name, "%s-scroll-xy", prefix); snapshot(name);
        CHECK(memcmp(previous, pixels, PIXELS) != 0);
        wheel(-100000, -100000);
        float xmax = scroll()->x, ymax = scroll()->y;
        if (!editor) CHECK(xmax > 100 && ymax > 1000 && xmax < 10000 && ymax < 3000);
        render(); memcpy(previous, pixels, PIXELS);
        wheel(-100000, -100000);
        render(); CHECK(!memcmp(previous, pixels, PIXELS));
        if (!editor) CHECK(fabsf(scroll()->x - xmax) < 0.1f && fabsf(scroll()->y - ymax) < 0.1f);
        snprintf(name, sizeof name, "%s-scroll-clamped", prefix); snapshot(name);
        if (editor) printf("SCROLL\teditor\txy-displacement-and-pixel-clamping\n");
        else printf("SCROLL\t%s\tmax=%.1f,%.1f\n", prefix, xmax, ymax);
        wheel(100000, 100000); if (!editor) CHECK(scroll()->x == 0 && scroll()->y == 0);
        CHECK(!strcmp(buffer, text));
        snprintf(name, sizeof name, "%s-scroll-reset", prefix); snapshot(name);
        CHECK(same_scroll_content(top, pixels));
        free(top); free(previous); finish();
    }
    free(text);
}

static void editing(void) {
    const char *text = "  café\talpha\n\tbeta logs\n";
    start(true, "logs", text); capacity = strlen(text) + 1;
    memset(buffer + capacity, 0x5a, 16); settle();
    cui_code_editor_select(ui, "subject", 2, 7); frame();
    CHECK(result.focused && result.anchor == 2 && result.cursor == 7);
    CHECK(result.length == (int)strlen(text) && result.line_count == 3 && !result.changed);
    key(CUI_KEY_C, CUI_MOD_CTRL);
    CHECK(clipboard_calls == 1 && !strcmp(clipboard, "café"));
    snapshot("editor-readonly-selection");
    cui_input_text(ui, "ignored"); frame(); CHECK(!result.changed);
    cui_key blocked[] = { CUI_KEY_BACKSPACE, CUI_KEY_DELETE, CUI_KEY_ENTER, CUI_KEY_TAB };
    for (int i = 0; i < 4; i++) { key(blocked[i], 0); CHECK(!result.changed && !strcmp(buffer, text)); }
    /* Readonly Tab may legitimately move focus. Restore focus/selection before
     * exercising clipboard shortcuts, rather than accidentally testing no-op
     * input delivered to an unfocused widget. */
    cui_code_editor_select(ui, "subject", 2, 7); frame(); CHECK(result.focused);
    key(CUI_KEY_V, CUI_MOD_CTRL); CHECK(!result.changed && !strcmp(buffer, text));
    key(CUI_KEY_X, CUI_MOD_CTRL); CHECK(!result.changed && !strcmp(buffer, text));
    key(CUI_KEY_A, CUI_MOD_CTRL);
    CHECK(result.anchor == 0 && result.cursor == (int)strlen(text));
    key(CUI_KEY_C, CUI_MOD_CTRL);
    CHECK(clipboard_calls == 3 && !strcmp(clipboard, text));
    for (int i = 0; i < 16; i++) CHECK((unsigned char)buffer[capacity + i] == 0x5a);
    snapshot("editor-readonly-all"); finish();

    start(true, "logs", "hi"); read_only = false; capacity = 16; settle();
    cui_code_editor_select(ui, "subject", 2, 2); frame();
    cui_input_text(ui, " café"); frame();
    CHECK(result.changed && !result.refused && !strcmp(buffer, "hi café"));
    cui_input_text(ui, "01234567890123456789"); frame();
    CHECK(result.refused && !result.changed && !strcmp(buffer, "hi café"));
    finish();
    printf("EDIT\treadonly-copy=utf8-exact\tmutations=blocked\teditable-capacity=checked\n");
}

int main(void) {
    buffer = malloc(BUFFER_CAP); pixels = malloc(PIXELS);
    CHECK(buffer && pixels); if (!buffer || !pixels) return 1;
    tokenizer_cases(); severity_cases(); pictures(); severity_pictures(); scrolling(); editing();
    free(buffer); free(pixels);
    printf("%d checks, %d failed\n", checks, failed);
    return failed != 0;
}
