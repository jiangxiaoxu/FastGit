#include "../../git-compat-util.h"
#include "../../hash.h"
#include "../../lockfile.h"
#include "../../read-cache-ll.h"
#include "../../repository.h"
#include "../../strbuf.h"
#include "fastgit.h"
#include "lazyload.h"

typedef int (__cdecl *prepare_fn)(const wchar_t *, int, const char **,
				  int, const char **, int);
typedef int (__cdecl *execute_fn)(char *, int, const char *, const char *);
typedef int (__cdecl *try_index_fn)(void *);
typedef int (__cdecl *lock_index_fn)(const char *, try_index_fn, void *);
typedef void (__cdecl *recheck_fn)(char *, int);
typedef void (__cdecl *published_fn)(void);
static execute_fn execute;
static lock_index_fn lock_index;
static published_fn published;
static recheck_fn recheck;
static int writer;
static int status_query;
static int bypassed;
static HANDLE index_protocol;
int fastgit_active;
int fastgit_check_others;
static char others_map[64];
static struct strbuf exclude_files = STRBUF_INIT;
#define EXCLUDE_MAP_SIZE (128 * 1024)
/* The last byte stays zero even when the client fills its buffer. */
char fastgit_dirty_paths[16384 + 1];

void fastgit_begin_others(void)
{
	fastgit_check_others = !!others_map[0];
}

void fastgit_begin_exclude(int fd, const char *path, size_t size)
{
	HANDLE file = (HANDLE)_get_osfhandle(fd);
	FILE_STANDARD_INFO info;
	FILE_ID_INFO id;
	FILE_BASIC_INFO basic;
	size_t len = strlen(path) + 1;

	/* mingw_fstat reports one link even for a file with other names. */
	if (sizeof(uint32_t) + sizeof(id) + sizeof(basic.ChangeTime) +
	    GIT_SHA256_RAWSZ + len > EXCLUDE_MAP_SIZE - exclude_files.len ||
	    !GetFileInformationByHandleEx(file, FileStandardInfo, &info, sizeof(info)) ||
	    info.NumberOfLinks != 1 || info.DeletePending || info.Directory ||
	    (uint64_t)info.EndOfFile.QuadPart != size ||
	    !GetFileInformationByHandleEx(file, FileIdInfo, &id, sizeof(id)) ||
	    !GetFileInformationByHandleEx(file, FileBasicInfo, &basic, sizeof(basic))) {
		fastgit_check_others = 0;
		return;
	}

	/* Capture the version before Git reads the file. */
	strbuf_add(&exclude_files, &id, sizeof(id));
	strbuf_add(&exclude_files, &basic.ChangeTime, sizeof(basic.ChangeTime));
	if (!size)
		fastgit_finish_exclude(path, "", 0);
}

void fastgit_finish_exclude(const char *path, const char *buf, size_t size)
{
	struct git_hash_ctx ctx;
	unsigned char digest[GIT_SHA256_RAWSZ];

	/* Hash the raw bytes before Git appends LF or skips a BOM. */
	git_hash_init(&ctx, &hash_algos[GIT_HASH_SHA256]);
	git_hash_update(&ctx, buf, size);
	git_hash_final(digest, &ctx);
	strbuf_add(&exclude_files, digest, sizeof(digest));
	strbuf_add(&exclude_files, path, strlen(path) + 1);
}

/* IgnoreInputs.cs reads the byte count, including itself, after exit. */
void fastgit_end_others(int complete)
{
	if (fastgit_check_others && complete) {
		HANDLE map = OpenFileMappingA(FILE_MAP_WRITE, FALSE, others_map);

		if (map) {
			uint32_t *size = MapViewOfFile(map, FILE_MAP_WRITE, 0, 0,
						       EXCLUDE_MAP_SIZE);
			if (size) {
				memcpy(size + 1, exclude_files.buf, exclude_files.len);
				*size = (uint32_t)(sizeof(*size) + exclude_files.len);
				UnmapViewOfFile(size);
			}
			CloseHandle(map);
		}
	}
	strbuf_release(&exclude_files);
	fastgit_check_others = 0;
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
	const char *others = getenv("FASTGIT_OTHERS_MAP");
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
	/* A submodule or filter process must not answer for its parent. */
	if (others && bypass && !strcmp(bypass, "client")) {
		if (strlen(others) == 32 && strspn(others, "0123456789abcdef") == 32)
			xsnprintf(others_map, sizeof(others_map),
				  "Local\\FastGit.others.v3.%s", others);
		unsetenv("FASTGIT_OTHERS_MAP");
	}

	/*
	 * A bypassed Git skips the client, including waiting and recovery.
	 * Keep its index transactions visible to other processes, just as
	 * for aliases and native commands that never load the client.
	 */
	snprintf(name, sizeof(name), "Local\\FastGit.index-protocol.v1.%lu",
		 GetCurrentProcessId());
	index_protocol = index_event(name);
}

static HANDLE index_owner_event(const char *path, int len)
{
	wchar_t parent[MAX_LONG_PATH];
	DWORD share = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
	FILE_ID_INFO id;
	uint64_t halves[2];
	int root = offset_1st_component(path);
	HANDLE dir;
	BOOL ok;
	char name[96];

	if (len < root)
		len = root;
	if (xutftowcs_path_ex(parent, path, MAX_LONG_PATH, len, MAX_PATH,
			      are_long_paths_enabled()) < 0)
		return NULL;
	dir = CreateFileW(parent, 0, share, NULL, OPEN_EXISTING,
			  FILE_FLAG_BACKUP_SEMANTICS, NULL);
	if (dir == INVALID_HANDLE_VALUE)
		return NULL;
	ok = GetFileInformationByHandleEx(dir, FileIdInfo, &id, sizeof(id));
	CloseHandle(dir);
	if (!ok)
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

static int is_candidate(const char *cmd)
{
	/* Include the index writers gated by FastGit's IndexLock.MayWrite. */
	static const char * const commands[] = {
		"status", "ls-files", "diff", "diff-files", "diff-index",
		"update-index", "fastgit", "add", "stage", "rm", "mv", "apply",
		"stash", "restore", "reset", "commit", "checkout", "switch",
		"read-tree", "merge", "rebase", "cherry-pick", "revert",
		"pull", "am"
	};

	for (size_t i = 0; i < ARRAY_SIZE(commands); i++)
		if (!strcmp(cmd, commands[i]))
			return 1;
	return 0;
}

static int supported_options(int argc, const char **argv, const char *cmd)
{
	/* Git has already applied -C and -c. The client checks each key. */
	for (int i = 0; i < argc; i++) {
		if (!strcmp(argv[i], "-C") || !strcmp(argv[i], "-c"))
			i++;
		else if (!strcmp(argv[i], "--literal-pathspecs") &&
			 !strcmp(cmd, "status"))
			continue;
		else if (strcmp(argv[i], "--no-optional-locks") &&
			 strcmp(argv[i], "--no-pager") &&
			 strcmp(argv[i], "-P"))
			return 0;
	}
	return 1;
}

static HMODULE load_client(wchar_t *path, DWORD capacity)
{
	static const wchar_t * const directories[] = {
		L"\\ucrt64\\bin\\",
		L"\\ucrt64\\libexec\\git-core\\"
	};
	static const wchar_t dll[] = L"\\ucrt64\\bin\\fastgit-client.dll";
	DWORD len = GetModuleFileNameW(NULL, path, capacity);
	const wchar_t *name;
	size_t name_len;

	/* Never search PATH, the working tree or a custom GIT_EXEC_PATH. */
	if (!len || len >= capacity)
		return NULL;
	name = wcsrchr(path, L'\\');
	if (!name || !name[1])
		return NULL;
	name++;
	name_len = wcslen(name);
	/* Installed dashed builtins are hardlinks to the same git image. */
	if (_wcsicmp(name, L"git.exe") &&
	    (name_len < 8 || _wcsnicmp(name, L"git-", 4) ||
	     _wcsicmp(name + name_len - 4, L".exe")))
		return NULL;

	for (size_t i = 0; i < ARRAY_SIZE(directories); i++) {
		size_t dir_len = wcslen(directories[i]);
		size_t suffix_len = dir_len + name_len;

		if (len <= suffix_len ||
		    _wcsnicmp(path + len - suffix_len, directories[i], dir_len))
			continue;
		if (len - suffix_len + ARRAY_SIZE(dll) > capacity)
			return NULL;
		memcpy(path + len - suffix_len, dll, sizeof(dll));
		return LoadLibraryExW(path, NULL,
				      LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR |
				      LOAD_LIBRARY_SEARCH_SYSTEM32);
	}
	return NULL;
}

int fastgit_prepare(int global_argc, const char **global_argv,
		    int argc, const char **argv, int allow_client)
{
	static wchar_t path[MAX_LONG_PATH];
	int management, kind;
	HMODULE module;
	prepare_fn prepare;
	execute_fn run;

	if (bypassed || !is_candidate(argv[0]) ||
	    !supported_options(global_argc, global_argv, argv[0]))
		return -1;
	fastgit_active = 1;
	/* An inherited -c can disable IPC without disabling local
	 * preload in child builtins such as "stash create". */
	if (!allow_client)
		return -1;
	management = !strcmp(argv[0], "fastgit");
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
		GetProcAddress(module, "fastgit_prepare_v2");
	run = (execute_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_execute_v4");
	lock_index = (lock_index_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_lock_index_v1");
	recheck = (recheck_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_recheck_v1");
	published = (published_fn)(FARVOIDPROC)
		GetProcAddress(module, "fastgit_published_v1");
	if (!prepare || !run || !lock_index || !published || !recheck)
		return -1;
	kind = prepare(path, global_argc, global_argv, argc, argv, isatty(1));
	if (kind != 1 && kind != 2)
		return -1;

	writer = kind == 2;
	status_query = !strcmp(argv[0], "status");
	execute = run;
	return management ? fastgit_execute(NULL, NULL) : -1;
}

int fastgit_execute(struct repository *repo, const char *prefix)
{
	execute_fn run = execute;
	const char *root = NULL, *index_path = NULL;
	int result;

	execute = NULL;
	if (!run || getenv("GIT_PAGER_IN_USE"))
		return -1;
	if (writer) {
		if (!repo || !(root = repo_get_work_tree(repo)))
			return -1;
		index_path = repo_get_index_file(repo);
	} else if (prefix) {
		return -1;
	} else if (status_query && repo) {
		/* Borrow Git's setup result for a contended status only. */
		root = repo_get_work_tree(repo);
		index_path = repo_get_index_file(repo);
	}
	result = run(fastgit_dirty_paths, sizeof(fastgit_dirty_paths) - 1,
		     root, index_path);
	/*
	 * A sequencer can publish conflicts before returning nonzero or
	 * calling exit(). Check the final file, once, even in those cases.
	 */
	/* A declined status measures its native work in the same callback. */
	if ((writer || status_query) && result < 0)
		atexit(published);
	return result >= 0 && result <= 255 ? result : -1;
}

void fastgit_recheck(void)
{
	if (writer && recheck)
		recheck(fastgit_dirty_paths, sizeof(fastgit_dirty_paths) - 1);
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
