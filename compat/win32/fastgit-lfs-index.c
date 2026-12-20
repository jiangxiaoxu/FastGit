#define USE_THE_REPOSITORY_VARIABLE

#include "../../git-compat-util.h"
#include "../../abspath.h"
#include "../../hash.h"
#include "../../hex.h"
#include "../../object-file.h"
#include "../../read-cache-ll.h"
#include "../../repository.h"
#include "../../symlinks.h"
#include "../../trace2.h"
#include "fastgit.h"
#include "fastgit-lfs.h"

/* Bind a scan to Git's resolved destinations, not the index contents.
 * Unrelated entries may be staged while LFS is downloading. */
const char *fastgit_lfs_index_target(struct repository *repo)
{
	const char *paths[] = {
		repo_get_work_tree(repo), repo_get_git_dir(repo),
		repo_get_common_dir(repo)
	};
	const char *index, *sep;
	FILE_ID_INFO parent;
	int legacy;
	const struct git_hash_algo *algo = &hash_algos[GIT_HASH_SHA256];
	struct git_hash_ctx ctx;
	unsigned char digest[GIT_SHA256_RAWSZ];

	if (!paths[0])
		die("LFS index refresh requires a worktree");
	git_hash_init(&ctx, algo);
	for (size_t i = 0; i < ARRAY_SIZE(paths); i++) {
		const char *path = absolute_path(paths[i]);
		git_hash_update(&ctx, path, strlen(path) + 1);
	}
	/* Replacing an index is normal. Replacing its parent under the
	 * same pathname must not redirect a pending refresh. */
	index = absolute_path(repo_get_index_file(repo));
	sep = find_last_dir_sep(index);
	if (!sep || !fastgit_index_parent_id(index, sep - index, &parent, &legacy))
		die("cannot identify LFS index directory");
	git_hash_update(&ctx, index, strlen(index) + 1);
	git_hash_update(&ctx, &legacy, sizeof(legacy));
	git_hash_update(&ctx, &parent, sizeof(parent));
	git_hash_final(digest, &ctx);
	return hash_to_hex_algop(digest, algo);
}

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

int fastgit_lfs_index_next(struct fastgit_lfs_index *index,
			    const struct cache_entry *ce, struct stat *st)
{
	const struct lfs_index_slot *shared = &index->slots[index->line++ % LFS_INDEX_SLOTS];
	struct index_state *istate = the_repository->index;
	const char *path = ce->name;
	struct lfs_index_slot slot;
	FILE_ID_INFO id;
	wchar_t name[MAX_LONG_PATH];
	HANDLE file;
	int ok;

	if (__atomic_load_n(&shared->seq, __ATOMIC_ACQUIRE) != index->line)
		return 0;
	memcpy(&slot, shared, sizeof(slot));
	if (ce_stage(ce) || !S_ISREG(ce->ce_mode) ||
	    (ce->ce_flags & (CE_SKIP_WORKTREE | CE_VALID | CE_INTENT_TO_ADD)) ||
	    slot.size <= 0 ||
	    !verify_path(path, ce->ce_mode) || has_symlink_leading_path(path, ce_namelen(ce)) ||
	    !matches_pointer(ce, &slot) || !fastgit_lfs_plain_filter(istate, path) ||
	    xutftowcs_long_path(name, path) < 0)
		return 0;

	file = CreateFileW(name, FILE_READ_ATTRIBUTES, FILE_SHARE_READ |
			   FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
			   OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, NULL);
	if (file == INVALID_HANDLE_VALUE)
		return 0;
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
		return 0;
	index->hits++;
	index->bytes += slot.size;
	return 1;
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
