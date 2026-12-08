static int g_ffxi_service;
static int g_friends_loaded, g_groups_loaded;
static int g_lean;
static unsigned g_notice, g_notice_days;
static int g_bad_password;

static char g_presence[32] = "starting";

/* Provenance's own numbering (POL_HOME), from 10 so the viewer's 01-08 are never touched, and never 84 */
static int login_home_slot_ok(int s) { return s >= 10 && s <= 99 && s != LEGACY_HOME; }
static int login_home_from_env(void)
{
    char v[8];
    int s;
    DWORD n = GetEnvironmentVariableA(ENV_HOME, v, sizeof v);
    if (n == 0 || n >= sizeof v || !requests_parse_num(v, 2, &s) || !login_home_slot_ok(s)) return -1;
    return s;
}
static void login_home_pick(BYTE *b)
{
    int slot = login_home_from_env();
    if (!g_viewer[0] || slot < 0) {
        base_log("home: no user slot from Provenance - staying in home%02d\r\n", g_home);
        return;
    }
    if (!viewer_home_set(b, slot)) return;
    base_log("home: user slot %d (pub\\home%02d)\r\n", slot, slot);
}

static int login_notice_blocks(unsigned st)
{
    static const unsigned char block[] = { 221, 226, 227, 228, 229, 230, 231, 233, 235, 237, 239,
                                           240, 241, 242, 243, 244, 245, 246, 247, 248, 251 };
    if (st >= 253 && st <= 255) return 1;
    for (int i = 0; i < (int)sizeof block; i++) if (block[i] == st) return 1;
    return 0;
}
static void login_notice_read(BYTE *b)
{
    if (!pc_has(b, SV_NOTICE_STATUS)) return;
    g_notice = pc_notice_status(b);
    base_log("login: account notice status %u (LM-%02u)\r\n", g_notice, g_notice > 220 && g_notice <= 252 ? g_notice - 220 : 0);
    if (g_notice == 222 && pc_has(b, SV_NOTICE_DAYS)) {
        g_notice_days = pc_notice_days(b);
        base_log("login: LM-02 days left %u\r\n", g_notice_days);
    }
}

/* SIGN_OUT closes the link on a thread of polcore's own, which needs its turn before pol.exe ends */
#define SIGN_OUT_SETTLE_MS 250
static void login_viewer_sign_out(BYTE *b)
{
    if (pc_has(b, SV_SIGN_OUT_PREPARE)) pc_sign_out_prepare(b, 1);
    if (pc_has(b, SV_SIGN_OUT)) pc_sign_out(b);
    if (pc_has(b, SV_GCHAT_SIGN_OUT)) pc_gchat_sign_out(b);
    group_chat_signed_out();
    Sleep(SIGN_OUT_SETTLE_MS);
}
NORETURN static void login_account_blocked(BYTE *b, const char *what)
{
    base_log(LOG_ACCOUNT_BLOCKED "%s - logged out, nothing started\r\n", what);
    login_viewer_sign_out(b);
    base_end_pol(TURNED_AWAY_EXIT);
}

static void login_status_start(BYTE *b, int handle, int status, int location)
{
    int chr = location >= 0 ? -1 : -2;
    int t = pc_change_my_status(b, handle, chr, 1, status, 0, location);
    if (t == NO_SLOT) { g_s.status_handle = handle; g_s.status_want = status; g_s.status_loc = location; return; }
    g_s.status_want = -1;
    base_log("status: ChangeMyStatus(%d,%d,1,%d,0,%d) -> ticket %d\r\n", handle, chr, status, location, t);
    if (t >= 0) g_s.status_job = t;
    else if (g_s.loc_sending >= 0) {
        base_log("status: location %d not taken %d\r\n", g_s.loc_sending, t);
        g_s.loc_sending = -1;
    } else {
        g_s.status_all = -1;
        lstrcpyA(g_presence, requests_failed(t));
    }
}
static void login_all_groups_pump(BYTE *b)
{
    int r;
    if (g_s.all_grp_job >= 0) {
        if ((r = pc_all_groups_status_check(b, g_s.all_grp_job)) == 0) return;
        g_s.all_grp_job = -1;
        base_log("status: all groups done -> %d\r\n", r);
        return;
    }
    if (g_s.all_grp_want < 0) return;
    if (!pc_has(b, SV_GROUP_COUNT) || !pc_has(b, SV_ALL_GROUPS_STATUS) || pc_group_count(b) <= 0) {
        g_s.all_grp_want = -1;
        return;
    }
    if ((r = pc_all_groups_status(b, g_s.all_grp_want)) == NO_SLOT) return;
    base_log("status: all groups %d -> ticket %d\r\n", g_s.all_grp_want, r);
    g_s.all_grp_want = -1;
    if (r >= 0) g_s.all_grp_job = r;
}
static void login_status_pump(BYTE *b)
{
    login_all_groups_pump(b);
    if (g_s.status_job < 0) return;
    int r = pc_change_my_status_check(b, g_s.status_job);
    if (r == 0) return;
    g_s.status_job = -1;
    base_log("status: ChangeMyStatus done -> %d (current handle %d, my status %d)\r\n", r,
       pc_current_handle_or(b, -1), pc_my_status_or(b, -1));
    if (g_s.loc_sending >= 0) {
        if (r == 1) g_s.loc_now = g_s.loc_sending;
        else base_log("status: location %d not taken %d\r\n", g_s.loc_sending, r);
        g_s.loc_sending = -1;
        return;
    }
    if (r == 1) g_s.all_grp_want = g_s.status_all;
    g_s.status_all = -1;
    if (r == 1) lstrcpyA(g_presence, "online"); else lstrcpyA(g_presence, requests_failed(r));
    g_snap_dirty = 1;
}

#define STOP_BEAT_MS 16
static int login_stop_due(ULONGLONG *last)
{
    ULONGLONG now = GetTickCount64();
    if (*last && now - *last < STOP_BEAT_MS) return 0;
    *last = now;
    return base_stop_requested();
}

struct pending_load { const char *name; int (*load)(BYTE *); int (*check)(BYTE *, int); int ticket, res, write; };
#define LOADS_IN_FLIGHT 4
/* the viewer steps the login and its jobs once a frame */
#define LOGIN_FRAME_MS 16
static int login_loads_pass(BYTE *b, struct pending_load *items, int n, ULONGLONG *started)
{
    int i, pending = 0, active;
    for (active = 0, i = 0; i < n; i++) if (started[i] && items[i].res == 0) active++;
    for (i = 0; i < n; i++) {
        int t;
        if (items[i].res != 0) continue;
        if (!started[i]) {
            if (active >= LOADS_IN_FLIGHT) { pending++; continue; }
            t = items[i].load(b);
            if (t >= 0) active++;
            if (t == NO_SLOT) { pending++; continue; }
            items[i].ticket = t;
            started[i] = GetTickCount64();
            base_log(LOG_PROFILE "%s load -> ticket %d\r\n", items[i].name, t);
            if (t < 0) {
                items[i].res = t;
                continue;
            }
        }
        items[i].res = items[i].check(b, items[i].ticket);
        if (items[i].res == 0) { pending++; continue; }
        base_log(LOG_PROFILE "%s -> %d after %ums\r\n", items[i].name, items[i].res,
           (unsigned)(GetTickCount64() - started[i]));
        if (items[i].load == pc_status_load && items[i].res == 1)
            base_log(LOG_PROFILE "my status from the server: handle %d, status %d\r\n", pc_current_handle_or(b, -1),
               pc_my_status_or(b, -1));
    }
    login_status_pump(b);
    return pending;
}
static void login_loads_stop(BYTE *b, struct pending_load *items, int n, const ULONGLONG *started, ULONGLONG *beat)
{
    int i;
    for (i = 0; i < n; i++) if (items[i].write && started[i] && items[i].res == 0) return;
    if (login_stop_due(beat))
        base_log(LOG_STOP_REQUESTED " during profile load - logging out and exiting, the game wasn't started\r\n");
    else if (base_owner_gone())
        base_log("login: Provenance ended during profile load - logging out and exiting, the game wasn't started\r\n");
    else
        return;
    for (i = 0; i < n; i++)
        if (items[i].res == 0 && started[i]) pc_cancel_job(b, items[i].ticket);
    {
        char spath[MAX_PATH];
        base_ipc_file(spath, IPC_SOCIAL);
        DeleteFileA(spath);
        message_store_drop();
    }
    login_viewer_sign_out(b);
    base_end_pol(STOPPED_EXIT);
}
static void login_run_loads(BYTE *b, struct pending_load *items, int n)
{
    ULONGLONG started[8] = {0}, beat = 0;
    int i;
    if (n > 8) n = 8;
    for (i = 0; i < n; i++) { items[i].ticket = -1; items[i].res = 0; }
    while (login_loads_pass(b, items, n, started)) {
        login_loads_stop(b, items, n, started, &beat);
        pc_pump_once(b);
        Sleep(LOGIN_FRAME_MS);
    }
    for (i = 0; i < n; i++)
        if (items[i].res != 1)
            base_log(LOG_PROFILE "%s -> %d (FAILED)\r\n", items[i].name, items[i].res);
}

static int login_count_handles(BYTE *b)
{
    pol_handle rec;
    int n = 0;
    for (int i = 0; i < 64; i++)
        if (handle_get(b, i, &rec)) n++;
    return n;
}

static int login_wait_handle_name(BYTE *b, char *name, int cap)
{
    WCHAR tbuf[256];
    char user[64], ans[256];
    int warned = 0;
    const WCHAR *t = cred_target(ENV_CRED_HANDLE, tbuf, 256);
    if (!t) return -2;
    base_log(LOG_HANDLE_WANTED " from Provenance\r\n");
    /* waits rather than exits, as exiting skips the QUIT and a stale session blocks the next login for a while */
    for (int ticks = 0; ticks < 10 * 60 * 5; ticks++) {
        int rc = cred_read(t, user, sizeof user, ans, sizeof ans);
        if (rc == PC_OK) {
            if (strcmp(user, "handle") != 0) {
                SecureZeroMemory(ans, sizeof ans);
            } else {
                lstrcpynA(name, ans, cap);
                SecureZeroMemory(ans, sizeof ans);
                if (cred_launch_target(t)) CredDeleteW(t, CRED_TYPE_GENERIC, 0);
                return name[0] ? 1 : -1;
            }
        } else if (rc != PC_NOT_FOUND && !warned) {
            /* any program of the user can plant an unreadable entry, so it mustn't end the handle creation */
            warned = 1;
            base_log("login: handle answer unreadable (%s) - ignored, still waiting\r\n", cred_why(rc));
        }
        if (base_stop_requested()) {
            base_log(LOG_STOP_REQUESTED
                " while waiting for a handle name - logging out and exiting, the game wasn't started\r\n");
            login_viewer_sign_out(b);
            base_end_pol(STOPPED_EXIT);
        }
        if (base_owner_gone()) {
            base_log("login: Provenance ended while waiting for a handle name - logging out and exiting\r\n");
            login_viewer_sign_out(b);
            base_end_pol(STOPPED_EXIT);
        }
        pc_pump_once(b);
        Sleep(200);
    }
    base_log("login: no handle name within 10 minutes\r\n");
    return -3;
}
static int g_boot_slot;
static int login_boot_status(BYTE *b) { return pc_change_my_status(b, g_boot_slot, -2, 1, -2, 0, -2); }
/* a new account has no handle and FFXI's world login dies with POL-0001. Handles are permanent and public, so only the
   typed name's used, and a refused one gets another go like the viewer gives it */
static int login_handle_bootstrap(BYTE *b)
{
    static const char *const why[] = { "creation cancelled", "no launcher target", "no answer within 10 minutes" };
    char name[32];
    WCHAR wname[32];
    BYTE id[16];
    int n, w, ng, reload;
    n = login_count_handles(b);
    base_log("login: PlayOnline handles on the account: %d\r\n", n);
    if (n > 0) return 0;
    for (;;) {
        struct pending_load put[2] = {
            { "handle status", login_boot_status, pc_change_my_status_check, 0, 0, 1 },
            { "handle save", pc_handles_save, pc_handles_save_check, 0, 0, 1 }
        };
        ZeroMemory(name, sizeof name);
        w = login_wait_handle_name(b, name, sizeof name);
        if (w < 0) {
            base_log("login: " LOG_NO_HANDLE " - this account needs a PlayOnline handle before the game "
               "can log in (%s)\r\n", w >= -3 ? why[-w - 1] : "unknown");
            return NO_HANDLE_EXIT;
        }
        if (!peers_ascii_name_ok(name)) {
            base_log("login: " LOG_HANDLE_REJECTED " locally (1-15 characters, not all spaces)\r\n");
            continue;
        }
        MultiByteToWideChar(CP_ACP, 0, name, -1, wname, 32);
        ng = my_profile_handle_ngword(b, wname);
        if (ng < 0) {
            base_log("login: " LOG_HANDLE_REJECTED " (the PlayOnline Viewer's word list could not be read)\r\n");
            return HANDLE_REFUSED_EXIT;
        }
        if (ng > 0) {
            base_log("login: " LOG_HANDLE_REJECTED " (the PlayOnline Viewer's word list)\r\n");
            continue;
        }
        ZeroMemory(id, sizeof id);
        pc_wide_to_sjis(b, (char *)id, wname, SJIS_GETA);
        g_boot_slot = pc_claim_handle(b, -1, 1, id);
        if (g_boot_slot < 0) {
            base_log("login: " LOG_HANDLE_CLAIM_FAILED " %d (0x%08x)\r\n", g_boot_slot, (unsigned)g_boot_slot);
            continue;
        }
        /* polcore's save turns into a load when the server's list is newer, which wipes the claim */
        reload = pc_handle_list_server_newer(b);
        login_run_loads(b, put, 2);
        if (put[1].res == 1 && reload) {
            base_log("login: " LOG_HANDLE_SAVE_FAILED " - the server's handle list was newer and came back instead\r\n");
            if (login_count_handles(b) > 0) return 0;
            continue;
        }
        if (put[1].res != 1) {
            base_log("login: " LOG_HANDLE_SAVE_FAILED " %d - releasing slot %d\r\n", put[1].res, g_boot_slot);
            pc_release_handle(b, g_boot_slot);
            continue;
        }
        n = login_count_handles(b);
        if (n < 1) {
            base_log("login: handle save reported ok but the handle list is still empty\r\n");
            return HANDLE_REFUSED_EXIT;
        }
        base_log("login: PlayOnline handle created '%s' (slot %d), handles now %d\r\n", name, g_boot_slot, n);
        return 0;
    }
}

static HANDLE login_go_watch(void)
{
    char dir[MAX_PATH];
    HANDLE h;
    base_ipc_dir(dir);
    h = FindFirstChangeNotificationA(dir, FALSE, FILE_NOTIFY_CHANGE_FILE_NAME);
    return h ? h : INVALID_HANDLE_VALUE;
}
static void login_go_nap(HANDLE *watch)
{
    HANDLE h[2];
    DWORD n = 0, r;
    if (*watch == INVALID_HANDLE_VALUE) {
        Sleep(16);
        return;
    }
    h[n++] = *watch;
    if (g_owner && !g_owner_gone) h[n++] = g_owner;
    r = WaitForMultipleObjects(n, h, FALSE, 400);
    if (r == WAIT_TIMEOUT || (r == WAIT_OBJECT_0 && FindNextChangeNotification(*watch))) return;
    if (r == WAIT_OBJECT_0 + 1) {
        g_owner_gone = 1;
        return;
    }
    FindCloseChangeNotification(*watch);
    *watch = INVALID_HANDLE_VALUE;
    Sleep(16);
}

static void login_prestart_wait(void)
{
    static const char *allowed[] = { ENV_CRED_POL, ENV_CRED_SEA, ENV_CRED_ONESHOT, ENV_CRED_OTP,
                                     ENV_CRED_HANDLE, ENV_CRED_PLAY, ENV_CRED_CHAT, ENV_HOME,
                                     ENV_HANDLE, ENV_LEAN, ENV_ACCEPT_LICENCE, ENV_CHARACTER, ENV_CHARACTER_WORLD, ENV_CHARACTER_SLOT,
                                     ENV_RESTART };
    char gp[MAX_PATH + 64];
    HANDLE watch;
    if (!base_getenv_set(ENV_PRESTART)) return;
    base_ipc_file(gp, IPC_GO);
    watch = login_go_watch();
    base_log(LOG_PRESTART_READY " - waiting for the login (nothing sent yet)\r\n");
    for (;;) {
        if (base_stop_requested()) {
            base_log("prestart: stop requested - exiting, nothing was sent\r\n"); base_end_pol(0);
        }
        if (base_owner_gone()) {
            base_log("prestart: Provenance ended - exiting, nothing was sent\r\n"); base_end_pol(0);
        }
        if (GetFileAttributesA(gp) != INVALID_FILE_ATTRIBUTES) {
            char buf[2048], *p, *line, *eq;
            DWORD got = 0;
            HANDLE f = CreateFileA(gp, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
            if (f == INVALID_HANDLE_VALUE) { Sleep(16); continue; }
            ReadFile(f, buf, sizeof buf - 1, &got, NULL);
            CloseHandle(f);
            if (got == 0) { Sleep(16); continue; }
            DeleteFileA(gp);
            buf[got] = 0;
            for (p = buf; *p; ) {
                line = requests_line(&p);
                if (!(eq = strchr(line, '='))) continue;
                *eq = 0;
                for (int k = 0; k < (int)(sizeof allowed / sizeof allowed[0]); k++)
                    if (lstrcmpA(line, allowed[k]) == 0) { SetEnvironmentVariableA(line, eq + 1); break; }
            }
            break;
        }
        login_go_nap(&watch);
    }
    if (watch != INVALID_HANDLE_VALUE) FindCloseChangeNotification(watch);
    base_log("prestart: go\r\n");
}

static int login_ffxi_count(BYTE *b, int *any)
{
    pol_chr rec;
    int ffxi = 0;
    *any = 0;
    for (int i = 0; i < 64; i++)
        if (peers_get_chr(b, i, &rec)) {
            (*any)++;
            if (rec.title == 1) ffxi++;
        }
    return ffxi;
}
static void login_ffxi_gate_read(BYTE *b)
{
    int any, ffxi = login_ffxi_count(b, &any);
    g_ffxi_service = ffxi > 0;
    base_log("login: " LOG_CONTENT_IDS "%d valid, %d FFXI\r\n", any, ffxi);
}

/* the viewer looks at Play (app.dll 0x1012fc19), and a list reload can bring one or take one away */
static int login_ffxi_recount(BYTE *b)
{
    int any, now = login_ffxi_count(b, &any) > 0;
    if (now != g_ffxi_service) g_snap_dirty = 1;
    return g_ffxi_service = now;
}

#define LOAD_RETRY_MS 30000
#define LOAD_TRIES 4
/* password changed, IP restricted, suspended, unauthorised: no retry for those, anything else gets the viewer's 30s gap and four tries */
static int login_load_refused(int res)
{
    return res == -5332 || res == -5333 || res == -5434 || res == -5441 || res == -5442;
}
static void login_loads_wait(BYTE *b)
{
    ULONGLONG until = GetTickCount64() + LOAD_RETRY_MS, beat = 0;
    while (GetTickCount64() < until) {
        login_loads_stop(b, NULL, 0, NULL, &beat);
        pc_pump_once(b);
        Sleep(LOGIN_FRAME_MS);
    }
}
static void login_loads_tries(BYTE *b, struct pending_load *run, int n)
{
    struct pending_load again[8];
    int at[8], i, k, tries;
    login_run_loads(b, run, n);
    for (tries = 2; tries <= LOAD_TRIES; tries++) {
        for (i = 0; i < n; i++)
            if (login_load_refused(run[i].res)) return;
        for (k = i = 0; i < n && k < 8; i++)
            if (run[i].res != 1) { at[k] = i; again[k++] = run[i]; }
        if (!k) return;
        for (i = 0; i < k; i++)
            base_log("login: %s didn't load (%d) - trying again in %ds, try %d of %d\r\n", again[i].name, again[i].res,
               LOAD_RETRY_MS / 1000, tries, LOAD_TRIES);
        login_loads_wait(b);
        login_run_loads(b, again, k);
        for (i = 0; i < k; i++) run[at[i]] = again[i];
    }
}
static void login_loads(BYTE *b, struct pending_load *run, int n)
{
    login_loads_tries(b, run, 1);
    if (run[0].res == 1) login_loads_tries(b, run + 1, n - 1);
}
static void login_loads_check(BYTE *b, struct pending_load *run, int n)
{
    char what[48];
    int i;
    for (i = 0; i < n; i++)
        if (login_load_refused(run[i].res)) {
            wsprintfA(what, "load:%s=%d", run[i].name, run[i].res);
            login_account_blocked(b, what);
        }
    for (i = 0; i < n; i++)
        if (run[i].res != 1) {
            base_log(LOG_LOAD_FAILED "%s=%d - logged out, nothing started\r\n", run[i].name, run[i].res);
            login_viewer_sign_out(b);
            base_end_pol(LIST_LOAD_EXIT);
        }
    if (pc_has(b, SV_BAD_PASSWORD_FLAG) && (pc_bad_password_flag(b) & 0xff)) {
        g_bad_password = 1;
        base_log("login: bad password flag set (PlayOnline Viewer message 0x7007)\r\n");
    }
}

static void login_auth_turn(BYTE *b)
{
    if (*pc_auth_state(b) >= AUTH_REDIRECTOR_STATE) redirector_await(g_red.wait_ms);
    pc_pump_once(b);
    Sleep(LOGIN_FRAME_MS);
}
#define LOGIN_CANCEL_MS 1000
#define LINK_CONNECT_LIMIT_MS 30000
static void login_auth_cancel(BYTE *b)
{
    ULONGLONG until;
    if (!pc_has(b, SV_LOGIN_CANCEL)) return;
    pc_login_cancel(b);
    until = GetTickCount64() + LOGIN_CANCEL_MS;
    while (!auth_settled(*pc_auth_state(b)) && GetTickCount64() < until) {
        pc_pump_once(b);
        Sleep(LOGIN_FRAME_MS);
    }
    if (auth_settled(*pc_auth_state(b)))
        base_log("login: cancelled, polcore settled at state %u, reason %d\r\n", *pc_auth_state(b), *pc_auth_reason(b));
    else
        base_log("login: cancelled, polcore still at state %u after %us\r\n", *pc_auth_state(b), LOGIN_CANCEL_MS / 1000);
}
static void login_auth_run(BYTE *b)
{
    unsigned sm;
    int last = -1;
    ULONGLONG beat = 0, chat_since = 0;
    for (;;) {
        sm = *pc_auth_state(b);
        if (sm != (unsigned)last) {
            last = (int)sm;
            base_log(LOG_AUTH_STATE "%u res=%d err=%08x\r\n", sm, *pc_auth_result(b), *pc_auth_error(b));
        }
        if (auth_settled(sm)) break;
        if (sm != AUTH_CHAT_LINK) chat_since = 0;
        else if (!chat_since) chat_since = GetTickCount64();
        else if (GetTickCount64() - chat_since >= LINK_CONNECT_LIMIT_MS) {
            base_log("login: no chat link after %us - cancelling\r\n", LINK_CONNECT_LIMIT_MS / 1000);
            login_auth_cancel(b);
            break;
        }
        if (login_stop_due(&beat)) {
            base_log(LOG_STOP_REQUESTED " during login - exiting, the game wasn't started\r\n");
            login_auth_cancel(b);
            base_end_pol(STOPPED_EXIT);
        }
        if (base_owner_gone()) {
            base_log("login: Provenance ended during login - exiting, the game wasn't started\r\n");
            login_auth_cancel(b);
            base_end_pol(STOPPED_EXIT);
        }
        login_auth_turn(b);
    }
    sm = *pc_auth_state(b);
    if (sm != AUTH_IN) {
        base_log(LOG_AUTH_FAILED " (state=%u res=%d err=%08x " LOG_REASON "%d) - exiting, the game wasn't started\r\n",
           sm, *pc_auth_result(b), *pc_auth_error(b), *pc_auth_reason(b));
        base_end_pol(AUTH_REFUSED_EXIT);
    }
    base_log(LOG_AUTH_OK " (state 30) - session bound\r\n");
}
#define LOGIN_ID_SIZE 16
#define LOGIN_PW_SIZE 40
static void login_push_callbacks(BYTE *b)
{
    void *cb[6];
    if (!pc_has(b, SV_SET_PUSH_CALLBACKS)) return;
    chat_frame_push_callbacks(b, cb);
    pc_set_push_callbacks(b, cb);
    base_log("messages: push callbacks registered (svc 0xd9c)\r\n");
}
static void login_session(BYTE *b, char *id, char *pw)
{
    char what[48];
    static unsigned char zero[0x400];
    struct { int kind; void *dialup[5]; } conn = { 1, { zero, zero, zero, zero, zero } };
    unsigned char encpw[0x12], hostbuf[0x42], encid[8];
    struct pending_load all[5] = {
        { "status",     pc_status_load, pc_status_check, 0, 0 },
        { "friends",    pc_friends_load, pc_friends_check, 0, 0 },
        { "handles",    pc_handles_load, pc_handles_check, 0, 0 },
        { "content_ids", pc_characters_load, pc_characters_check, 0, 0 },
        { "groups",     pc_groups_load, pc_groups_check, 0, 0 }
    };
    unsigned flags;
    int r, rc, jail;
    redirector_start();
    base_timer_begin();
    pc_session_init(b);
    if (!g_lean) login_push_callbacks(b);
    /* the connect helper returns -2071 without the inet flag */
    r = pc_inet_init(b);
    base_log("login: inet init -> %d\r\n", r);
    r = pc_con_open(b, CON_TYPE, &conn);
    base_log("login: POLCON_OPEN(%d) -> %d\r\n", CON_TYPE, r);
    /* POLCON_OPEN rewrites the password buffer from its connection record, so the credentials go in after it */
    pc_encode_password(b, encpw, pw);
    SecureZeroMemory(pw, LOGIN_PW_SIZE);
    pc_set_password(b, encpw, 1);
    SecureZeroMemory(encpw, sizeof encpw);
    pc_encode_host(b, hostbuf, "ci000.pol.com");
    pc_set_polcom_host(b, hostbuf);
    pc_encode_polid(b, encid, id);
    SecureZeroMemory(id, LOGIN_ID_SIZE);
    pc_set_polid(b, encid);
    SecureZeroMemory(encid, sizeof encid);
    seed_account_login(b);
    *pc_auth_error(b) = AUTH_NO_ERROR;
    if (*pc_auth_state(b) == 0)
        *pc_auth_state(b) = AUTH_START;
    login_auth_run(b);
    flags = *pc_login_flags(b);
    jail = pc_jailed_or(b, 0);
    base_log("login: result flags %04x jail %d\r\n", flags, jail);
    if (flags & 1) base_log("login: result flags %04x (bit 0 set, polcore carries on)\r\n", flags);
    if (jail) login_account_blocked(b, "jail");
    login_home_pick(b);
    if (!g_lean) pc_message_notices(b, 1);
    login_loads(b, all, 5);
    g_friends_loaded = all[1].res == 1;
    g_groups_loaded = all[4].res == 1;
    login_loads_check(b, all, 5);
    login_notice_read(b);
    if (login_notice_blocks(g_notice)) {
        wsprintfA(what, "LM-%02u", g_notice <= 252 ? g_notice - 220 : 1);
        login_account_blocked(b, what);
    }
    login_ffxi_gate_read(b);
    rc = login_handle_bootstrap(b);
    if (rc) {
        base_log("login: stopping before the game boots (exit %d) - logging out\r\n", rc);
        login_viewer_sign_out(b);
        base_end_pol((UINT)rc);
    }
    base_timer_end();
    base_log("login: session ready (notices and lists loaded) - game can boot\r\n");
}
/* polcore's encoder writes a 16th character over its own length byte, and the login goes out with a wrong password */
static int login_password_fits(const char *pw) { return lstrlenA(pw) <= 15; }

static void log_in(HMODULE pc)
{
    char id[LOGIN_ID_SIZE] = {0}, pw[LOGIN_PW_SIZE] = {0}, m[24];
    login_prestart_wait();
    g_lean = base_getenv_set(ENV_LEAN);
    cred_read_details(ENV_CRED_POL, "POL", id, sizeof id, pw, sizeof pw);
    if (!login_password_fits(pw)) {
        SecureZeroMemory(pw, sizeof pw);
        base_log("login: PlayOnline password longer than 15 characters - exiting, the game wasn't started\r\n");
        base_end_pol(DETAILS_UNREADABLE_EXIT);
    }
    base_log(LOG_REAL_AUTH ", PlayOnline ID='%s'\r\n", cred_mask_id(id, m));
    login_session((BYTE *)pc, id, pw);
}

static void fake_session(void)
{
    HMODULE pc = viewer_polcore_module();
    if (!pc) { base_log("pol_hook: polcore.dll not loaded at menu time?!\r\n"); base_end_pol(NOT_HOOKED_EXIT); }
    addr_require(IN_POLCORE, viewer_region()->polcore, (BYTE *)pc, (DWORD)(ULONG_PTR)pc);
    /* not a VEH, that'd catch IsBadReadPtr's first-chance probes and recurse through base_log */
    SetUnhandledExceptionFilter(crash_filter);
    polcore_sockets_patch((BYTE *)pc);
    viewer_init((BYTE *)pc);
    log_in(pc);
    if (!g_home_made && viewer_home_set((BYTE *)pc, g_home))
        base_log("viewer_init: user slot %d (pub\\home%02d)\r\n", g_home, g_home);
}

/* gate 7 (FFXiMain.dll 0x04245cb0) decodes patch.ver from the current directory. Real POL boots from the FFXI folder, the hook would inherit POL's and bail silently (silently being the key word) */
static void login_set_cwd_ffxi(void)
{
    HKEY k;
    char path[MAX_PATH] = "", cur[MAX_PATH] = "", sub[64];
    DWORD n = sizeof path - 1, t = 0;
    wsprintfA(sub, "SOFTWARE\\%s\\InstallFolder", viewer_pol_hive());
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, sub, 0, KEY_READ | KEY_WOW64_32KEY, &k) != 0) {
        base_log("pol_hook: InstallFolder key open failed\r\n");
        return;
    }
    if (RegQueryValueExA(k, "0001", 0, &t, (LPBYTE)path, &n) != 0 || t != REG_SZ || !*path) {
        base_log("pol_hook: InstallFolder\\0001 read failed\r\n");
        RegCloseKey(k);
        return;
    }
    RegCloseKey(k);
    GetCurrentDirectoryA(sizeof cur, cur);
    if (SetCurrentDirectoryA(path))
        base_log("pol_hook: cwd '%s' -> '%s'\r\n", cur, path);
    else
        base_log("pol_hook: SetCurrentDirectory('%s') failed\r\n", path);
}
