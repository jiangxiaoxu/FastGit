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
/* Preload workers can collect file IDs with their ordinary directory reads. */
void fscache_collect_file_ids(int collect_listings);
void fscache_visit_listings(int (*visit)(DIR *, const char *, size_t, void *), void *data);
int fscache_lstat_file(const char *filename, struct stat *st,
		       unsigned char id[16], HANDLE *parent);

/* Report matching change and write times only for an exact directory entry. */
int fscache_lstat_directory(const char *filename, struct stat *st, int *coherent);

struct fscache_path {
	const char *name;
	unsigned int len;
	unsigned int scope;
};

struct fscache_notification {
	HANDLE handle;
	volatile LONG stopped;
};

struct fscache_watch {
	struct fscache_notification tree, *scopes;
	unsigned int scope_nr;
};

#define FSCACHE_SCOPE_MIN 64
int fscache_watch_worktree(struct fscache_watch *watch, struct fscache_path *paths,
			   size_t nr, int sampled);
int fscache_watch_current(struct fscache_watch *watch, unsigned int scope);
LONG fscache_close_watch(struct fscache_watch *watch);

struct fscache_batch;
int fscache_copy_listing(DIR *dir, const char *path, size_t len,
			 struct strbuf *out, size_t limit);
int fscache_can_open(const char *dirname);
struct fscache *fscache_begin_prefetch(int standalone, struct fscache_path *paths, size_t nr);
DIR *fscache_open_prefetched(struct fscache *cache, const char *dirname);
int fscache_prefetched_missing_exclude(struct fscache *cache, const char *path, size_t baselen);
struct fscache_batch *fscache_prefetch(struct fscache *cache,
				      const struct fscache_path *paths, size_t nr);
size_t fscache_accept_prefetch(struct fscache *cache, struct fscache_batch *batch,
			      size_t *attempted);
size_t fscache_end_prefetch(struct fscache *cache, struct fscache *retry, uint32_t *flags);
#endif

void fscache_merge(struct fscache *dest);
#define merge_fscache(dest) fscache_merge(dest)

#endif
