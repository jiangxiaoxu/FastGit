#include "../../git-compat-util.h"
#include "../../abspath.h"
#include "../../config.h"
#include "../../dir.h"
#include "../../environment.h"
#include "../../fsmonitor-settings.h"
#include "../../hash.h"
#include "../../lockfile.h"
#include "../../path.h"
#include "../../pathspec.h"
#include "../../preload-index.h"
#include "../../read-cache-ll.h"
#include "../../repository.h"
#include "../../setup.h"
#include "../../strbuf.h"
#include "../../trace.h"
#include "../../trace2.h"
#include "../../wt-status.h"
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
	unsigned char *recheck;
	const uint32_t *gate;
};

/* Same-build diagnostics only. A missing phase is distinct from zero work. */
struct fastgit_command_activity {
	uint64_t elapsed_ns, begin_ns, publish_ns;
	int32_t tracked_hits, tracked_checked, preload_lstat, refresh_lstat;
	int32_t directories_visited, directory_hit;
	struct fastgit_fill directory;
	uint64_t preload_ns;
	int32_t preload_routes, limited_scans;
	uint64_t main_thread_cpu_ns, directory_warning_ns;
	int32_t directory_open_warnings, tracked_late_hits, diff_pathspec_items;
	uint32_t diff_pathspec_flags;
};

typedef void (__cdecl *activity_fn)(const char *, const struct fastgit_command_activity *);
typedef int (__cdecl *prepare_fn)(const wchar_t *, int, const char **,
				  int, const char **);
typedef int (__cdecl *before_write_fn)(char *, int, const char *, const char *);
typedef int (__cdecl *digest_fn)(const void *, int, unsigned char *);
typedef int (__cdecl *begin_fn)(const char *, const char *, const char *,
				const char *, const struct index_version *, int,
				const void *, int, struct cache_reply *);
typedef int (__cdecl *publish_fn)(const char *, const unsigned char *,
				  const void *, int, const void *, int,
				  const struct fastgit_fill *);
typedef int (__cdecl *progress_fn)(const char *, const unsigned char *,
				   const void *, int, int, unsigned char **);
typedef int (__cdecl *checkpoint_fn)(const char *, const unsigned char *, const void *, int);
typedef int (__cdecl *refresh_fn)(const char *, const unsigned char *, int, unsigned char **);
typedef void (__cdecl *free_fn)(const void *);
typedef int (__cdecl *try_index_fn)(void *);
typedef int (__cdecl *lock_index_fn)(const char *, try_index_fn, void *);
typedef void (__cdecl *recheck_fn)(char *, int);
typedef void (__cdecl *published_fn)(void);
static before_write_fn before_write;
static digest_fn index_digest;
static begin_fn cache_begin;
static publish_fn cache_publish;
static progress_fn cache_progress;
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
const unsigned char *fastgit_rebuild_key;
const wchar_t *fastgit_rebuild_root;
int fastgit_rebuild_bypass;
static int rebuilt_tracked, rebuilt_index_only;
int fastgit_lfs_preview;
int fastgit_writer_hints_enabled;
/* Reserve the hint buffer only for writers. Leave a final NUL even
 * when the client uses the entire capacity. See WriterHints.cs. */
#define WRITER_HINT_BYTES (4 * 1024 * 1024)
/* add and merge can run without a client. stash can still ask for a
 * full recheck ("/") in that case, so keep a writable empty list. */
static char no_writer_hints[2];
char *fastgit_dirty_paths = no_writer_hints;

static DWORD command_thread;
static HMODULE command_client;
static const char *command_name;
static unsigned int command_id;
static int command_reader;
static int sample_requested;
static struct fastgit_command_activity activity = {
	.tracked_hits = -1, .tracked_checked = -1,
	.preload_lstat = -1, .refresh_lstat = -1,
	.directories_visited = -1, .directory_hit = -1,
	.main_thread_cpu_ns = UINT64_MAX, .directory_warning_ns = UINT64_MAX,
	.directory_open_warnings = -1, .tracked_late_hits = -1, .diff_pathspec_items = -1
};

/* The main thread already aggregates Git's counters, even without Trace2. */
static void add_activity_count(int32_t *count, unsigned int amount)
{
	unsigned int prior = *count < 0 ? 0 : *count;

	if (fastgit_command_exit)
		*count = amount > INT32_MAX - prior ? INT32_MAX : prior + amount;
}

void fastgit_note_tracked(unsigned int hits, unsigned int checked)
{
	add_activity_count(&activity.tracked_hits, hits);
	add_activity_count(&activity.tracked_checked, checked);
}

void fastgit_note_late_hits(unsigned int hits)
{
	add_activity_count(&activity.tracked_late_hits, hits);
}

/* diff-files supplies the effective preload pathspec before the first
 * cache request has installed the exit callback. Retain no patterns. */
void fastgit_note_diff_pathspec(const struct pathspec *ps)
{
	activity.diff_pathspec_items = ps->nr;
	activity.diff_pathspec_flags = fastgit_pathspec_flags(ps);
}

int fastgit_preload_reader(void)
{
	return command_reader;
}

void fastgit_note_preload(unsigned int nr_lstat, uint64_t elapsed_ns)
{
	add_activity_count(&activity.preload_lstat, nr_lstat);
	if (fastgit_command_exit)
		activity.preload_ns += elapsed_ns;
}

void fastgit_note_preload_route(int use_fscache)
{
	/* Several eligible preloads can make different choices in one Git. */
	if (fastgit_command_exit)
		activity.preload_routes |= use_fscache ? 2 : 1;
}

void fastgit_note_limited_scan(void)
{
	add_activity_count(&activity.limited_scans, 1);
}

void fastgit_note_refresh(unsigned int nr_lstat)
{
	add_activity_count(&activity.refresh_lstat, nr_lstat);
}

void fastgit_note_directory(unsigned int visited, int restored, const struct fastgit_fill *fill)
{
	if (!fastgit_command_exit)
		return;
	/* A command can perform several walks. The counts accumulate, but a
	 * query description must belong to one walk. Keep the longest one. */
	if (fill && fill->client_ns >= activity.directory.client_ns)
		activity.directory = *fill;
	if (fill && (fill->flags & FASTGIT_FILL_WALK) && activity.directory_open_warnings < 0)
		activity.directory_open_warnings = 0;
	add_activity_count(&activity.directories_visited, visited);
	if (restored || visited)
		activity.directory_hit = restored || activity.directory_hit == 1;
}

/* A rebuild bypass clears fastgit_active, but still reports its native
 * walk. Preserve the caller's errors on each side of warning_errno(). */
uint64_t fastgit_directory_warning_begin(void)
{
	DWORD error = GetLastError();
	int saved_errno = errno;
	uint64_t start = 0;

	if (GetCurrentThreadId() == command_thread && fastgit_command_exit) {
		if (activity.directory_open_warnings <= 0)
			activity.directory_warning_ns = 0;
		add_activity_count(&activity.directory_open_warnings, 1);
		start = getnanotime();
		if (!start)
			activity.directory_warning_ns = UINT64_MAX;
	}
	errno = saved_errno;
	SetLastError(error);
	return start;
}

void fastgit_directory_warning_end(uint64_t start)
{
	DWORD error;
	int saved_errno;
	uint64_t end;

	if (!start)
		return;
	error = GetLastError();
	saved_errno = errno;
	end = getnanotime();
	if (end < start || end - start > UINT64_MAX - activity.directory_warning_ns)
		activity.directory_warning_ns = UINT64_MAX;
	else
		activity.directory_warning_ns += end - start;
	errno = saved_errno;
	SetLastError(error);
}

/* Thread lifetime, including startup before wmain. This can exceed the
 * command timer and excludes any work performed on other threads. */
static uint64_t main_thread_cpu_ns(void)
{
	FILETIME created, exited, kernel, user;
	uint64_t k, u;

	if (!GetThreadTimes(GetCurrentThread(), &created, &exited, &kernel, &user))
		return UINT64_MAX;
	k = (uint64_t)kernel.dwHighDateTime << 32 | kernel.dwLowDateTime;
	u = (uint64_t)user.dwHighDateTime << 32 | user.dwLowDateTime;
	if (k > UINT64_MAX - u || k + u > UINT64_MAX / 100)
		return UINT64_MAX;
	return (k + u) * 100;
}

static void finish_activity(void)
{
	int saved_errno = errno;
	DWORD error = GetLastError();

	(void)BUILD_ASSERT_OR_ZERO(sizeof(struct fastgit_command_activity) == 288);
	(void)BUILD_ASSERT_OR_ZERO(offsetof(struct fastgit_command_activity, main_thread_cpu_ns) == 256);
	(void)BUILD_ASSERT_OR_ZERO(offsetof(struct fastgit_command_activity, directory_warning_ns) == 264);
	(void)BUILD_ASSERT_OR_ZERO(offsetof(struct fastgit_command_activity, directory_open_warnings) == 272);
	(void)BUILD_ASSERT_OR_ZERO(offsetof(struct fastgit_command_activity, tracked_late_hits) == 276);
	(void)BUILD_ASSERT_OR_ZERO(offsetof(struct fastgit_command_activity, diff_pathspec_items) == 280);
	(void)BUILD_ASSERT_OR_ZERO(offsetof(struct fastgit_command_activity, diff_pathspec_flags) == 284);
	if (GetCurrentThreadId() != command_thread)
		return;
	fastgit_command_exit = NULL;
	activity.elapsed_ns = getnanotime() - fastgit_command_start;
	fastgit_end_rechecks(1);
	if (sample_requested || activity.elapsed_ns >= 500000000) {
		activity_fn report = (activity_fn)(FARVOIDPROC)
			GetProcAddress(command_client, "fastgit_command_activity_v5");

		if (report) {
			if (activity.elapsed_ns >= 500000000)
				activity.main_thread_cpu_ns = main_thread_cpu_ns();
			if (activity.directory_warning_ns > activity.elapsed_ns)
				activity.directory_warning_ns = UINT64_MAX;
			report(command_name, &activity);
		}
	}
	errno = saved_errno;
	SetLastError(error);
}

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
	/* The first nine IDs match ForegroundSamples.Commands. The remaining
	 * index writers are gated by FastGit's IndexLock.MayWrite. */
	static const char * const commands[] = {
		"status", "ls-files", "diff", "diff-index", "diff-files",
		"update-index", "show", "rev-parse", "cat-file",
		"fastgit", "add", "stage", "rm", "mv", "apply",
		"stash", "restore", "reset", "commit", "checkout", "switch",
		"read-tree", "merge", "rebase", "cherry-pick", "revert",
		"pull", "am", "checkout-index", "sparse-checkout", "write-tree",
		"merge-recursive", "merge-recursive-ours", "merge-recursive-theirs",
		"merge-subtree"
	};

	/* Match handle_builtin() before Git strips the executable suffix. */
	for (size_t i = 0; i < ARRAY_SIZE(commands); i++) {
		const char *tail;
		if (skip_prefix(cmd, commands[i], &tail) &&
		    (!*tail || !strcmp(tail, STRIP_EXTENSION))) {
			command_id = i < 9 ? i + 1 : 0;
			return commands[i];
		}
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

static void bind_cache(HMODULE module)
{
	index_digest = (digest_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_index_digest_v1");
	cache_publish = (publish_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_cache_publish_v5");
	cache_free = (free_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_cache_free_v1");
	if (cache_publish && cache_free && index_digest)
		cache_begin = (begin_fn)(FARVOIDPROC)
			GetProcAddress(module, "fastgit_cache_begin_v7");
}

/* No command dispatch, refresh_index(), worktree diff, or optional lock.
 * An automatic rebuild takes a real reader's stat key. A single zero
 * requests the repository defaults for an explicit cache rebuild. */
int fastgit_rebuild(struct repository *repo)
{
	static wchar_t path[MAX_LONG_PATH];
	static wchar_t root[MAX_PATH];
	static unsigned char key[33];
	DWORD len;
	struct repo_config_values *cfg;
	HMODULE module;
	prepare_fn prepare;
	int defaults, size;

	if (bypassed || use_optional_locks() || repo->fetch_if_missing ||
	    GetFileType(GetStdHandle(STD_INPUT_HANDLE)) != FILE_TYPE_PIPE)
		return 1;
	size = read_in_full(0, key, sizeof(key));
	defaults = size == 1 && !key[0];
	if (!defaults && (size != 32 || key[0] != 2 || key[7] ||
	    key[10] > SHOW_ALL_UNTRACKED_FILES || (key[8] && !key[10])))
		return 1;
	if (!SetPriorityClass(GetCurrentProcess(), PROCESS_MODE_BACKGROUND_BEGIN))
		SetPriorityClass(GetCurrentProcess(), IDLE_PRIORITY_CLASS);
	module = load_client(path, ARRAY_SIZE(path));
	if (!module)
		return 1;
	prepare = (prepare_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_prepare_v3");
	if (!prepare || prepare(path, 0, NULL, 0, NULL) != 1)
		return 1;
	bind_cache(module);
	if (!cache_begin)
		return 1;
	cache_progress = (progress_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_cache_progress_v1");

	len = GetEnvironmentVariableW(L"FASTGIT_REBUILD_ROOT", root, ARRAY_SIZE(root));
	if (len < 3 || len >= ARRAY_SIZE(root) ||
	    !((root[1] == L':' && root[2] == L'\\') ||
	      (root[0] == L'\\' && root[1] == L'\\')))
		return 1;
	fastgit_rebuild_root = root;
	fastgit_rebuild_key = key;
	fastgit_active = 1;
	if (!defaults) {
		git_config_push_parameter(key[6] ? "core.longpaths=true" : "core.longpaths=false");
		git_config_push_parameter("core.wslcompat=false");
	}
	if (setup_git_directory(repo))
		return 1;
	setup_work_tree(repo);
	prepare_repo_settings(repo);
	repo->settings.command_requires_full_index = 0;
	fsm_settings__set_disabled(repo);
	repo_config(repo, git_default_config, NULL);
	cfg = repo_config_values(repo);
	if (cfg->apply_sparse_checkout || repo->compat_hash_algo)
		return 1;
	if (defaults) {
		const char *value;
		enum untracked_status_type mode = SHOW_NORMAL_UNTRACKED_FILES;

		if (!repo_config_get_value(repo, "status.showuntrackedfiles", &value))
			mode = wt_status_parse_untracked(value);
		if (mode == SHOW_UNTRACKED_FILES_ERROR)
			return 1;
		key[10] = mode;
		key[8] = mode && core_fscache;
	} else {
		/* Keep stat settings without forwarding arbitrary arguments. */
		cfg->check_stat = key[1];
		cfg->trust_ctime = key[2];
		cfg->trust_executable_bit = key[3];
		cfg->ignore_case = key[4];
		cfg->has_symlinks = key[5];
		core_fscache = key[8] || (cfg->ignore_case && !key[11]);
	}
	enable_fscache(0);
	if (repo_read_index(repo) > 0 && fastgit_cache_enabled(repo->index)) {
		fastgit_enable_status_preload(repo, key[10]);
		preload_index(repo->index, NULL, 0);
	}
	/* Without a journal an NTFS directory ticket can still be valid.
	 * Only an explicit index-only reply permits this second request.
	 * A failed IPC call must never trigger a walk. */
	if ((rebuilt_tracked || rebuilt_index_only) && key[10]) {
		struct dir_struct dir = DIR_INIT;
		struct pathspec ps = { 0 };
		struct lock_file unlocked = LOCK_INIT;

		if (key[10] == SHOW_NORMAL_UNTRACKED_FILES)
			dir.flags = DIR_SHOW_OTHER_DIRECTORIES | DIR_HIDE_EMPTY_DIRECTORIES;
		dir.untracked = repo->index->untracked;
		fastgit_enable_directory(&dir, repo->index, &unlocked);
		setup_standard_excludes(&dir);
		fill_directory(&dir, repo->index, &ps);
		dir_clear(&dir);
	}
	disable_fscache();
	return !(rebuilt_tracked || rebuilt_index_only);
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
		bind_cache(module);
		/* Exit samples use only the constant from candidate_name().
		 * Neither management commands nor the worker enter here. */
		command_name = cmd;
		command_client = module;
		command_reader = reader;
		command_thread = GetCurrentThreadId();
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

	fastgit_end_rechecks(0);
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

static int bound_index(const struct index_state *istate)
{
	return istate && bound == istate && istate->initialized &&
		!istate->split_index && !istate->sparse_index;
}

int fastgit_cache_enabled(struct index_state *istate)
{
	return !fastgit_rebuild_bypass && bound_index(istate);
}

static void bypass_rebuild(struct repository *repo, int partial)
{
	/* Preserve index verification and the writer's lock protocol. A
	 * late refusal cannot undo work done before the monitoring gap. */
	fastgit_rebuild_bypass = 1;
	fastgit_active = fastgit_lfs_preview = 0;
	sample_requested = 1;
	trace2_data_intmax("fastgit", repo,
			   partial ? "rebuild_transition" : "rebuild_bypass", 1);
}

static int read_view(struct repository *repo, const struct index_version *v,
		     enum fastgit_cache_kind kind, const void *key, size_t key_len,
		     struct fastgit_view *view, unsigned int flags)
{
	static const unsigned char no_ticket[16];
	const char *root = repo_get_work_tree(repo);
	const char *git_dir, *common_dir, *index_file;
	struct cache_reply reply = { 0 };
	uint64_t start;
	int saved_errno = errno;
	int result, ok = 0;

	(void)BUILD_ASSERT_OR_ZERO(sizeof(struct index_version) == 88);
	(void)BUILD_ASSERT_OR_ZERO(sizeof(struct cache_reply) == 64);
	(void)BUILD_ASSERT_OR_ZERO(offsetof(struct cache_reply, gate) == 56);
	if ((fastgit_rebuild_bypass && kind != FASTGIT_LISTINGS) || !root || key_len > INT_MAX)
		goto done;
	if (fastgit_rebuild_key && fastgit_rebuild_key[0] && kind == FASTGIT_TRACKED &&
	    (key_len != 32 || memcmp(key, fastgit_rebuild_key, key_len)))
		goto done;
	git_dir = repo_get_git_dir(repo);
	common_dir = repo_get_common_dir(repo);
	index_file = repo_get_index_file(repo);
	start = getnanotime();
	result = cache_begin(root, git_dir, common_dir, index_file, v,
			     kind | (fastgit_rebuild_key ? 0x100 : command_id << 16) | flags,
			     key, key_len, &reply);
	if (command_client) {
		activity.begin_ns += getnanotime() - start;
		fastgit_command_exit = finish_activity;
		if (result == 2 || result == 4)
			sample_requested = 1;
	}
	/* A gap invalidates the snapshot. The trigger may still know which
	 * IDs were withdrawn. Use those slots only for additional lookups,
	 * independently of the borrowed gate and any publication ticket. */
	if (reply.recheck) {
		if ((result == -1 || result == -3 || result == 3) &&
		    kind == FASTGIT_TRACKED && command_reader && !fastgit_rebuild_key &&
		    v == &version && bound && bound->repo == repo &&
		    bound->cache_nr == (unsigned int)v->entries)
			fastgit_prepare_rechecks(bound, reply.recheck);
		cache_free(reply.recheck);
	}
	if (result == -2 && fastgit_rebuild_key && kind == FASTGIT_TRACKED) {
		rebuilt_index_only = 1;
	} else if (result == -1 || result == -3) {
		bypass_rebuild(repo, result == -3);
	}
	view->gate = NULL;
	view->progress_hints = NULL;
	view->previous_progress_hints = NULL;
	view->supplement = result == 4;
	if (result == 3 || view->supplement) {
		/* Both triggers and followers can start before the service has
		 * armed their individual observation. Only the initial bitmap
		 * belongs to cache_free(), never the mapping. */
		if (kind != FASTGIT_TRACKED || fastgit_rebuild_key || !command_reader ||
		    !(flags & FASTGIT_ALLOW_HANDOFF) || !(flags & FASTGIT_ALLOW_PROGRESS) ||
		    !reply.gate || (uintptr_t)reply.gate % sizeof(*reply.gate) ||
		    reply.dirty_len || (reply.hit ?
			    (!view->supplement || reply.hit != 1 || reply.len <= 0) :
			    (reply.block || reply.refs || reply.len)) ||
		    !memcmp(reply.token, no_ticket, sizeof(no_ticket))) {
			cache_free(reply.block);
			goto done;
		}
		view->gate = reply.gate;
		if (!view->supplement)
			bypass_rebuild(repo, 0);
	} else if (result != 1 && result != 2) {
		goto done;
	}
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
			const unsigned char *key, size_t key_len, struct fastgit_view *view,
			unsigned int flags)
{
	const char *phase = kind == FASTGIT_TRACKED ? "tracked-begin" : "directory-begin";
	int ok;

	if (!bound_index(istate) ||
	    (kind == FASTGIT_LISTINGS ? (!command_reader || fastgit_rebuild_key) : fastgit_rebuild_bypass) ||
	    ((kind == FASTGIT_TRACKED || kind == FASTGIT_LISTINGS) &&
	     istate->cache_nr != (unsigned int)version.entries))
		return 0;
	trace2_region_enter("fastgit", phase, istate->repo);
	ok = read_view(istate->repo, &version, kind, key, key_len, view, flags);
	trace2_region_leave("fastgit", phase, istate->repo);
	if (!ok)
		return 0;
	if (kind != FASTGIT_TRACKED && view->dirty_len)
		trace2_data_intmax("fastgit", istate->repo, "directory/dirty_bytes", view->dirty_len);
	view->client_start = getnanotime();
	memset(&view->fill, 0, sizeof(view->fill));
	return 1;
}

/* Only the coordinator exchanges proofs. A rebuild transfer is
 * independent of the normal Begin ticket and cannot enable writes. */
static int tracked_reader(const struct fastgit_view *view)
{
	static const unsigned char no_ticket[16];

	return command_reader && command_client && !fastgit_rebuild_key &&
		view->kind == FASTGIT_TRACKED && version.entries > 0 &&
		(!fastgit_rebuild_bypass || view->gate) &&
		memcmp(view->token, no_ticket, sizeof(no_ticket)) &&
		(!view->hit || view->len == DIV_ROUND_UP((size_t)version.entries, 8));
}

static int send_checkpoint(const struct fastgit_view *view, const void *data,
			   size_t len, const char *symbol)
{
	int saved_errno = errno, accepted = 0;
	checkpoint_fn checkpoint;

	checkpoint = (checkpoint_fn)(FARVOIDPROC)GetProcAddress(command_client, symbol);
	if (checkpoint) {
		uint64_t start = getnanotime();

		accepted = checkpoint(view->root, view->token, data, len) == 1;
		activity.publish_ns += getnanotime() - start;
	}
	errno = saved_errno;
	return accepted;
}

int fastgit_listing_checkpoint(struct fastgit_view *view, const void *data, size_t len)
{
	if (!command_reader || !command_client || fastgit_rebuild_key ||
	    view->kind != FASTGIT_LISTINGS || !data || !len || len > 4 * 1024 * 1024)
		return 0;
	return send_checkpoint(view, data, len, "fastgit_listing_checkpoint_v1");
}

int fastgit_cache_checkpoint(struct fastgit_view *view, const void *data, size_t len)
{
	if (!tracked_reader(view) || !data || !len || len % 20 || len > 128 * 1024 * 20 ||
	    (view->gate && __atomic_load_n(view->gate, __ATOMIC_ACQUIRE) != 1))
		return 0;
	return send_checkpoint(view, data, len, "fastgit_cache_checkpoint_v1");
}

const unsigned char *fastgit_refresh_tracked(const struct fastgit_view *view)
{
	int saved_errno = errno;
	unsigned char *bits = NULL;
	refresh_fn refresh;

	if (!tracked_reader(view))
		return NULL;
	refresh = (refresh_fn)(FARVOIDPROC)
		GetProcAddress(command_client, "fastgit_cache_refresh_v3");
	if (refresh) {
		uint64_t start = getnanotime();
		int ok = refresh(view->root, view->token, version.entries, &bits);

		activity.begin_ns += getnanotime() - start;
		if (ok != 1 && bits) {
			cache_free(bits);
			bits = NULL;
		}
	}
	errno = saved_errno;
	return bits;
}

void fastgit_free_refresh(const unsigned char *bits)
{
	cache_free(bits);
}

/* Checkpoints serialize on the progress lock. A worker can still be
 * reading the first scheduling bitmap after the second is published.
 * Retain both until all joins, within the original 4 MiB total budget. */
int fastgit_rebuild_progress(struct fastgit_view *view, const void *data, size_t len)
{
	int saved_errno = errno;
	unsigned char *hints = NULL;
	int ok = fastgit_rebuild_key && cache_progress && len <= INT_MAX &&
		cache_progress(view->root, view->token, data, len, version.entries, &hints) == 1;

	if (hints) {
		if (ok && (fastgit_rebuild_key[8] || !fastgit_rebuild_key[10]) &&
		    !view->previous_progress_hints &&
		    (!__atomic_load_n(&view->progress_hints, __ATOMIC_RELAXED) ||
		     version.entries <= 16 * 1024 * 1024))
			view->previous_progress_hints =
				__atomic_exchange_n(&view->progress_hints, hints, __ATOMIC_RELEASE);
		else
			cache_free(hints);
	}

	errno = saved_errno;
	return ok;
}

int fastgit_cache_publish(struct fastgit_view *view, const void *data,
			  size_t len, const void *extra, size_t extra_len)
{
	const char *phase = view->kind == FASTGIT_TRACKED ? "tracked-publish" : "directory-publish";
	int saved_errno = errno;
	struct fastgit_fill *fill = &view->fill;
	int accepted;

	(void)BUILD_ASSERT_OR_ZERO(sizeof(struct fastgit_fill) == 192);
	fill->client_ns = getnanotime() - view->client_start;
	trace2_region_enter("fastgit", phase, NULL);
	accepted = 0;
	if (view->kind != FASTGIT_LISTINGS && (!fastgit_rebuild_bypass || view->gate) &&
	    len <= INT_MAX && extra_len <= INT_MAX) {
		uint64_t start = getnanotime();
		int result = cache_publish(view->root, view->token, data, len,
					   extra, extra_len, fill);

		if (fastgit_command_exit)
			activity.publish_ns += getnanotime() - start;
		if (result == -1)
			bypass_rebuild(NULL, 1);
		accepted = result == 1;
	}
	if (fastgit_rebuild_key && view->kind == FASTGIT_TRACKED)
		rebuilt_tracked = accepted;
	trace2_region_leave("fastgit", phase, NULL);
	if (fill->git_ns <= fill->client_ns) {
		const char *git = view->kind == FASTGIT_TRACKED ?
			"tracked/git_us" : "directory/git_us";
		const char *client = view->kind == FASTGIT_TRACKED ?
			"tracked/fastgit_client_us" : "directory/fastgit_client_us";

		trace2_data_intmax("fastgit", NULL, git, fill->git_ns / 1000);
		trace2_data_intmax("fastgit", NULL, client, (fill->client_ns - fill->git_ns) / 1000);
	}
	errno = saved_errno;
	return accepted;
}

void fastgit_cache_release(struct fastgit_view *view)
{
	int saved_errno = errno;

	cache_free(view->data);
	if (view->progress_hints)
		cache_free(view->progress_hints);
	if (view->previous_progress_hints)
		cache_free(view->previous_progress_hints);
	memset(view, 0, sizeof(*view));
	errno = saved_errno;
}

void fastgit_seed_index(struct index_state *istate)
{
	struct fastgit_view view;

	if (fastgit_cache_enabled(istate) &&
	    read_view(istate->repo, &version, FASTGIT_SEED, NULL, 0, &view, 0))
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
	if (read_view(repo, &current, FASTGIT_LOOKUP, key.buf, key.len, &view, 0)) {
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
