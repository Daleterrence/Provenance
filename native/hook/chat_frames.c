#define CR_LINES 256
#define CR_RAW 128            /* matches the viewer's ring size, a busy room can land 3s of lines in one pump */
#define CR_PEOPLE 128

#define CR_REPLIES 4
#define CR_WAIT_MS 360000
#define CR_BYE_MS 5000
#define CR_TRIES_ENTER 3600
#define CR_TRIES 5
#define CR_TRIES_FRAME 20
#define CR_TEXT_MAX 400
#define CR_NAME_MAX 15

typedef struct { char text[0x200]; char chan[0x40]; DWORD lo, hi; int whisper; } cr_raw;
typedef struct { DWORD lo, hi; int key, member, away, master; WCHAR name[0x21]; } cr_person;
typedef struct { DWORD seq, time; int kind, me, from, colour, emote; WCHAR name[0x21]; WCHAR text[0x201]; } cr_line;

enum { CRK_SAY, CRK_ENTERED, CRK_LEFT, CRK_AWAY, CRK_BACK, CRK_MASTER, CRK_KICKED, CRK_WHISPER };
static const char *const g_cr_kind[] = { "say", "entered", "left", "away", "back", "master", "kicked", "whisper" };

enum { CR_OUT, CR_AWAY, CR_JOIN, CR_WHO, CR_TOPIC, CR_IN, CR_PART, CR_SETTOPIC, CR_MODE_N, CR_MODE_K, CR_MODE_L, CR_BYE };
enum { CRW_NONE, CRW_CMD, CRW_MSG };
enum { CRM_SAY, CRM_HELLO = 2, CRM_REPLY = 3, CRM_KEY = 7, CRM_BYE = 8, CRM_MASTER = 10, CRM_KICK = 11 };
enum { MO_NONE, MO_KICK, MO_MASTER, MO_KEY, MO_SETTINGS };
enum { MS_BAN, MS_KICKFRAME, MS_KICK, MS_OP, MS_OPFRAME, MS_UNKEY, MS_KEY, MS_KEYFRAME, MS_TOPIC, MS_LIMIT };
#define CR_SLOT_TOPIC 0x33
#define CR_SLOT_TOPIC_MAX 72

static int g_cr_used;
static void *g_cr_room_notice;

static cr_raw g_cr_raw[CR_RAW];
static volatile LONG g_cr_raw_n;
static int g_cr_raw_lost;

static int g_cr_msg_kind = -1, g_cr_skip_topic, g_cr_reread, g_cr_kicked_me;
static ULONGLONG g_cr_out_by;
static char g_cr_cancel_tok[48];
static DWORD g_cr_written_seq;
static ULONGLONG g_cr_written_at;
static ULONGLONG g_cr_sent_at;
static char g_cr_room[64], g_cr_key[32];
static WCHAR g_cr_nick[CR_NAME_MAX + 1];
static char g_cr_frame[0x200];
static char g_cr_tok[48], g_cr_state[32] = "";
static char g_cr_stok[48], g_cr_sstate[32] = "";
static unsigned __int64 g_cr_me;
static BYTE g_cr_slot[0x98];
static BYTE g_cr_mem[0x40 * 16];
static cr_person g_cr_people[CR_PEOPLE];
static int g_cr_people_n, g_cr_next_key;
static cr_line g_cr_line[CR_LINES];
static int g_cr_line_n, g_cr_line_next, g_cr_lines_dirty;
static DWORD g_cr_seq;
static int g_cr_making;
static char g_cr_new_topic[0x80], g_cr_new_limit[4];
static int g_cr_colour = -1, g_cr_emote;
static int g_cr_mop, g_cr_msteps[4], g_cr_mn, g_cr_mi;
static DWORD g_cr_mlo, g_cr_mhi;
static WCHAR g_cr_mname[0x21];
static char g_cr_mtok[48], g_cr_mstate[32] = "", g_cr_newkey[32];

static int chat_frame_session(BYTE *b) { return pc_has(b, SV_CHAT_SESSION) ? pc_chat_session(b) : NO_CHAT_LINK; }

static DWORD chat_frame_now(void)
{
    ULARGE_INTEGER t;
    GetSystemTimeAsFileTime((FILETIME *)&t);
    return (DWORD)(t.QuadPart / 10000000ull - 11644473600ull);
}

/* polcore's room callbacks run inside its line handling on the hold loop's thread, so copy and get out. With no room
   open a line's dropped */
static void chat_frame_take(const char *text, const char *chan, DWORD lo, DWORD hi, int whisper)
{
    LONG n = g_cr_raw_n;
    if (!g_s.cr_open || !text || !chan || IsBadStringPtrA(text, 0x200) || IsBadStringPtrA(chan, 0x40)) return;
    if (n >= CR_RAW) { g_cr_raw_lost++; return; }
    lstrcpynA(g_cr_raw[n].text, text, sizeof g_cr_raw[n].text);
    lstrcpynA(g_cr_raw[n].chan, chan, sizeof g_cr_raw[n].chan);
    g_cr_raw[n].lo = lo;
    g_cr_raw[n].hi = hi;
    g_cr_raw[n].whisper = whisper;
    g_cr_raw_n = n + 1;
}
static void __cdecl chat_frame_line(const char *text, const char *chan, DWORD lo, DWORD hi) { chat_frame_take(text, chan, lo, hi, 0); }
static void __cdecl chat_frame_private(const char *text, DWORD myLo, DWORD myHi, DWORD lo, DWORD hi)
{
    (void)myLo; (void)myHi;
    chat_frame_take(text, "", lo, hi, 1);
}
static int __cdecl chat_frame_notice(const char *text, const char *chan, DWORD lo, DWORD hi)
{
    int r = ((int (__cdecl *)(const char *, const char *, DWORD, DWORD))g_cr_room_notice)(text, chan, lo, hi);
    if (r == 0) chat_frame_take(text, chan, lo, hi, 0);
    return r;
}
static void chat_frame_push_callbacks(BYTE *b, void *cb[6])
{
    g_cr_room_notice = pc_slot(b, SV_ROOM_NOTICE);
    cb[0] = (void *)chat_frame_private;
    cb[1] = pc_slot(b, SV_PUSH_DEFAULT);
    cb[2] = (void *)chat_frame_line;
    cb[3] = g_cr_room_notice ? (void *)chat_frame_notice : NULL;
    cb[4] = (void *)mail_inbox_raw;
    cb[5] = (void *)mail_inbox_evt;
}

static void chat_frame_wide(BYTE *b, const char *sj, WCHAR *w, int cap)
{
    static char tmp[0x201];
    memset(tmp, 0, sizeof tmp);
    lstrcpynA(tmp, sj, sizeof tmp - 2);
    memset(w, 0, cap * sizeof(WCHAR));
    if (!tmp[0] || cap < 0x202) return;
    pc_sjis_to_wide(b, w, tmp, WIDE_GETA);
    w[cap - 1] = 0;
}
static int chat_frame_sjis(BYTE *b, const WCHAR *w, char *out, int cap)
{
    int n = pc_wide_to_sjis(b, NULL, w, SJIS_GETA);
    out[0] = 0;
    if (n < 0 || n >= cap) return -1;
    pc_wide_to_sjis(b, out, w, SJIS_GETA);
    out[n] = 0;
    return n;
}
/* svc 0xa40 never fails, it puts its default in for anything Shift-JIS hasn't got, so it's checked on the way back */
static int chat_frame_sjis_exact(BYTE *b, const WCHAR *w, char *out, int cap)
{
    static WCHAR back[0x202];
    int n = chat_frame_sjis(b, w, out, cap);
    if (n < 0) return -1;
    chat_frame_wide(b, out, back, 0x202);
    return lstrcmpW(back, w) ? -1 : n;
}
static void chat_frame_u8(const WCHAR *w, char *out, int cap)
{
    int n = json_cut((WCHAR *)w, lstrlenW(w), cap - 1, json_utf8_len, NULL), m;
    m = n > 0 ? WideCharToMultiByte(CP_UTF8, 0, w, n, out, cap - 1, NULL, NULL) : 0;
    out[m > 0 ? m : 0] = 0;
}
static void chat_frame_copy_but(WCHAR *out, int cap, const WCHAR *src, int n, WCHAR keep)
{
    int i;
    for (i = 0; i < n && i < cap - 1 && src[i]; i++) out[i] = src[i] < 0x20 && src[i] != keep ? L' ' : src[i];
    out[i] = 0;
}
static void chat_frame_copy(WCHAR *out, int cap, const WCHAR *src, int n) { chat_frame_copy_but(out, cap, src, n, 0); }
static void chat_frame_text(WCHAR *out, int cap, const WCHAR *src, int n) { chat_frame_copy_but(out, cap, src, n, L'\n'); }

static cr_person *chat_frame_person_for(DWORD lo, DWORD hi, int add)
{
    int i, drop = -1;
    for (i = 0; i < g_cr_people_n; i++)
        if (g_cr_people[i].lo == lo && g_cr_people[i].hi == hi) return &g_cr_people[i];
    if (!add) return NULL;
    if (g_cr_people_n < CR_PEOPLE) i = g_cr_people_n++;
    else {
        for (i = 0; i < CR_PEOPLE; i++)
            if (!g_cr_people[i].member && (drop < 0 || g_cr_people[i].key < g_cr_people[drop].key)) drop = i;
        if (drop < 0) return NULL;
        i = drop;
    }
    memset(&g_cr_people[i], 0, sizeof g_cr_people[i]);
    g_cr_people[i].lo = lo;
    g_cr_people[i].hi = hi;
    g_cr_people[i].key = ++g_cr_next_key;
    return &g_cr_people[i];
}
static int chat_frame_is_me(DWORD lo, DWORD hi)
{
    return g_cr_me && lo == (DWORD)g_cr_me && hi == (DWORD)(g_cr_me >> 32);
}
static int chat_frame_master_is_me(void)
{
    for (int i = 0; i < g_cr_people_n; i++)
        if (g_cr_people[i].member && g_cr_people[i].master && chat_frame_is_me(g_cr_people[i].lo, g_cr_people[i].hi)) return 1;
    return 0;
}

static cr_line *chat_frame_add_line(int kind, int me, const cr_person *p, const WCHAR *name, const WCHAR *text)
{
    cr_line *l = &g_cr_line[g_cr_line_next];
    memset(l, 0, sizeof *l);
    l->colour = -1;
    l->seq = ++g_cr_seq;
    l->time = chat_frame_now();
    l->kind = kind;
    l->me = me;
    l->from = p ? p->key : 0;
    chat_frame_copy(l->name, 0x21, name ? name : L"", 0x20);
    chat_frame_text(l->text, 0x201, text ? text : L"", 0x200);
    g_cr_line_next = (g_cr_line_next + 1) % CR_LINES;
    if (g_cr_line_n < CR_LINES) g_cr_line_n++;
    g_cr_lines_dirty = 1;
    g_snap_dirty = 1;
    return l;
}

static int chat_frame_hex(WCHAR c)
{
    if (c >= L'0' && c <= L'9') return c - L'0';
    if (c >= L'a' && c <= L'n') return c - L'a' + 10;
    if (c >= L'A' && c <= L'N') return c - L'A' + 10;
    return c == L'z' ? -1 : 0;
}
static int chat_room_key_ok(const char *s);

static int chat_frame_tab(const WCHAR *w, int n, int from)
{
    for (int i = from; i < n; i++) if (w[i] == L'\t') return i;
    return -1;
}
static void chat_frame_parse(const WCHAR *w, DWORD lo, DWORD hi, int whisper)
{
    WCHAR name[0x21], text[0x201];
    int n = lstrlenW(w), tab;
    cr_person *p;
    if (n < 1 || chat_frame_is_me(lo, hi)) return;
    if (whisper) {
        if (w[0] != L'1' || n < 6 || (tab = chat_frame_tab(w, n, 6)) < 0 || !(p = chat_frame_person_for(lo, hi, 0)) || !p->member) return;
        chat_frame_copy(name, 0x21, w + 6, tab - 6);
        chat_frame_text(text, 0x201, tab + 3 <= n ? w + tab + 3 : L"", 0x200);
        if (name[0]) lstrcpyW(p->name, name);
        chat_frame_add_line(CRK_WHISPER, 0, p, name, text);
        return;
    }
    p = chat_frame_person_for(lo, hi, 1);
    switch (w[0]) {
    case L'0':
        if (n < 6 || (tab = chat_frame_tab(w, n, 6)) < 0) return;
        chat_frame_copy(name, 0x21, w + 6, tab - 6);
        chat_frame_text(text, 0x201, tab + 3 <= n ? w + tab + 3 : L"", 0x200);
        if (p && name[0]) lstrcpyW(p->name, name);
        {
            cr_line *l = chat_frame_add_line(CRK_SAY, 0, p, name, text);
            int page = chat_frame_hex(w[1]) * 16 + chat_frame_hex(w[2]);
            l->colour = chat_frame_hex(w[5]);
            l->emote = w[1] == L'z' || w[2] == L'z' || page < 0 ? 0 : chat_frame_hex(w[3]) * 16 + chat_frame_hex(w[4]);
        }
        return;
    case L'7':
        if (p && p->master && n > 8) {
            char k[32];
            int m = WideCharToMultiByte(CP_ACP, 0, w + 8, -1, k, sizeof k, NULL, NULL);
            if (m > 1 && chat_room_key_ok(k)) lstrcpynA(g_cr_key, k, sizeof g_cr_key);
            SecureZeroMemory(k, sizeof k);
        }
        return;
    case L'2':
    case L'3':
        chat_frame_copy(name, 0x21, n > 0x68 ? w + 0x68 : L"", 0x20);
        if (p) {
            if (name[0]) lstrcpyW(p->name, name);
            p->away = n > 0x67 && w[0x67] == L'0';
        }
        if (w[0] == L'3') return;
        chat_frame_add_line(CRK_ENTERED, 0, p, name, NULL);
        if (g_s.cr_open && g_s.cr_replies < CR_REPLIES) g_s.cr_replies++;
        return;
    case L'9':
        if (n < 6 || (tab = chat_frame_tab(w, n, 6)) < 0) return;
        chat_frame_copy(name, 0x21, w + 6, tab - 6);
        if (p && name[0]) lstrcpyW(p->name, name);
        if (tab + 3 < n && w[tab + 3] == L'0') {
            int at = tab + 3 + (tab - 6) + 2;
            chat_frame_text(text, 0x201, at < n ? w + at : L"", 0x200);
            for (int i = 0; text[i]; i++) if (text[i] == L'\t') { text[i] = 0; break; }
            if (p) p->away = 1;
            chat_frame_add_line(CRK_AWAY, 0, p, name, text);
        } else {
            if (p) p->away = 0;
            chat_frame_add_line(CRK_BACK, 0, p, name, NULL);
        }
        return;
    case L'a':
    case L'b':
        chat_frame_copy(name, 0x21, n > 8 ? w + 8 : L"", 0x20);
        if (w[0] == L'b' && p && p->master && !lstrcmpW(name, g_cr_nick)) g_cr_kicked_me = 1;
        chat_frame_add_line(w[0] == L'a' ? CRK_MASTER : CRK_KICKED, 0, NULL, name, NULL);
        return;
    }
}

static void chat_frame_hello(BYTE *b, int type, WCHAR *w)
{
    int lang = pc_viewer_language_or(b, 0);
    wsprintfW(w, L"%xz000000000000000z0z000z000z000z000z000z000z000z000z0000000z0000000z000000000000000z000000000000000z0%x%x1",
              type, (lang >> 4) & 0xf, lang & 0xf);
    lstrcpynW(w + 104, g_cr_nick, CR_NAME_MAX + 1);
}
static void chat_frame_say(BYTE *b, const WCHAR *text, WCHAR *w, int cap)
{
    static const WCHAR cc[] = L"0123456789abcdefghijklmn";
    int lang = pc_viewer_language_or(b, 0), n;
    wsprintfW(w, L"%x%2x%2x%c", 0, 0, g_cr_emote,
              g_cr_colour >= 0 ? cc[g_cr_colour + 5] : chat_frame_master_is_me() ? L'2' : L'0');
    lstrcatW(w, g_cr_nick);
    n = lstrlenW(w);
    wsprintfW(w + n, L"\t%02x", lang & 0xff);
    n = lstrlenW(w);
    lstrcpynW(w + n, text, cap - n);
}
/* from 0x1fa bytes polcore sends the line with no checksum */
static int chat_frame_fits(int frameBytes) { return 16 + lstrlenA(g_cr_room) + frameBytes < 0x1fa; }
