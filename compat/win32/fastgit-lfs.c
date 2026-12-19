#define USE_THE_REPOSITORY_VARIABLE

#include "../../git-compat-util.h"
#include "../../config.h"
#include "../../hash.h"
#include "../../pkt-line.h"
#include "../../repository.h"
#include "../../run-command.h"
#include "../../trace.h"
#include "fastgit.h"
#include "fastgit-lfs.h"
#include <winioctl.h>

/* fastgit-file-v1: 24 little-endian bytes, ':', decimal int64, NUL. */
#define ID_HEX_LEN (2 * sizeof(FILE_ID_INFO))
#define TOKEN_SIZE (ID_HEX_LEN + 1 + 19 + 1)
static const char hex[] = "0123456789abcdef";

const char *fastgit_lfs_capability(const char *cmd)
{
	const char *bypass = getenv("FASTGIT_BYPASS");
	const char *cow = getenv("FASTGIT_LFS_COW");

	/* Internal disk checks must avoid IPC but can still clone files. */
	if ((bypass && *bypass && strcmp(bypass, "client")) ||
	    (cow && !strcmp(cow, "0")) ||
	    strcmp(cmd, "git-lfs filter-process"))
		return NULL;
	return "fastgit-file-v1";
}

static int64_t file_token(HANDLE file, char *token)
{
	FILE_STANDARD_INFO info;
	FILE_ID_INFO id;
	const unsigned char *bytes = (const unsigned char *)&id;
	wchar_t fs[16];

	if (GetFileType(file) != FILE_TYPE_DISK ||
	    !GetFileInformationByHandleEx(file, FileStandardInfo, &info,
					  sizeof(info)) ||
	    info.Directory || info.EndOfFile.QuadPart <= 0 ||
	    !GetVolumeInformationByHandleW(file, NULL, 0, NULL, NULL, NULL,
					   fs, ARRAY_SIZE(fs)) ||
	    _wcsicmp(fs, L"ReFS") ||
	    !GetFileInformationByHandleEx(file, FileIdInfo, &id, sizeof(id)))
		return 0;

	for (size_t i = 0; i < sizeof(id); i++) {
		token[2 * i] = hex[bytes[i] >> 4];
		token[2 * i + 1] = hex[bytes[i] & 15];
	}
	xsnprintf(token + ID_HEX_LEN, TOKEN_SIZE - ID_HEX_LEN, ":%" PRId64,
		  (int64_t)info.EndOfFile.QuadPart);
	return info.EndOfFile.QuadPart;
}

/*
 * A named stream can have the same file ID and size as the default
 * stream. FileNameInfo is volume-relative, without a drive letter.
 */
static int unnamed_stream(HANDLE src)
{
	const DWORD capacity = MAX_LONG_PATH * sizeof(WCHAR);
	const DWORD size = offsetof(FILE_NAME_INFO, FileName) + capacity;
	FILE_NAME_INFO *name = xmalloc(size);
	int ok = GetFileInformationByHandleEx(src, FileNameInfo, name, size) &&
		name->FileNameLength && name->FileNameLength <= capacity &&
		!(name->FileNameLength % sizeof(WCHAR)) &&
		!wmemchr(name->FileName, L':',
			 name->FileNameLength / sizeof(WCHAR));

	free(name);
	return ok;
}

#define LFS_READ_OPTIONS (PACKET_READ_GENTLE_ON_EOF | \
			  PACKET_READ_GENTLE_ON_READ_ERROR)

/*
 * File requests require one complete text status and a real flush.
 * An empty list must never inherit success from the preceding phase.
 */
int fastgit_lfs_read_status(int fd, struct strbuf *status)
{
	struct packet_reader reader;
	const char *value;

	strbuf_reset(status);
	packet_reader_init(&reader, fd, NULL, 0,
			   LFS_READ_OPTIONS | PACKET_READ_CHOMP_NEWLINE);
	if (packet_reader_read(&reader) != PACKET_READ_NORMAL ||
	    memchr(reader.line, '\0', reader.pktlen) ||
	    !skip_prefix(reader.line, "status=", &value) ||
	    !*value || strpbrk(value, "\r\n"))
		return -1;
	strbuf_addstr(status, value);
	if (packet_reader_read(&reader) != PACKET_READ_FLUSH) {
		strbuf_reset(status);
		return -1;
	}
	return 0;
}

int fastgit_lfs_flush_headers(struct child_process *process, int *fd,
			      size_t *mapped_len,
			      const struct fastgit_lfs_file *dest)
{
	struct strbuf status = STRBUF_INIT;
	LARGE_INTEGER pos, zero = { 0 };
	char token[TOKEN_SIZE];
	HANDLE src;
	int64_t size;
	int err;

	if (dest) {
		/* Diff and merge inputs also accept handles, but must honor skip. */
		if (packet_write_fmt_gently(process->in,
					    "fastgit-destination=1\n") ||
		    (dest->checkout && packet_write_fmt_gently(process->in,
							       "fastgit-checkout=1\n")) ||
		    packet_flush_gently(process->in))
			return -1;
		return 1;
	}

	/* Redirected stdin may share its file offset with the caller. */
	if (*fd <= STDIN_FILENO)
		return packet_flush_gently(process->in);
	src = (HANDLE)_get_osfhandle(*fd);
	size = file_token(src, token);
	if (!size || (mapped_len && (uint64_t)size != *mapped_len) ||
	    !SetFilePointerEx(src, zero, &pos, FILE_CURRENT) || pos.QuadPart ||
	    !unnamed_stream(src))
		return packet_flush_gently(process->in);

	/* Decide before sending any data. Never replay a filter request. */
	if (packet_write_fmt_gently(process->in, "fastgit-source=%s\n",
				    token) ||
	    (fastgit_lfs_preview && size >= 1024 * 1024 &&
	     packet_write_fmt_gently(process->in, "fastgit-preview=1\n")) ||
	    packet_flush_gently(process->in))
		return -1;
	err = fastgit_lfs_read_status(process->out, &status);
	if (!err) {
		if (!strcmp(status.buf, "fastgit-file")) {
			*fd = -1; /* Send the empty body. The caller owns fd. */
			if (mapped_len)
				*mapped_len = 0;
		} else if (strcmp(status.buf, "fastgit-stream"))
			err = -1;
		if (!err)
			trace_printf("fastgit-lfs: clean %s\n",
				     *fd < 0 ? "file" : "stream");
	}
	strbuf_release(&status);
	return err ? -1 : 1;
}

int fastgit_lfs_store(struct strbuf *path)
{
	const char *storage;
	int drive;

	/*
	 * Match git-lfs fs.New without expanding config as a pathname.
	 * An ambiguous location falls back to the ordinary filter stream.
	 */
	if (repo_config_get_value(the_repository, "lfs.storage", &storage))
		storage = "lfs";
	if (!storage || !*storage || *storage == '~' || is_dir_sep(*storage))
		return 0;
	drive = has_dos_drive_prefix(storage);
	if ((drive && (drive != 2 || !isalpha(*storage) ||
		       !is_dir_sep(storage[drive]))) ||
	    strchr(storage + drive, ':'))
		return 0;
	if (!drive)
		strbuf_addf(path, "%s/", repo_get_common_dir(the_repository));
	strbuf_addf(path, "%s/objects/", storage);
	return 1;
}

/* This is deliberately a subset of the Git LFS pointer grammar. Every
 * other input, including an extension or a delayed retry, stays with LFS. */
const char *fastgit_lfs_pointer(const char *src, size_t len, int64_t *size)
{
	static const char header[] = "version https://git-lfs.github.com/spec/v1\noid sha256:";
	static const char empty[] = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
	const size_t fixed = sizeof(header) - 1 + GIT_SHA256_HEXSZ + 6;
	const char *oid, *p;
	int64_t n = 0;

	if (!src || len < fixed + 2 || len > fixed + 20 ||
	    memcmp(src, header, sizeof(header) - 1) || src[len - 1] != '\n' ||
	    memcmp(src + fixed - 6, "\nsize ", 6))
		return NULL;
	oid = src + sizeof(header) - 1;
	if (strspn(oid, hex) != GIT_SHA256_HEXSZ ||
	    !memcmp(oid, empty, GIT_SHA256_HEXSZ))
		return NULL;
	p = src + fixed;
	if (*p == '0')
		return NULL;
	for (; p != src + len - 1; p++) {
		if (*p < '0' || *p > '9' || n > (INT64_MAX - (*p - '0')) / 10)
			return NULL;
		n = n * 10 + (*p - '0');
	}
	*size = n;
	return oid;
}

HANDLE fastgit_lfs_open_object(const char *oid)
{
	struct strbuf path = STRBUF_INIT;
	wchar_t name[MAX_LONG_PATH];
	DWORD share = FILE_SHARE_READ | FILE_SHARE_DELETE;
	HANDLE src = INVALID_HANDLE_VALUE;

	if (!fastgit_lfs_store(&path))
		return INVALID_HANDLE_VALUE;
	strbuf_addf(&path, "%.2s/%.2s/%.64s", oid, oid + 2, oid);
	if (xutftowcs_long_path(name, path.buf) >= 0)
		src = CreateFileW(name, GENERIC_READ, share, NULL,
				  OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN,
				  NULL);
	strbuf_release(&path);
	return src;
}

static void open_offer(const char *offer, struct fastgit_lfs_file *file)
{
	char token[TOKEN_SIZE];
	HANDLE src;
	int64_t size;

	/* Never open a pathname supplied by the filter. */
	if (strspn(offer, hex) != GIT_SHA256_HEXSZ ||
	    offer[GIT_SHA256_HEXSZ] != ':')
		return;
	src = fastgit_lfs_open_object(offer);
	if (src == INVALID_HANDLE_VALUE)
		return;

	/*
	 * Compare the canonical token on the handle we will actually read.
	 * A rename cannot redirect it and writers cannot change its bytes.
	 */
	size = file_token(src, token);
	if (!size || strcmp(offer + GIT_SHA256_HEXSZ + 1, token)) {
		CloseHandle(src);
		return;
	}
	file->handle = src;
	file->size = size;
}

void fastgit_lfs_release(struct fastgit_lfs_file *file)
{
	if (file->handle) {
		CloseHandle(file->handle);
		file->handle = NULL;
	}
}

static int read_body_and_status(int fd, struct strbuf *body,
				struct strbuf *status, int require_empty)
{
	for (;;) {
		int len;
		enum packet_read_status kind;

		strbuf_grow(body, LARGE_PACKET_DATA_MAX);
		kind = packet_read_with_status(fd, NULL, NULL,
					       body->buf + body->len,
					       LARGE_PACKET_DATA_MAX + 1,
					       &len, LFS_READ_OPTIONS);
		if (kind == PACKET_READ_FLUSH)
			return fastgit_lfs_read_status(fd, status);
		if (kind != PACKET_READ_NORMAL || !len || require_empty)
			return -1;
		strbuf_setlen(body, body->len + len);
	}
}

int fastgit_lfs_receive(struct child_process *process,
			struct fastgit_lfs_file *dest,
			struct strbuf *body, struct strbuf *status)
{
	struct fastgit_lfs_file file = { 0 };
	const char *offer;

	if (read_body_and_status(process->out, body, status, 0))
		return -1;
	if (!dest || !skip_prefix(status->buf, "fastgit-offer:", &offer))
		return strcmp(status->buf, "success");
	if (body->len)
		return -1;
	open_offer(offer, &file);
	trace_printf("fastgit-lfs: smudge %s\n",
		     file.handle ? "file" : "stream");

	/*
	 * Both replies are followed by a body and a final success or error.
	 * Do not expose an open file to checkout until both are complete.
	 */
	if (packet_write_fmt_gently(process->in, "status=fastgit-%s\n",
				    file.handle ? "file" : "stream") ||
	    packet_flush_gently(process->in) ||
	    read_body_and_status(process->out, body, status, !!file.handle) ||
	    strcmp(status->buf, "success")) {
		fastgit_lfs_release(&file);
		return -1;
	}
	*dest = file;
	return 0;
}

static int64_t clone_prefix(HANDLE dst, const struct fastgit_lfs_file *file,
			    HANDLE lanes)
{
	DUPLICATE_EXTENTS_DATA range = { .FileHandle = file->handle };
	LARGE_INTEGER end = { .QuadPart = file->size };
	FILE_BASIC_INFO info;
	int64_t offset = 0, limit = file->size;
	int tried_64k = 0;
	DWORD bytes;

	/* ReFS can clone the last partial cluster when both EOFs match.
	 * Preserve sparse allocation before extending the new file. */
	if (GetFileInformationByHandleEx(file->handle, FileBasicInfo, &info,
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
			} else if (offset + len > file->size)
				limit = file->size & ~4095LL;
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
	return offset > file->size ? file->size : offset;
}

int fastgit_lfs_write_bounded(const struct fastgit_lfs_file *file, int fd,
			      HANDLE lanes, int64_t *cloned)
{
	HANDLE dst = (HANDLE)_get_osfhandle(fd);
	LARGE_INTEGER pos = { .QuadPart = clone_prefix(dst, file, lanes) };
	int64_t left = file->size - pos.QuadPart;
	char buf[65536];

	*cloned = pos.QuadPart;
	if (!left)
		return 0;
	/*
	 * Copy the unaligned tail, or everything after a failed extent.
	 * The destination is a newly created, exclusive checkout file.
	 */
	if (!SetFilePointerEx(file->handle, pos, NULL, FILE_BEGIN) ||
	    !SetFilePointerEx(dst, pos, NULL, FILE_BEGIN))
		goto win_error;
	while (left) {
		DWORD got, want = left > (int64_t)sizeof(buf) ?
			sizeof(buf) : (DWORD)left;
		if (!ReadFile(file->handle, buf, want, &got, NULL))
			goto win_error;
		if (!got) {
			errno = EIO;
			return -1;
		}
		if (write_in_full(fd, buf, got) < 0)
			return -1;
		left -= got;
	}
	return 0;

win_error:
	errno = err_win_to_posix(GetLastError());
	return -1;
}

int fastgit_lfs_write(const struct fastgit_lfs_file *file, int fd)
{
	int64_t cloned;
	int ret = fastgit_lfs_write_bounded(file, fd, NULL, &cloned);

	trace_printf("fastgit-lfs: checkout cloned=%" PRId64 " size=%" PRId64
		     "\n", cloned, file->size);
	return ret;
}
