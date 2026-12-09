static struct {
    int n;
    struct { int idx, from, to, step, order; BYTE old, want; } r[64];
} g_cid;
static struct { int n, slot[64]; DWORD old[64]; } g_hren;

static void handle_set_order(BYTE *b, int slot, pol_handle *h, DWORD bits)
{
    h->flags = (h->flags & ~(0x3fu << 2)) | (bits & (0x3fu << 2));
    pc_set_handle(b, (unsigned)slot, h);
}
/* the viewer numbers every handle by its row when its list closes (app.dll 0x102cb7a4), here it goes in the same upload */
static void handle_renumber(BYTE *b, int last)
{
    pol_handle h;
    int rows[64], n = 0;
    g_hren.n = 0;
    for (int i = 0; i < 64; i++) {
        if (i == last || !handle_get(b, i, &h)) continue;
        int at = n++;
        DWORD o = (h.flags >> 2) & 0x3f;
        for (; at > 0; at--) {
            pol_handle p;
            handle_get(b, rows[at - 1], &p);
            if (((p.flags >> 2) & 0x3f) <= o) break;
            rows[at] = rows[at - 1];
        }
        rows[at] = i;
    }
    if (last >= 0 && handle_get(b, last, &h)) rows[n++] = last;
    for (int r = 0; r < n; r++) {
        handle_get(b, rows[r], &h);
        if ((int)((h.flags >> 2) & 0x3f) == r) continue;
        g_hren.slot[g_hren.n] = rows[r];
        g_hren.old[g_hren.n++] = h.flags;
        handle_set_order(b, rows[r], &h, (DWORD)r << 2);
    }
}
static void handle_renumber_back(BYTE *b)
{
    pol_handle h;
    for (int i = 0; i < g_hren.n; i++)
        if (handle_get(b, g_hren.slot[i], &h)) handle_set_order(b, g_hren.slot[i], &h, g_hren.old[i]);
    g_hren.n = 0;
}

static void handle_create_release(BYTE *b)
{
    pol_handle h;
    if (handle_get(b, g_s.handle_slot, &h) && !handle_hid(&h)) pc_release_handle(b, g_s.handle_slot);
}
static void handle_edit_undo(BYTE *b)
{
    if (g_s.handle_op == HOP_CREATE || g_s.handle_op == HOP_DELETE) handle_renumber_back(b);
    if (g_s.handle_op == HOP_CREATE) handle_create_release(b);
}

/* a failed one leaves its slot marked as changed in polcore, and the next handle list upload would send it again */
static void handle_list_failed(BYTE *b, const char *state)
{
    handle_edit_undo(b);
    g_s.handle_unconfirmed = 1;
    handles_done(state);
}
static void handle_list_done(BYTE *b, int r)
{
    pol_handle h;
    int there = handle_get(b, g_s.handle_slot, &h);
    if (r == 1 && g_s.handle_reload) {
        handles_done("failed:reloaded");
    } else if (r == 1 && (g_s.handle_op == HOP_CREATE ? there && handle_hid(&h) : !there)) {
        handles_done("saved");
    } else if (r == HANDLE_REFUSED && g_s.handle_op == HOP_CREATE) {
        handle_renumber_back(b);
        handle_create_release(b);
        handles_done(requests_failed(r));
    } else {
        handle_list_failed(b, r == 1 ? "failed:not saved" : requests_failed(r));
    }
}
static void handle_list_put_start(BYTE *b)
{
    int reload = pc_handle_list_server_newer(b);
    int t = pc_handles_save(b);
    g_s.handle_want = t == NO_SLOT;
    if (g_s.handle_want) return;
    base_log("handles: handle list upload -> %d%s\r\n", t, reload ? " (the server list is newer: reload)" : "");
    g_s.handle_reload = reload;
    if (t < 0) { handle_list_failed(b, requests_failed(t)); return; }
    g_s.handle_job = t;
}
static void handle_edit_done(BYTE *b, int r)
{
    handle_list_done(b, r);
}

static int handle_list_busy(BYTE *b) { return g_me.step != 0 || mail_send_slots_free(b) < 1; }
static void handle_edit_started(int op, int slot)
{
    g_s.handle_op = op;
    g_s.handle_slot = slot;
    g_s.handle_idx = -1;
    lstrcpyA(g_s.handle_state, "working");
    g_snap_dirty = 1;
}

static void handle_create(BYTE *b, char *p)
{
    WCHAR wname[32];
    BYTE id[16];
    char sj[64], *name = requests_line(&p);
    pol_handle h;
    int used = 0, len, ng, slot;
    if (g_s.handle_unconfirmed) { handle_fail("failed:unconfirmed"); return; }
    for (int i = 0; i < 64; i++) used += handle_get(b, i, &h);
    if (used >= 64) { handle_fail("failed:handles full"); return; }
    memset(wname, 0, sizeof wname);
    if (!name[0] || MultiByteToWideChar(CP_UTF8, 0, name, -1, wname, 31) <= 0) {
        handle_fail("failed:bad name");
        return;
    }
    ng = my_profile_handle_name_check(b, wname, sj, &len);
    if (ng == HR_E_NAME) { handle_fail("failed:bad name"); return; }
    if (ng == HR_E_NGWORD) { handle_fail("failed:word"); return; }
    if (ng) { handle_fail("failed:no dictionary"); return; }
    if (handle_list_busy(b)) { handle_fail("failed:busy"); return; }
    memset(id, 0, sizeof id);
    memcpy(id, sj, (size_t)len);
    slot = pc_claim_handle(b, -1, 1, id);
    if (slot < 0) { handle_fail(requests_failed(slot)); return; }
    handle_renumber(b, slot);
    handle_edit_started(HOP_CREATE, slot);
    base_log("handles: create '%s' in slot %d\r\n", sj, slot);
    handle_list_put_start(b);
}

static void handle_delete(BYTE *b, int slot, const pol_handle *h)
{
    pol_handle o;
    char name[16];
    int others = 0, r;
    if (g_s.handle_unconfirmed) { handle_fail("failed:unconfirmed"); return; }
    if (slot == pc_current_handle(b) || slot == g_my_slot) { handle_fail("failed:active"); return; }
    for (int i = 0; i < 64; i++) others += i != slot && handle_get(b, i, &o);
    if (!others) { handle_fail("failed:active"); return; }
    if (handle_list_busy(b)) { handle_fail("failed:busy"); return; }
    memcpy(name, h->name, 15);
    name[15] = 0;
    base_log("handles: delete slot %d '%s'\r\n", slot, name);
    r = pc_release_handle(b, slot);
    if (r < 0) { handle_fail(requests_failed(r)); return; }
    handle_renumber(b, -1);
    handle_edit_started(HOP_DELETE, slot);
    handle_list_put_start(b);
}

static void handle_cids_back(BYTE *b)
{
    pol_chr c;
    for (int i = g_cid.n - 1; i >= 0; i--) {
        if (!(g_cid.r[i].step & 4) || !peers_get_chr(b, g_cid.r[i].idx, &c)) continue;
        c.link = (c.link & ~0xffu) | g_cid.r[i].old;
        pc_set_content_id(b, (unsigned)g_cid.r[i].idx, &c);
    }
    for (int i = 0; i < g_cid.n; i++)
        if (g_cid.r[i].step & 2) pc_unlink_content(b, g_cid.r[i].idx, g_cid.r[i].to);
    for (int i = 0; i < g_cid.n; i++)
        if ((g_cid.r[i].step & 3) && g_cid.r[i].from >= 0) pc_link_content(b, g_cid.r[i].idx, g_cid.r[i].from);
    for (int i = 0; i < g_cid.n; i++) g_cid.r[i].step = 0;
}
static int handle_cids_kept(BYTE *b)
{
    pol_chr c;
    for (int i = 0; i < g_cid.n; i++) {
        if (!peers_get_chr(b, g_cid.r[i].idx, &c)) return 0;
        if (g_cid.r[i].to >= 0 && (!(c.link & CHR_LINKED) || (int)CHR_HANDLE(c.link) != g_cid.r[i].to)) return 0;
        if (g_cid.r[i].order && (BYTE)c.link != g_cid.r[i].want) return 0;
    }
    return 1;
}
#define cids_fail(why) do { g_cid.n = n; handle_cids_back(b); g_cid.n = 0; handle_fail(why); return; } while (0)

/* every link and order change from one visit to the handles page, then one upload like the viewer's list closing */
static void handle_cids(BYTE *b, char *p)
{
    BYTE had[256], has[256], now[64];
    char in_use[64], named[64], k[17], *ix, *ck, *sl, *hk, *ov;
    pol_chr c;
    pol_handle h;
    int used[64], n = 0, total = 0, orders = 0, same = 1, packed = 1, idx, slot, val, r;
    memset(named, 0, sizeof named);
    memset(had, 0, sizeof had);
    memset(has, 0, sizeof has);
    for (int i = 0; i < 64; i++) {
        in_use[i] = (char)peers_get_chr(b, i, &c);
        now[i] = (BYTE)c.link;
        used[i] = handle_get(b, i, &h) ? peers_handle_used(&h) : -1;
    }
    while (*(ix = requests_line(&p))) {
        ck = requests_line(&p); sl = requests_line(&p); hk = requests_line(&p); ov = requests_line(&p);
        if (n == 64 || !requests_parse_num(ix, 2, &idx) || idx > 63 || named[idx] || (!sl[0] && !ov[0]) || (!sl[0] && hk[0])) {
            handle_fail("failed:bad request");
            return;
        }
        if (!in_use[idx] || !peers_get_chr(b, idx, &c) || !peers_chr_is(&c, ck)) { handle_fail("failed:list changed"); return; }
        named[idx] = 1;
        g_cid.r[n].idx = idx;
        g_cid.r[n].from = (c.link & CHR_LINKED) ? (int)CHR_HANDLE(c.link) : -1;
        g_cid.r[n].to = -1;
        g_cid.r[n].step = g_cid.r[n].order = 0;
        g_cid.r[n].old = now[idx];
        if (sl[0]) {
            if (!requests_parse_num(sl, 2, &slot) || slot > 63) { handle_fail("failed:bad request"); return; }
            if (!handle_get(b, slot, &h) || c.title != 1) { handle_fail("failed:list changed"); return; }
            peers_hid_key(handle_hid(&h), k);
            if (lstrcmpA(k, hk) != 0) { handle_fail("failed:list changed"); return; }
            if (g_cid.r[n].from == slot) { handle_fail("failed:already linked"); return; }
            /* one linked to a slot with no handle can't be unlinked (-0x1c04) */
            if (g_cid.r[n].from >= 0 && used[g_cid.r[n].from] < 0) { handle_fail("failed:orphan"); return; }
            g_cid.r[n].to = slot;
            used[slot]++;
            if (g_cid.r[n].from >= 0) used[g_cid.r[n].from]--;
        }
        if (ov[0]) {
            if (!requests_parse_num(ov, 3, &val) || val > 255) { handle_fail("failed:bad request"); return; }
            g_cid.r[n].order = 1;
            g_cid.r[n].want = (BYTE)val;
            now[idx] = (BYTE)val;
            orders++;
        }
        n++;
    }
    if (!n) { handle_fail("failed:bad request"); return; }
    for (int i = 0; i < 64; i++)
        if (used[i] > 8) { handle_fail("failed:handle full"); return; }
    for (int i = 0; orders && i < 64; i++) {
        if (!in_use[i]) continue;
        total++;
        if (has[now[i]]++) { handle_fail("failed:bad request"); return; }
        had[named[i] ? 0 : now[i]] += !named[i];
    }
    for (int i = 0; orders && i < n; i++) had[g_cid.r[i].old]++;
    for (int v = 0; orders && v < 256; v++) {
        if (had[v] != has[v]) same = 0;
        if (has[v] != (v < total)) packed = 0;
    }
    if (orders && !same && !packed) { handle_fail("failed:bad request"); return; }
    for (int i = 0; i < n; i++) {
        if (g_cid.r[i].to < 0 || g_cid.r[i].from < 0) continue;
        if ((r = pc_unlink_content(b, g_cid.r[i].idx, g_cid.r[i].from)) < 0) cids_fail(requests_failed(r));
        g_cid.r[i].step |= 1;
    }
    for (int i = 0; i < n; i++) {
        if (g_cid.r[i].to < 0) continue;
        if ((r = pc_link_content(b, g_cid.r[i].idx, g_cid.r[i].to)) < 0) cids_fail(requests_failed(r));
        g_cid.r[i].step |= 2;
    }
    for (int i = 0; i < n; i++) {
        if (!g_cid.r[i].order) continue;
        r = peers_get_chr(b, g_cid.r[i].idx, &c) ? 0 : -1;
        c.link = (c.link & ~0xffu) | g_cid.r[i].want;
        if (r == 0) r = pc_set_content_id(b, (unsigned)g_cid.r[i].idx, &c);
        if (r < 0) cids_fail(requests_failed(r));
        g_cid.r[i].step |= 4;
    }
    g_cid.n = n;
    handle_edit_started(HOP_CIDS, -1);
    base_log("handles: %d Content ID change(s), %d of them order\r\n", n, orders);
    handles_put_start(b);
}
