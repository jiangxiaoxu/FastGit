#include "../../git-compat-util.h"
#include "../../copy.h"
#include "../../trace2.h"
#include "fastgit-copy.h"
#include <winioctl.h>

int fastgit_cow_enabled(void)
{
	const char *bypass = getenv("FASTGIT_BYPASS");
	const char *cow = getenv("FASTGIT_COW");

	return (!bypass || !*bypass || !strcmp(bypass, "client")) &&
		(!cow || strcmp(cow, "0"));
}

int64_t fastgit_clone_prefix(HANDLE src, HANDLE dst, int64_t size, HANDLE lanes)
{
	DUPLICATE_EXTENTS_DATA range = { .FileHandle = src };
	LARGE_INTEGER end = { .QuadPart = size };
	FILE_BASIC_INFO info;
	int64_t offset = 0, limit = size;
	int tried_64k = 0;
	DWORD bytes;

	/* ReFS can clone the last partial cluster when both EOFs match.
	 * Preserve sparse allocation before extending the new file. */
	if (GetFileInformationByHandleEx(src, FileBasicInfo, &info,
					 sizeof(info)) &&
	    (info.FileAttributes & FILE_ATTRIBUTE_SPARSE_FILE) &&
	    !DeviceIoControl(dst, FSCTL_SET_SPARSE, NULL, 0, NULL, 0, &bytes, NULL))
		return 0;
	if (!SetFileInformationByHandle(dst, FileEndOfFileInfo, &end, sizeof(end)))
		return 0;
	if (limit <= INT64_MAX - 4095)
		limit = (limit + 4095) & ~4095LL;
	if (lanes && WaitForSingleObject(lanes, INFINITE) != WAIT_OBJECT_0)
		return 0;
	while (offset < limit) {
		int64_t len = limit - offset;
		if (len > (64 << 20))
			len = 64 << 20;
		range.SourceFileOffset.QuadPart = offset;
		range.TargetFileOffset.QuadPart = offset;
		range.ByteCount.QuadPart = len;
		if (!DeviceIoControl(dst, FSCTL_DUPLICATE_EXTENTS_TO_FILE,
				     &range, sizeof(range), NULL, 0, &bytes,
				     NULL)) {
			/* Try a 64 KiB cluster volume before giving up the tail.
			 * Never extend past EOF; only the requested range rounds up. */
			if (!tried_64k && (len & 65535) && limit <= INT64_MAX - 65535) {
				limit = (limit + 65535) & ~65535LL;
				tried_64k = 1;
			} else if (offset + len > size)
				limit = size & ~4095LL;
			else if (len & 65535)
				limit &= ~65535LL;
			else
				break;
			continue;
		}
		offset += len;
	}
	if (lanes)
		ReleaseSemaphore(lanes, 1, NULL);
	return offset > size ? size : offset;
}

static int at_start(HANDLE file)
{
	LARGE_INTEGER zero = { 0 }, pos;

	return SetFilePointerEx(file, zero, &pos, FILE_CURRENT) && !pos.QuadPart;
}

static HANDLE pin_source(HANDLE src, HANDLE dst, int64_t size)
{
	BY_HANDLE_FILE_INFORMATION from, to;
	HANDLE attrs, pin;
	wchar_t fs[16];
	int ok;

	if (GetFileType(dst) != FILE_TYPE_DISK ||
	    !GetVolumeInformationByHandleW(src, NULL, 0, NULL, NULL, NULL,
					   fs, ARRAY_SIZE(fs)) ||
	    _wcsicmp(fs, L"ReFS") || !at_start(src) || !at_start(dst))
		return INVALID_HANDLE_VALUE;

	/* copy_file opens its destination write-only. Inspect that same
	 * object without requiring read access to its contents. */
	attrs = ReOpenFile(dst, FILE_READ_ATTRIBUTES, FILE_SHARE_READ |
			   FILE_SHARE_WRITE | FILE_SHARE_DELETE, 0);
	if (attrs == INVALID_HANDLE_VALUE)
		return INVALID_HANDLE_VALUE;
	ok = GetFileInformationByHandle(attrs, &to) &&
		!(to.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) &&
		!to.nFileSizeHigh && !to.nFileSizeLow;
	CloseHandle(attrs);
	if (!ok)
		return INVALID_HANDLE_VALUE;

	/* Git's original handle permits writes. Exclude writers on that
	 * object through the last byte of any fallback, even across renames. */
	pin = ReOpenFile(src, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, 0);
	if (pin == INVALID_HANDLE_VALUE)
		return INVALID_HANDLE_VALUE;
	if (!GetFileInformationByHandle(pin, &from) ||
	    (((uint64_t)from.nFileSizeHigh << 32) | from.nFileSizeLow) != (uint64_t)size ||
	    from.dwVolumeSerialNumber != to.dwVolumeSerialNumber ||
	    ((from.dwFileAttributes ^ to.dwFileAttributes) & FILE_ATTRIBUTE_INTEGRITY_STREAM)) {
		CloseHandle(pin);
		return INVALID_HANDLE_VALUE;
	}
	return pin;
}

static int finish_copy(int ifd, int ofd, int64_t size, int64_t cloned)
{
	HANDLE src = (HANDLE)_get_osfhandle(ifd);
	HANDLE dst = (HANDLE)_get_osfhandle(ofd);
	LARGE_INTEGER pos = { .QuadPart = cloned }, end;

	/* Discard preallocation beyond the verified prefix. A subsequent
	 * short read or failed write must not leave a zero-filled suffix. */
	if (cloned < size &&
	    (!GetFileSizeEx(dst, &end) || end.QuadPart != cloned) &&
	    !SetFileInformationByHandle(dst, FileEndOfFileInfo, &pos, sizeof(pos))) {
		errno = err_win_to_posix(GetLastError());
		return COPY_WRITE_ERROR;
	}
	if (cloned && !SetFilePointerEx(src, pos, NULL, FILE_BEGIN)) {
		errno = err_win_to_posix(GetLastError());
		return COPY_READ_ERROR;
	}
	if (cloned && !SetFilePointerEx(dst, pos, NULL, FILE_BEGIN)) {
		errno = err_win_to_posix(GetLastError());
		return COPY_WRITE_ERROR;
	}
	return cloned == size ? 0 : copy_fd(ifd, ofd);
}

int copy_file_fd(int ifd, int ofd)
{
	HANDLE src = (HANDLE)_get_osfhandle(ifd);
	HANDLE dst = (HANDLE)_get_osfhandle(ofd);
	FILE_STANDARD_INFO info;
	HANDLE pin;
	int64_t size, cloned = 0;
	int ret, saved_errno;

	if (GetFileType(src) != FILE_TYPE_DISK ||
	    !GetFileInformationByHandleEx(src, FileStandardInfo, &info, sizeof(info)) ||
	    info.Directory || info.EndOfFile.QuadPart < 65536 ||
	    !fastgit_cow_enabled())
		return copy_fd(ifd, ofd);

	size = info.EndOfFile.QuadPart;
	pin = pin_source(src, dst, size);
	if (pin == INVALID_HANDLE_VALUE)
		ret = copy_fd(ifd, ofd);
	else {
		cloned = fastgit_clone_prefix(pin, dst, size, NULL);
		ret = finish_copy(ifd, ofd, size, cloned);
	}
	saved_errno = errno;
	if (pin != INVALID_HANDLE_VALUE)
		CloseHandle(pin);
	trace2_data_intmax("fastgit", NULL, "cow/bytes", size);
	trace2_data_intmax("fastgit", NULL, "cow/cloned", cloned);
	errno = saved_errno;
	return ret;
}
