#include "../../git-compat-util.h"
#include "../../abspath.h"
#include "../../config.h"
#include "../../environment.h"
#include "../../fsmonitor-settings.h"
#include "../../hash.h"
#include "../../lockfile.h"
#include "../../path.h"
#include "../../read-cache-ll.h"
#include "../../repository.h"
#include "../../strbuf.h"
#include "../../trace.h"
#include "../../trace2.h"
#include "fastgit.h"
#include "lazyload.h"

/* NativeCache.cs reads this version from the descriptor Git mapped.
 * A path or trailing checksum alone is not a generation (index.skipHash). */
struct index_version {
	FILE_ID_INFO file;
	int64_t changed, written, length;
	int32_t entries, rawsz;
	unsigned char digest[GIT_SHA256_RAWSZ];
};

struct cache_reply {
	unsigned char token[16];
	unsigned char *block;
	int32_t len, dirty_len, hit, refs;
	uint64_t worktree_volume;
};

typedef int (__cdecl *prepare_fn)(const wchar_t *, int, const char **,
				  int, const char **);
typedef int (__cdecl *before_write_fn)(char *, int, const char *, const char *);
typedef int (__cdecl *digest_fn)(const void *, int, unsigned char *);
typedef int (__cdecl *begin_fn)(const char *, const char *, const char *,
				const char *, const struct index_version *, int,
				const void *, int, struct cache_reply *);
typedef int (__cdecl *publish_fn)(const char *, const unsigned char *,
				  const void *, int, const void *, int,
				  uint64_t, uint64_t);
typedef void (__cdecl *free_fn)(const void *);
typedef int (__cdecl *try_index_fn)(void *);
typedef int (__cdecl *lock_index_fn)(const char *, try_index_fn, void *);
typedef void (__cdecl *recheck_fn)(char *, int);
typedef void (__cdecl *published_fn)(void);
static before_write_fn before_write;
static digest_fn index_digest;
static begin_fn cache_begin;
static publish_fn cache_publish;
static free_fn cache_free;
static const char *lookup_name;
static lock_index_fn lock_index;
static published_fn published;
static recheck_fn recheck;
static enum { WRITER_NONE, WRITER_AT_SETUP, WRITER_IN_BUILTIN } writer;
static int bypassed;
static HANDLE index_protocol;
static struct index_state *bound;
static struct index_version version;
static HANDLE index_read = INVALID_HANDLE_VALUE;
int fastgit_active;
int fastgit_lfs_preview;
int fastgit_writer_hints_enabled;
/* Reserve the hint buffer only for writers. Leave a final NUL even
 * when the client uses the entire capacity. See WriterHints.cs. */
#define WRITER_HINT_BYTES (4 * 1024 * 1024)
/* add and merge can run without a client. stash can still ask for a
 * full recheck ("/") in that case, so keep a writable empty list. */
static char no_writer_hints[2];
char *fastgit_dirty_paths = no_writer_hints;

static HANDLE index_event(const char *name)
{
	HANDLE event = CreateEventA(NULL, TRUE, TRUE, name);

	/* An observer can still have the previous event open. */
	if (event && GetLastError() == ERROR_ALREADY_EXISTS &&
	    !SetEvent(event)) {
		CloseHandle(event);
		return NULL;
	}
	return event;
}

/* Match DaemonProcess.Start. Zero leaves the Windows priority alone. */
static DWORD fastgit_priority(void)
{
	const char *value = getenv("FASTGIT_PRIORITY");

	if (!value)
		return 0;
	if (!strcasecmp(value, "normal"))
		return NORMAL_PRIORITY_CLASS;
	if (!strcasecmp(value, "above-normal"))
		return ABOVE_NORMAL_PRIORITY_CLASS;
	if (!strcasecmp(value, "high"))
		return HIGH_PRIORITY_CLASS;
	return 0;
}

static void restrict_to_efficiency_cores(void)
{
	SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX cores[MAXIMUM_PROC_PER_GROUP];
	DWORD size = sizeof(cores);
	BYTE lowest = UCHAR_MAX, highest = 0;
	DWORD_PTR mask = 0, allowed, system_mask;
	HANDLE process = GetCurrentProcess();

	/* A process affinity mask can only describe a single group. */
	if (GetActiveProcessorGroupCount() != 1 ||
	    !GetLogicalProcessorInformationEx(RelationProcessorCore,
					      cores, &size))
		return;

	/* Find the lowest class across all cores, even excluded ones. */
	for (DWORD offset = 0; offset < size; ) {
		const SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX *entry =
			(void *)((char *)cores + offset);
		const PROCESSOR_RELATIONSHIP *core = &entry->Processor;

		if (core->GroupCount != 1 || core->GroupMask[0].Group)
			return;
		if (core->EfficiencyClass < lowest) {
			lowest = core->EfficiencyClass;
			mask = 0;
		}
		if (core->EfficiencyClass == lowest)
			mask |= core->GroupMask[0].Mask;
		if (core->EfficiencyClass > highest)
			highest = core->EfficiencyClass;
		offset += entry->Size;
	}

	if (lowest >= highest ||
	    !GetProcessAffinityMask(process, &allowed, &system_mask))
		return;
	mask &= allowed;
	if (mask && mask != allowed)
		SetProcessAffinityMask(process, mask);
}

void fastgit_initialize(void)
{
	const char *bypass = getenv("FASTGIT_BYPASS");
	const char *affinity = getenv("FASTGIT_AFFINITY");
	DWORD priority = fastgit_priority();
	char name[64];

	/* A restricted job may decline the request. Git can still run. */
	if (affinity && skip_iprefix(affinity, "efficiency", &affinity) &&
	    !*affinity)
		restrict_to_efficiency_cores();
	if (priority)
		SetPriorityClass(GetCurrentProcess(), priority);
	bypassed = bypass && *bypass;

	/*
	 * A bypassed Git skips the client, including waiting and recovery.
	 * Keep its index transactions visible to other processes, just as
	 * for aliases and native commands that never load the client.
	 */
	snprintf(name, sizeof(name), "Local\\FastGit.index-protocol.v1.%lu",
		 GetCurrentProcessId());
	index_protocol = index_event(name);
}

int fastgit_index_parent_id(const char *path, int len, FILE_ID_INFO *id, int *legacy)
{
	wchar_t parent[MAX_LONG_PATH];
	DWORD share = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
	int root = offset_1st_component(path);
	HANDLE dir;
	BOOL ok;

	if (len < root)
		len = root;
	if (xutftowcs_path_ex(parent, path, MAX_LONG_PATH, len, MAX_PATH,
			      are_long_paths_enabled()) < 0)
		return 0;
	dir = CreateFileW(parent, 0, share, NULL, OPEN_EXISTING,
			  FILE_FLAG_BACKUP_SEMANTICS, NULL);
	if (dir == INVALID_HANDLE_VALUE)
		return 0;
	ok = GetFileInformationByHandleEx(dir, FileIdInfo, id, sizeof(*id));
	/* Owner events require a full ID. LFS can distinguish a legacy ID
	 * on a filesystem that does not implement FileIdInfo. */
	if (legacy) {
		DWORD error = ok ? ERROR_SUCCESS : GetLastError();

		*legacy = 0;
		if (error == ERROR_INVALID_PARAMETER || error == ERROR_INVALID_FUNCTION ||
		    error == ERROR_NOT_SUPPORTED) {
			BY_HANDLE_FILE_INFORMATION info;

			if (GetFileInformationByHandle(dir, &info)) {
				uint64_t file = ((uint64_t)info.nFileIndexHigh << 32) |
						info.nFileIndexLow;
				memset(id, 0, sizeof(*id));
				id->VolumeSerialNumber = info.dwVolumeSerialNumber;
				memcpy(id->FileId.Identifier, &file, sizeof(file));
				*legacy = 1;
				ok = TRUE;
			}
		}
	}
	CloseHandle(dir);
	return ok;
}

static HANDLE index_owner_event(const char *path, int len)
{
	FILE_ID_INFO id;
	uint64_t halves[2];
	char name[96];

	if (!fastgit_index_parent_id(path, len, &id, NULL))
		return NULL;

	/* Match FileIdentity's little-endian UInt128 on Windows. */
	memcpy(halves, id.FileId.Identifier, sizeof(halves));
	snprintf(name, sizeof(name), "Local\\FastGit.index-owner.v1."
		 "%016" PRIX64 ".%016" PRIX64 "%016" PRIX64,
		 (uint64_t)id.VolumeSerialNumber, halves[1], halves[0]);
	return index_event(name);
}

HANDLE fastgit_index_owner(const char *path)
{
	const char *sep;
	HANDLE owner;
	int saved_errno = errno;

	if (!index_protocol)
		return NULL;
	sep = find_last_dir_sep(path);
	/* A hook can edit the pending index even if its parent exits. */
	if (!sep || (strcasecmp(sep + 1, "index.lock") &&
		     strcasecmp(sep + 1, "index.lock.lock")))
		return NULL;

	/* A child can replace the lock file before the parent commits it. */
	owner = index_owner_event(path, sep - path);
	if (!owner) {
		/* Fall back to the checks for an unmodified Git process. */
		ResetEvent(index_protocol);
		CloseHandle(index_protocol);
		index_protocol = NULL;
	}
	errno = saved_errno;
	return owner;
}

static const char *candidate_name(const char *cmd)
{
	/* Include the index writers gated by FastGit's IndexLock.MayWrite. */
	static const char * const commands[] = {
		"status", "ls-files", "diff", "diff-files", "diff-index",
		"update-index", "fastgit", "add", "stage", "rm", "mv", "apply",
		"stash", "restore", "reset", "commit", "checkout", "switch",
		"read-tree", "merge", "rebase", "cherry-pick", "revert",
		"pull", "am", "checkout-index", "sparse-checkout", "write-tree",
		"merge-recursive", "merge-recursive-ours", "merge-recursive-theirs",
		"merge-subtree", "rev-parse", "cat-file", "show"
	};

	/* Match handle_builtin() before Git strips the executable suffix. */
	for (size_t i = 0; i < ARRAY_SIZE(commands); i++) {
		const char *tail;
		if (skip_prefix(cmd, commands[i], &tail) &&
		    (!*tail || !strcmp(tail, STRIP_EXTENSION)))
			return commands[i];
	}
	return NULL;
}

/* A batch or a range must keep Git's single in-process index snapshot.
 * Text conversion can resolve the object again and consult attributes. */
static int single_index_object(const char *cmd, int argc, const char **argv)
{
	const char *path;

	if (argc < 2 || !skip_prefix(argv[argc - 1], ":", &path))
		return 0;
	if (path[0] >= '0' && path[0] <= '3' && path[1] == ':')
		path += 2;
	if (!*path || *path == '/' || strchr(path, ':'))
		return 0;
	if (!strcmp(cmd, "cat-file"))
		return argc == 3 && (!strcmp(argv[1], "-p") ||
				     !strcmp(argv[1], "-e") ||
				     !strcmp(argv[1], "-t") ||
				     !strcmp(argv[1], "-s") ||
				     !strcmp(argv[1], "blob"));
	if (strstr(path, "..") || strchr(path, '^'))
		return 0;
	if (!strcmp(cmd, "show"))
		return argc == 2 || (argc == 3 && !strcmp(argv[1], "--no-textconv"));
	for (int i = 1; i < argc - 1; i++)
		if (strcmp(argv[i], "--verify") && strcmp(argv[i], "--quiet") &&
		    strcmp(argv[i], "-q") && strcmp(argv[i], "--short") &&
		    !starts_with(argv[i], "--short=") &&
		    !(i == argc - 2 && !strcmp(argv[i], "--end-of-options")))
			return 0;
	return 1;
}

int fastgit_runtime_path(wchar_t *path, DWORD capacity, const wchar_t *suffix)
{
	static const wchar_t * const directories[] = {
		L"\\ucrt64\\bin\\",
		L"\\ucrt64\\libexec\\git-core\\"
	};
	DWORD len = GetModuleFileNameW(NULL, path, capacity);
	const wchar_t *name;
	size_t name_len, size = wcslen(suffix) + 1;

	/* Never search PATH, the working tree or a custom GIT_EXEC_PATH. */
	if (!len || len >= capacity)
		return 0;
	name = wcsrchr(path, L'\\');
	if (!name || !name[1])
		return 0;
	name++;
	name_len = wcslen(name);
	/* Installed dashed builtins are hardlinks to the same git image. */
	if (_wcsicmp(name, L"git.exe") &&
	    (name_len < 8 || _wcsnicmp(name, L"git-", 4) ||
	     _wcsicmp(name + name_len - 4, L".exe")))
		return 0;

	for (size_t i = 0; i < ARRAY_SIZE(directories); i++) {
		size_t dir_len = wcslen(directories[i]);
		size_t suffix_len = dir_len + name_len;

		if (len <= suffix_len ||
		    _wcsnicmp(path + len - suffix_len, directories[i], dir_len))
			continue;
		if (len - suffix_len + size > capacity)
			return 0;
		wmemcpy(path + len - suffix_len, suffix, size);
		return 1;
	}
	return 0;
}

static HMODULE load_client(wchar_t *path, DWORD capacity)
{
	if (!fastgit_runtime_path(path, capacity,
				  L"\\ucrt64\\bin\\fastgit-client.dll"))
		return NULL;
	return LoadLibraryExW(path, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR |
			      LOAD_LIBRARY_SEARCH_SYSTEM32);
}

int fastgit_prepare(int global_argc, const char **global_argv,
		    int argc, const char **argv, int allow_client)
{
	static wchar_t path[MAX_LONG_PATH];
	int management, kind, index_query, reader, native_options;
	const char *original = argv[0], *cmd;
	HMODULE module;
	prepare_fn prepare;

	if (bypassed || !(cmd = candidate_name(original)))
		return -1;
	index_query = !strcmp(cmd, "show") || !strcmp(cmd, "rev-parse") ||
		!strcmp(cmd, "cat-file");
	if (index_query && !single_index_object(cmd, argc, argv))
		return -1;
	reader = index_query || !strcmp(cmd, "status") || !strcmp(cmd, "ls-files") ||
		!strcmp(cmd, "diff") || !strcmp(cmd, "diff-files") ||
		!strcmp(cmd, "diff-index");
	fastgit_lfs_preview = reader && !index_query;
	if (!strcmp(cmd, "checkout-index")) {
		int i;

		/* Keep the normal read and diagnostic order when no option
		 * can request an index update. Git makes the final decision. */
		for (i = 1; i < argc; i++) {
			const char *arg = argv[i];
			if (arg[0] == '-' && (arg[1] == '-' ?
			    arg[2] && starts_with("index", arg + 2) :
			    strchr(arg + 1, 'u') != NULL))
				break;
		}
		if (i == argc)
			return -1;
	}
	fastgit_active = !index_query;
	/* Effective read options come from Git after repository setup. */
	if (!allow_client && !reader)
		return -1;
	if (reader && (getenv("GIT_INDEX_FILE") || getenv("GIT_DIR") ||
		       getenv("GIT_WORK_TREE") || getenv("GIT_COMMON_DIR")))
		return -1;
	management = !strcmp(cmd, "fastgit");
	/* A filename or commit message can look like a help or dry-run
	 * option. Prepare only the name and let the builtin start the writer. */
	native_options = !strcmp(cmd, "add") || !strcmp(cmd, "stage") ||
		!strcmp(cmd, "rm") || !strcmp(cmd, "mv") ||
		!strcmp(cmd, "commit") || !strcmp(cmd, "checkout") ||
		!strcmp(cmd, "restore");
	if (native_options)
		argc = 1;
	if (!management) {
		for (int i = 1; i < argc && strcmp(argv[i], "--"); i++)
			if (!strcmp(argv[i], "-h") ||
			    !strcmp(argv[i], "--help") ||
			    !strcmp(argv[i], "--help-all"))
				return -1;
	}

	/* A NativeAOT library must stay loaded for the process lifetime. */
	module = load_client(path, ARRAY_SIZE(path));
	if (!module)
		return -1;
	prepare = (prepare_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_prepare_v3");
	if (!prepare)
		return -1;
	if (reader && prepare(path, 0, NULL, 0, NULL) != 1)
		return -1;
	if (reader || !strcmp(cmd, "update-index")) {
		/* The cache never sees the command, arguments or output streams. */
		index_digest = (digest_fn)(FARVOIDPROC)
			GetProcAddress(module, "fastgit_index_digest_v1");
		cache_publish = (publish_fn)(FARVOIDPROC)
			GetProcAddress(module, "fastgit_cache_publish_v2");
		cache_free = (free_fn)(FARVOIDPROC)
			GetProcAddress(module, "fastgit_cache_free_v1");
		if (cache_publish && cache_free && index_digest)
			cache_begin = (begin_fn)(FARVOIDPROC)
				GetProcAddress(module, "fastgit_cache_begin_v2");
	}
	if (reader) {
		if (index_query)
			lookup_name = argv[argc - 1];
		return -1;
	}
	/* Preserve the original spelling for Git's alias and help dispatch. */
	argv[0] = cmd;
	kind = prepare(path, global_argc, global_argv, argc, argv);
	argv[0] = original;
	if (management)
		return kind >= 256 && kind < 512 ? kind - 256 : -1;
	if (kind != 2) {
		cache_begin = NULL;
		return -1;
	}

	before_write = (before_write_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_before_write_v1");
	lock_index = (lock_index_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_lock_index_v1");
	recheck = (recheck_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_recheck_v1");
	published = (published_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_published_v1");
	if (before_write && lock_index && published && recheck)
		writer = native_options || !strcmp(cmd, "checkout-index") ||
			!strcmp(cmd, "apply") || !strcmp(cmd, "am") ||
			!strcmp(cmd, "rebase") ? WRITER_IN_BUILTIN : WRITER_AT_SETUP;
	return -1;
}

static int get_index_version(struct repository *repo, HANDLE file, int entries,
			     struct index_version *v)
{
	FILE_STANDARD_INFO info;
	FILE_BASIC_INFO basic;

	if (!GetFileInformationByHandleEx(file, FileIdInfo, &v->file, sizeof(v->file)) ||
	    !GetFileInformationByHandleEx(file, FileBasicInfo, &basic, sizeof(basic)) ||
	    !GetFileInformationByHandleEx(file, FileStandardInfo, &info, sizeof(info)) ||
	    info.DeletePending || info.Directory || info.NumberOfLinks != 1)
		return 0;
	v->changed = basic.ChangeTime.QuadPart;
	v->written = basic.LastWriteTime.QuadPart;
	v->length = info.EndOfFile.QuadPart;
	v->entries = entries;
	v->rawsz = repo->hash_algo->rawsz;
	return 1;
}

void fastgit_end_index(void)
{
	if (index_read != INVALID_HANDLE_VALUE) {
		CloseHandle(index_read);
		index_read = INVALID_HANDLE_VALUE;
	}
}

/* Permit Git's normal lockfile rename. Exclude in-place writers only
 * while hashing and decoding the mapping, never while running hooks. */
void fastgit_bind_index(struct index_state *istate, const char *path,
			int fd, unsigned int entries, const void *data, size_t len)
{
	int saved_errno = errno;
	struct repository *repo = istate->repo;

	bound = NULL;
	if (!cache_begin || fd < 0 || entries > INT_MAX || len > INT_MAX ||
	    !repo || repo->compat_hash_algo || !repo_get_work_tree(repo) ||
	    strcmp(repo_get_index_file(repo), path))
		return;
	index_read = ReOpenFile((HANDLE)_get_osfhandle(fd), GENERIC_READ,
				FILE_SHARE_READ | FILE_SHARE_DELETE, 0);
	if (index_read != INVALID_HANDLE_VALUE &&
	    get_index_version(repo, index_read, entries, &version) &&
	    version.length == (int64_t)len &&
	    index_digest(data, len, version.digest))
		bound = istate;
	errno = saved_errno;
}

/* A status refresh takes its optional lock after reading the index.
 * With index.skipHash, two unrelated files have identical zero tails. */
int fastgit_verify_index(const struct index_state *istate, int fd)
{
	struct index_version current = { 0 };
	const void *data;
	int same;

	if (!cache_begin)
		return 1;
	if (bound != istate ||
	    !get_index_version(istate->repo, (HANDLE)_get_osfhandle(fd),
			       version.entries, &current) ||
	    memcmp(&current, &version, offsetof(struct index_version, digest)))
		return 0;
	data = xmmap_gently(NULL, current.length, PROT_READ, MAP_PRIVATE, fd, 0);
	if (data == MAP_FAILED)
		return 0;
	same = index_digest(data, current.length, current.digest) &&
		!memcmp(current.digest, version.digest, sizeof(current.digest));
	munmap((void *)data, current.length);
	return same;
}

int fastgit_cache_enabled(struct index_state *istate)
{
	return istate && bound == istate && istate->initialized &&
		!istate->split_index && !istate->sparse_index;
}

static int read_view(struct repository *repo, const struct index_version *v,
		     enum fastgit_cache_kind kind, const void *key, size_t key_len,
		     struct fastgit_view *view)
{
	const char *root = repo_get_work_tree(repo);
	struct cache_reply reply = { 0 };
	int saved_errno = errno;
	int ok = 0;

	(void)BUILD_ASSERT_OR_ZERO(sizeof(struct index_version) == 88);
	(void)BUILD_ASSERT_OR_ZERO(sizeof(struct cache_reply) == 48);
	if (!root || key_len > INT_MAX ||
	    !cache_begin(root, repo_get_git_dir(repo), repo_get_common_dir(repo),
			 repo_get_index_file(repo), v, kind, key, key_len, &reply))
		goto done;
	if ((unsigned int)reply.len > 64 * 1024 * 1024 ||
	    (unsigned int)reply.dirty_len > 16 * 1024 * 1024 ||
	    (!reply.block && (reply.len || reply.dirty_len)) ||
	    (reply.dirty_len && reply.block[reply.len + reply.dirty_len - 1])) {
		cache_free(reply.block);
		goto done;
	}
	view->kind = kind;
	view->root = root;
	view->data = reply.block;
	view->len = reply.len;
	view->dirty = reply.dirty_len ? (const char *)reply.block + reply.len : NULL;
	view->dirty_len = reply.dirty_len;
	view->hit = reply.hit;
	view->refs = reply.refs;
	/* Linked worktrees can keep their index on a different volume. */
	view->volume = reply.worktree_volume;
	memcpy(view->token, reply.token, sizeof(view->token));
	ok = 1;
done:
	errno = saved_errno;
	return ok;
}

int fastgit_cache_begin(struct index_state *istate, enum fastgit_cache_kind kind,
			const unsigned char *key, size_t key_len, struct fastgit_view *view)
{
	const char *phase = kind == FASTGIT_TRACKED ? "tracked-begin" : "directory-begin";
	int ok;

	if (!fastgit_cache_enabled(istate) ||
	    (kind == FASTGIT_TRACKED &&
	     istate->cache_nr != (unsigned int)version.entries))
		return 0;
	trace2_region_enter("fastgit", phase, istate->repo);
	ok = read_view(istate->repo, &version, kind, key, key_len, view);
	trace2_region_leave("fastgit", phase, istate->repo);
	if (!ok)
		return 0;
	if (kind == FASTGIT_DIRECTORY && view->dirty_len)
		trace2_data_intmax("fastgit", istate->repo, "directory/dirty_bytes", view->dirty_len);
	view->client_start = getnanotime();
	view->git_ns = 0;
	return 1;
}

int fastgit_cache_publish(struct fastgit_view *view, const void *data,
			  size_t len, const void *extra, size_t extra_len)
{
	const char *phase = view->kind == FASTGIT_TRACKED ? "tracked-publish" : "directory-publish";
	int saved_errno = errno;
	uint64_t client_ns = getnanotime() - view->client_start;
	int accepted;

	trace2_region_enter("fastgit", phase, NULL);
	accepted = len <= INT_MAX && extra_len <= INT_MAX &&
		cache_publish(view->root, view->token, data, len, extra, extra_len,
			      client_ns, view->git_ns);
	trace2_region_leave("fastgit", phase, NULL);
	if (view->git_ns <= client_ns) {
		const char *git = view->kind == FASTGIT_TRACKED ?
			"tracked/git_us" : "directory/git_us";
		const char *client = view->kind == FASTGIT_TRACKED ?
			"tracked/fastgit_client_us" : "directory/fastgit_client_us";

		trace2_data_intmax("fastgit", NULL, git, view->git_ns / 1000);
		trace2_data_intmax("fastgit", NULL, client, (client_ns - view->git_ns) / 1000);
	}
	errno = saved_errno;
	return accepted;
}

void fastgit_cache_release(struct fastgit_view *view)
{
	int saved_errno = errno;

	cache_free(view->data);
	memset(view, 0, sizeof(*view));
	errno = saved_errno;
}

void fastgit_seed_index(struct index_state *istate)
{
	struct fastgit_view view;

	if (fastgit_cache_enabled(istate) &&
	    read_view(istate->repo, &version, FASTGIT_SEED, NULL, 0, &view))
		fastgit_cache_release(&view);
}

int fastgit_lookup_index(struct repository *repo, const char *name,
			 const char *path, int stage, struct object_id *oid,
			 unsigned short *mode)
{
	struct index_version current = { 0 };
	struct fastgit_view view;
	struct strbuf key = STRBUF_INIT;
	const char *query = lookup_name;
	int saved_errno = errno;
	int fd, result = 0, threads;

	lookup_name = NULL;
	if (!query || !cache_begin || strcmp(name, query) || repo->compat_hash_algo ||
	    (repo->index && (repo->index->initialized || repo->index->cache)) ||
	    !repo_get_work_tree(repo) ||
	    !repo_config_get(repo, "core.usebuiltinfsmonitor") ||
	    fsm_settings__get_mode(repo) != FSMONITOR_MODE_DISABLED)
		return 0;
	fd = open(repo_get_index_file(repo), O_RDONLY);
	if (fd < 0)
		goto done;
	if (!get_index_version(repo, (HANDLE)_get_osfhandle(fd), -1, &current))
		goto close_file;
	strbuf_addch(&key, stage);
	strbuf_addstr(&key, path);
	if (read_view(repo, &current, FASTGIT_LOOKUP, key.buf, key.len, &view)) {
		if (view.hit && view.len == sizeof(uint32_t) + repo->hash_algo->rawsz) {
			uint32_t value;

			memcpy(&value, view.data, sizeof(value));
			if (value == 0100644 || value == 0100755 ||
			    value == 0120000 || value == 0160000) {
				repo_config_get_index_threads(repo, &threads);
				oidread(oid, view.data + sizeof(value), repo->hash_algo);
				*mode = value;
				result = 1;
			}
		}
		fastgit_cache_release(&view);
	}
	strbuf_release(&key);
close_file:
	close(fd);
done:
	errno = saved_errno;
	return result;
}

int fastgit_writer_pending(void)
{
	return writer && before_write && !getenv("GIT_PAGER_IN_USE");
}

void fastgit_before_builtin(struct repository *repo)
{
	if (writer == WRITER_AT_SETUP)
		fastgit_before_write(repo);
}

void fastgit_before_write(struct repository *repo)
{
	before_write_fn run = before_write;
	const char *root;
	int result;

	if (!fastgit_writer_pending())
		return;
	before_write = NULL;
	if (!(root = repo_get_work_tree(repo)))
		return;
	fastgit_dirty_paths = xcalloc(WRITER_HINT_BYTES + 1, 1);
	result = run(fastgit_dirty_paths, WRITER_HINT_BYTES,
		     root, repo_get_index_file(repo));
	if (result > 0 && result <= 255)
		exit(result);
	/* NativeClient.BeforeWrite opts in even when a recheck returns no paths. */
	fastgit_writer_hints_enabled = result == -2;
	/* A sequencer can publish conflicts even when the builtin fails. */
	if (result < 0)
		atexit(published);
}

void fastgit_recheck(void)
{
	if (writer && recheck && fastgit_dirty_paths != no_writer_hints)
		recheck(fastgit_dirty_paths, WRITER_HINT_BYTES);
}

struct index_attempt {
	struct repository *repo;
	struct lock_file *lock;
	int error;
};

/* The client orders attempts. Only Git can create the actual lock. */
static int __cdecl try_index(void *data)
{
	struct index_attempt *attempt = data;

	if (repo_hold_locked_index(attempt->repo, attempt->lock, 0) >= 0)
		return 0;
	attempt->error = errno;
	return errno == EEXIST ? 1 : -1;
}

/* Interactive add has no single early lock. Never queue its editor. */
void fastgit_wait_interactive(struct repository *repo)
{
	fastgit_before_write(repo);
	if (writer && lock_index) {
		const char *path = repo_get_index_file(repo);
		int status = lock_index(path, NULL, NULL);

		if (status > 0)
			exit(status);
		fastgit_recheck();
	}
}

/* Never retry a lock once the caller has read its index. */
void fastgit_lock_index_before_read(struct repository *repo,
				    struct lock_file *lock, int dry_run)
{
	if (!dry_run)
		fastgit_before_write(repo);
	if (!dry_run && writer && lock_index &&
	    (!repo->index || !repo->index->initialized)) {
		struct index_attempt attempt = { repo, lock, 0 };
		const char *path = repo_get_index_file(repo);
		int status = lock_index(path, try_index, &attempt);

		if (!status)
			return;
		if (status > 0)
			exit(status);
		if (attempt.error)
			unable_to_lock_die(path, attempt.error);
	}
	repo_hold_locked_index(repo, lock, LOCK_DIE_ON_ERROR);
}
