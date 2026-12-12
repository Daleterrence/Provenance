static struct {
    int on;
    char name[LB_NAME], world[LB_NAME];
} g_dr;

static int dr_wanted(void) { return g_dr.on; }

static int dr_ready(void)
{
    char v[8];
    memset(&g_dr, 0, sizeof g_dr);
    if (GetEnvironmentVariableA(ENV_RESTART, v, sizeof v) != 1 || v[0] != '1') return 0;
    if (!pc_addr_found(AT_POLL_CALLBACK)) {
        base_log("drop: no POLL callback pointer the hook knows, a lost connection won't be restarted\r\n");
        return 0;
    }
    g_dr.on = 1;
    base_log("drop: a lost connection ends the game for a restart\r\n");
    return 1;
}

static int dr_error(const BYTE *box, char out[16])
{
    static const int codes[] = { 3115, 3331, 2001, 3001, 4001, 4002, 4003, 3109 };
    static const int pol[] = { 2059, 24, 35, 128, 207, 250, 251, 252, 512, 515, 1024, 1025, 1055, 2063, 4534 };
    int code = fx_error_code(box, "FFXI-"), i;
    for (i = 0; i < (int)(sizeof codes / sizeof codes[0]); i++)
        if (code == codes[i]) return wsprintfA(out, "FFXI-%d", code);
    /* a whole connection going shows PlayOnline's error, and the game's own never comes */
    code = fx_error_code(box, "POL-");
    for (i = 0; i < (int)(sizeof pol / sizeof pol[0]); i++)
        if (code == pol[i]) return wsprintfA(out, "POL-%04d", code);
    return 0;
}

static void dr_copy_unpadded(char *out, const char *from)
{
    int i, n = 0;
    for (i = 0; i < LB_NAME && from[i]; i++)
        if (from[i] != ' ') out[n++] = from[i];
    out[n < LB_NAME ? n : 0] = 0;
}

/* a pick by hand has the same confirm box as mine. With no list behind it, it's some yes/no in the world */
static void dr_remember(const char *front)
{
    const BYTE *list, *e;
    int index;
    if (memcmp(front, "menu    ptc6yesn", 16) || !pc_addr_found(AT_FX_CHAR_INDEX) || !pc_addr_found(AT_FX_CHAR_LIST_MENU)) return;
    list = lb_menu(AT_FX_CHAR_LIST_MENU);
    index = *(const int *)pc_addr_of(g_fx.base, AT_FX_CHAR_INDEX);
    if (!list || index < 0 || index >= LB_ENTRIES) return;
    e = list + 0x34 + LB_STRIDE * index;
    g_dr.name[0] = g_dr.world[0] = 0;
    if (*(const int *)(e + 0x34) != 1) return;
    dr_copy_unpadded(g_dr.name, (const char *)e + 0x10);
    if (!lb_name_ok(g_dr.name)) g_dr.name[0] = 0;
    else dr_copy_unpadded(g_dr.world, (const char *)e + 0x20);
}

static int dr_note(const char *error)
{
    char path[MAX_PATH + 64], text[96];
    DWORD wrote = 0, n;
    HANDLE f;
    base_ipc_file(path, IPC_RESTART);
    if (GetFileAttributesA(path) == INVALID_FILE_ATTRIBUTES) return 0;
    base_ipc_file(path, IPC_DROPPED);
    f = CreateFileA(path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (f == INVALID_HANDLE_VALUE) return 0;
    n = (DWORD)wsprintfA(text, "error=%s\nname=%s\nworld=%s\n", error, g_dr.name, g_dr.world);
    WriteFile(f, text, n, &wrote, NULL);
    CloseHandle(f);
    return wrote == n;
}

static void dr_step(void)
{
    char front[17], error[16];
    BYTE *box;
    if (!g_fx.resolved) {
        if (!lb_wanted() && !g_fx.worker_dead && lb_alone() && g_lb.tried < FX_TRIES) lb_look(GetTickCount64());
        return;
    }
    if (!fx_menu_name(front)) return;
    dr_remember(front);
    if (memcmp(front, "menu    ok      ", 16) || !pc_addr_found(AT_FX_OK_MENU) || !(box = lb_menu(AT_FX_OK_MENU))) return;
    if (!dr_error(box, error)) return;
    if (!dr_note(error)) {
        g_dr.on = 0;
        base_log("drop: %s, but nothing's set to bring this game back, so it's left on its box\r\n", error);
        return;
    }
    base_log("drop: %s, ending the game for a restart\r\n", error);
    /* killed where it stands, other hooks and all. Past this box the game's no use, and a clean exit can hang on one of them */
    ingame_stop();
    base_end_pol(DROPPED_EXIT);
}

static void dr_tick(void)
{
    if (!g_dr.on) return;
    __try {
        dr_step();
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        g_dr.on = 0;
        base_log("drop: fault %08x, a lost connection won't be restarted in this game\r\n", GetExceptionCode());
    }
}
