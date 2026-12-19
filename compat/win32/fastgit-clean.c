#include "../../git-compat-util.h"
#include "../../strbuf.h"
#include "fastgit-clean.h"
#include "fastgit-lfs.h"
#include <winioctl.h>

/* One event and one file per pending conversion. Do not evict the earlier
 * filespecs of a large diff when we run out of handles for later ones. */
#define MAX_CLEAN_WATCHES 4096
static LONG active_watches;

struct fastgit_clean_watch {
	HANDLE file;
	FILE_ID_INFO id;
	OVERLAPPED io;
	PTP_WAIT wait;
	SRWLOCK lock;
	int pending;
	REQUEST_OPLOCK_INPUT_BUFFER request;
	REQUEST_OPLOCK_OUTPUT_BUFFER reply;
	struct strbuf pointer;
};

/* Even a shared metadata handle can prevent replacing a file by name.
 * Use RH, not R, and acknowledge a break by closing the handle without
 * waiting for the thread that's running filters or printing the diff. */
static void CALLBACK clean_break(PTP_CALLBACK_INSTANCE instance UNUSED,
				 void *context, PTP_WAIT wait UNUSED,
				 TP_WAIT_RESULT result UNUSED)
{
	struct fastgit_clean_watch *watch = context;
	HANDLE file;

	AcquireSRWLockExclusive(&watch->lock);
	file = watch->file;
	watch->file = INVALID_HANDLE_VALUE;
	ReleaseSRWLockExclusive(&watch->lock);
	CloseHandle(file);
}

/* Watch the file Git actually mapped, not a second lookup of its name. */
struct fastgit_clean_watch *fastgit_clean_begin(int fd)
{
	struct fastgit_clean_watch *watch;
	HANDLE src = (HANDLE)_get_osfhandle(fd), file;
	wchar_t fs[16];

	if (InterlockedIncrement(&active_watches) > MAX_CLEAN_WATCHES ||
	    !GetVolumeInformationByHandleW(src, NULL, 0, NULL, NULL, NULL,
					   fs, ARRAY_SIZE(fs)) || _wcsicmp(fs, L"ReFS"))
		goto miss;
	file = ReOpenFile(src, FILE_READ_ATTRIBUTES,
			  FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
			  FILE_FLAG_OVERLAPPED);
	if (file == INVALID_HANDLE_VALUE)
		goto miss;
	CALLOC_ARRAY(watch, 1);
	strbuf_init(&watch->pointer, 0);
	watch->file = file;
	InitializeSRWLock(&watch->lock);
	watch->io.hEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
	watch->wait = CreateThreadpoolWait(clean_break, watch, NULL);
	watch->request.StructureVersion = REQUEST_OPLOCK_CURRENT_VERSION;
	watch->request.StructureLength = sizeof(watch->request);
	watch->request.RequestedOplockLevel = OPLOCK_LEVEL_CACHE_READ | OPLOCK_LEVEL_CACHE_HANDLE;
	watch->request.Flags = REQUEST_OPLOCK_INPUT_FLAG_REQUEST;
	if (watch->io.hEvent && watch->wait &&
	    GetFileInformationByHandleEx(file, FileIdInfo, &watch->id, sizeof(watch->id))) {
		SetThreadpoolWait(watch->wait, watch->io.hEvent, NULL);
		if (!DeviceIoControl(file, FSCTL_REQUEST_OPLOCK,
				     &watch->request, sizeof(watch->request),
				     &watch->reply, sizeof(watch->reply), NULL, &watch->io) &&
		    GetLastError() == ERROR_IO_PENDING) {
			watch->pending = 1;
			return watch;
		}
	}
	fastgit_clean_release(watch);
	return NULL;
miss:
	InterlockedDecrement(&active_watches);
	return NULL;
}

/* A normal clean republishes missing media and rejects a size mismatch.
 * A pointer already in the worktree passes through without needing media;
 * leave that and any other ambiguous conversion to the filter. */
static int valid_clean_media(const char *pointer, size_t len, off_t worktree_size)
{
	int64_t size;
	const char *oid = fastgit_lfs_pointer(pointer, len, &size);
	LARGE_INTEGER actual;
	HANDLE media;
	int ok;

	if (!oid || size != worktree_size || size == (int64_t)len)
		return 0;
	media = fastgit_lfs_open_object(oid);
	if (media == INVALID_HANDLE_VALUE)
		return 0;
	ok = GetFileSizeEx(media, &actual) && actual.QuadPart == size;
	CloseHandle(media);
	return ok;
}

/* A replacement can leave the old file and its oplock intact. Reopen
 * without writers, verify identity, then check for any intervening write. */
int fastgit_clean_matches(struct fastgit_clean_watch *watch, const char *path,
			  const char *pointer, size_t len, off_t worktree_size)
{
	wchar_t name[MAX_LONG_PATH];
	FILE_ID_INFO id;
	HANDLE current;
	DWORD bytes;
	int ok;

	if (!watch || !valid_clean_media(pointer, len, worktree_size) ||
	    xutftowcs_long_path(name, path) < 0)
		return 0;
	current = CreateFileW(name, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE,
			      NULL, OPEN_EXISTING, 0, NULL);
	if (current == INVALID_HANDLE_VALUE)
		return 0;
	ok = GetFileInformationByHandleEx(current, FileIdInfo, &id, sizeof(id)) &&
		!memcmp(&id, &watch->id, sizeof(id));
	/* Do not hold this lock across an open that could itself break RH. */
	AcquireSRWLockShared(&watch->lock);
	ok = ok && watch->file != INVALID_HANDLE_VALUE &&
		!GetOverlappedResult(watch->file, &watch->io, &bytes, FALSE) &&
		GetLastError() == ERROR_IO_INCOMPLETE &&
		WaitForSingleObject(watch->io.hEvent, 0) == WAIT_TIMEOUT;
	ReleaseSRWLockShared(&watch->lock);
	CloseHandle(current);
	return ok;
}

struct strbuf *fastgit_clean_buffer(struct fastgit_clean_watch *watch)
{
	return &watch->pointer;
}

void fastgit_clean_release(struct fastgit_clean_watch *watch)
{
	if (!watch)
		return;
	if (watch->wait) {
		SetThreadpoolWait(watch->wait, NULL, NULL);
		WaitForThreadpoolWaitCallbacks(watch->wait, TRUE);
		CloseThreadpoolWait(watch->wait);
	}
	if (watch->file != INVALID_HANDLE_VALUE) {
		/* Drop RH and its only handle together. Cancelling first leaves
		 * a window where the bare handle could block a replacement. */
		CloseHandle(watch->file);
		if (watch->pending)
			WaitForSingleObject(watch->io.hEvent, INFINITE);
	}
	if (watch->io.hEvent)
		CloseHandle(watch->io.hEvent);
	strbuf_release(&watch->pointer);
	free(watch);
	InterlockedDecrement(&active_watches);
}
