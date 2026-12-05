static void chat_room_master_next(void)
{
    if (!g_cr_mop) return;
    if (++g_cr_mi >= g_cr_mn) {
        if (g_cr_mop == MO_KEY) lstrcpynA(g_cr_key, g_cr_newkey, sizeof g_cr_key);
        chat_room_master_end("done");
    }
}
static void chat_room_master_step(BYTE *b)
{
    WCHAR k[32];
    int r = 0;
    switch (g_cr_msteps[g_cr_mi]) {
    case MS_BAN: r = chat_room_mode(b, 4, g_cr_mlo, g_cr_mhi, NULL, 1); break;
    case MS_KICK: {
        int s = chat_frame_session(b);
        r = s < 0 ? NO_CHAT_LINK : pc_chat_kick(b, s, g_cr_room, g_cr_mlo, g_cr_mhi);
        break;
    }
    case MS_OP: r = chat_room_mode(b, 0xc, g_cr_mlo, g_cr_mhi, NULL, 1); break;
    case MS_UNKEY: r = chat_room_mode(b, 8, 0, 0, g_cr_key, 0); break;
    case MS_KEY: r = chat_room_mode(b, 8, 0, 0, g_cr_newkey, 1); break;
    case MS_TOPIC: {
        int s = chat_frame_session(b);
        r = s < 0 ? NO_CHAT_LINK : pc_chat_topic(b, s, g_cr_room, g_cr_new_topic);
        break;
    }
    case MS_LIMIT: r = chat_room_mode(b, 9, 0, 0, g_cr_new_limit, 1); break;
    case MS_KICKFRAME:
        chat_frame_add_line(CRK_KICKED, 0, NULL, g_cr_mname, NULL);
        chat_room_frame_tail(b, CRM_KICK, g_cr_mname);
        return;
    case MS_OPFRAME:
        chat_frame_add_line(CRK_MASTER, 0, NULL, g_cr_mname, NULL);
        chat_room_frame_tail(b, CRM_MASTER, g_cr_mname);
        return;
    case MS_KEYFRAME:
        MultiByteToWideChar(CP_ACP, 0, g_cr_newkey, -1, k, 32);
        chat_room_frame_tail(b, CRM_KEY, k);
        SecureZeroMemory(k, sizeof k);
        return;
    }
    if (r == 0) {
        if (++g_s.cr_tries < CR_TRIES) return;
        r = -1;
    }
    g_s.cr_tries = 0;
    if (r < 0) { chat_room_master_end(requests_failed(r)); return; }
    g_s.cr_wait = CRW_CMD;
    g_cr_sent_at = GetTickCount64();
}
static void chat_room_master_done(int r)
{
    int step = g_cr_msteps[g_cr_mi];
    g_s.cr_wait = CRW_NONE;
    if (r < 0 && step == MS_OP)
        chat_room_master_end(r == -0x1192 ? "failed:left" : chat_command_harmless(r) ? "done" : requests_failed(r));
    else if (r == -0x11d9 && step == MS_LIMIT) chat_room_master_end("failed:occupancy");
    else if (r < 0 && !chat_command_harmless(r)) chat_room_master_end(requests_failed(r));
    else chat_room_master_next();
}
static void chat_room_master_refused(const char *state)
{
    SecureZeroMemory(g_cr_newkey, sizeof g_cr_newkey);
    lstrcpynA(g_cr_mstate, state, sizeof g_cr_mstate);
    base_log("chat rooms: master request refused - %s\r\n", state);
    g_snap_dirty = 1;
}
static int chat_room_password(const char *tok, char *key, int cap);
static const char *chat_room_settings(BYTE *b, char *p)
{
    static WCHAR w[0x40];
    char sj[0x80], *limit = requests_line(&p), *c0 = requests_line(&p), *c1 = requests_line(&p), *c2 = requests_line(&p);
    const char *name;
    WORD now[5] = {0};
    int l, k0, k1, k2;
    if (!requests_parse_num(limit, 2, &l) || l < 2 || l > 20 || !chat_room_cate(c0, 100, 4, &k0) ||
        !chat_room_cate(c1, 200, 5, &k1) || !chat_room_cate(c2, 300, 4, &k2)) return "failed:bad request";
    if (!chat_room_name_ok(b, requests_line(&p), w, sj)) return "failed:bad name";
    if (chat_name_blocked(b, w)) return "failed:blocked name";
    if (!chat_room_members(b)) { g_cr_reread = 1; return "failed:no topic"; }
    if (!(name = chat_room_topic_now(b, now)) || !chat_list_zone_known(now[0])) return "failed:no topic";
    if (lstrlenA(name) != lstrlenA(sj) || memcmp(name, sj, lstrlenA(sj)) || now[1] != k0 || now[2] != k1 || now[3] != k2) {
        chat_room_topic_text(b, now[0], k0, k1, k2, sj);
        g_cr_msteps[g_cr_mn++] = MS_TOPIC;
    }
    if ((DWORD)l != *(DWORD *)(g_cr_slot + 0x94)) {
        wsprintfA(g_cr_new_limit, "%d", l);
        g_cr_msteps[g_cr_mn++] = MS_LIMIT;
    }
    return g_cr_mn ? NULL : "done";
}
static void chat_room_master_request(BYTE *b)
{
    char buf[512], *p, *tok, *haskey, *op, *key, nk[sizeof g_cr_newkey];
    cr_person *me = NULL, *who = NULL;
    int k = -1, pw = 0;
    if (requests_take(REQ_CHATMASTER, buf, sizeof buf) < 0) return;
    p = buf;
    tok = requests_line(&p); haskey = requests_line(&p); op = requests_line(&p); key = requests_line(&p);
    nk[0] = 0;
    if (haskey[0]) pw = chat_room_password(tok, nk, sizeof nk);
    if (g_cr_mop) {
        SecureZeroMemory(nk, sizeof nk);
        base_log("chat rooms: master request ignored, one's still going\r\n");
        return;
    }
    lstrcpynA(g_cr_mtok, tok, sizeof g_cr_mtok);
    lstrcpynA(g_cr_newkey, nk, sizeof g_cr_newkey);
    SecureZeroMemory(nk, sizeof nk);
    if (g_s.cr_st != CR_IN || g_s.cr_leave) { chat_room_master_refused("failed:not in a room"); return; }
    for (int i = 0; i < g_cr_people_n; i++) {
        cr_person *q = &g_cr_people[i];
        if (!q->member) continue;
        if (chat_frame_is_me(q->lo, q->hi)) me = q;
        else if (requests_parse_num(key, 9, &k) && q->key == k) who = q;
    }
    if (!me || !me->master) { chat_room_master_refused("failed:not master"); return; }
    g_cr_mn = g_cr_mi = 0;
    if (!lstrcmpA(op, "password")) {
        if (haskey[0] && (!pw || !chat_room_new_key_ok(g_cr_newkey))) {
            chat_room_master_refused("failed:no password"); return;
        }
        if (*(DWORD *)(g_cr_slot + 0x8c) & (1u << 8)) g_cr_msteps[g_cr_mn++] = MS_UNKEY;
        if (haskey[0]) { g_cr_msteps[g_cr_mn++] = MS_KEY; g_cr_msteps[g_cr_mn++] = MS_KEYFRAME; }
        if (!g_cr_mn) { chat_room_master_refused("done"); return; }
        g_cr_mop = MO_KEY;
    } else if (!lstrcmpA(op, "kick") || !lstrcmpA(op, "master")) {
        BYTE *m = NULL;
        if (!who) { chat_room_master_refused("failed:left"); return; }
        g_cr_mlo = who->lo;
        g_cr_mhi = who->hi;
        lstrcpynW(g_cr_mname, who->name, 0x21);
        if (op[0] == 'k') {
            for (int i = 0; i < 0x40; i++)
                if ((g_cr_mem[i * 16 + 0xc] & 1) && *(DWORD *)(g_cr_mem + i * 16) == who->lo &&
                    *(DWORD *)(g_cr_mem + i * 16 + 4) == who->hi)
                    m = g_cr_mem + i * 16;
            if (!m || !(*(DWORD *)(m + 8) & (1u << 4))) g_cr_msteps[g_cr_mn++] = MS_BAN;
            g_cr_msteps[g_cr_mn++] = MS_KICKFRAME;
            g_cr_msteps[g_cr_mn++] = MS_KICK;
            g_cr_mop = MO_KICK;
        } else {
            g_cr_msteps[g_cr_mn++] = MS_OP;
            g_cr_msteps[g_cr_mn++] = MS_OPFRAME;
            g_cr_mop = MO_MASTER;
        }
    } else if (!lstrcmpA(op, "settings")) {
        const char *no = chat_room_settings(b, p);
        if (no) { chat_room_master_refused(no); return; }
        g_cr_mop = MO_SETTINGS;
    } else {
        chat_room_master_refused("failed:bad request");
        return;
    }
    g_s.cr_tries = 0;
    lstrcpyA(g_cr_mstate, "working");
    base_log("chat rooms: master job %d, %d step(s)\r\n", g_cr_mop, g_cr_mn);
    g_snap_dirty = 1;
}
