static FARPROC g_pCreateMutexW, g_pOpenMutexW;

/* each mutex name gets "_X" + 16 bytes of HMAC-SHA256(per-process secret, name) in hex, so nothing without admin can guess it and squat it first */
#define MUTEX_NAME_KEEP 200
#define MUTEX_SUFFIX_LEN 34
static BYTE g_mutex_secret[32];
static int g_mutex_secret_ok;
static INIT_ONCE g_mutex_secret_once = INIT_ONCE_STATIC_INIT;
static BOOL CALLBACK pol_exe_mutex_secret_init(PINIT_ONCE once, PVOID param, PVOID *ctx)
{
    (void)once; (void)param; (void)ctx;
    g_mutex_secret_ok =
        BCryptGenRandom(NULL, g_mutex_secret, sizeof g_mutex_secret, BCRYPT_USE_SYSTEM_PREFERRED_RNG) == 0;
    return TRUE;
}
static void pol_exe_mutex_name(LPCWSTR name, WCHAR *out)
{
    BYTE mac[32];
    int i, n = lstrlenW(name);
    InitOnceExecuteOnce(&g_mutex_secret_once, pol_exe_mutex_secret_init, NULL, NULL);
    if (!g_mutex_secret_ok
        || BCryptHash(BCRYPT_HMAC_SHA256_ALG_HANDLE, g_mutex_secret, sizeof g_mutex_secret,
                      (PUCHAR)name, (ULONG)n * sizeof(WCHAR), mac, sizeof mac) != 0) {
        base_log("pol_hook: no safe mutex name (%s) - ending pol.exe (exit %d)\r\n",
           g_mutex_secret_ok ? "HMAC failed" : "BCryptGenRandom failed", MUTEX_EXIT);
        base_end_pol(MUTEX_EXIT);
    }
    if (n > MUTEX_NAME_KEEP) n = MUTEX_NAME_KEEP;
    CopyMemory(out, name, n * sizeof(WCHAR));
    out[n++] = L'_';
    out[n++] = L'X';
    for (i = 0; i < 16; i++) {
        out[n++] = L"0123456789abcdef"[mac[i] >> 4];
        out[n++] = L"0123456789abcdef"[mac[i] & 15];
    }
    out[n] = 0;
    SecureZeroMemory(mac, sizeof mac);
}
static HANDLE WINAPI pol_exe_my_CreateMutexW(void *sa, BOOL own, LPCWSTR name)
{
    WCHAR buf[MUTEX_NAME_KEEP + MUTEX_SUFFIX_LEN + 1];
    if (!name || !name[0])
        return ((HANDLE(WINAPI *)(void *, BOOL, LPCWSTR))g_pCreateMutexW)(sa, own, name);
    pol_exe_mutex_name(name, buf);
    return ((HANDLE(WINAPI *)(void *, BOOL, LPCWSTR))g_pCreateMutexW)(sa, own, buf);
}
static HANDLE WINAPI pol_exe_my_OpenMutexW(DWORD acc, BOOL inh, LPCWSTR name)
{
    WCHAR buf[MUTEX_NAME_KEEP + MUTEX_SUFFIX_LEN + 1];
    if (!name || !name[0])
        return ((HANDLE(WINAPI *)(DWORD, BOOL, LPCWSTR))g_pOpenMutexW)(acc, inh, name);
    pol_exe_mutex_name(name, buf);
    return ((HANDLE(WINAPI *)(DWORD, BOOL, LPCWSTR))g_pOpenMutexW)(acc, inh, buf);
}

static FARPROC pol_exe_user32_proc(const char *name)
{
    HMODULE u = GetModuleHandleW(L"user32.dll");
    if (!u) u = LoadLibraryW(L"user32.dll");
    return u ? GetProcAddress(u, name) : NULL;
}
typedef HWND (WINAPI *cdip_t)(HINSTANCE, LPCDLGTEMPLATEW, HWND, DLGPROC, LPARAM);
static DWORD g_splash_tmpl[64];
static HWND pol_exe_hidden_splash(HINSTANCE hInst, LPCWSTR tmpl, HWND parent, DLGPROC proc, LPARAM init)
{
    cdip_t cdip = (cdip_t)pol_exe_user32_proc("CreateDialogIndirectParamW");
    HRSRC rs = FindResourceW(hInst, tmpl, (LPCWSTR)RT_DIALOG);
    HGLOBAL hg = rs ? LoadResource(hInst, rs) : NULL;
    const BYTE *src = hg ? (const BYTE *)LockResource(hg) : NULL;
    DWORD n = rs ? SizeofResource(hInst, rs) : 0, *style;
    BYTE *t = (BYTE *)g_splash_tmpl;
    if (!cdip || !src || n < 18 || n > sizeof g_splash_tmpl) return NULL;
    CopyMemory(t, src, n);
    /* DLGTEMPLATE: style @0. DLGTEMPLATEEX (dlgVer 1, sig 0xFFFF): style @12 */
    style = (*(WORD *)t == 1 && *(WORD *)(t + 2) == 0xFFFF) ? (DWORD *)(t + 12) : (DWORD *)t;
    *style &= ~(DWORD)(WS_VISIBLE | DS_SETFOREGROUND);
    HWND h = cdip(hInst, (LPCDLGTEMPLATEW)t, parent, proc, init);
    if (h)
        SetWindowPos(h, NULL, -32000, -32000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOREDRAW);
    return h;
}

static HWND (WINAPI *g_realCreateDialogParamW)(HINSTANCE, LPCWSTR, HWND, DLGPROC, LPARAM);
static HWND WINAPI pol_exe_my_CreateDialogParamW(HINSTANCE hInst, LPCWSTR tmpl, HWND parent, DLGPROC proc, LPARAM init)
{
    BYTE *exe = (BYTE *)GetModuleHandleW(NULL);
    if (tmpl == (LPCWSTR)(ULONG_PTR)0x67 && pc_addr_found(AT_SPLASH_PROC)
        && (BYTE *)proc == pc_addr_of(exe, AT_SPLASH_PROC)) {
        HWND h = pol_exe_hidden_splash(hInst, tmpl, parent, proc, init);
        base_log("pol_hook: startup splash created hidden hwnd=%08x%s\r\n",
           (unsigned)(ULONG_PTR)h, h ? "" : " (NULL fallback)");
        return h;   /* NULL is pol.exe's own no-splash path, never the real call (it'd flash) */
    }
    if (!g_realCreateDialogParamW)
        g_realCreateDialogParamW = (HWND (WINAPI *)(HINSTANCE, LPCWSTR, HWND, DLGPROC, LPARAM))
            pol_exe_user32_proc("CreateDialogParamW");
    return g_realCreateDialogParamW ? g_realCreateDialogParamW(hInst, tmpl, parent, proc, init) : NULL;
}

static int pol_exe_slot_unfilled(BYTE *exe, DWORD opbase, DWORD slot)
{
    addr_module m;
    DWORD stub = *(DWORD *)(exe + slot) - opbase;
    return addr_module_open(&m, exe, opbase)
        && addr_sig_fits(&m, stub, "68 ?? ?? ?? ?? ff 35 ?? ?? ?? ?? 68 ?? ?? ?? ??")
        && *(DWORD *)(exe + stub + 12) - opbase == slot;
}

/* the real target comes from GetProcAddress, never *slot (the stub would overwrite the hook) */
static int pol_exe_hook_slot(HMODULE exe, int id, void *hook, const char *what)
{
    void **slot = (void **)pc_addr_of((BYTE *)exe, id);
    DWORD o, rva = g_addr[id].at;
    if (!pc_addr_found(id)) {
        base_log("pol_hook: %s slot not found - skipped\r\n", what);
        return 0;
    }
    if (!pol_exe_slot_unfilled((BYTE *)exe, (DWORD)(ULONG_PTR)exe, rva)) {
        base_log("pol_hook: %s slot +%05x = %08x, not MSLU's own stub - skipped\r\n",
           what, (unsigned)rva, (unsigned)(ULONG_PTR)*slot);
        return 0;
    }
    if (!VirtualProtect(slot, sizeof(void *), PAGE_READWRITE, &o)) {
        base_log("pol_hook: %s slot protect failed\r\n", what);
        return 0;
    }
    *slot = hook;
    VirtualProtect(slot, sizeof(void *), o, &o);
    base_log("pol_hook: %s slot +%05x hooked\r\n", what, (unsigned)rva);
    return 1;
}

static int pol_exe_skip_dx_check(BYTE *exe)
{
    BYTE *p;
    DWORD old, now;
    if (!pc_addr_found(AT_DX_CHECK)) {
        base_log("pol_hook: DirectX check not found - left alone\r\n");
        return 0;
    }
    p = pc_addr_of(exe, AT_DX_CHECK);
    if (!VirtualProtect(p, 4, PAGE_EXECUTE_READWRITE, &old)) {
        base_log("pol_hook: DirectX check protect failed - left alone\r\n");
        return 0;
    }
    now = 0xb0 | 0x01 << 8 | 0xc3 << 16 | (DWORD)p[3] << 24;
    *(volatile DWORD *)p = now;
    FlushInstructionCache(GetCurrentProcess(), p, 4);
    VirtualProtect(p, 4, old, &old);
    base_log("pol_hook: DirectX check skipped\r\n");
    return 1;
}

static int pol_exe_skip_mouse_hook(BYTE *exe, DWORD opbase, const void *make_hook)
{
    static const BYTE skip[] = { 0xb0, 0x01, 0x90, 0x90, 0x90, 0x90 };
    addr_module m;
    BYTE *p;
    DWORD old, slot;
    if (!pc_addr_found(AT_MOUSE_HOOK)) {
        base_log("pol_hook: mouse hook not found - left alone\r\n");
        return 0;
    }
    p = pc_addr_of(exe, AT_MOUSE_HOOK);
    slot = *(DWORD *)(p + 2) - opbase;
    if (!make_hook || !addr_module_open(&m, exe, opbase) || slot >= m.size || m.size - slot < 4 ||
        *(const void **)(exe + slot) != make_hook) {
        base_log("pol_hook: mouse hook isn't polhook's - left alone\r\n");
        return 0;
    }
    if (!VirtualProtect(p, sizeof skip, PAGE_EXECUTE_READWRITE, &old)) {
        base_log("pol_hook: mouse hook protect failed - left alone\r\n");
        return 0;
    }
    CopyMemory(p, skip, sizeof skip);
    FlushInstructionCache(GetCurrentProcess(), p, sizeof skip);
    VirtualProtect(p, sizeof skip, old, &old);
    base_log("pol_hook: mouse hook skipped\r\n");
    return 1;
}

static void crash_where(unsigned addr, char *out)
{
    MEMORY_BASIC_INFORMATION mbi;
    char mod[MAX_PATH] = "", *name = mod, *slash;
    mbi.AllocationBase = 0;
    if (VirtualQuery((void *)(ULONG_PTR)addr, &mbi, sizeof mbi) && mbi.Type == MEM_IMAGE && mbi.AllocationBase &&
        GetModuleFileNameA((HMODULE)mbi.AllocationBase, mod, sizeof mod)) {
        if ((slash = strrchr(mod, '\\')) != NULL) name = slash + 1;
        wsprintfA(out, "%.40s+%05x", name, addr - (unsigned)(ULONG_PTR)mbi.AllocationBase);
    } else {
        lstrcpyA(out, "?");
    }
}

static void crash_context(EXCEPTION_POINTERS *ep)
{
    CONTEXT *c = ep->ContextRecord;
    EXCEPTION_RECORD *r = ep->ExceptionRecord;
    DWORD *sp;
    char w[64];
    int i, shown = 0;
    if (!c) return;
    base_log(LOG_CRASH "regs eax=%08x ebx=%08x ecx=%08x edx=%08x esi=%08x edi=%08x ebp=%08x esp=%08x\r\n",
             c->Eax, c->Ebx, c->Ecx, c->Edx, c->Esi, c->Edi, c->Ebp, c->Esp);
    if ((r->ExceptionCode == EXCEPTION_ACCESS_VIOLATION || r->ExceptionCode == EXCEPTION_IN_PAGE_ERROR) &&
        r->NumberParameters >= 2) {
        crash_where((unsigned)r->ExceptionInformation[1], w);
        base_log(LOG_CRASH "fault %s %08x (%s)\r\n",
                 r->ExceptionInformation[0] == 8 ? "executing" : r->ExceptionInformation[0] ? "writing" : "reading",
                 (unsigned)r->ExceptionInformation[1], w);
    }
    sp = (DWORD *)(ULONG_PTR)c->Esp;
    for (i = 0; i < 64 && shown < 12; i++) {
        if (IsBadReadPtr(sp + i, 4)) break;
        crash_where(sp[i], w);
        if (w[0] == '?') continue;
        base_log(LOG_CRASH "stack[%02x] %08x = %s\r\n", i * 4, sp[i], w);
        shown++;
    }
}

static LONG WINAPI crash_filter(EXCEPTION_POINTERS *ep)
{
    unsigned eip = (unsigned)(ULONG_PTR)ep->ExceptionRecord->ExceptionAddress;
    unsigned code = ep->ExceptionRecord->ExceptionCode;
    MEMORY_BASIC_INFORMATION mbi;
    char mod[MAX_PATH] = "?", *name = mod, *slash;
    unsigned base = 0;
    if (code != 0x406d1388 && code != 0x80000004) {
        mbi.AllocationBase = 0;
        /* a null base would hand GetModuleFileNameA the exe's own name for a jump into nowhere */
        if (VirtualQuery((void *)(ULONG_PTR)eip, &mbi, sizeof mbi) && mbi.AllocationBase) {
            base = (unsigned)(ULONG_PTR)mbi.AllocationBase;
            GetModuleFileNameA((HMODULE)mbi.AllocationBase, mod, sizeof mod);
        }
        if ((slash = strrchr(mod, '\\')) != NULL) name = slash + 1;
        base_log(LOG_CRASH "%08x at %08x = %s+%05x\r\n", code, eip, name, eip - base);
        crash_context(ep);
    }
    return EXCEPTION_CONTINUE_SEARCH;
}
