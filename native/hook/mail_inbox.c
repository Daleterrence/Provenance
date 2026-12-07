#define MAIL_MAX 200
#define MAIL_SEEN 256
typedef struct {
    __declspec(align(8)) BYTE hdr[sizeof(pol_mail)];   /* 8-aligned: 0x518 rejects anything else */
    __declspec(align(8)) BYTE twin[sizeof(pol_mail)];
    int state;                             /* 0 listed, 1 read, 2 failed, 3 real-time, 4 saved, 5 deleted, 6 skip, 7 stored, 8 stored and answered */
    BYTE raw[0x180];
    int raw_len, raw_pending;
    int mid;
    char subj[400];
    char text[13000];
    BYTE att[0x20];
    int has_att;
    int stored, shome, has_twin, twin_deleted, del_tries, del_lost, moved, move_fails;
    int filed, srv_gone, del_failed, read_want, del_early, shown, twin_get;
    int read_tries, read_err;
    ULONGLONG del_at, move_at, read_at;
    char sname[100];
} mailrec;
static int g_mail_listed;
static int message_store_put(BYTE *b, int sub, const BYTE *hdr, const char *body, char *name);
static int message_store_trim(BYTE *b, int sub);
static int message_store_move_read_ex(BYTE *b, const BYTE *hdr, const char *name, int home, int read);
static void message_store_secure_add(const char *name);
static int message_store_imp_pump(BYTE *b);
static int message_store_imp_pending(void);
static void message_store_imp_want(int mid);
static int g_store_open;
#define STORED_TRIES 3
#define MSG_RETRY_MS 60000
#define STORED_MOVE_GAP_MS 2000
static mailrec g_mail[MAIL_MAX];
static BYTE g_mail_seen[MAIL_SEEN][0x1a];
static __declspec(align(8)) BYTE g_inbox[sizeof(pol_mail) * MAIL_MAX];
static int g_mail_fresh;
static char g_mail_state[24] = "pending";
static volatile int g_mail_raw_new;
static int g_mail_fails;
#define NOTICE_MAX 64
static BYTE g_push_q[NOTICE_MAX][MAIL_KEY_SIZE];
static __declspec(align(8)) BYTE g_receipt_q[NOTICE_MAX][MAIL_BUILT_SIZE + 8];
#define SYSTEM_MAX 8
static struct { char subj[0x80], text[0x80]; } g_system[SYSTEM_MAX];

/* body "subject 0x07 text 0x00 [attachment]". Group invitations and their answers add a type-10 {u64 group id,
   char[0x14] name} (svc 0x440 appends it raw). */
static void mail_inbox_parse(BYTE *b, mailrec *m, const char *body, int len)
{
    int i, bel = -1, end;
    for (i = 0; i < len; i++) if (body[i] == 0x07) { bel = i; break; }
    if (bel < 0) m->subj[0] = 0;
    else pol_utf8(b, body, bel > 0x80 ? 0x80 : bel, m->subj, sizeof m->subj);
    for (end = bel + 1; end < len && body[end]; end++) ;
    pol_utf8(b, body + bel + 1, end - bel - 1, m->text, sizeof m->text);
    if (bel >= 0 && pc_mail_att_type(m->hdr) == 10 && len - (end + 1) >= 0x20) {
        memcpy(m->att, body + end + 1, 0x20);
        m->has_att = 1;
    }
}
static int mail_inbox_same(const BYTE *a, const BYTE *c)
{
    return memcmp(a, c, offsetof(pol_mail, name)) == 0 && MAIL(a)->seq == MAIL(c)->seq && MAIL(a)->time == MAIL(c)->time &&
           MAIL(a)->from_slot == MAIL(c)->from_slot && MAIL(a)->to_slot == MAIL(c)->to_slot;
}
static void mail_inbox_ident(const BYTE *h, BYTE out[0x1a])
{
    memcpy(out, h, offsetof(pol_mail, name));
    memcpy(out + 0x10, &MAIL(h)->seq, 8);
    out[0x18] = MAIL(h)->from_slot;
    out[0x19] = MAIL(h)->to_slot;
}
static int mail_inbox_next(int after, unsigned mask)
{
    int best = -1;
    for (int i = 0; i < g_s.mail_n; i++)
        if (g_mail[i].mid > after && ((mask >> g_mail[i].state) & 1) && (best < 0 || g_mail[i].mid < g_mail[best].mid))
            best = i;
    return best;
}
static mailrec *mail_inbox_by_mid(int mid)
{
    for (int i = 0; i < g_s.mail_n; i++) if (g_mail[i].mid == mid) return &g_mail[i];
    return NULL;
}
static ULONGLONG mail_inbox_order(const BYTE *h)
{
    return (ULONGLONG)MAIL(h)->time << 32 | MAIL(h)->seq;
}
static int mail_inbox_held(const mailrec *m)
{
    const BYTE *e = m->hdr, *o;
    if (m->state != 1 || pc_mail_kind(e) != 0) return 0;
    for (int i = 0; i < g_s.mail_n; i++) {
        o = g_mail[i].hdr;
        if (g_mail[i].state == 0 && pc_mail_kind(o) == 0 && MAIL(o)->from_lo == MAIL(e)->from_lo &&
            MAIL(o)->from_hi == MAIL(e)->from_hi && MAIL(o)->from_slot == MAIL(e)->from_slot &&
            mail_inbox_order(o) < mail_inbox_order(e))
            return 1;
    }
    return 0;
}
static int mail_inbox_saved_spare(void)
{
    for (int i = mail_inbox_next(0, 1 << 4); i >= 0; i = mail_inbox_next(g_mail[i].mid, 1 << 4))
        if (g_s.del_job < 0 || i != g_s.del_idx) return i;
    return -1;
}
static void mail_inbox_stored_twin(mailrec *m, const BYTE *hdr)
{
    if (!m->stored || m->has_twin) return;
    memset(m->twin, 0, sizeof m->twin);
    memcpy(m->twin, hdr, MAIL_KEY_SIZE);
    m->has_twin = 1;
    m->twin_get = 1;
    base_log("messages: the server's copy of a stored request or invitation joined it\r\n");
    if (m->state == 5) {
        m->state = 8;
        m->move_fails = 0;
        m->move_at = 0;
    }
}
static int mail_inbox_evictable(void)
{
    int best = -1;
    for (int i = 0; i < g_s.mail_n; i++) {
        unsigned st = g_mail[i].state;
        if (!g_mail[i].stored && !g_mail[i].read_want && (st == 2 || st == 5 || st == 6) &&
            (best < 0 || g_mail[i].mid < g_mail[best].mid)) best = i;
    }
    return best;
}
static mailrec *mail_inbox_add_from(const BYTE *hdr, int listed)
{
    BYTE id[0x1a];
    int i;
    for (i = 0; i < g_s.mail_n; i++)
        if (mail_inbox_same(g_mail[i].hdr, hdr)) {
            if (listed) mail_inbox_stored_twin(&g_mail[i], hdr);
            return NULL;
        }
    mail_inbox_ident(hdr, id);
    for (i = 0; i < g_s.mail_seen_n; i++)
        if (memcmp(g_mail_seen[i], id, sizeof id) == 0) return NULL;
    if (g_s.mail_n < MAIL_MAX) {
        i = g_s.mail_n++;
    } else if ((i = mail_inbox_evictable()) >= 0 || (i = mail_inbox_saved_spare()) >= 0) {
        mail_inbox_ident(g_mail[i].hdr, g_mail_seen[g_s.mail_seen_next]);
        g_s.mail_seen_next = (g_s.mail_seen_next + 1) % MAIL_SEEN;
        if (g_s.mail_seen_n < MAIL_SEEN) g_s.mail_seen_n++;
    } else {
        base_log("messages: cache full (%d) - message not kept this session (still on the server)\r\n", MAIL_MAX);
        return NULL;
    }
    memset(&g_mail[i], 0, sizeof g_mail[0]);
    memcpy(g_mail[i].hdr, hdr, MAIL_KEY_SIZE);
    g_mail[i].mid = ++g_s.mail_mid;
    return &g_mail[i];
}
static mailrec *mail_inbox_add(const BYTE *hdr) { return mail_inbox_add_from(hdr, 0); }
static void mail_inbox_file(BYTE *b, mailrec *m, const char *body, int listed)
{
    char name[100];
    unsigned kd = pc_mail_kind(m->hdr);
    if (!message_store_put(b, 1, m->hdr, body, name)) return;
    m->filed = 1;
    m->shome = g_home;
    lstrcpyA(m->sname, name);
    if (kd == 1 || (kd == 0xe && m->has_att)) {
        m->state = 7;
        m->stored = 1;
        if (listed) {
            memcpy(m->twin, m->hdr, MAIL_KEY_SIZE);
            m->has_twin = 1;
            m->del_early = 1;
        }
    }
    message_store_trim(b, 1);
}
static int mail_inbox_shown_kind(unsigned kd)
{
    return kd == 0 || kd == 1 || kd == 9 || kd == 10 || kd == 0xe || kd == 0xf || kd == 0x10 || kd == 0x12 || kd == 0x13;
}
/* the viewer never writes kinds 5 and 0x1f, or a body with no 0x07 */
static void mail_inbox_unshown(BYTE *b, mailrec *m, const char *body, int len, int listed)
{
    unsigned kd = pc_mail_kind(m->hdr);
    int keep = 0, i;
    for (i = 0; i < len && kd != 5 && kd != 0x1f; i++) if (body[i] == 0x07) { keep = 1; break; }
    if (keep) mail_inbox_file(b, m, body, 0);
    m->state = !listed ? 5 : keep && !m->filed ? 6 : 4;
    base_log("messages: kind %u isn't shown by Provenance - %s\r\n", kd,
             m->filed ? "filed" : keep ? "not filed, so it stays on the server" : "not filed");
}
static void mail_inbox_log_hdr(const char *what, const BYTE *h)
{
    base_log("messages: %s slot=%u kind=%u len=%u seq=%u time=%u 3e=%04x 40=%u 42=%04x\r\n", what,
       MAIL(h)->from_slot, (unsigned)pc_mail_kind(h), MAIL(h)->len,
       MAIL(h)->seq, MAIL(h)->time, MAIL(h)->flags, MAIL(h)->r40, MAIL(h)->seen);
}
static void __cdecl mail_inbox_evt(int code, void *arg)
{
    base_log("messages: evt code=%d arg=%p\r\n", code, arg);
    if (code >= 2 && code <= 6) g_snap_dirty = 1;
    /* polcore hands over its own stack copy: the subject at +0 and the text at +0x80 */
    if (code == 1 && arg && !IsBadReadPtr(arg, sizeof g_system[0])) {
        LONG n = g_s.system_n;
        memcpy(&g_system[n % SYSTEM_MAX], arg, sizeof g_system[0]);
        g_system[n % SYSTEM_MAX].subj[0x7f] = g_system[n % SYSTEM_MAX].text[0x7f] = 0;
        g_s.system_n = n + 1;
        g_snap_dirty = 1;
    }
    if (code == 0 && arg && !IsBadReadPtr(arg, MAIL_KEY_SIZE)) {
        LONG n = g_s.push_n;
        if (n < NOTICE_MAX) { memcpy(g_push_q[n], arg, MAIL_KEY_SIZE); g_s.push_n = n + 1; }
        else base_log("messages: notice dropped, %d are already waiting for the next turn\r\n", NOTICE_MAX);
    }
}
static void mail_inbox_receipt_want(const BYTE *h)
{
    if (((MAIL(h)->flags >> 12) & 3) || g_s.receipt_n >= NOTICE_MAX) return;
    memset(g_receipt_q[g_s.receipt_n], 0, sizeof g_receipt_q[0]);
    memcpy(g_receipt_q[g_s.receipt_n++], h, MAIL_KEY_SIZE);
}
static void mail_inbox_receipt_build(BYTE *b, pol_mail *r)
{
    pol_handle mine;
    DWORD lo = r->from_lo, hi = r->from_hi;
    BYTE slot = r->from_slot;
    r->from_lo = r->to_lo; r->from_hi = r->to_hi; r->from_slot = r->to_slot;
    r->to_lo = lo; r->to_hi = hi; r->to_slot = slot;
    memset(r->name, 0, sizeof r->name);
    memset(&mine, 0, sizeof mine);
    if (pc_has(b, SV_GET_HANDLE)) pc_get_handle(b, r->from_slot, &mine);
    if (mine.lo & 1) lstrcpynA(r->name, mine.name, sizeof r->name);
    r->len = 2;
    r->flags = (r->flags & MAIL_VALID) | 0x5000;
    r->r40 = 1000;
    ((BYTE *)r)[MAIL_BUILT_SIZE] = 0x07;
}
static void mail_inbox_receipts(BYTE *b)
{
    static int said;
    int r;
    if (!pc_has(b, SV_MAIL_RECEIPT)) g_s.receipt_n = 0;
    while (g_s.receipt_n > 0) {
        if (!pc_mail_receipt(g_receipt_q[0])) mail_inbox_receipt_build(b, MAIL(g_receipt_q[0]));
        r = pc_mail_send_receipt(b, g_receipt_q[0]);
        if (r < 0) {
            if (said != r) base_log("messages: receipt not sent (%d) - again next turn\r\n", r);
            said = r;
            return;
        }
        said = 0;
        mail_inbox_log_hdr("receipt sent", g_receipt_q[0]);
        g_s.receipt_n--;
        memmove(g_receipt_q[0], g_receipt_q[1], g_s.receipt_n * sizeof g_receipt_q[0]);
    }
}
static void __cdecl mail_inbox_raw(void *arg)
{
    BYTE *h = (BYTE *)arg;
    if (!h || IsBadReadPtr(h, sizeof(pol_mail))) return;
    mail_inbox_log_hdr("real-time", h);
    mail_inbox_receipt_want(h);
    if (pc_mail_receipt(h)) return;
    mailrec *m = mail_inbox_add(h);
    if (m) {
        const char *body = MAIL(h)->body;
        DWORD len = MAIL(h)->len;
        if (body && len <= 0x180 && !IsBadReadPtr(body, len)) {
            memcpy(m->raw, body, len);
            m->raw_len = (int)len;
            m->raw_pending = 1;
        }
        m->state = 3;
        if (!mail_inbox_shown_kind(pc_mail_kind(h))) {
            if (!m->raw_pending) m->state = 6;
            return;
        }
        g_snap_dirty = g_mail_fresh = g_mail_raw_new = 1;
    }
}

static int mail_inbox_mine(BYTE *b, const BYTE *h)
{
    return pc_mail_kind(h) == 0 && peers_is_me(b, MAIL(h)->from_lo, MAIL(h)->from_hi);
}

#define SENT_IDS 256
static struct { DWORD time, seq; BYTE from_slot; } g_sent_ids[SENT_IDS];
static int mail_inbox_sent_by_me(const BYTE *h)
{
    for (int i = 0; i < g_s.sent_ids_n; i++)
        if (g_sent_ids[i].time == MAIL(h)->time && g_sent_ids[i].seq == MAIL(h)->seq &&
            g_sent_ids[i].from_slot == MAIL(h)->from_slot)
            return 1;
    return 0;
}
static int mail_inbox_polid_ok(BYTE *b, DWORD lo, DWORD hi)
{
    char id[64];
    if (!lo && !hi) return 0;
    peers_fmt_polid(b, lo, hi, id);
    return lstrlenA(id) == 8;
}
static int mail_inbox_echo(BYTE *b, const BYTE *h)
{
    DWORD lo = MAIL(h)->to_lo, hi = MAIL(h)->to_hi;
    if (!mail_inbox_mine(b, h)) return 0;
    return mail_inbox_sent_by_me(h) || (mail_inbox_polid_ok(b, lo, hi) && peers_is_me(b, lo, hi) &&
           MAIL(h)->from_slot == MAIL(h)->to_slot);
}
#define RETURNED_MAX 16
static struct { DWORD time, seq; BYTE from_slot; } g_returned[RETURNED_MAX];
static void mail_inbox_returned(const BYTE *h)
{
    DWORD t = MAIL(h)->time, q = MAIL(h)->seq;
    for (int i = 0; i < g_s.returned_n; i++)
        if (g_returned[i].time == t && g_returned[i].seq == q && g_returned[i].from_slot == MAIL(h)->from_slot) return;
    g_returned[g_s.returned_next].time = t;
    g_returned[g_s.returned_next].seq = q;
    g_returned[g_s.returned_next].from_slot = MAIL(h)->from_slot;
    g_s.returned_next = (g_s.returned_next + 1) % RETURNED_MAX;
    if (g_s.returned_n < RETURNED_MAX) g_s.returned_n++;
    g_snap_dirty = 1;
}
static int mail_send_going(void);
static int g_friends_loaded, g_groups_loaded;
static int groups_has_member(BYTE *b, DWORD lo, DWORD hi, int slot);
static int mail_inbox_polid_formed(BYTE *b, DWORD lo, DWORD hi)
{
    char id[64];
    int sum = 0, i;
    peers_fmt_polid(b, lo, hi, id);
    for (i = 0; i < 4; i++)
        if (id[i] < 'A' || id[i] > 'Z' || id[i + 4] < '0' || id[i + 4] > '9') return 0;
    for (i = 1; i < 8; i++) sum += (BYTE)id[i];
    return sum % 26 + 'A' == id[0];
}
static int mail_inbox_stranger(BYTE *b, const BYTE *h)
{
    DWORD lo = MAIL(h)->from_lo, hi = MAIL(h)->from_hi;
    if (pc_mail_kind(h) != 0 || !g_friends_loaded || !g_groups_loaded || !mail_inbox_polid_formed(b, lo, hi)) return 0;
    return peers_find_friend_row(b, lo, hi, MAIL(h)->from_slot) < 0 && !groups_has_member(b, lo, hi, MAIL(h)->from_slot);
}
static int mail_inbox_undecided(BYTE *b, const mailrec *m)
{
    return mail_send_going() && (m->state == 0 || m->state == 3) && mail_inbox_mine(b, m->hdr);
}
static void mail_inbox_recheck(BYTE *b)
{
    if (!g_mail_raw_new) return;
    g_mail_raw_new = 0;
    for (int i = 0; i < g_s.mail_n; i++)
        if (g_mail[i].state == 3 && mail_inbox_echo(b, g_mail[i].hdr)) {
            base_log("messages: a chat line I sent came back real-time - not shown\r\n");
            mail_inbox_returned(g_mail[i].hdr);
            g_mail[i].state = 6;
        }
}
static int mail_inbox_sender_ignored(BYTE *b, const BYTE *h)
{
    for (int bi = 0; bi < 100; bi++) {
        const pol_friend *a = pc_ignore_row(b, bi);
        if (IsBadReadPtr(a, sizeof *a)) break;
        if (!pc_friend_valid(a)) continue;
        if (a->id_lo != MAIL(h)->from_lo || a->id_hi != MAIL(h)->from_hi) continue;
        if ((a->flags & 3) || pc_friend_slot(a) == MAIL(h)->from_slot) return 1;
    }
    return 0;
}
static void mail_inbox_list_done(int r)
{
    int found = 0, added = 0;
    if (r != 1) {
        if (r != MAIL_SUSPENDED && g_mail_fails++ == 0) {
            base_log("messages: list failed %d - retry once in 30s\r\n", r);
            g_s.mail_retry_at = GetTickCount64() + 30000;
            g_s.mail_refresh = 1;
        } else {
            base_log("messages: list failed %d again - waiting for new mail\r\n", r);
            g_mail_listed = 1;
            if (lstrcmpA(g_mail_state, "ok") != 0) lstrcpyA(g_mail_state, requests_failed(r));
            g_snap_dirty = 1;
        }
        return;
    }
    g_mail_fails = 0;
    g_mail_listed = 1;
    lstrcpyA(g_mail_state, "ok");
    g_snap_dirty = 1;
    for (int i = 0; i < MAIL_MAX; i++) {
        BYTE *e = g_inbox + i * sizeof(pol_mail);
        if (!(MAIL(e)->flags & MAIL_VALID)) continue;
        found++;
        mail_inbox_log_hdr("listed", e);
        if (mail_inbox_add_from(e, 1)) added++;
    }
    base_log("messages: list done, %d on server, %d new\r\n", found, added);
}
static int mail_inbox_again(BYTE *b, int *tries, int r)
{
    return ++*tries < STORED_TRIES && pc_has(b, SV_RETRYABLE) && pc_retryable(b, r);
}
static void mail_inbox_read_failed(BYTE *b, mailrec *m, int r)
{
    if (r == NO_SLOT) return;
    if (mail_inbox_again(b, &m->read_tries, r)) {
        m->read_at = GetTickCount64() + MSG_RETRY_MS;
        base_log("messages: body read failed %d - again in 60s (try %d of %d)\r\n", r, m->read_tries, STORED_TRIES);
        return;
    }
    m->state = 2;
    m->read_err = r;
    base_log("messages: body read failed %d\r\n", r);
}
static void mail_inbox_read_done(BYTE *b, int lane, int r)
{
    mailrec *m = &g_mail[g_s.mail_lanes[lane].idx];
    if (r == 1 && !mail_inbox_shown_kind(pc_mail_kind(m->hdr))) {
        mail_inbox_unshown(b, m, g_s.mail_lanes[lane].body, (int)MAIL(m->hdr)->len, 1);
    } else if (r == 1) {
        mail_inbox_parse(b, m, g_s.mail_lanes[lane].body, (int)MAIL(m->hdr)->len);
        m->state = 1;
        mail_inbox_file(b, m, g_s.mail_lanes[lane].body, 1);
        g_mail_fresh = 1;
        base_log("messages: body read (%u bytes)\r\n", MAIL(m->hdr)->len);
    } else {
        mail_inbox_read_failed(b, m, r);
    }
    MAIL(m->hdr)->body = NULL;
    HeapFree(GetProcessHeap(), 0, g_s.mail_lanes[lane].body);
    g_s.mail_lanes[lane].body = NULL;
    g_snap_dirty = 1;
}
static int mail_send_msg_jobs(void);
static int mail_send_msg_slot_ok(BYTE *b);

static int hold_writes_waiting(void);
static int handles_switching(void);
static int mail_inbox_lane_busy(int kind, int idx)
{
    for (int l = 0; l < FETCH_LANES; l++)
        if (g_s.mail_lanes[l].job >= 0 && g_s.mail_lanes[l].kind == kind && (kind == 1 || g_s.mail_lanes[l].idx == idx)) return 1;
    return 0;
}
static void mail_inbox_twin_read_done(int lane, int r)
{
    mailrec *m = &g_mail[g_s.mail_lanes[lane].idx];
    MAIL(m->twin)->body = NULL;
    HeapFree(GetProcessHeap(), 0, g_s.mail_lanes[lane].body);
    g_s.mail_lanes[lane].body = NULL;
    m->twin_get = 0;
    if (r == 1) m->del_early = 1;
    base_log(r == 1 ? "messages: the server's copy was read again, not filed twice\r\n"
                    : "messages: reading the server's copy again failed %d - it stays till the answer\r\n", r);
}
static int mail_inbox_twin_read_start(BYTE *b, int lane)
{
    for (int i = 0; i < g_s.mail_n; i++) {
        mailrec *m = &g_mail[i];
        DWORD len = MAIL(m->twin)->len;
        char *body;
        int t;
        if (!m->twin_get || !m->has_twin || m->twin_deleted || mail_inbox_lane_busy(3, i)) continue;
        if (len == 0 || len > 0x101100 || !(body = (char *)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, len + 1))) {
            m->twin_get = 0;
            continue;
        }
        MAIL(m->twin)->body = body;
        t = pc_mail_read(b, m->twin);
        if (t != NO_SLOT) base_log("messages: read start -> %d (a stored request's server copy)\r\n", t);
        if (t < 0) {
            MAIL(m->twin)->body = NULL;
            HeapFree(GetProcessHeap(), 0, body);
            if (t != NO_SLOT) m->twin_get = 0;
            return 1;
        }
        g_s.mail_lanes[lane].job = t; g_s.mail_lanes[lane].kind = 3; g_s.mail_lanes[lane].idx = i; g_s.mail_lanes[lane].body = body;
        return 1;
    }
    return 0;
}
static void mail_inbox_fetch_start(BYTE *b, int lane)
{
    int i, t;
    char *body;
    if (g_s.mail_refresh && !mail_inbox_lane_busy(1, 0) && GetTickCount64() >= g_s.mail_retry_at) {
        memset(g_inbox, 0, sizeof g_inbox);
        t = pc_mail_list(b, g_inbox, MAIL_MAX);
        if (t == NO_SLOT) return;
        base_log("messages: list start -> %d\r\n", t);
        g_s.mail_refresh = 0;
        if (t < 0) { mail_inbox_list_done(t); return; }
        g_s.mail_lanes[lane].job = t; g_s.mail_lanes[lane].kind = 1;
        return;
    }
    if (mail_inbox_twin_read_start(b, lane)) return;
    for (i = mail_inbox_next(0, 1); i >= 0; i = mail_inbox_next(g_mail[i].mid, 1)) {
        mailrec *m = &g_mail[i];
        DWORD len = MAIL(m->hdr)->len;
        unsigned kd = pc_mail_kind(m->hdr);
        if (mail_inbox_lane_busy(2, i) || GetTickCount64() < m->read_at) continue;
        if (len == 0 || len > 0x101100) { m->state = 2; continue; }
        if (kd == 0 && mail_inbox_sender_ignored(b, m->hdr)) {
            base_log("messages: chat message from an ignored sender - deleted unread\r\n");
            m->state = 4;
            continue;
        }
        if (mail_inbox_echo(b, m->hdr)) {
            base_log("messages: a chat line I sent came back - deleted unread\r\n");
            mail_inbox_returned(m->hdr);
            m->state = 4;
            continue;
        }
        if (mail_inbox_undecided(b, m)) continue;
        if (mail_inbox_stranger(b, m->hdr)) {
            if (g_s.edit_job >= 0 || g_s.edit_upload_want || g_s.grp_job >= 0) continue;
            base_log("messages: chat message from someone who's not a friend or in my groups - deleted unread\r\n");
            m->state = 4;
            continue;
        }
        body = (char *)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, len + 1);
        if (!body) return;
        MAIL(m->hdr)->body = body;
        t = pc_mail_read(b, m->hdr);
        if (t != NO_SLOT) base_log("messages: read start -> %d\r\n", t);
        if (t < 0) {
            MAIL(m->hdr)->body = NULL;
            HeapFree(GetProcessHeap(), 0, body);
            mail_inbox_read_failed(b, m, t);
            return;
        }
        g_s.mail_lanes[lane].job = t; g_s.mail_lanes[lane].kind = 2; g_s.mail_lanes[lane].idx = i; g_s.mail_lanes[lane].body = body;
        return;
    }
}
static void mail_inbox_delete_failed(BYTE *b, mailrec *m, int r)
{
    int again;
    if (r == NO_SLOT) return;
    again = mail_inbox_again(b, &m->del_tries, r);
    m->del_at = GetTickCount64() + MSG_RETRY_MS;
    if (m->state >= 7) {
        if (!again && m->del_tries < STORED_TRIES) m->del_lost = 1;
        base_log("store: the server copy's delete failed %d (try %d of %d%s)\r\n", r, m->del_tries, STORED_TRIES,
                 m->del_lost ? ", it isn't tried again" : "");
    } else if (again) {
        base_log("messages: delete failed %d - again in 60s (try %d of %d)\r\n", r, m->del_tries, STORED_TRIES);
    } else {
        if (m->state == 4) m->state = 5; else m->del_failed = 1;
        base_log("messages: delete failed %d - the message stays on the server\r\n", r);
    }
}
static void mail_inbox_stored_pump(BYTE *b);
static void mail_inbox_read_pump(BYTE *b);
#define DELETE_STATES (1 << 1 | 1 << 4 | 1 << 7 | 1 << 8)
static int mail_inbox_delete_due(const mailrec *m, ULONGLONG now)
{
    if (m->del_tries && (g_s.draining || now < m->del_at)) return 0;
    if (m->state == 4) return 1;
    if (m->state == 1) return m->filed && !m->srv_gone && !m->del_failed;
    if (m->twin_get && !g_s.draining) return 0;
    return (m->state == 8 || (m->state == 7 && m->del_early)) && m->has_twin && !m->twin_deleted && !m->del_lost &&
           m->del_tries < STORED_TRIES && now >= m->del_at;
}
static void mail_inbox_delete_start(BYTE *b)
{
    int i, t;
    ULONGLONG now = GetTickCount64();
    for (i = mail_inbox_next(0, DELETE_STATES); i >= 0; i = mail_inbox_next(g_mail[i].mid, DELETE_STATES)) {
        mailrec *m = &g_mail[i];
        BYTE *h = m->state >= 7 ? m->twin : m->hdr;
        if (!mail_inbox_delete_due(m, now)) continue;
        t = pc_mail_delete(b, h);
        if (t == NO_SLOT) return;
        base_log("messages: delete start -> %d (from slot %u to slot %u)\r\n", t, MAIL(h)->from_slot, MAIL(h)->to_slot);
        if (t < 0) {
            mail_inbox_delete_failed(b, m, t);
            continue;
        }
        g_s.del_job = t; g_s.del_idx = i;
        return;
    }
}
static void mail_inbox_pump(BYTE *b)
{
    int i, r, done = 0;
    mail_inbox_receipts(b);
    for (i = 0; i < g_s.push_n; i++) {
        mail_inbox_log_hdr("notice", g_push_q[i]);
        mail_inbox_add(g_push_q[i]);
    }
    g_s.push_n = 0;
    for (i = 0; i < g_s.mail_n; i++)
        if (g_mail[i].raw_pending) {
            if (!mail_inbox_shown_kind(pc_mail_kind(g_mail[i].hdr))) {
                mail_inbox_unshown(b, &g_mail[i], (const char *)g_mail[i].raw,
                                   g_mail[i].raw_len == (int)MAIL(g_mail[i].hdr)->len ? g_mail[i].raw_len : 0, 0);
            } else {
                mail_inbox_parse(b, &g_mail[i], (const char *)g_mail[i].raw, g_mail[i].raw_len);
                if (g_mail[i].raw_len == (int)MAIL(g_mail[i].hdr)->len) mail_inbox_file(b, &g_mail[i], (const char *)g_mail[i].raw, 0);
            }
            g_mail[i].raw_pending = 0;
            g_mail[i].raw_len = 0;
            SecureZeroMemory(g_mail[i].raw, sizeof g_mail[i].raw);
            g_snap_dirty = 1;
        }
    mail_inbox_recheck(b);
    /* never cancelled here, polcore fails a stuck job itself and svc 0x520 stalls every job poll 10s */
    for (i = 0; i < FETCH_LANES; i++)
        if (g_s.mail_lanes[i].job >= 0 &&
            (r = g_s.mail_lanes[i].kind == 1 ? pc_mail_list_check(b, g_s.mail_lanes[i].job) : pc_mail_read_check(b, g_s.mail_lanes[i].job)) != 0) {
            g_s.mail_lanes[i].job = -1;
            if (g_s.mail_lanes[i].kind == 1) mail_inbox_list_done(r);
            else if (g_s.mail_lanes[i].kind == 3) mail_inbox_twin_read_done(i, r);
            else mail_inbox_read_done(b, i, r);
            done = 1;
        }
    if (g_s.del_job >= 0 && (r = pc_mail_delete_check(b, g_s.del_job)) != 0) {
        mailrec *dm = &g_mail[g_s.del_idx];
        g_s.del_job = -1;
        if (r != 1) {
            mail_inbox_delete_failed(b, dm, r);
        } else {
            if (dm->state == 7 || dm->state == 8) dm->twin_deleted = 1;
            else dm->srv_gone = 1;
            if (dm->state == 4) dm->state = 5;
            base_log("messages: deleted from the server after saving\r\n");
        }
        done = 1;
    }
    mail_inbox_stored_pump(b);
    mail_inbox_read_pump(b);
    if (done) return;
    if (!g_s.draining)
        for (i = 0; i < FETCH_LANES && mail_send_msg_slot_ok(b); i++) {
            if (g_s.mail_lanes[i].job >= 0) continue;
            mail_inbox_fetch_start(b, i);
            if (g_s.mail_lanes[i].job < 0) break;
        }
    if (g_s.del_job < 0 && mail_send_msg_jobs() < 2 && (!g_s.draining ||
        (!mail_send_msg_jobs() && !hold_writes_waiting())) && mail_send_msg_slot_ok(b))
        mail_inbox_delete_start(b);
}
#define ACK_MAX (1024 * 1024)
static int message_store_move_read(BYTE *b, const BYTE *hdr, const char *name, int home);
static void mail_inbox_stored_step(BYTE *b, mailrec *m)
{
    ULONGLONG now = GetTickCount64();
    if (!g_mail_listed) return;
    if (m->has_twin && !m->twin_deleted) {
        if (m->del_lost || m->del_tries >= STORED_TRIES) {
            base_log("store: the answered request stays in r\\b, its server copy wasn't deleted\r\n");
            m->state = 5;
        }
        return;
    }
    if (m->moved) { m->state = 5; return; }
    if (now < m->move_at) return;
    if (message_store_move_read(b, m->hdr, m->sname, m->shome)) {
        m->moved = 1;
        m->state = 5;
        base_log("store: an answered request moved to r\\a\r\n");
    } else if (++m->move_fails >= STORED_TRIES) {
        base_log("store: the answered request stays in r\\b, the move failed %d times\r\n", m->move_fails);
        m->state = 5;
    } else {
        m->move_at = now + STORED_MOVE_GAP_MS;
    }
}
static void mail_inbox_stored_pump(BYTE *b)
{
    for (int i = 0; i < g_s.mail_n; i++) if (g_mail[i].state == 8) mail_inbox_stored_step(b, &g_mail[i]);
}
static void mail_inbox_read_step(BYTE *b, mailrec *m)
{
    ULONGLONG now = GetTickCount64();
    if (m->del_failed || !m->filed) { m->read_want = 0; return; }
    if (!g_mail_listed || now < m->move_at || (m->state != 3 && !m->srv_gone)) return;
    if (message_store_move_read_ex(b, m->hdr, m->sname, m->shome, 1)) {
        m->moved = 1;
        m->read_want = 0;
        base_log("store: a read message moved to r\\a\r\n");
        message_store_trim(b, 0);
    } else if (++m->move_fails >= STORED_TRIES) {
        base_log("store: a read message stays in r\\b, the move failed %d times\r\n", m->move_fails);
        m->read_want = 0;
    } else {
        m->move_at = now + STORED_MOVE_GAP_MS;
    }
}
static void mail_inbox_read_pump(BYTE *b)
{
    if (!g_store_open) return;
    for (int i = 0; i < g_s.mail_n; i++) if (g_mail[i].read_want) mail_inbox_read_step(b, &g_mail[i]);
    message_store_imp_pump(b);
}
static void mail_inbox_stored_done(BYTE *b, mailrec *m)
{
    m->text[0] = 0; m->subj[0] = 0;
    SecureZeroMemory(m->att, sizeof m->att);
    m->has_att = 0;
    m->state = 8;
    mail_inbox_stored_step(b, m);
    g_snap_dirty = 1;
}
static int mail_inbox_twin_pending(void)
{
    for (int i = 0; i < g_s.mail_n; i++) {
        const mailrec *m = &g_mail[i];
        if (m->state == 8 && !(g_s.draining && m->del_tries)) return 1;
        if (g_store_open && m->filed && (mail_inbox_delete_due(m, ~0ULL) || (m->read_want && !m->del_failed))) return 1;
    }
    return g_store_open && message_store_imp_pending();
}
static void mail_inbox_each_mid(char *buf, int got, void (*act)(BYTE *b, int mid), BYTE *b)
{
    int v = -1;
    for (int i = 0; i <= got; i++) {
        char c = buf[i];
        if (c >= '0' && c <= '9') v = v > 9999999 ? v : (v < 0 ? 0 : v * 10) + (c - '0');
        else {
            act(b, v);
            v = -1;
        }
    }
    HeapFree(GetProcessHeap(), 0, buf);
}
static void mail_inbox_ack_one(BYTE *b, int v)
{
    mailrec *m = v > 0 ? mail_inbox_by_mid(v) : NULL;
    if (m && m->state == 7) {
        mail_inbox_stored_done(b, m);
    } else if (m && (m->state == 1 || m->state == 3)) {
        if (m->filed) message_store_secure_add(m->sname);
        if (m->state == 3) m->srv_gone = 1;
        m->state = m->state == 3 || (m->filed && (m->srv_gone || m->del_failed)) ? 5 : 4;
        m->text[0] = 0; m->subj[0] = 0;
        m->raw_pending = 0; m->raw_len = 0;
        SecureZeroMemory(m->raw, sizeof m->raw);
        g_snap_dirty = 1;
    }
}
static void mail_inbox_read_one(BYTE *b, int v)
{
    mailrec *m = v > 0 ? mail_inbox_by_mid(v) : NULL;
    (void)b;
    if (m && m->filed && !m->stored && !m->moved) {
        m->read_want = 1;
        m->move_fails = 0;
        m->move_at = 0;
    } else if (!m && v > 0) {
        message_store_imp_want(v);
    }
}
static void mail_inbox_ack_request(BYTE *b)
{
    char *buf;
    int got;
    if (!requests_waiting(REQ_ACK)) return;
    if ((got = requests_take_ex(REQ_ACK, NULL, 0, &buf, ACK_MAX)) < 0) return;
    mail_inbox_each_mid(buf, got, mail_inbox_ack_one, b);
}
static void mail_inbox_read_request(void)
{
    char *buf;
    int got;
    if (!requests_waiting(REQ_READ)) return;
    if ((got = requests_take_ex(REQ_READ, NULL, 0, &buf, ACK_MAX)) < 0) return;
    mail_inbox_each_mid(buf, got, mail_inbox_read_one, NULL);
}
