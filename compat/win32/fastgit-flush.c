#include "../../git-compat-util.h"
#include "../../parse.h"
#include "../../wrapper.h"
#include "fastgit.h"
#include "fastgit-flush.h"
#include "lazyload.h"

/* The minimal Git SDK ships libshell32 but omits shellapi.h and
 * libole32. Keep the ShellExecuteExW ABI local and load COM on demand. */
#ifndef SEE_MASK_NOCLOSEPROCESS
#define SEE_MASK_NOCLOSEPROCESS 0x40
#define SEE_MASK_NOASYNC 0x100
#define SEE_MASK_FLAG_NO_UI 0x400
typedef struct {
	DWORD cbSize;
	ULONG fMask;
	HWND hwnd;
	LPCWSTR lpVerb, lpFile, lpParameters, lpDirectory;
	int nShow;
	HINSTANCE hInstApp;
	void *lpIDList;
	LPCWSTR lpClass;
	HKEY hkeyClass;
	DWORD dwHotKey;
	HANDLE hIcon, hProcess;
} SHELLEXECUTEINFOW;
__declspec(dllimport) BOOL WINAPI ShellExecuteExW(SHELLEXECUTEINFOW *);
#endif

struct fastgit_flush {
	HANDLE volume;
	HANDLE process, request, ack, stop;
};

/* Resolve the actual mount point. Only a fixed local ReFS volume GUID,
 * never a worktree path, crosses the elevation boundary. */
static int worktree_volume(const char *worktree, wchar_t *path)
{
	static const wchar_t prefix[] = L"\\\\?\\Volume{";
	const size_t brace = ARRAY_SIZE(prefix) - 1 + 36;
	wchar_t fs[16];
	HANDLE dir;
	DWORD len;

	if (xutftowcs_long_path(path, worktree) < 0)
		return 0;
	dir = CreateFileW(path, FILE_READ_ATTRIBUTES, FILE_SHARE_READ |
			  FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
			  OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
	if (dir == INVALID_HANDLE_VALUE)
		return 0;
	len = GetFinalPathNameByHandleW(dir, path, MAX_LONG_PATH, VOLUME_NAME_GUID);
	CloseHandle(dir);
	if (len < brace + 2 || len >= MAX_LONG_PATH ||
	    _wcsnicmp(path, prefix, ARRAY_SIZE(prefix) - 1) ||
	    path[brace] != L'}' || path[brace + 1] != L'\\')
		return 0;
	path[brace + 2] = 0;
	if (GetDriveTypeW(path) != DRIVE_FIXED ||
	    !GetVolumeInformationW(path, NULL, 0, NULL, NULL, NULL,
				   fs, ARRAY_SIZE(fs)) || _wcsicmp(fs, L"ReFS"))
		return 0;
	path[brace + 1] = 0;
	return 1;
}

static int may_prompt(void)
{
	USEROBJECTFLAGS flags;
	DWORD bytes;
	const char *prompt = getenv("GIT_TERMINAL_PROMPT");

	if ((prompt && git_parse_maybe_bool(prompt) != 1) ||
	    getenv("CI") || getenv("SSH_CONNECTION"))
		return 0;
	return GetUserObjectInformationW(GetProcessWindowStation(), UOI_FLAGS,
					 &flags, sizeof(flags), &bytes) &&
		(flags.dwFlags & WSF_VISIBLE);
}

static HANDLE create_event(const wchar_t *nonce, const wchar_t *kind, BOOL manual)
{
	wchar_t name[80];
	HANDLE event;

	swprintf(name, ARRAY_SIZE(name), L"Local\\FastGit.Flush.%ls.%ls", nonce, kind);
	event = CreateEventW(NULL, manual, FALSE, name);
	if (event && GetLastError() == ERROR_ALREADY_EXISTS) {
		CloseHandle(event);
		return NULL;
	}
	return event;
}

static int wait_ack(struct fastgit_flush *flush, int requested)
{
	HANDLE handles[] = { flush->process, flush->ack };
	DWORD result = WaitForMultipleObjects(ARRAY_SIZE(handles), handles,
					      FALSE, 30000);

	/* Only one request is outstanding. A zero-time wait atomically
	 * retracts its auto-reset signal unless the helper already took it.
	 * Once claimed, wait for completion or exit, just like a direct flush. */
	if (requested && result == WAIT_TIMEOUT &&
	    WaitForSingleObject(flush->request, 0) == WAIT_TIMEOUT)
		result = WaitForMultipleObjects(ARRAY_SIZE(handles), handles,
						FALSE, INFINITE);
	return result == WAIT_OBJECT_0 + 1;
}

/* VolumeFlush.cs accepts a single fixed operation for this process.
 * The elevated process never reads checkout data or returns its handle. */
static int start_helper(struct fastgit_flush *flush, const wchar_t *volume)
{
	DECLARE_PROC_ADDR(ole32.dll, HRESULT, WINAPI, CoInitializeEx, LPVOID, DWORD);
	DECLARE_PROC_ADDR(ole32.dll, void, WINAPI, CoUninitialize, void);
	static const wchar_t hex[] = L"0123456789abcdef";
	wchar_t exe[MAX_LONG_PATH], args[128], nonce[33], system_dir[MAX_PATH];
	unsigned char bytes[16];
	SHELLEXECUTEINFOW info = { 0 };
	DWORD len;
	HRESULT hr;

	if (!fastgit_runtime_path(exe, ARRAY_SIZE(exe),
			L"\\ucrt64\\libexec\\fastgit\\fastgit-daemon.exe") ||
	    GetFileAttributesW(exe) == INVALID_FILE_ATTRIBUTES ||
	    csprng_bytes(bytes, sizeof(bytes), 0))
		return 0;
	len = GetSystemDirectoryW(system_dir, ARRAY_SIZE(system_dir));
	if (!len || len >= ARRAY_SIZE(system_dir))
		return 0;
	for (size_t i = 0; i < sizeof(bytes); i++) {
		nonce[2 * i] = hex[bytes[i] >> 4];
		nonce[2 * i + 1] = hex[bytes[i] & 15];
	}
	nonce[32] = 0;
	flush->request = create_event(nonce, L"request", FALSE);
	flush->ack = create_event(nonce, L"ack", FALSE);
	flush->stop = create_event(nonce, L"stop", TRUE);
	if (!flush->request || !flush->ack || !flush->stop)
		return 0;
	swprintf(args, ARRAY_SIZE(args), L"--flush-volume %.36ls %lu %ls",
		 volume + wcslen(L"\\\\?\\Volume{"), GetCurrentProcessId(), nonce);
	(void)BUILD_ASSERT_OR_ZERO(sizeof(info) == (sizeof(void *) == 8 ? 112 : 60));
	info.cbSize = sizeof(info);
	info.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI;
	info.lpVerb = L"runas";
	info.lpFile = exe;
	info.lpParameters = args;
	info.lpDirectory = system_dir;
	info.nShow = SW_HIDE;
	if (!INIT_PROC_ADDR(CoInitializeEx) || !INIT_PROC_ADDR(CoUninitialize))
		return 0;
	hr = CoInitializeEx(NULL, 0x2 | 0x4); /* STA, disable OLE 1 DDE */
	if (FAILED(hr))
		return 0;
	if (ShellExecuteExW(&info))
		flush->process = info.hProcess;
	CoUninitialize();
	return flush->process && wait_ack(flush, 0);
}

struct fastgit_flush *fastgit_flush_begin(const char *worktree)
{
	const char *enabled = getenv("FASTGIT_LFS_FLUSH");
	wchar_t path[MAX_LONG_PATH];
	struct fastgit_flush *flush;
	DWORD error;

	if ((enabled && git_parse_maybe_bool(enabled) != 1) ||
	    !worktree_volume(worktree, path))
		return NULL;
	CALLOC_ARRAY(flush, 1);
	flush->volume = CreateFileW(path, GENERIC_WRITE, FILE_SHARE_READ |
				    FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
				    OPEN_EXISTING, 0, NULL);
	if (flush->volume != INVALID_HANDLE_VALUE)
		return flush;
	error = GetLastError();
	if (error == ERROR_ACCESS_DENIED && may_prompt() && start_helper(flush, path))
		return flush;
	fastgit_flush_end(flush);
	return NULL;
}

int fastgit_flush_run(struct fastgit_flush *flush)
{
	if (!flush)
		return -1;
	if (flush->volume != INVALID_HANDLE_VALUE)
		return FlushFileBuffers(flush->volume) ? 0 : -1;
	return SetEvent(flush->request) && wait_ack(flush, 1) ? 0 : -1;
}

void fastgit_flush_end(struct fastgit_flush *flush)
{
	if (!flush)
		return;
	if (flush->volume != INVALID_HANDLE_VALUE)
		CloseHandle(flush->volume);
	if (flush->stop) {
		SetEvent(flush->stop);
		CloseHandle(flush->stop);
	}
	if (flush->process)
		CloseHandle(flush->process);
	if (flush->request)
		CloseHandle(flush->request);
	if (flush->ack)
		CloseHandle(flush->ack);
	free(flush);
}
