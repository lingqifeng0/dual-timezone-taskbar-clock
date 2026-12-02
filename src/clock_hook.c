/*
 * Dual-zone taskbar clock: dynamic, version-independent IAT hook for SystemTray.dll.
 * This DLL is loaded into Explorer by the companion controller. It does not
 * modify files on disk or rely on hardcoded SystemTray.dll hashes/RVAs.
 * Instead, it dynamically parses SystemTray.dll's PE import table and scans
 * executable sections for verified indirect IAT calls (FF 15) to
 * GetTimeFormatEx, GetDateFormatEx, and ScheduleNextUpdate's GetLocalTime.
 */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <string.h>
#include <wchar.h>
#include <strsafe.h>

#ifdef _MSC_VER
#include <intrin.h>
#pragma intrinsic(_ReturnAddress)
#define CALLER_ADDRESS() _ReturnAddress()
#else
#define CALLER_ADDRESS() __builtin_return_address(0)
#endif

#define STATUS_OK 0
#define STATUS_BAD_ARGUMENT 1
#define STATUS_UNSUPPORTED_MODULE 2
#define STATUS_ALREADY_ACTIVE 3
#define STATUS_IMPORT_MISSING 4
#define STATUS_CONFLICT 5
#define STATUS_PROTECT_FAILED 6
#define STATUS_MONITOR_FAILED 7
#define STATUS_INVALID_TIMEZONE 8

#define MAX_CALL_SITES 64

typedef struct ClockOptions {
    DWORD size;
    DWORD controller_pid;
    DWORD top_is_china;
    DWORD reserved;
    WCHAR local_label[32];
    WCHAR china_label[32];
    WCHAR time_format[64];
    WCHAR date_format[64];
    WCHAR top_template[96];
    WCHAR bottom_template[96];
    WCHAR local_zone_id[128];
    WCHAR target_zone_id[128];
#ifdef CLOCK_TEST
    uintptr_t test_module;
    uintptr_t test_time_return;
    uintptr_t test_date_return;
    uintptr_t test_local_return;
#endif
} ClockOptions;

typedef int (WINAPI *FormatTimeFn)(LPCWSTR, DWORD, const SYSTEMTIME *, LPCWSTR, LPWSTR, int);
typedef int (WINAPI *FormatDateFn)(LPCWSTR, DWORD, const SYSTEMTIME *, LPCWSTR, LPWSTR, int, LPCWSTR);
typedef VOID (WINAPI *LocalTimeFn)(LPSYSTEMTIME);

typedef struct DiscoveryResult {
    PVOID volatile *time_slot;
    PVOID volatile *date_slot;
    PVOID volatile *local_slot;
    PVOID volatile *sys_time_slot;
    uintptr_t time_returns[MAX_CALL_SITES];
    size_t time_return_count;
    uintptr_t date_returns[MAX_CALL_SITES];
    size_t date_return_count;
    uintptr_t schedule_returns[MAX_CALL_SITES];
    size_t schedule_return_count;
} DiscoveryResult;

static FormatTimeFn g_original_time;
static FormatDateFn g_original_date;
static LocalTimeFn g_original_local;
static PVOID volatile *g_time_slot;
static PVOID volatile *g_date_slot;
static PVOID volatile *g_local_slot;
static HMODULE g_tray;
static uintptr_t g_time_returns[MAX_CALL_SITES];
static size_t g_time_return_count;
static uintptr_t g_date_returns[MAX_CALL_SITES];
static size_t g_date_return_count;
static uintptr_t g_schedule_returns[MAX_CALL_SITES];
static size_t g_schedule_return_count;
static ClockOptions g_options;
static DYNAMIC_TIME_ZONE_INFORMATION g_target_zone;
static DYNAMIC_TIME_ZONE_INFORMATION g_local_zone;
static BOOL g_use_system_zone;
static BOOL g_target_uses_system_zone;
static volatile LONG g_active;
static volatile LONG g_inflight;
static unsigned long long g_generation;
static HANDLE g_stop_event;
static SRWLOCK g_lock = SRWLOCK_INIT;

#ifdef CLOCK_DIAGNOSTICS
static volatile LONG diag_time_all, diag_time_match, diag_date_all, diag_date_match;
static volatile LONG diag_last_time_rva, diag_last_date_rva;
#endif

static int copy_result(const WCHAR *text, LPWSTR output, int capacity) {
    size_t length = wcslen(text) + 1;
    if (capacity == 0) return (int)length;
    if (!output || capacity < 0 || (size_t)capacity < length) {
        SetLastError(ERROR_INSUFFICIENT_BUFFER);
        return 0;
    }
    memcpy(output, text, length * sizeof(WCHAR));
    return (int)length;
}

static BOOL match_return_list(void *return_address, const uintptr_t *list, size_t count) {
    uintptr_t address = (uintptr_t)return_address;
    for (size_t i = 0; i < count; ++i) {
        if (address == list[i]) return TRUE;
    }
    return FALSE;
}

static BOOL is_clock_call(void *return_address, BOOL is_time) {
    if (is_time) return match_return_list(return_address, g_time_returns, g_time_return_count);
    return match_return_list(return_address, g_date_returns, g_date_return_count);
}

static BOOL find_timezone(const WCHAR *id, DYNAMIC_TIME_ZONE_INFORMATION *result) {
    DYNAMIC_TIME_ZONE_INFORMATION info;
    for (DWORD i = 0; EnumDynamicTimeZoneInformation(i, &info) == ERROR_SUCCESS; ++i) {
        if (_wcsicmp(info.TimeZoneKeyName, id) == 0) { *result = info; return TRUE; }
    }
    return FALSE;
}

static BOOL render_line(BOOL upper, WCHAR *line, size_t capacity) {
    BOOL use_china = upper ? g_options.top_is_china != 0 : g_options.top_is_china == 0;
    const WCHAR *label = use_china ? g_options.china_label : g_options.local_label;
    const WCHAR *format = upper ? g_options.top_template : g_options.bottom_template;
    SYSTEMTIME utc, value;
    DYNAMIC_TIME_ZONE_INFORMATION system_zone;
    const DYNAMIC_TIME_ZONE_INFORMATION *zone = use_china ? &g_target_zone : &g_local_zone;
    if ((use_china && g_target_uses_system_zone) || (!use_china && g_use_system_zone)) {
        if (GetDynamicTimeZoneInformation(&system_zone) == TIME_ZONE_ID_INVALID) return FALSE;
        zone = &system_zone;
    }
    GetSystemTime(&utc);
    if (!SystemTimeToTzSpecificLocalTimeEx(zone, &utc, &value)) return FALSE;
    WCHAR clock[128], date[128], weekday[128], offset[32], second[8];
    if (!g_original_time(NULL, 0, &value, g_options.time_format, clock, 128) ||
        !g_original_date(NULL, 0, &value, g_options.date_format, date, 128, NULL) ||
        !g_original_date(NULL, 0, &value, L"dddd", weekday, 128, NULL)) return FALSE;
    FILETIME utc_file, local_file;
    if (!SystemTimeToFileTime(&utc, &utc_file) || !SystemTimeToFileTime(&value, &local_file)) return FALSE;
    ULARGE_INTEGER utc_ticks, local_ticks;
    utc_ticks.LowPart = utc_file.dwLowDateTime; utc_ticks.HighPart = utc_file.dwHighDateTime;
    local_ticks.LowPart = local_file.dwLowDateTime; local_ticks.HighPart = local_file.dwHighDateTime;
    LONGLONG delta = (LONGLONG)local_ticks.QuadPart - (LONGLONG)utc_ticks.QuadPart;
    int minutes = (int)(delta / 600000000LL), abs_minutes = minutes < 0 ? -minutes : minutes;
    if (FAILED(StringCchPrintfW(offset, 32, L"UTC%c%02d:%02d", minutes < 0 ? L'-' : L'+', abs_minutes / 60, abs_minutes % 60))) return FALSE;
    size_t used = 0;
    BOOL previous_was_time = FALSE;
    while (*format) {
        const WCHAR *replacement = NULL;
        size_t advance = 1;
        BOOL this_is_time = FALSE;
        if (!wcsncmp(format, L"%label%", 7)) { replacement = label; advance = 7; }
        else if (!wcsncmp(format, L"%time%", 6)) { replacement = clock; advance = 6; this_is_time = TRUE; }
        else if (!wcsncmp(format, L"%date%", 6)) { replacement = date; advance = 6; }
        else if (!wcsncmp(format, L"%weekday%", 9)) { replacement = weekday; advance = 9; }
        else if (!wcsncmp(format, L"%offset%", 8)) { replacement = offset; advance = 8; }
        else if (!wcsncmp(format, L"%second%", 8)) {
            if (FAILED(StringCchPrintfW(second, 8, L"%s%02u", previous_was_time ? L":" : L"",
                (unsigned)value.wSecond))) return FALSE;
            replacement = second; advance = 8;
        }
        else if (!wcsncmp(format, L"%%", 2)) { replacement = L"%"; advance = 2; }
        if (replacement) {
            size_t count = wcslen(replacement);
            if (used + count >= capacity) return FALSE;
            memcpy(line + used, replacement, count * sizeof(WCHAR));
            used += count;
        } else {
            if (used + 1 >= capacity) return FALSE;
            line[used++] = *format;
        }
        previous_was_time = this_is_time;
        format += advance;
    }
    line[used] = 0;
    return TRUE;
}

/* The original scheduler computes (60 - wSecond) * 10,000,000 when Windows'
 * own seconds option is off. Restrict the adjusted wSecond = 59 strictly to
 * verified ScheduleNextUpdate call sites, giving a 1-second refresh interval
 * without changing Windows' registry settings. All other callers get exact time. */
static VOID WINAPI hooked_local(LPSYSTEMTIME time) {
    void *caller = CALLER_ADDRESS();
    InterlockedIncrement(&g_inflight);
    g_original_local(time);
    if (time && InterlockedCompareExchange(&g_active, 0, 0) && g_options.reserved == 1) {
        if (match_return_list(caller, g_schedule_returns, g_schedule_return_count))
            time->wSecond = 59;
    }
    InterlockedDecrement(&g_inflight);
}

static int WINAPI hooked_time(LPCWSTR locale, DWORD flags, const SYSTEMTIME *time,
                              LPCWSTR format, LPWSTR result, int length) {
    void *caller = CALLER_ADDRESS();
    InterlockedIncrement(&g_inflight);
#ifdef CLOCK_DIAGNOSTICS
    InterlockedIncrement(&diag_time_all);
    InterlockedExchange(&diag_last_time_rva, (LONG)((uintptr_t)caller - (uintptr_t)g_tray));
    if (is_clock_call(caller, TRUE)) InterlockedIncrement(&diag_time_match);
#endif
    if (!InterlockedCompareExchange(&g_active, 0, 0) || !is_clock_call(caller, TRUE)) {
        InterlockedDecrement(&g_inflight);
        return g_original_time(locale, flags, time, format, result, length);
    }
    WCHAR line[512];
    if (!render_line(TRUE, line, 512)) {
        InterlockedDecrement(&g_inflight);
        return g_original_time(locale, flags, time, format, result, length);
    }
    int ret = copy_result(line, result, length);
    InterlockedDecrement(&g_inflight);
    return ret;
}

static int WINAPI hooked_date(LPCWSTR locale, DWORD flags, const SYSTEMTIME *date,
                              LPCWSTR format, LPWSTR result, int length, LPCWSTR calendar) {
    void *caller = CALLER_ADDRESS();
    InterlockedIncrement(&g_inflight);
#ifdef CLOCK_DIAGNOSTICS
    InterlockedIncrement(&diag_date_all);
    InterlockedExchange(&diag_last_date_rva, (LONG)((uintptr_t)caller - (uintptr_t)g_tray));
    if (is_clock_call(caller, FALSE) && !(flags & DATE_LONGDATE)) InterlockedIncrement(&diag_date_match);
#endif
    if (!InterlockedCompareExchange(&g_active, 0, 0) || !is_clock_call(caller, FALSE) || (flags & DATE_LONGDATE)) {
        InterlockedDecrement(&g_inflight);
        return g_original_date(locale, flags, date, format, result, length, calendar);
    }
    WCHAR line[512];
    if (!render_line(FALSE, line, 512)) {
        InterlockedDecrement(&g_inflight);
        return g_original_date(locale, flags, date, format, result, length, calendar);
    }
    int ret = copy_result(line, result, length);
    InterlockedDecrement(&g_inflight);
    return ret;
}

static BOOL get_nt_headers(HMODULE module, IMAGE_NT_HEADERS64 **out_nt, DWORD *out_image_size) {
    if (!module) return FALSE;
    BYTE *base = (BYTE *)module;
    IMAGE_DOS_HEADER *dos = (IMAGE_DOS_HEADER *)base;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return FALSE;
    if (dos->e_lfanew < (LONG)sizeof(IMAGE_DOS_HEADER) || dos->e_lfanew > 0x10000) return FALSE;
    IMAGE_NT_HEADERS64 *nt = (IMAGE_NT_HEADERS64 *)(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) return FALSE;
    DWORD image_size = nt->OptionalHeader.SizeOfImage;
    if (image_size <= (DWORD)dos->e_lfanew + (DWORD)sizeof(IMAGE_NT_HEADERS64)) return FALSE;
    *out_nt = nt;
    *out_image_size = image_size;
    return TRUE;
}

static BOOL find_imports(HMODULE module, DiscoveryResult *out) {
    IMAGE_NT_HEADERS64 *nt = NULL;
    DWORD image_size = 0;
    if (!get_nt_headers(module, &nt, &image_size)) return FALSE;
    BYTE *base = (BYTE *)module;
    DWORD rva = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT].VirtualAddress;
    if (!rva || rva + sizeof(IMAGE_IMPORT_DESCRIPTOR) > image_size) return FALSE;

    for (DWORD desc_rva = rva; desc_rva + sizeof(IMAGE_IMPORT_DESCRIPTOR) <= image_size;
         desc_rva += sizeof(IMAGE_IMPORT_DESCRIPTOR)) {
        IMAGE_IMPORT_DESCRIPTOR *desc = (IMAGE_IMPORT_DESCRIPTOR *)(base + desc_rva);
        if (!desc->Name) break;
        if (!desc->OriginalFirstThunk || !desc->FirstThunk) continue;
        DWORD oft = desc->OriginalFirstThunk;
        DWORD ft = desc->FirstThunk;
        for (DWORD offset = 0;
             oft + offset + sizeof(IMAGE_THUNK_DATA64) <= image_size &&
             ft + offset + sizeof(IMAGE_THUNK_DATA64) <= image_size;
             offset += sizeof(IMAGE_THUNK_DATA64)) {
            IMAGE_THUNK_DATA64 *name_thunk = (IMAGE_THUNK_DATA64 *)(base + oft + offset);
            IMAGE_THUNK_DATA64 *slot_thunk = (IMAGE_THUNK_DATA64 *)(base + ft + offset);
            if (!name_thunk->u1.AddressOfData) break;
            if (IMAGE_SNAP_BY_ORDINAL64(name_thunk->u1.Ordinal)) continue;
            ULONGLONG name_rva = name_thunk->u1.AddressOfData;
            if (name_rva + 3 >= image_size) continue;
            IMAGE_IMPORT_BY_NAME *by_name = (IMAGE_IMPORT_BY_NAME *)(base + (DWORD)name_rva);
            const char *name = (const char *)by_name->Name;
            size_t max_len = (size_t)(image_size - (DWORD)name_rva - 2);
            if (!memchr(name, 0, max_len)) continue;
            if (strcmp(name, "GetTimeFormatEx") == 0)
                out->time_slot = (PVOID volatile *)&slot_thunk->u1.Function;
            else if (strcmp(name, "GetDateFormatEx") == 0)
                out->date_slot = (PVOID volatile *)&slot_thunk->u1.Function;
            else if (strcmp(name, "GetLocalTime") == 0)
                out->local_slot = (PVOID volatile *)&slot_thunk->u1.Function;
            else if (strcmp(name, "GetSystemTime") == 0)
                out->sys_time_slot = (PVOID volatile *)&slot_thunk->u1.Function;
        }
    }
    return out->time_slot != NULL && out->date_slot != NULL;
}

/* ScheduleNextUpdate calls GetLocalTime and computes the Windows FILETIME
 * relative wait in 100ns ticks: (60 - wSecond) * 10,000,000 or
 * (1000 - wMilliseconds) * 10,000. It does not immediately call GetSystemTime. */
static BOOL looks_like_schedule_next_update(const BYTE *after_call, size_t remaining,
                                            PVOID volatile *sys_time_slot) {
    size_t window = remaining < 160 ? remaining : 160;
    if (window < 16) return FALSE;
    if (sys_time_slot) {
        size_t check_len = window < 32 ? window : 32;
        for (size_t i = 0; i + 6 <= check_len; ++i) {
            if (after_call[i] == 0xff && after_call[i + 1] == 0x15) {
                int32_t disp;
                memcpy(&disp, after_call + i + 2, sizeof(disp));
                uintptr_t target = (uintptr_t)((intptr_t)(after_call + i + 6) + (intptr_t)disp);
                if (target == (uintptr_t)sys_time_slot) return FALSE;
            }
        }
    }
    BOOL has_10m = FALSE;
    BOOL has_10k = FALSE;
    BOOL has_60 = FALSE;
    BOOL has_1000 = FALSE;
    for (size_t i = 0; i + 4 <= window; ++i) {
        uint32_t imm;
        memcpy(&imm, after_call + i, sizeof(imm));
        if (imm == 0x00989680u || imm == 0xFF676980u) has_10m = TRUE;      /* +/- 10,000,000 (1s in 100ns) */
        else if (imm == 0x00002710u || imm == 0xFFFFD8F0u) has_10k = TRUE; /* +/- 10,000 (1ms in 100ns) */
        else if (imm == 0x0000003Cu) has_60 = TRUE;                        /* 60 seconds */
        else if (imm == 0x000003E8u) has_1000 = TRUE;                      /* 1000 milliseconds */
    }
    return has_10m && (has_10k || has_60 || has_1000);
}

static BOOL discover_call_sites(HMODULE module, DiscoveryResult *out) {
    IMAGE_NT_HEADERS64 *nt = NULL;
    DWORD image_size = 0;
    if (!get_nt_headers(module, &nt, &image_size)) return FALSE;
    BYTE *base = (BYTE *)module;
    IMAGE_SECTION_HEADER *sec = IMAGE_FIRST_SECTION(nt);
    WORD section_count = nt->FileHeader.NumberOfSections;

    out->time_return_count = 0;
    out->date_return_count = 0;
    out->schedule_return_count = 0;

    for (WORD s = 0; s < section_count; ++s, ++sec) {
        if ((sec->Characteristics & IMAGE_SCN_MEM_EXECUTE) == 0) continue;
        DWORD sec_va = sec->VirtualAddress;
        DWORD sec_len = sec->Misc.VirtualSize ? sec->Misc.VirtualSize : sec->SizeOfRawData;
        if (sec_va >= image_size || sec_len < 6) continue;
        if (sec_len > image_size - sec_va) sec_len = image_size - sec_va;
        if (sec_len < 6) continue;

        const BYTE *code = base + sec_va;
        for (DWORD off = 0; off <= sec_len - 6; ++off) {
            if (code[off] != 0xff || code[off + 1] != 0x15) continue;
            int32_t disp;
            memcpy(&disp, code + off + 2, sizeof(disp));
            const BYTE *next_ip = code + off + 6;
            uintptr_t target = (uintptr_t)((intptr_t)next_ip + (intptr_t)disp);
            if (target == (uintptr_t)out->time_slot) {
                if (out->time_return_count >= MAX_CALL_SITES) return FALSE;
                out->time_returns[out->time_return_count++] = (uintptr_t)next_ip;
            } else if (target == (uintptr_t)out->date_slot) {
                if (out->date_return_count >= MAX_CALL_SITES) return FALSE;
                out->date_returns[out->date_return_count++] = (uintptr_t)next_ip;
            } else if (out->local_slot && target == (uintptr_t)out->local_slot) {
                size_t remaining = (size_t)(sec_len - (off + 6));
                if (looks_like_schedule_next_update(next_ip, remaining, out->sys_time_slot)) {
                    if (out->schedule_return_count >= MAX_CALL_SITES) return FALSE;
                    out->schedule_returns[out->schedule_return_count++] = (uintptr_t)next_ip;
                }
            }
        }
    }
    return out->time_return_count > 0 && out->date_return_count > 0;
}

static BOOL is_system_import(PVOID actual, const char *name) {
    if (!actual) return FALSE;
    HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll");
    HMODULE kernelbase = GetModuleHandleW(L"KernelBase.dll");
    if (kernel32 && actual == (PVOID)GetProcAddress(kernel32, name)) return TRUE;
    if (kernelbase && actual == (PVOID)GetProcAddress(kernelbase, name)) return TRUE;
    return FALSE;
}

static BOOL replace_slot(PVOID volatile *slot, PVOID expected, PVOID value) {
    DWORD old_protection, ignored;
    if (!VirtualProtect((void *)slot, sizeof(PVOID), PAGE_READWRITE, &old_protection)) return FALSE;
    PVOID previous = InterlockedCompareExchangePointer(slot, value, expected);
    VirtualProtect((void *)slot, sizeof(PVOID), old_protection, &ignored);
    return previous == expected;
}

static BOOL stop_internal(unsigned long long generation) {
    BOOL restored = TRUE;
    AcquireSRWLockExclusive(&g_lock);
    if ((!generation || generation == g_generation) && InterlockedExchange(&g_active, 0)) {
        BOOL time_ok = replace_slot(g_time_slot, (PVOID)hooked_time, (PVOID)g_original_time);
        BOOL date_ok = replace_slot(g_date_slot, (PVOID)hooked_date, (PVOID)g_original_date);
        BOOL local_ok = !g_options.reserved || replace_slot(g_local_slot, (PVOID)hooked_local, (PVOID)g_original_local);
        restored = time_ok && date_ok && local_ok;
        if (g_stop_event) SetEvent(g_stop_event);
    }
    ReleaseSRWLockExclusive(&g_lock);
    return restored;
}

typedef struct MonitorData { HANDLE process; HANDLE stop_event; unsigned long long generation; } MonitorData;
static DWORD WINAPI monitor_controller(void *parameter) {
    MonitorData *data = (MonitorData *)parameter;
    HANDLE handles[2] = {data->process, data->stop_event};
    DWORD result = WaitForMultipleObjects(2, handles, FALSE, INFINITE);
    if (result == WAIT_OBJECT_0) stop_internal(data->generation);
    AcquireSRWLockExclusive(&g_lock);
    if (g_generation == data->generation && g_stop_event == data->stop_event) g_stop_event = NULL;
    ReleaseSRWLockExclusive(&g_lock);
    CloseHandle(data->process);
    CloseHandle(data->stop_event);
    HeapFree(GetProcessHeap(), 0, data);
    return 0;
}

__declspec(dllexport) DWORD WINAPI InstallClockHook(void *parameter) {
    ClockOptions *options = (ClockOptions *)parameter;
    if (!options || options->size != sizeof(ClockOptions) || !options->controller_pid ||
        !wmemchr(options->local_label, 0, 32) || !wmemchr(options->china_label, 0, 32) ||
        !wmemchr(options->time_format, 0, 64) || !wmemchr(options->date_format, 0, 64) ||
        !wmemchr(options->top_template, 0, 96) || !wmemchr(options->bottom_template, 0, 96) ||
        !wmemchr(options->local_zone_id, 0, 128) || !wmemchr(options->target_zone_id, 0, 128) ||
        !options->time_format[0] || !options->date_format[0] || options->top_is_china > 1 || options->reserved > 1)
        return STATUS_BAD_ARGUMENT;
    DYNAMIC_TIME_ZONE_INFORMATION target_zone;
    memset(&target_zone, 0, sizeof(target_zone));
    if (options->target_zone_id[0] && !find_timezone(options->target_zone_id, &target_zone)) return STATUS_INVALID_TIMEZONE;
    DYNAMIC_TIME_ZONE_INFORMATION local_zone;
    memset(&local_zone, 0, sizeof(local_zone));
    if (options->local_zone_id[0] && !find_timezone(options->local_zone_id, &local_zone)) return STATUS_INVALID_TIMEZONE;

    AcquireSRWLockExclusive(&g_lock);
    if (g_active) { ReleaseSRWLockExclusive(&g_lock); return STATUS_ALREADY_ACTIVE; }

    HMODULE tray = NULL;
#ifdef CLOCK_TEST
    tray = (HMODULE)options->test_module;
#else
    tray = GetModuleHandleW(L"SystemTray.dll");
#endif
    if (!tray) { ReleaseSRWLockExclusive(&g_lock); return STATUS_UNSUPPORTED_MODULE; }

    DiscoveryResult discovered;
    memset(&discovered, 0, sizeof(discovered));
    if (!find_imports(tray, &discovered)) { ReleaseSRWLockExclusive(&g_lock); return STATUS_IMPORT_MISSING; }
    if (options->reserved && !discovered.local_slot) { ReleaseSRWLockExclusive(&g_lock); return STATUS_IMPORT_MISSING; }

#ifdef CLOCK_TEST
    if (options->test_time_return || options->test_date_return) {
        if (!options->test_time_return || !options->test_date_return) {
            ReleaseSRWLockExclusive(&g_lock); return STATUS_UNSUPPORTED_MODULE;
        }
        discovered.time_returns[0] = options->test_time_return;
        discovered.time_return_count = 1;
        discovered.date_returns[0] = options->test_date_return;
        discovered.date_return_count = 1;
        if (options->reserved) {
            if (!options->test_local_return) { ReleaseSRWLockExclusive(&g_lock); return STATUS_UNSUPPORTED_MODULE; }
            discovered.schedule_returns[0] = options->test_local_return;
            discovered.schedule_return_count = 1;
        }
    } else
#endif
    {
        if (!discover_call_sites(tray, &discovered)) {
            ReleaseSRWLockExclusive(&g_lock); return STATUS_UNSUPPORTED_MODULE;
        }
        if (options->reserved && discovered.schedule_return_count == 0) {
            ReleaseSRWLockExclusive(&g_lock); return STATUS_UNSUPPORTED_MODULE;
        }
    }

    PVOID current_time = *discovered.time_slot;
    PVOID current_date = *discovered.date_slot;
    PVOID current_local = discovered.local_slot ? *discovered.local_slot : NULL;
    if (!is_system_import(current_time, "GetTimeFormatEx") ||
        !is_system_import(current_date, "GetDateFormatEx") ||
        (options->reserved && !is_system_import(current_local, "GetLocalTime"))) {
        ReleaseSRWLockExclusive(&g_lock); return STATUS_CONFLICT;
    }

    HANDLE controller = OpenProcess(SYNCHRONIZE, FALSE, options->controller_pid);
    if (!controller) { ReleaseSRWLockExclusive(&g_lock); return STATUS_MONITOR_FAILED; }

    /* Prior callbacks may still be reading previous immutable globals until they return. */
    for (int n = 0; InterlockedCompareExchange(&g_inflight, 0, 0) && n < 200; ++n) Sleep(10);
    if (InterlockedCompareExchange(&g_inflight, 0, 0)) {
        CloseHandle(controller); ReleaseSRWLockExclusive(&g_lock); return STATUS_CONFLICT;
    }

    MonitorData *monitor_data = (MonitorData *)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(MonitorData));
    if (!monitor_data) { CloseHandle(controller); ReleaseSRWLockExclusive(&g_lock); return STATUS_MONITOR_FAILED; }
    monitor_data->process = controller;
    monitor_data->stop_event = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (!monitor_data->stop_event) {
        CloseHandle(controller); HeapFree(GetProcessHeap(), 0, monitor_data);
        ReleaseSRWLockExclusive(&g_lock); return STATUS_MONITOR_FAILED;
    }

    g_tray = tray;
    g_time_slot = discovered.time_slot;
    g_date_slot = discovered.date_slot;
    g_local_slot = discovered.local_slot;
    g_original_time = (FormatTimeFn)current_time;
    g_original_date = (FormatDateFn)current_date;
    g_original_local = (LocalTimeFn)current_local;
    memcpy(g_time_returns, discovered.time_returns, sizeof(g_time_returns));
    g_time_return_count = discovered.time_return_count;
    memcpy(g_date_returns, discovered.date_returns, sizeof(g_date_returns));
    g_date_return_count = discovered.date_return_count;
    memcpy(g_schedule_returns, discovered.schedule_returns, sizeof(g_schedule_returns));
    g_schedule_return_count = discovered.schedule_return_count;
    monitor_data->generation = ++g_generation;
    g_stop_event = monitor_data->stop_event;
    g_options = *options;
    g_target_zone = target_zone;
    g_local_zone = local_zone;
    g_use_system_zone = !options->local_zone_id[0];
    g_target_uses_system_zone = !options->target_zone_id[0];
    InterlockedExchange(&g_active, 1);

    if (!replace_slot(g_time_slot, (PVOID)g_original_time, (PVOID)hooked_time)) {
        InterlockedExchange(&g_active, 0); g_stop_event = NULL; CloseHandle(controller);
        CloseHandle(monitor_data->stop_event); HeapFree(GetProcessHeap(), 0, monitor_data);
        ReleaseSRWLockExclusive(&g_lock); return STATUS_PROTECT_FAILED;
    }
    if (!replace_slot(g_date_slot, (PVOID)g_original_date, (PVOID)hooked_date)) {
        InterlockedExchange(&g_active, 0);
        replace_slot(g_time_slot, (PVOID)hooked_time, (PVOID)g_original_time);
        g_stop_event = NULL; CloseHandle(controller); CloseHandle(monitor_data->stop_event); HeapFree(GetProcessHeap(), 0, monitor_data);
        ReleaseSRWLockExclusive(&g_lock); return STATUS_PROTECT_FAILED;
    }
    if (options->reserved && !replace_slot(g_local_slot, (PVOID)g_original_local, (PVOID)hooked_local)) {
        InterlockedExchange(&g_active, 0);
        replace_slot(g_time_slot, (PVOID)hooked_time, (PVOID)g_original_time);
        replace_slot(g_date_slot, (PVOID)hooked_date, (PVOID)g_original_date);
        g_stop_event = NULL; CloseHandle(controller); CloseHandle(monitor_data->stop_event); HeapFree(GetProcessHeap(), 0, monitor_data);
        ReleaseSRWLockExclusive(&g_lock); return STATUS_PROTECT_FAILED;
    }
    HANDLE monitor = CreateThread(NULL, 0, monitor_controller, monitor_data, 0, NULL);
    if (!monitor) {
        InterlockedExchange(&g_active, 0);
        replace_slot(g_time_slot, (PVOID)hooked_time, (PVOID)g_original_time);
        replace_slot(g_date_slot, (PVOID)hooked_date, (PVOID)g_original_date);
        if (options->reserved) replace_slot(g_local_slot, (PVOID)hooked_local, (PVOID)g_original_local);
        g_stop_event = NULL; CloseHandle(controller); CloseHandle(monitor_data->stop_event); HeapFree(GetProcessHeap(), 0, monitor_data);
        ReleaseSRWLockExclusive(&g_lock); return STATUS_MONITOR_FAILED;
    }
    CloseHandle(monitor);
    ReleaseSRWLockExclusive(&g_lock);
    return STATUS_OK;
}

__declspec(dllexport) DWORD WINAPI UninstallClockHook(void *unused) {
    (void)unused;
    return stop_internal(0) ? STATUS_OK : STATUS_PROTECT_FAILED;
}

#ifdef CLOCK_TEST
typedef struct TestTimezoneArgs {
    WCHAR zone_id[128];
    SYSTEMTIME utc;
    SYSTEMTIME local;
} TestTimezoneArgs;
__declspec(dllexport) DWORD WINAPI TestTimezoneConversion(void *parameter) {
    TestTimezoneArgs *args = (TestTimezoneArgs *)parameter;
    DYNAMIC_TIME_ZONE_INFORMATION zone;
    if (!args || !wmemchr(args->zone_id, 0, 128) || !find_timezone(args->zone_id, &zone)) return 1;
    return SystemTimeToTzSpecificLocalTimeEx(&zone, &args->utc, &args->local) ? 0 : 2;
}

typedef struct TestDiscoveryArgs {
    uintptr_t module_base;
    DWORD time_count;
    DWORD date_count;
    DWORD schedule_count;
} TestDiscoveryArgs;
__declspec(dllexport) DWORD WINAPI TestDiscoverModule(void *parameter) {
    TestDiscoveryArgs *args = (TestDiscoveryArgs *)parameter;
    if (!args || !args->module_base) return STATUS_BAD_ARGUMENT;
    DiscoveryResult discovered;
    memset(&discovered, 0, sizeof(discovered));
    if (!find_imports((HMODULE)args->module_base, &discovered)) return STATUS_IMPORT_MISSING;
    if (!discover_call_sites((HMODULE)args->module_base, &discovered)) return STATUS_UNSUPPORTED_MODULE;
    args->time_count = (DWORD)discovered.time_return_count;
    args->date_count = (DWORD)discovered.date_return_count;
    args->schedule_count = (DWORD)discovered.schedule_return_count;
    return STATUS_OK;
}
#endif

#ifdef CLOCK_DIAGNOSTICS
__declspec(dllexport) DWORD WINAPI HookDiagnosticCounts(void *unused) {
    (void)unused;
    DWORD a = (DWORD)InterlockedCompareExchange(&diag_time_all, 0, 0);
    DWORD b = (DWORD)InterlockedCompareExchange(&diag_time_match, 0, 0);
    DWORD c = (DWORD)InterlockedCompareExchange(&diag_date_all, 0, 0);
    DWORD d = (DWORD)InterlockedCompareExchange(&diag_date_match, 0, 0);
    return (a > 255 ? 255 : a) | ((b > 255 ? 255 : b) << 8) |
           ((c > 255 ? 255 : c) << 16) | ((d > 255 ? 255 : d) << 24);
}
__declspec(dllexport) DWORD WINAPI HookDiagnosticTimeRva(void *unused) {
    (void)unused; return (DWORD)InterlockedCompareExchange(&diag_last_time_rva, 0, 0);
}
__declspec(dllexport) DWORD WINAPI HookDiagnosticDateRva(void *unused) {
    (void)unused; return (DWORD)InterlockedCompareExchange(&diag_last_date_rva, 0, 0);
}
#endif

BOOL WINAPI DllMain(HINSTANCE module, DWORD reason, LPVOID reserved) {
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(module);
    return TRUE;
}
