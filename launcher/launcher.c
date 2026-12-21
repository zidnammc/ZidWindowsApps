/*
 * ZidWindowsApps launcher (pengganti "apphost" .NET untuk build lintas-platform).
 * Mencari hostfxr.dll dari .NET Runtime yang terpasang lalu menjalankan ZidWindowsApps.dll di proses yang sama.
 * Subsystem GUI: tidak ada jendela konsol; bila runtime tidak ada, hostfxr menampilkan dialog unduhan resmi .NET.
 */
#include <windows.h>
#include <shellapi.h>
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>

typedef int (__cdecl *hostfxr_main_startupinfo_fn)(const int argc, const wchar_t *argv[],
        const wchar_t *host_path, const wchar_t *dotnet_root, const wchar_t *app_path);

static int is_dir(const wchar_t *p) { DWORD a = GetFileAttributesW(p); return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_DIRECTORY); }
static int is_file(const wchar_t *p) { DWORD a = GetFileAttributesW(p); return a != INVALID_FILE_ATTRIBUTES && !(a & FILE_ATTRIBUTE_DIRECTORY); }

/* Proses elevated (task terjadwal /RL HIGHEST atau "runas") tetap mewarisi environment pengguna (HKCU\\Environment),
 * yang bisa diubah program non-admin. Di proses seperti itu, runtime hanya boleh diambil dari lokasi milik admin. */
static int is_elevated(void)
{
    HANDLE tok;
    TOKEN_ELEVATION el = { 0 };
    DWORD len = 0;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &tok)) return 1;
    BOOL ok = GetTokenInformation(tok, TokenElevation, &el, sizeof(el), &len);
    CloseHandle(tok);
    return !ok || el.TokenIsElevated;
}

/* Variabel yang membuat hostfxr/CoreCLR memuat kode dari path pilihan pengguna. */
static void scrub_code_loading_env(void)
{
    static const wchar_t *names[] = {
        L"DOTNET_ROOT", L"DOTNET_ROOT_X64", L"DOTNET_STARTUP_HOOKS", L"DOTNET_ADDITIONAL_DEPS", L"DOTNET_SHARED_STORE",
        L"CORECLR_ENABLE_PROFILING", L"CORECLR_PROFILER", L"CORECLR_PROFILER_PATH", L"CORECLR_PROFILER_PATH_64",
    };
    for (size_t i = 0; i < sizeof(names) / sizeof(names[0]); i++) SetEnvironmentVariableW(names[i], NULL);
}

static int read_hklm_string(const wchar_t *subkey, const wchar_t *value, wchar_t *out, DWORD cap)
{
    HKEY key;
    int ok = 0;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, subkey, 0, KEY_READ | KEY_WOW64_64KEY, &key) != ERROR_SUCCESS) return 0;
    DWORD size = (cap - 1) * sizeof(wchar_t), type = 0;
    if (RegQueryValueExW(key, value, NULL, &type, (LPBYTE)out, &size) == ERROR_SUCCESS && type == REG_SZ) {
        out[size / sizeof(wchar_t)] = 0;
        ok = out[0] != 0;
    }
    RegCloseKey(key);
    return ok;
}

static int use_root(const wchar_t *root, wchar_t *out, size_t cap)
{
    wchar_t full[MAX_PATH], fxr[MAX_PATH];
    /* Path absolut: LoadLibraryExW dengan LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR menolak path relatif. */
    DWORD n = GetFullPathNameW(root, MAX_PATH, full, NULL);
    if (n == 0 || n >= MAX_PATH) return 0;
    if (swprintf(fxr, MAX_PATH, L"%ls\\host\\fxr", full) < 0 || !is_dir(fxr)) return 0;
    wcsncpy(out, full, cap - 1);
    out[cap - 1] = 0;
    return 1;
}

static int find_dotnet_root(wchar_t *out, size_t cap, int elevated)
{
    wchar_t tmp[MAX_PATH];
    if (!elevated) {
        DWORD n = GetEnvironmentVariableW(L"DOTNET_ROOT", tmp, MAX_PATH);
        if (n > 0 && n < MAX_PATH && use_root(tmp, out, cap)) return 1;
    }
    if (read_hklm_string(L"SOFTWARE\\dotnet\\Setup\\InstalledVersions\\x64", L"InstallLocation", tmp, MAX_PATH)
            && use_root(tmp, out, cap)) return 1;
    /* Program Files dari HKLM, bukan dari %ProgramW6432%/%ProgramFiles% yang bisa ditimpa environment pengguna. */
    if (read_hklm_string(L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion", L"ProgramFilesDir", tmp, MAX_PATH - 8)) {
        wcscat(tmp, L"\\dotnet");
        if (use_root(tmp, out, cap)) return 1;
    }
    return 0;
}

/* Pilih folder versi hostfxr tertinggi yang berisi hostfxr.dll. */
static int find_hostfxr(const wchar_t *root, wchar_t *out, size_t cap)
{
    wchar_t pattern[MAX_PATH], best[MAX_PATH] = L"";
    int bmaj = -1, bmin = -1, bpat = -1;
    swprintf(pattern, MAX_PATH, L"%ls\\host\\fxr\\*", root);
    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileW(pattern, &fd);
    if (h == INVALID_HANDLE_VALUE) return 0;
    do {
        if (!(fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) || fd.cFileName[0] == L'.') continue;
        int maj = 0, min = 0, pat = 0;
        if (swscanf(fd.cFileName, L"%d.%d.%d", &maj, &min, &pat) < 1) continue;
        wchar_t cand[MAX_PATH];
        swprintf(cand, MAX_PATH, L"%ls\\host\\fxr\\%ls\\hostfxr.dll", root, fd.cFileName);
        if (!is_file(cand)) continue;
        if (maj > bmaj || (maj == bmaj && (min > bmin || (min == bmin && pat > bpat)))) {
            bmaj = maj; bmin = min; bpat = pat;
            wcsncpy(best, cand, MAX_PATH - 1);
        }
    } while (FindNextFileW(h, &fd));
    FindClose(h);
    if (bmaj < 0) return 0;
    wcsncpy(out, best, cap);
    return 1;
}

static void fail(const wchar_t *msg)
{
    int r = MessageBoxW(NULL, msg, L"ZidWindowsApps", MB_YESNO | MB_ICONERROR);
    if (r == IDYES) ShellExecuteW(NULL, L"open", L"https://dotnet.microsoft.com/download/dotnet", NULL, NULL, SW_SHOWNORMAL);
}

int WINAPI wWinMain(HINSTANCE inst, HINSTANCE prev, PWSTR cmd, int show)
{
    (void)inst; (void)prev; (void)cmd; (void)show;
    wchar_t exe[MAX_PATH], dir[MAX_PATH], app[MAX_PATH], root[MAX_PATH], fxr[MAX_PATH];
    GetModuleFileNameW(NULL, exe, MAX_PATH);
    wcsncpy(dir, exe, MAX_PATH);
    wchar_t *slash = wcsrchr(dir, L'\\');
    if (slash) *slash = 0;
    swprintf(app, MAX_PATH, L"%ls\\ZidWindowsApps.dll", dir);

    if (!is_file(app)) { MessageBoxW(NULL, L"ZidWindowsApps.dll tidak ditemukan di folder aplikasi. Instal ulang aplikasi.", L"ZidWindowsApps", MB_OK | MB_ICONERROR); return 2; }

    int elevated = is_elevated();
    if (elevated) scrub_code_loading_env();

    if (!find_dotnet_root(root, MAX_PATH, elevated) || !find_hostfxr(root, fxr, MAX_PATH)) {
        fail(L"ZidWindowsApps membutuhkan .NET Desktop Runtime 8 (atau lebih baru), x64.\n\nBuka halaman unduhan sekarang?");
        return 3;
    }

    HMODULE lib = LoadLibraryExW(fxr, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!lib) { fail(L"hostfxr.dll tidak dapat dimuat. Instal ulang .NET Desktop Runtime.\n\nBuka halaman unduhan sekarang?"); return 4; }
    hostfxr_main_startupinfo_fn fn = (hostfxr_main_startupinfo_fn)GetProcAddress(lib, "hostfxr_main_startupinfo");
    if (!fn) { fail(L".NET Runtime terlalu lama/rusak (hostfxr_main_startupinfo tidak ada).\n\nBuka halaman unduhan sekarang?"); return 5; }

    int argc = 0;
    LPWSTR *argvw = CommandLineToArgvW(GetCommandLineW(), &argc);
    const wchar_t **argv = (const wchar_t **)calloc((size_t)argc + 1, sizeof(wchar_t *));
    if (!argv || !argvw) return 6;
    argv[0] = exe;
    for (int i = 1; i < argc; i++) argv[i] = argvw[i];

    return fn(argc, argv, exe, root, app);
}
