#ifndef COMPAT_WIN32_FASTGIT_H
#define COMPAT_WIN32_FASTGIT_H

/* Eligible builtin in this process, with acceleration enabled. */
extern int fastgit_active;
/* Only the private, read-only worker has a rebuild key. The foreground
 * process keeps its index binding and lock protocol even on a bypass. */
extern const unsigned char *fastgit_rebuild_key;
extern const wchar_t *fastgit_rebuild_root;
extern int fastgit_rebuild_bypass;
extern int fastgit_lfs_preview;
extern int fastgit_writer_hints_enabled;
extern char *fastgit_dirty_paths;
struct lock_file;
struct object_id;
struct pathspec;
struct repository;
struct index_state;

enum fastgit_cache_kind {
	FASTGIT_TRACKED = 1,
	FASTGIT_DIRECTORY,
	FASTGIT_SEED,
	FASTGIT_LOOKUP,
	FASTGIT_LISTINGS
};

/* Optional foreground preload capabilities in NativeCache.cs. */
enum fastgit_begin_flags {
	FASTGIT_ALLOW_PROGRESS = 0x200,
	FASTGIT_ALLOW_HANDOFF = 0x400,
	FASTGIT_LOCAL_FSCACHE = 0x800
};

/* Same-build publish diagnostics only. Keep in sync with FillTiming in
 * CacheProtocol.cs. Counts describe Git's work, never a cache decision. */
enum fastgit_fill_mode {
	FASTGIT_TRACKED_SERIAL = 1,
	FASTGIT_TRACKED_DIRECT,
	FASTGIT_TRACKED_FSCACHE,
	FASTGIT_DIR_COLD,
	FASTGIT_DIR_RESTORED,
	FASTGIT_DIR_PARTIAL,
	FASTGIT_DIR_SCOPE,
	FASTGIT_DIR_UNTRACKED,
	FASTGIT_DIR_NESTED,
	FASTGIT_DIR_INVALID
};

enum fastgit_fill_flags {
	FASTGIT_FILL_PRELOADED = 1,
	FASTGIT_FILL_PREFETCH = 2,
	FASTGIT_FILL_UNTRACKED = 4,
	FASTGIT_FILL_NATIVE_UNTRACKED = 8,
	FASTGIT_FILL_PREPARE = 16,
	FASTGIT_FILL_WALK = 32,
	FASTGIT_FILL_HOOKS = 64,
	FASTGIT_FILL_ENCODE = 128,
	FASTGIT_FILL_VERIFY = 256,
	FASTGIT_FILL_WRITE = 512,
	FASTGIT_FILL_PREFETCH_CHANGED = 1024,
	FASTGIT_FILL_PREFETCH_ERROR = 2048,
	FASTGIT_FILL_PREFETCH_SCOPED = 4096,
	/* A listing-only reply and an exact subtree restore are exclusive.
	 * The two reuse counters hold pages available and opens served. */
	FASTGIT_FILL_LISTINGS = 8192,
	FASTGIT_FILL_LISTINGS_CHANGED = 16384,
	FASTGIT_FILL_LISTINGS_SCOPED = 32768,
	FASTGIT_FILL_LISTINGS_RETRY = 65536
};

/* Categories only. No pattern, path or key crosses the logging boundary. */
enum fastgit_query {
	FASTGIT_QUERY_PRESENT = 1,
	FASTGIT_QUERY_LISTING = 2,
	FASTGIT_QUERY_WRITABLE = 4,
	FASTGIT_QUERY_UNTRACKED = 8,
	FASTGIT_QUERY_IGNORED = 16,
	FASTGIT_QUERY_MATCHING = 32,
	FASTGIT_QUERY_COLLAPSED = 64,
	FASTGIT_QUERY_PREFIX = 128,
	FASTGIT_QUERY_EXOTIC = 256,
	FASTGIT_QUERY_EXCLUDE = 512,
	FASTGIT_QUERY_ICASE = 1024,
	FASTGIT_QUERY_GLOB = 2048,
	FASTGIT_QUERY_LITERAL = 4096,
	FASTGIT_QUERY_KILLED = 8192
};

enum fastgit_fallback {
	FASTGIT_FALLBACK_COLD = 1,
	FASTGIT_FALLBACK_DIRTY,
	FASTGIT_FALLBACK_DISPLAY,
	FASTGIT_FALLBACK_PATHSPEC,
	FASTGIT_FALLBACK_PREFIX,
	FASTGIT_FALLBACK_BORROWED,
	FASTGIT_FALLBACK_UNTRACKED,
	FASTGIT_FALLBACK_NESTED,
	FASTGIT_FALLBACK_INVALID,
	FASTGIT_FALLBACK_REBUILD,
	FASTGIT_FALLBACK_UNAVAILABLE,
	FASTGIT_FALLBACK_UNSAFE,
	FASTGIT_FALLBACK_UNSUPPORTED
};

struct fastgit_fill {
	uint64_t client_ns, git_ns;
	uint32_t mode, flags, pathspec_items;
	uint32_t checked, reused, reused_checks;
	uint32_t prefetched, untracked_candidates, untracked_hits, untracked_nodes;
	uint32_t query, fallback, verified_nodes, encoded_nodes;
	uint64_t prepare_ns, verify_ns, hooks_ns, encode_ns, write_ns;
	uint32_t prefetch_unused, untracked_copied;
	uint64_t prefetch_ns;
	/* Scope counters are per query, including any supplementary pass. */
	uint32_t prefetch_candidates, prefetch_planned, prefetch_attempted;
	uint32_t prefetch_accepted, prefetch_skipped, prefetch_expired;
	uint32_t prefetch_covered, prefetch_scopes, prefetch_invalidated;
	uint32_t listings_covered, listings_scopes, listings_invalidated, listings_expired;
	uint32_t prefetch_stage;
	/* Policy rechecks and stale notification scopes have separate causes. */
	uint32_t prefetch_rechecked, listings_rechecked;
};

/* Borrowed until fastgit_cache_release(). A miss can still carry a
 * publication ticket. Each builtin always produces its own output. */
struct fastgit_view {
	const unsigned char *data;
	/* Worker scheduling only. Never merge this with the Begin bitmap. */
	const unsigned char *progress_hints, *previous_progress_hints;
	size_t len;
	const char *dirty;
	size_t dirty_len;
	enum fastgit_cache_kind kind;
	int hit;
	int refs;
	/* A stats-only contributor can join before its watch is armed. */
	int supplement;
	uint64_t volume;
	unsigned char token[16];
	const char *root;
	/* Borrowed until publication. Only the first word gates capture.
	 * Generation and peer presence are advisory, never cache hits. */
	const uint32_t *gate;
	/* Local monotonic durations only. No shared epoch with the daemon. */
	uint64_t client_start;
	struct fastgit_fill fill;
};

void fastgit_bind_index(struct index_state *istate, const char *path,
			int fd, unsigned int entries, const void *data, size_t len);
void fastgit_end_index(void);
/* Recheck withdrawn paths only after Git has found their exact spelling. */
void fastgit_prepare_rechecks(struct index_state *istate, const unsigned char *bits);
void fastgit_end_rechecks(int exiting);
int fastgit_verify_index(const struct index_state *istate, int fd);
int fastgit_cache_enabled(struct index_state *istate);
int fastgit_preload_reader(void);
int fastgit_cache_begin(struct index_state *istate, enum fastgit_cache_kind kind,
			const unsigned char *key, size_t key_len, struct fastgit_view *view,
			unsigned int flags);
int fastgit_cache_publish(struct fastgit_view *view, const void *data,
			  size_t len, const void *extra, size_t extra_len);
int fastgit_rebuild_progress(struct fastgit_view *view, const void *data, size_t len);
int fastgit_listing_checkpoint(struct fastgit_view *view, const void *data, size_t len);
int fastgit_cache_checkpoint(struct fastgit_view *view, const void *data, size_t len);
const unsigned char *fastgit_refresh_tracked(const struct fastgit_view *view);
void fastgit_free_refresh(const unsigned char *bits);
void fastgit_cache_release(struct fastgit_view *view);
void fastgit_seed_index(struct index_state *istate);
int fastgit_lookup_index(struct repository *repo, const char *name,
			 const char *path, int stage, struct object_id *oid,
			 unsigned short *mode);
void fastgit_recheck(void);
void fastgit_wait_interactive(struct repository *repo);
void fastgit_lock_index_before_read(struct repository *repo,
				    struct lock_file *lock, int dry_run);

/* Scheduling hints only. The coordinating thread acquires the budget
 * before splitting the full scan and releases it after all workers join. */
struct fastgit_scan_budget {
	uint64_t *lanes, ticket;
	HANDLE owner, slot;
	unsigned int nr;
	int contended; /* Overlap observed by release, even if no reduction. */
};

enum fastgit_scan_metric {
	FASTGIT_COST_DIRECT_NS,
	FASTGIT_COST_PARENT_NS,
	FASTGIT_COST_PREFETCH_USED, /* 1 + permille, so zero always means unknown */
	FASTGIT_COST_DEFERRED
};

uint64_t fastgit_worktree_volume(uint64_t volume);
int fastgit_yield_scan(void);
unsigned int fastgit_scan_workers(struct fastgit_scan_budget *budget,
				  uint64_t volume, unsigned int requested,
				  int speculative);
void fastgit_release_workers(struct fastgit_scan_budget *budget);
uint32_t fastgit_prefetch_phase(uint64_t volume, uint32_t bucket);
uint32_t fastgit_scan_cost(uint64_t volume, enum fastgit_scan_metric metric,
			   uint32_t bucket);
void fastgit_note_scan_cost(uint64_t volume, enum fastgit_scan_metric metric,
			    uint32_t bucket, uint64_t value);

void fastgit_initialize(void);
extern uint64_t fastgit_command_start;
extern void (*fastgit_command_exit)(void);
void fastgit_note_tracked(unsigned int hits, unsigned int checked);
void fastgit_note_late_hits(unsigned int hits);
unsigned int fastgit_pathspec_flags(const struct pathspec *ps);
void fastgit_note_diff_pathspec(const struct pathspec *ps);
uint64_t fastgit_directory_warning_begin(void);
void fastgit_directory_warning_end(uint64_t start);
void fastgit_note_preload(unsigned int nr_lstat, uint64_t elapsed_ns);
void fastgit_note_preload_route(int use_fscache);
void fastgit_note_limited_scan(void);
void fastgit_note_refresh(unsigned int nr_lstat);
void fastgit_note_directory(unsigned int visited, int restored, const struct fastgit_fill *fill);
int fastgit_rebuild(struct repository *repo);
int fastgit_runtime_path(wchar_t *path, DWORD capacity, const wchar_t *suffix);
int fastgit_index_parent_id(const char *path, int len, FILE_ID_INFO *id, int *legacy);
HANDLE fastgit_index_owner(const char *path);

/* Only "git fastgit" runs here. Writers wait after repository setup. */
int fastgit_prepare(int global_argc, const char **global_argv,
		    int argc, const char **argv, int allow_client);
int fastgit_writer_pending(void);
void fastgit_before_builtin(struct repository *repo);
void fastgit_before_write(struct repository *repo);

#endif
