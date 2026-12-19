#define USE_THE_REPOSITORY_VARIABLE

#include "../../git-compat-util.h"
#include "../../hash.h"
#include "../../hex.h"
#include "../../object-file.h"
#include "../../read-cache-ll.h"
#include "../../repository.h"
#include "../../symlinks.h"
#include "../../trace2.h"
#include "fastgit.h"
#include "fastgit-lfs.h"

/* The matching Git LFS keeps its output open without write or delete
 * sharing. Each slot describes exactly one ordinary update-index stdin
 * line. The writer revokes the sequence before closing or reusing it. */
#define LFS_INDEX_SLOTS 4096
struct lfs_index_slot {
	uint64_t seq;
	FILE_ID_INFO id;
	int64_t size;
	unsigned char oid[GIT_SHA256_RAWSZ];
};

struct fastgit_lfs_index {
	HANDLE writer;
	const struct lfs_index_slot *slots;
	uint64_t line, hits, bytes;
};

static HANDLE open_writer(DWORD pid)
{
	wchar_t expected[MAX_LONG_PATH], image[MAX_LONG_PATH];
	DWORD size = ARRAY_SIZE(image);
	ULONG peer;
	HANDLE writer;

	if (!GetNamedPipeClientProcessId((HANDLE)_get_osfhandle(0), &peer) ||
	    peer != pid || !fastgit_runtime_path(expected, ARRAY_SIZE(expected),
						 L"\\ucrt64\\bin\\git-lfs.exe"))
		return NULL;
	writer = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
	if (!writer)
		return NULL;
	if (!QueryFullProcessImageNameW(writer, 0, image, &size) || _wcsicmp(expected, image)) {
		CloseHandle(writer);
		return NULL;
	}
	return writer;
}

struct fastgit_lfs_index *fastgit_lfs_index_begin(void)
{
	const char *request = getenv("FASTGIT_LFS_REFRESH");
	struct fastgit_lfs_index *index;
	const struct lfs_index_slot *slots;
	char *token, name[80];
	DWORD pid;
	HANDLE mapping, writer;

	(void)BUILD_ASSERT_OR_ZERO(sizeof(*slots) == 72);
	if (!request || !isdigit(*request) || !fastgit_lfs_capability("git-lfs filter-process"))
		return NULL;
	pid = strtoul(request, &token, 10);
	if (!pid || *token++ != ':' || strlen(token) != 32 ||
	    strspn(token, "0123456789abcdef") != 32)
		return NULL;
	writer = open_writer(pid);
	if (!writer)
		return NULL;
	xsnprintf(name, sizeof(name), "Local\\FastGit-LFS-v1-%s", token);
	mapping = OpenFileMappingA(FILE_MAP_READ, FALSE, name);
	slots = mapping ? MapViewOfFile(mapping, FILE_MAP_READ, 0, 0,
					sizeof(*slots) * LFS_INDEX_SLOTS) : NULL;
	if (mapping)
		CloseHandle(mapping);
	if (!slots) {
		CloseHandle(writer);
		return NULL;
	}
	CALLOC_ARRAY(index, 1);
	index->writer = writer;
	index->slots = slots;
	return index;
}

/* Only the canonical pointer can replace the clean filter's output.
 * Compare its Git blob ID in this repository's object format. */
static int matches_pointer(const struct cache_entry *ce, const struct lfs_index_slot *slot)
{
	char hex[GIT_SHA256_HEXSZ + 1], pointer[160];
	struct object_id blob;
	int len;

	hash_to_hex_algop_r(hex, slot->oid, &hash_algos[GIT_HASH_SHA256]);
	len = xsnprintf(pointer, sizeof(pointer),
			"version https://git-lfs.github.com/spec/v1\noid sha256:%s\nsize %" PRId64 "\n",
			hex, slot->size);
	hash_object_file(the_hash_algo, pointer, len, OBJ_BLOB, &blob);
	return oideq(&blob, &ce->oid);
}

const struct cache_entry *fastgit_lfs_index_next(struct fastgit_lfs_index *index,
						const char *path, struct stat *st)
{
	const struct lfs_index_slot *shared = &index->slots[index->line++ % LFS_INDEX_SLOTS];
	struct index_state *istate = the_repository->index;
	const struct cache_entry *ce;
	struct lfs_index_slot slot;
	FILE_ID_INFO id;
	wchar_t name[MAX_LONG_PATH];
	HANDLE file;
	int pos, ok, len;

	if (__atomic_load_n(&shared->seq, __ATOMIC_ACQUIRE) != index->line)
		return NULL;
	memcpy(&slot, shared, sizeof(slot));
	len = strlen(path);
	pos = index_name_pos(istate, path, len);
	if (pos < 0)
		return NULL;
	ce = istate->cache[pos];
	if (ce_stage(ce) || !S_ISREG(ce->ce_mode) ||
	    (ce->ce_flags & (CE_SKIP_WORKTREE | CE_VALID | CE_INTENT_TO_ADD)) ||
	    slot.size <= 0 ||
	    !verify_path(path, ce->ce_mode) || has_symlink_leading_path(path, len) ||
	    !matches_pointer(ce, &slot) || !fastgit_lfs_plain_filter(istate, path) ||
	    xutftowcs_long_path(name, path) < 0)
		return NULL;

	file = CreateFileW(name, FILE_READ_ATTRIBUTES, FILE_SHARE_READ |
			   FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
			   OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, NULL);
	if (file == INVALID_HANDLE_VALUE)
		return NULL;
	ok = GetFileInformationByHandleEx(file, FileIdInfo, &id, sizeof(id)) &&
		!memcmp(&id, &slot.id, sizeof(id)) &&
		!mingw_get_file_info_by_handle(file, st) &&
		S_ISREG(st->st_mode) && st->st_size == slot.size;
	CloseHandle(file);
	/* A changed generation or a dead writer breaks continuity, even if
	 * an intervening same-size write left both timestamps unchanged. */
	__atomic_thread_fence(__ATOMIC_ACQUIRE);
	if (!ok || __atomic_load_n(&shared->seq, __ATOMIC_ACQUIRE) != index->line ||
	    WaitForSingleObject(index->writer, 0) != WAIT_TIMEOUT)
		return NULL;
	index->hits++;
	index->bytes += slot.size;
	return ce;
}

void fastgit_lfs_index_end(struct fastgit_lfs_index *index)
{
	if (!index)
		return;
	trace2_data_intmax("fastgit", the_repository, "lfs/index_lines", index->line);
	trace2_data_intmax("fastgit", the_repository, "lfs/index_verified", index->hits);
	trace2_data_intmax("fastgit", the_repository, "lfs/index_bytes", index->bytes);
	UnmapViewOfFile(index->slots);
	CloseHandle(index->writer);
	free(index);
}
