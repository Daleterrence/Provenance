static int hold_db_free(void)
{
    return GetTickCount64() - g_s.db_last >= 3000 && !(requests_busy() & JB_DB);
}

/* the status load hands back the server's handle, else the first in use (app.dll 0x10028a76 in 1.18.15e). POL_HANDLE goes before the first in use */
static int hold_login_handle(BYTE *b, const char **why)
{
    pol_handle rec;
    char want[24], k[17];
    int slot = pc_current_handle(b), i;
    DWORD n = GetEnvironmentVariableA(ENV_HANDLE, want, sizeof want);
    *why = "the server's";
    if (slot >= 0) return slot;
    for (i = 0; n > 0 && n < sizeof want && i < 64; i++) {
        if (!handle_get(b, i, &rec)) continue;
        peers_hid_key(handle_hid(&rec), k);
        if (!lstrcmpiA(k, want)) { *why = "the one last active in Provenance"; return i; }
    }
    *why = "the first in use";
    for (i = 0; i < 64; i++)
        if (handle_get(b, i, &rec)) return i;
    return -1;
}
/* the hold needs g_my_slot to be a handle in use, none by now means log out */
static const char *hold_handle_pick(BYTE *b)
{
    const char *why;
    g_my_slot = hold_login_handle(b, &why);
    if (g_my_slot < 0) {
        base_log("hold: " LOG_NO_HANDLE " - logging out (exit %d)\r\n", NO_HANDLE_EXIT);
        login_viewer_sign_out(b);
        base_end_pol(NO_HANDLE_EXIT);
    }
    return why;
}
/* the viewer changes handle only when the server gave none, then sends the menu's location keeping the server's status */
static void hold_go_online(BYTE *b, const char *why)
{
    int cur = pc_current_handle(b);
    base_log("status: going online on handle slot %d, %s (current handle %d)\r\n", g_my_slot, why, cur);
    if (cur >= 0) {
        login_status_start(b, -2, -2, 1000);
        return;
    }
    login_status_start(b, g_my_slot, -2, -2);
    g_s.online_due = 1;
}
static void hold_handle(BYTE *b)
{
    hold_go_online(b, hold_handle_pick(b));
}
static int hold_location_at(void) { return g_s.loc_sending >= 0 ? g_s.loc_sending : g_s.loc_now; }
static void hold_location_send(BYTE *b, int loc)
{
    g_s.loc_sending = loc;
    login_status_start(b, -2, -2, loc);
}
static void hold_status_turn(BYTE *b)
{
    login_status_pump(b);
    if (g_s.status_job >= 0) return;
    if (g_s.status_want != -1) {
        login_status_start(b, g_s.status_handle, g_s.status_want, g_s.status_loc);
    } else if (g_s.online_due) {
        g_s.online_due = 0;
        login_status_start(b, -2, -2, 1000);
    } else if (g_s.loc_want != -1) {
        int loc = g_s.loc_want;
        g_s.loc_want = -1;
        if (loc == hold_location_at() || g_lean || g_s.draining || pc_current_handle_or(b, -1) < 0) return;
        hold_location_send(b, loc);
    }
}
/* the viewer's location: 1001 while its chat rooms are open, 1000 back at the menu */
static void hold_location_take(void)
{
    char v[16];
    int loc;
    if (requests_take(REQ_LOCATION, v, sizeof v) < 0) return;
    loc = !lstrcmpA(v, "1000") ? 1000 : !lstrcmpA(v, "1001") ? 1001 : -1;
    if (loc < 0) {
        base_log("status: location %.8s refused\r\n", v);
        return;
    }
    if (g_lean) {
        base_log("status: location %d not sent in a lean session\r\n", loc);
        return;
    }
    if (g_s.status_want == -1) {
        g_s.loc_want = loc == hold_location_at() ? -1 : loc;
        return;
    }
    if (loc == g_s.loc_now) return;
    g_s.status_loc = g_s.loc_now = loc;
    g_s.loc_want = -1;
}
static void hold_db_reads_abandon(BYTE *b)
{
    if (g_prof.step != 0) profiles_profile_abandon(b);
    if (g_fp_read.j.step != 0) profiles_ffxiprofile_abandon(b);
    if (g_search.step != 0) profiles_search_abandon(b);
}

static int hold_writes_pending(void)
{
    return (requests_busy() & JB_WRITE) != 0;
}
static int hold_writes_waiting(void)
{
    return (requests_busy() & JB_WAIT) != 0;
}
static void hold_store_requests(BYTE *b)
{
    mail_inbox_ack_request(b);
    mail_inbox_read_request();
    message_store_delete_request(b);
}
static int g_drain_idle;
static void hold_drain_turn(BYTE *b, int mail)
{
    g_drain_idle = pc_pump_once(b);
    login_status_pump(b);
    if (mail) mail_inbox_pump(b);
    mail_send_pump(b);
    friends_edit_pump(b, 0);
    my_profile_pic_pump(b, 0);
    groups_pump(b, 0);
    mail_send_answer_pump(b, 0);
    my_profile_pump(b, 0);
    handles_pump(b, 0);
    Sleep(16);
}

/* the viewer sets the idle timeout from option.bin's GOPN1_AO at login and FFXI only turns the timer on,
   so session init's 0 would never fire. Left off till then */
static int hold_idle_timeout_for_game(BYTE *b)
{
    BYTE *rec = NULL;
    int r = 0, mins = -1, looks = 0;
    ULONGLONG until;
    if (!pc_has(b, SV_OPTION_LOAD_START) || !pc_has(b, SV_OPTION_LOAD_DONE) || !pc_has(b, SV_OPTION_LOAD_END) ||
        !pc_has(b, SV_OPTION_RECORD) || !pc_has(b, SV_SET_IDLE_TIMEOUT))
        return -1;
    base_log("hold: reading option.bin\r\n");
    pc_option_load_start(b);
    until = GetTickCount64() + 5000;
    while ((r = pc_option_load_done(b)) == 0 && GetTickCount64() < until) Sleep(looks++ < 16 ? 0 : 1);
    if (r > 0) rec = pc_option_record(b, "GOPN1_AO");
    if (rec) mins = *(int *)(rec + 0x18);
    pc_option_load_end(b);
    if (mins < 1 || mins > 60) {
        base_log("hold: auto-disconnect off in FFXI (%s)\r\n", r <= 0 ? "no option.bin" : rec ? "set off" : "not in option.bin");
        return -1;
    }
    pc_set_idle_timeout(b, mins * 60000);
    base_log("hold: auto-disconnect after %d min in FFXI\r\n", mins);
    return mins;
}

static HANDLE g_play_event;
static void hold_play_event_open(void)
{
    char name[64];
    wsprintfA(name, IPC_PLAY_EVENT, GetCurrentProcessId());
    g_play_event = CreateEventA(NULL, FALSE, FALSE, name);
}
static void hold_play_event_close(void)
{
    if (g_play_event) CloseHandle(g_play_event);
    g_play_event = NULL;
}
static int hold_beat(void)
{
    DWORD r;
    if (g_play_event) {
        r = WaitForSingleObject(g_play_event, 16);
        if (r == WAIT_OBJECT_0) return 1;
        if (r == WAIT_TIMEOUT) return 0;
        CloseHandle(g_play_event);
        g_play_event = NULL;
    }
    Sleep(16);
    return 0;
}
static int hold_ctl_due(ULONGLONG now, ULONGLONG *last, int woke)
{
    if (!woke && now - *last < 150) return 0;
    *last = now;
    return 1;
}

/* nothing new starts mid-switch or it'd go under whichever handle polcore has by then */
static void hold_turn(BYTE *b, int ctl)
{
    char sv[8];
    int wctl, want, was = handles_switching();
    handles_pump(b, ctl);
    /* refuse every turn including the last, or a write made during the switch goes out under the new handle */
    if (was || handles_switching()) handles_writes_refuse();
    wctl = ctl && !handles_switching();
    mail_send_pump(b);
    friends_edit_pump(b, wctl);
    profiles_search_pump(b, wctl);
    profiles_profile_pump(b, wctl);
    profiles_ffxiprofile_pump(b, wctl);
    groups_pump(b, wctl);
    my_profile_pump(b, wctl);
    mail_send_answer_pump(b, wctl);
    my_profile_pic_pump(b, wctl);
    if (!g_lean && !handles_switching()) chat_room_pump(b, wctl);
    if (!g_lean && !handles_switching()) group_chat_pump(b, wctl);
    if (wctl) hold_location_take();
    if (!g_lean && wctl && g_s.status_job < 0 && g_s.all_grp_job < 0 && g_s.all_grp_want < 0 &&
        requests_take(REQ_STATUS, sv, sizeof sv) >= 0) {
        want = sv[0] - '0';
        /* the viewer's OK maps busy (2) to online and 3 to appear offline */
        if (want == 2) want = 0;
        if (want == 3) want = 4;
        if (want == 0 || want == 1 || want == 4) {
            if (g_s.loc_sending >= 0) g_s.loc_now = g_s.loc_sending;
            g_s.loc_sending = -1;
            g_s.status_all = want;
            login_status_start(b, g_my_slot, want, g_s.status_want != -1 ? g_s.status_loc : -2);
        }
    }
}

/* an answered request's server copy gets a few seconds to go, or the next login lists it as new once its file has moved */
#define TWIN_DELETE_MS 3000
static void hold_twin_wait(BYTE *b, ULONGLONG ms, void (*turn)(BYTE *, int))
{
    ULONGLONG until = GetTickCount64() + ms;
    while (!g_lean && mail_inbox_twin_pending() && GetTickCount64() < until)
        turn(b, 1);
}
static void hold_twin_deletes(BYTE *b) { hold_twin_wait(b, TWIN_DELETE_MS, hold_drain_turn); }

static int hold_list_saves_running(void)
{
    return (g_s.edit_job >= 0 && g_edit_kind != 2) || (g_s.handle_job >= 0 && !handles_switching());
}
/* polcore fails any job 100s after it starts (up to 10s more if paused), so this only backs that up */
#define PLAY_SAVES_CAP_MS 120000
static DWORD g_play_saves_cap_ms = PLAY_SAVES_CAP_MS;
static int hold_play_wait_turn(BYTE *b, int saves, ULONGLONG cap)
{
    int gone;
    hold_drain_turn(b, !g_lean);
    gone = g_drain_idle < 0 || *pc_session_ready(b) < 0 || *pc_session_alive(b) == 0;
    if (saves && hold_list_saves_running() && (gone || base_owner_gone() || GetTickCount64() >= cap)) {
        base_log("hold: stopped waiting for the %s save at Play (%s)\r\n", g_s.edit_job >= 0 ? "friend list" : "handle list",
           gone ? "session lost" : base_owner_gone() ? "Provenance ended" : "no answer");
        saves = 0;
    }
    return gone ? -1 : saves;
}
/* Play: only writes hold it, ms at most, bar a friend or handle list save, which the viewer waits out however long. An
   inbox read or delete is cancelled after the wait: a cancel stalls job polls 10s, which FFXI's start-up sits out */
static void hold_play_drain(BYTE *b, const char *spath, DWORD ms)
{
    ULONGLONG until = GetTickCount64() + ms, cap = GetTickCount64() + g_play_saves_cap_ms;
    int saves = 1;
    g_s.draining = 1;
    if (!g_lean) hold_store_requests(b);
    hold_db_reads_abandon(b);
    my_profile_abandon(b);
    chat_room_end(b);
    group_chat_end(b, "left", 1);
    g_s.loc_want = -1;
    if (!g_lean && g_s.loc_now != 1000 && g_s.status_job < 0 && g_s.status_want == -1 && pc_current_handle_or(b, -1) >= 0)
        hold_location_send(b, 1000);
    while ((saves && hold_list_saves_running()) || (hold_writes_pending() && GetTickCount64() < until))
        if ((saves = hold_play_wait_turn(b, saves, cap)) < 0) break;
    hold_twin_deletes(b);
    for (int i = 0; i < FETCH_LANES; i++) if (g_s.mail_lanes[i].job >= 0) pc_cancel_job(b, g_s.mail_lanes[i].job);
    if (g_s.del_job >= 0) pc_cancel_job(b, g_s.del_job);
    for (int i = 0; i < g_s.send_queue_n; i++) if (g_sq[i].job >= 0) pc_cancel_job(b, g_sq[i].job);
    if (g_s.status_job >= 0) pc_cancel_job(b, g_s.status_job);
    if (g_s.all_grp_job >= 0) pc_cancel_job(b, g_s.all_grp_job);
    handles_abandon(b);
    g_in_hold = 0;
    if (g_s.edit_job >= 0) pc_cancel_job(b, g_s.edit_job);
    if (g_s.pic_want >= 0) my_profile_pic_cancel(b);
    if (g_s.grp_job >= 0) pc_cancel_job(b, g_s.grp_job);
    if (pc_has(b, SV_RESET_PUSH_CALLBACKS)) pc_reset_push_callbacks(b);
    /* the viewer always has notices on when a game starts, without them FFXI only sees new messages at its next lobby
       login. A local flag, nothing goes on the wire */
    if (g_lean && pc_has(b, SV_MESSAGE_NOTICES)) pc_message_notices(b, 1);
    hold_idle_timeout_for_game(b);
    DeleteFileA(spath);
    message_store_drop();
    g_store_open = 0;
}

#define SIGN_OUT_DRAIN_MS 5000
static void hold_sign_out(BYTE *b, const char *spath)
{
    ULONGLONG until;
    DeleteFileA(spath);
    message_store_drop();
    hold_play_event_close();
    g_s.draining = 1;
    if (!g_lean) hold_store_requests(b);
    my_profile_abandon(b);
    chat_room_end(b);
    until = GetTickCount64() + SIGN_OUT_DRAIN_MS;
    while (hold_writes_pending() && GetTickCount64() < until)
        hold_drain_turn(b, !g_lean);
    hold_twin_deletes(b);
    login_viewer_sign_out(b);
    base_log("hold: logged out\r\n");
    base_end_pol(0);
}

static void hold_go_full(BYTE *b)
{
    if (!g_lean) return;
    base_log("hold: adding friends and messages to this session\r\n");
    if (pc_has(b, SV_MESSAGE_NOTICES)) pc_message_notices(b, 1);
    g_lean = 0;
    login_push_callbacks(b);
    message_store_import(b);
    base_log("hold: friends and messages added\r\n");
    g_snap_dirty = 1;
}
static void hold_full_request(BYTE *b)
{
    char line[8];
    if (requests_take(REQ_FULL, line, sizeof line) >= 0) hold_go_full(b);
}

/* read only: polcore stamps conn+0x39d4 on every send (on a quiet hold, the PONG to the ~125s PING).
   The session drops as -250 at 400s */
#define LINK_LOG_MS 600000
static DWORD g_link_sent;
static ULONGLONG g_link_sent_at, g_link_logged_at;
static int g_link_sends;
static void hold_link_watch(BYTE *b)
{
    int s = *pc_link_index(b);
    DWORD *at, sent;
    if (s < 0 || s >= POLCORE_LINK_COUNT) return;
    at = pc_link_last_send(b, s);
    if (IsBadReadPtr(at, 4) || !(sent = *at) || sent == g_link_sent) return;
    g_link_sent = sent;
    g_link_sent_at = GetTickCount64();
    if (!g_link_logged_at) {
        g_link_logged_at = g_link_sent_at;
        return;
    }
    g_link_sends++;
    if (g_link_sent_at - g_link_logged_at < LINK_LOG_MS) return;
    base_log("link: polcore sent something %d time(s) since the last of these lines (on a quiet hold that's the PONG)\r\n",
       g_link_sends);
    g_link_logged_at = g_link_sent_at;
    g_link_sends = 0;
}

static void hold_run(BYTE *b)
{
    static ULONGLONG lastCtl;
    ULONGLONG lastSnap = 0;
    char spath[MAX_PATH + 64], path[MAX_PATH + 64], num[16];
    int ctl, idle, reason, why, woke = 0;
    HANDLE ef;
    DWORD wn;
    if (!b) return;
    if (*pc_auth_state(b) != AUTH_IN) {
        base_log(LOG_NO_SESSION " (auth state %u) - exiting, the game wasn't started\r\n", *pc_auth_state(b));
        base_end_pol(AUTH_REFUSED_EXIT);
    }
    base_ipc_file(spath, IPC_SOCIAL);
    if (base_owner_gone()) {
        base_log("hold: Provenance ended during the login - logging out and exiting\r\n");
        hold_sign_out(b, spath);
    }
    base_log(LOG_HELD "; waiting for Play (POL_CRED_PLAY)\r\n");
    if (g_lean) base_log("hold: no friends or messages for this session\r\n");
    g_store_open = 1;
    hold_handle(b);
    if (!g_lean) message_store_import(b);
    g_in_hold = 1;
    hold_play_event_open();
    snapshot_social(b);
    for (;;) {
        ctl = hold_ctl_due(GetTickCount64(), &lastCtl, woke);
        /* a dropped session ends the hold, so Play never boots FFXI on a dead one */
        idle = pc_pump_once(b);
        reason = *pc_session_ready(b);
        if (idle < 0 || reason < 0 || *pc_session_alive(b) == 0) {
            why = idle < 0 ? idle : reason < 0 ? reason : (int)*pc_auth_error(b);
            if (g_link_sent_at)
                base_log("hold: session lost, reason=%d - logged out (last answered the server %lus before)\r\n", why,
                   (DWORD)((GetTickCount64() - g_link_sent_at) / 1000));
            else base_log("hold: session lost, reason=%d - logged out\r\n", why);
            DeleteFileA(spath);
            message_store_drop();
            base_ipc_file(path, IPC_ENDED);
            ef = CreateFileA(path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, 0, NULL);
            if (ef != INVALID_HANDLE_VALUE) {
                wsprintfA(num, "%d", why);
                WriteFile(ef, num, (DWORD)lstrlenA(num), &wn, NULL);
                CloseHandle(ef);
            }
            base_end_pol(0);
        }
        if (ctl) hold_link_watch(b);
        if (ctl && pc_jailed_or(b, 0)) {
            DeleteFileA(spath);
            message_store_drop();
            login_account_blocked(b, "jail");
        }
        hold_status_turn(b);
        /* the new-mail flag (svc 0x1460, set by a push), cleared with 0x1464(0) like the viewer */
        if (!g_lean && pc_has(b, SV_NEW_MAIL_FLAG) && pc_new_mail_flag(b)) {
            pc_set_new_mail_flag(b, 0);
            base_log("messages: new messages flag set - listing the inbox\r\n");
            g_s.mail_refresh = 1;
        }
        if (ctl && !g_lean) hold_store_requests(b);
        if (!g_lean) mail_inbox_pump(b);
        if (ctl) hold_full_request(b);
        hold_turn(b, ctl);
        if (ctl && cred_play_signalled()) {
            if (!login_ffxi_recount(b)) {
                static int said;
                if (!said) base_log(LOG_PLAY_REFUSED "no-content-id\r\n");
                said = 1;
            } else {
                int friends = ingame_ready(b), lobby = lb_ready(b), restart = dr_ready();
                base_log(LOG_PLAY_STARTED " - finishing PlayOnline writes, then booting FFXI\r\n");
                hold_play_drain(b, spath, 15000);
                if (friends || lobby || restart) ingame_start(b);
                if (g_owner) CloseHandle(g_owner);
                g_owner = NULL;
                hold_play_event_close();
                base_log("hold: booting FFXI\r\n");
                return;
            }
        }
        /* only an admin can write in Provenance's folder, so a stop file there really is Provenance asking */
        if (ctl) {
            base_ipc_file(path, IPC_STOP);
            if (GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES) {
                base_log("hold: stop file seen - logging out and exiting\r\n");
                DeleteFileA(path);
                hold_sign_out(b, spath);
            }
        }
        if (ctl && base_owner_gone()) {
            base_log("hold: Provenance ended - logging out and exiting\r\n");
            hold_sign_out(b, spath);
        }
        if ((g_snap_dirty && GetTickCount64() - lastSnap >= 250) || GetTickCount64() - lastSnap > 2000) {
            g_snap_dirty = 0;
            snapshot_social(b);
            lastSnap = GetTickCount64();
        }
        woke = hold_beat();
    }
}
