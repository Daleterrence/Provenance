/* chat_name.dic as polcore decodes it, every character inverted */
#define CN_HEAD 0x8120
#define CN_TRIE 0x22c
#define CN_WHOLE_HEAD 0x1c
enum { CN_ANY, CN_START, CN_END, CN_WHOLE, CN_ALLOWED };

static BYTE *g_cn;
static DWORD g_cn_n;
static int g_cn_tried;

static BYTE chat_name_u8(DWORD at) { return at < g_cn_n ? g_cn[at] : 0; }
static WORD chat_name_u16(DWORD at) { return at <= g_cn_n - 2 ? *(WORD *)(g_cn + at) : 0; }
static DWORD chat_name_u32(DWORD at) { return at <= g_cn_n - 4 ? *(DWORD *)(g_cn + at) : 0; }
static DWORD chat_name_part(DWORD table, int part, DWORD head) { return table + head + chat_name_u32(table + part * 4); }
static int chat_name_skips(WORD c) { return (chat_name_u32(8 + (c >> 5) * 4) >> (c & 31)) & 1; }
static WORD chat_name_fold(WORD c)
{
    BYTE page = g_cn[0x8008 + (c >> 8)];
    return page ? chat_name_u16(0x7f20 + (page * 0x100 + (c & 0xff)) * 2) : c;
}

/* the count's the viewer's own sum, uneven around skipped characters */
static int chat_name_walk(DWORD t, const WORD *s, int n, int p, int left, DWORD node)
{
    int fold = chat_name_u32(t + 0x28) != 0, out = 0, steps, i;
    for (steps = 0; steps < 0x100; steps++) {
        BYTE kind = chat_name_u8(node);
        WORD child = chat_name_u16(node + 2), next;
        DWORD at = (chat_name_u32(node + 4) >> 1) * 2;
        if (kind == 0) {
            DWORD keys = chat_name_part(t, 2, CN_TRIE) + at;
            int lo = 0, hi = chat_name_u8(node + 1) - 1;
            WORD c;
            for (i = 0; p + i <= n && chat_name_skips(s[p + i]); ) if (++i >= left) return -1;
            if (p + i > n) return -1;
            c = fold ? chat_name_fold(s[p + i]) : s[p + i];
            while (lo < hi) {
                int mid = (lo + hi) >> 1;
                if (chat_name_u16(keys + mid * 2) < c) lo = mid + 1;
                else hi = mid;
            }
            if (chat_name_u16(keys + lo * 2) != c) return -1;
            next = child ? chat_name_u16(chat_name_part(t, 1, CN_TRIE) + (child + lo) * 2) : 0;
            if (!next) return out + i + 1;
            out++;
            left--;
            p += i + 1;
        } else if (kind == 1) {
            DWORD tail = chat_name_part(t, 3, CN_TRIE) + at;
            for (i = 0; chat_name_u16(tail); i++) {
                WORD have, want = chat_name_u16(tail);
                if (p + i > n) return -1;
                have = s[p + i];
                if (chat_name_skips(have)) continue;
                if (i >= left || (fold ? chat_name_fold(have) != chat_name_fold(want) : have != want)) return -1;
                tail += 2;
            }
            out += i;
            next = child ? chat_name_u16(chat_name_part(t, 1, CN_TRIE) + child * 2) : 0;
            if (!next) return out;
            left -= i;
            p += i;
        } else return -1;
        node = chat_name_part(t, 4, CN_TRIE) + next * 8;
    }
    return -1;
}

static int chat_name_word(int table, const WORD *s, int n, int at)
{
    DWORD t = chat_name_u32(0x810c + table * 4), row, node;
    WORD c;
    if (!t) return -1;
    c = chat_name_u32(t + 0x28) ? chat_name_fold(s[at]) : s[at];
    row = chat_name_u16(t + 0x2c + (c >> 8) * 2);
    node = row ? chat_name_u16(chat_name_part(t, 0, CN_TRIE) + ((c & 0xff) + row * 0x100) * 2) : 0;
    return node ? chat_name_walk(t, s, n, at + 1, n - at - 1, chat_name_part(t, 4, CN_TRIE) + node * 8) : -1;
}

/* picks the longer of two words, the listed one or the allowed one */
static int chat_name_find(int table, const WORD *s, int n, int *len)
{
    for (int i = 0; i < n; ) {
        int m, ok;
        if (chat_name_skips(s[i]) || (m = chat_name_word(table, s, n, i)) < 0) { i++; continue; }
        ok = chat_name_word(CN_ALLOWED, s, n, i);
        if (ok < 0 || m > ok) { *len = m + 1; return i; }
        i += ok ? ok : 1;
    }
    return -1;
}

static int chat_name_is_whole_word(const WORD *s, int n)
{
    DWORD t = chat_name_u32(0x810c + CN_WHOLE * 4), e, sum = 0;
    WORD f[64];
    int fold, tries, i;
    if (!t) return 0;
    fold = chat_name_u32(t + 0x18) != 0;
    for (i = 0; i < n; i++) sum += f[i] = fold ? chat_name_fold(s[i]) : s[i];
    f[n] = 0;
    e = chat_name_u32(chat_name_part(t, 0, CN_WHOLE_HEAD) + (sum & 0x3ff) * 4);
    for (tries = 0; e && tries < 0x1000; tries++) {
        DWORD entry = chat_name_part(t, 1, CN_WHOLE_HEAD) + (e - 1) * 8;
        DWORD word = chat_name_part(t, 2, CN_WHOLE_HEAD) + chat_name_u32(entry) * 2;
        for (i = 0; i <= n && chat_name_u16(word + i * 2) == f[i]; i++) if (!f[i]) return 1;
        e = chat_name_u32(entry + 4);
    }
    return 0;
}

static int chat_name_all_skipped(const WORD *s, int from, int to)
{
    for (; from < to; from++) if (!chat_name_skips(s[from])) return 0;
    return 1;
}

static int chat_name_list(BYTE *b)
{
    static const DWORD key[2] = { 1, 0 };
    WCHAR path[0x200 + 16];
    HANDLE f = INVALID_HANDLE_VALUE;
    DWORD sz, got = 0;
    BYTE *buf = NULL;
    if (g_cn_tried) return g_cn != NULL;
    g_cn_tried = 1;
    memset(path, 0, sizeof path);
    if (pc_has(b, SV_DATA_PATH) && pc_has(b, SV_FILE_DECODE) && pc_data_path(b, 0x13, path, 0x1ff, 0) > 0) {
        lstrcatW(path, L"chat_name.dic");
        f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    }
    if (f != INVALID_HANDLE_VALUE) {
        sz = GetFileSize(f, NULL);
        if (sz >= CN_HEAD + 8 && sz < 0x1000000 && !(sz & 7)) buf = (BYTE *)HeapAlloc(GetProcessHeap(), 0, sz);
        if (buf && (!ReadFile(f, buf, sz, &got, NULL) || got != sz || pc_file_decode(b, key, buf, buf, sz) < 0)) {
            HeapFree(GetProcessHeap(), 0, buf);
            buf = NULL;
        }
        CloseHandle(f);
        g_cn_n = sz - 8;
    }
    if (!buf) base_log("chat rooms: chat_name.dic couldn't be read, names aren't checked against it\r\n");
    g_cn = buf;
    return buf != NULL;
}

static int chat_name_blocked(BYTE *b, const WCHAR *name)
{
    WORD s[64];
    int n = lstrlenW(name), at, len = 0;
    if (n < 1 || n > 63 || !chat_name_list(b)) return 0;
    for (at = 0; at < n; at++) s[at] = (WORD)~name[at];
    s[n] = 0;
    if (chat_name_find(CN_ANY, s, n, &len) >= 0 || chat_name_is_whole_word(s, n)) return 1;
    if ((at = chat_name_find(CN_START, s, n, &len)) >= 0 && chat_name_all_skipped(s, 0, at)) return 1;
    return (at = chat_name_find(CN_END, s, n, &len)) >= 0 && chat_name_all_skipped(s, at + len, n);
}
