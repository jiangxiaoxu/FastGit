#ifndef FSCACHE_H
#define FSCACHE_H

/*
 * The fscache is thread specific. enable_fscache() must be called
 * for each thread where caching is desired.
 */

extern CRITICAL_SECTION fscache_cs;

int fscache_enable(size_t initial_size);
#define enable_fscache(initial_size) fscache_enable(initial_size)

void fscache_disable(void);
#define disable_fscache() fscache_disable()

int fscache_enabled(const char *path);
#define is_fscache_enabled(path) fscache_enabled(path)

void fscache_flush(void);
#define flush_fscache() fscache_flush()

DIR *fscache_opendir(const char *dir);
int fscache_lstat(const char *file_name, struct stat *buf);
int fscache_is_mount_point(struct strbuf *path);

/* opaque fscache structure */
struct fscache;

struct fscache *fscache_getcache(void);
#define getcache_fscache() fscache_getcache()

#ifdef WITH_FASTGIT
/* FileStatBasicByNameInfo supplies the stat and full ReFS ID. Its
 * SDK declaration requires a Windows 11 target. */
struct file_stat_by_name {
	uint64_t legacy_id;
	FILETIME created, accessed, written, changed;
	LARGE_INTEGER allocation, size;
	DWORD attributes, tag, links, device, characteristics, reserved;
	uint64_t volume;
	unsigned char id[16];
};

/* Preload workers can collect file IDs with their ordinary directory reads. */
void fscache_collect_file_ids(int collect_listings);
void fscache_visit_listings(int (*visit)(DIR *, const char *, size_t, void *), void *data);
int fscache_lstat_file(const char *filename, struct stat *st,
		       unsigned char id[16], HANDLE *parent);

/* Report matching change and write times only for an exact directory entry. */
int fscache_lstat_directory(const char *filename, struct stat *st, int *coherent);
int fscache_lstat_exclude(const char *filename, size_t baselen, struct stat *st, DIR **stream);

struct fscache_path {
	const char *name;
	unsigned int len;
	unsigned int scope;
};

struct fscache_notification {
	HANDLE handle;
	volatile LONG stopped;
};

struct fscache_scope {
	struct fscache_notification tree;
	struct fscache_path path;
	unsigned int parent, root;
	int has_children, detail_attempted;
	struct branch_changes *changes;
	struct fscache_scope *next;
	wchar_t *relative;
	int relative_len;
};

struct fscache_watch {
	struct fscache_notification tree;
	struct fscache_scope *scopes;
	unsigned int scope_nr, subscopes;
	struct index_state *listing_index;
	char *entry_path;
	size_t path_alloc, rechecked, child_probes;
	uint64_t refs_volume;
};

/* A bounded set of top-level prefixes for scheduling. nr counts all
 * groups, including those beyond the table and those without a watch. */
struct fscache_roots {
	size_t nr;
	struct fscache_path paths[64];
};

#define FSCACHE_SCOPE_MIN 64
int fscache_watch_worktree(struct fscache_watch *watch, struct index_state *istate,
			   struct fscache_path *paths, size_t nr, int sampled,
			   struct fscache_roots *roots);
/* A range can need per-page checks. A non-NULL path without the
 * trailing slash always gets a final current/stale decision. */
enum fscache_validity { FSCACHE_STALE, FSCACHE_CURRENT, FSCACHE_BY_PATH };
enum fscache_validity fscache_watch_current(struct fscache_watch *watch, unsigned int scope,
					    const char *path, size_t len);
int fscache_page_disjoint(struct fscache_watch *watch, unsigned int scope,
			  const char *path, size_t len);
int fscache_tracked_entry(struct fscache_watch *watch, const char *directory,
			  size_t len, const struct dirent *entry, const char **child);
int fscache_tracked_child(struct fscache_watch *watch, const char *directory,
			  size_t len, const char *child, int opening);
unsigned int fscache_invalidated_scopes(const struct fscache_watch *watch);
LONG fscache_close_watch(struct fscache_watch *watch);

struct fscache_batch;
/* Zero per worker before starting, then optionally set a shared wake event.
 * Only the joining thread visits completed lists, always before acceptance. */
struct fscache_progress {
	HANDLE event;
	struct fscache_batch *batch;
	size_t ready, consumed, stride;
};

struct fastgit_fill;
#define FSCACHE_PREFETCH_BLOCK 4096u
#define FSCACHE_PREFETCH_PER_WORKER 256u
#define FSCACHE_PREFETCH_MIN (2 * FSCACHE_PREFETCH_PER_WORKER)
int fscache_copy_listing(DIR *dir, const char *path, size_t len,
			 struct strbuf *out, size_t limit);
int fscache_can_open(const char *dirname);
struct fscache *fscache_begin_prefetch(struct index_state *istate, int standalone,
				       struct fscache_path *paths, size_t nr,
				       struct fscache_roots *roots);
int fscache_listing_only(const struct fscache *cache);
int fscache_can_overlap(const struct fscache *cache);
void fscache_measure_prefetch(struct fscache *cache, uint64_t volume, uint32_t bucket,
			      const struct fscache_path *paths, size_t nr,
			      size_t attempted, uint64_t elapsed_ns);
DIR *fscache_open_prefetched(struct fscache *cache, const char *dirname, int *reread,
			     const struct index_state **tracked_files);
int fscache_prefetched_missing_exclude(struct fscache *cache, const char *path,
				       size_t baselen, int borrowed_only);
struct fscache_batch *fscache_prefetch(struct fscache *cache,
				      const struct fscache_path *paths, size_t nr,
				      struct fscache_progress *progress);
void fscache_visit_prefetch(struct fscache *cache, struct fscache_progress *progress,
			    int (*visit)(DIR *, const char *, size_t, void *), void *data);
size_t fscache_accept_ready(struct fscache *cache, struct fscache_progress *progress);
size_t fscache_accept_prefetch(struct fscache *cache, struct fscache_batch *batch,
			      size_t *attempted);
size_t fscache_end_prefetch(struct fscache *cache, struct fscache *retry,
			    struct fastgit_fill *fill);
#endif

void fscache_merge(struct fscache *dest);
#define merge_fscache(dest) fscache_merge(dest)

#endif
