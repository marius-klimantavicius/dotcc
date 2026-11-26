/* Native-only oracle, appended to a PRIVATE cui_code.c after its three public
 * tokenizer definitions have been renamed. Never translated or product-linked.
 * The marker is local to this oracle; no managed marker representation is known.
 */
static const char *const logs_reference_tag[] = { NULL };

/* Parse fields as bounded slices, then classify the complete level via a table.
 * This deliberately uses neither the product's descriptor nor its lexer logic.
 * There are no locale-sensitive digit/case rules and no NUL-terminated reads. */
static bool logs_reference_space(char c) { return c == ' ' || c == '\t'; }
static int logs_reference_level(const char *text, int length, int *begin, int *end) {
    static const struct { const char *word; int length, kind; } levels[] = {
        { "trace", 5, 5 }, { "debug", 5, 5 }, { "info", 4, 6 },
        { "information", 11, 6 }, { "warn", 4, 4 }, { "warning", 7, 4 },
        { "error", 5, 7 }, { "critical", 8, 1 }, { "fatal", 5, 1 }
    };
    int stamp = 0;
    while (stamp < length && !logs_reference_space(text[stamp])) stamp++;
    if (stamp < 8 || stamp == length) return 0;
    if (text[2] != ':' || text[5] != ':') return 0;
    const int positions[] = { 0, 1, 3, 4, 6, 7 };
    for (int i = 0; i < 6; i++)
        if (text[positions[i]] < '0' || text[positions[i]] > '9') return 0;
    int hour = (text[0] - '0') * 10 + text[1] - '0';
    int minute = (text[3] - '0') * 10 + text[4] - '0';
    int second = (text[6] - '0') * 10 + text[7] - '0';
    if (hour > 23 || minute > 59 || second > 59) return 0;
    if (stamp != 8) {
        if (stamp < 10 || stamp > 16 || text[8] != '.') return 0;
        for (int i = 9; i < stamp; i++) if (text[i] < '0' || text[i] > '9') return 0;
    }
    *begin = stamp;
    while (*begin < length && logs_reference_space(text[*begin])) ++*begin;
    *end = *begin;
    while (*end < length && !logs_reference_space(text[*end])) ++*end;
    for (int i = 0; i < (int)(sizeof levels / sizeof levels[0]); i++) {
        if (*end - *begin != levels[i].length) continue;
        int j = 0;
        for (; j < levels[i].length; j++) {
            char c = text[*begin + j];
            if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
            if (c != levels[i].word[j]) break;
        }
        if (j == levels[i].length) return levels[i].kind;
    }
    return 0;
}

cui__lang cui__lang_for(const char *name) {
    cui__lang result = logs_reference_upstream_lang_for(name);
    if (name && !strcmp(name, "logs")) {
        memset(&result, 0, sizeof result);
        result.kw = logs_reference_tag;
        result.types = logs_reference_tag;
    }
    return result;
}

int cui__tokenize(const cui__lang *lang, bool json, const char *text, int length,
                  bool *block, cui__tok *tokens, int capacity) {
    if (lang->kw != logs_reference_tag)
        return logs_reference_upstream_tokenize(lang, json, text, length, block, tokens, capacity);
    if (length <= 0 || capacity <= 0) return 0;
    int begin = 0, end = 0;
    int kind = logs_reference_level(text, length, &begin, &end);
    if (kind) {
        int message = end;
        while (message < length && logs_reference_space(text[message])) message++;
        cui__tok spans[4] = { { 0, begin, 0 }, { begin, end - begin, (uint8_t)kind },
                             { end, message - end, 0 }, { message, length - message, 0 } };
        int count = 0;
        for (int i = 0; i < 4 && count < capacity; i++)
            if (spans[i].len) tokens[count++] = spans[i];
        return count;
    }
    /* Unrecognized lines retain the whitespace-preserving plain fallback. */
    int indent = 0, count = 0;
    while (indent < length && (text[indent] == ' ' || text[indent] == '\t')) indent++;
    if (capacity > count && indent > 0) {
        tokens[count].start = 0; tokens[count].len = indent; tokens[count].kind = 0;
        count++;
    }
    if (capacity > count && length > indent) {
        tokens[count].start = indent; tokens[count].len = length - indent; tokens[count].kind = 0;
        count++;
    }
    return count;
}

int cui__tokenize_lang(const char *name, const char *text, int length, bool *block,
                       cui__tok *tokens, int capacity) {
    return logs_reference_upstream_tokenize_lang(name, text, length, block, tokens, capacity);
}
