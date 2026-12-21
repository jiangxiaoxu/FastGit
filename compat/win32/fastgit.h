#ifndef COMPAT_WIN32_FASTGIT_H
#define COMPAT_WIN32_FASTGIT_H

/* Eligible builtin in this process, with acceleration enabled. */
extern int fastgit_active;
extern int fastgit_lfs_preview;
extern int fastgit_writer_hints_enabled;
extern char *fastgit_dirty_paths;
struct lock_file;
struct object_id;
struct repository;
struct index_state;

enum fastgit_cache_kind {
	FASTGIT_TRACKED = 1,
	FASTGIT_DIRECTORY,
	FASTGIT_SEED,
	FASTGIT_LOOKUP
};

/* Borrowed until fastgit_cache_release(). A miss can still carry a
 * publication ticket. Each builtin always produces its own output. */
struct fastgit_view {
	const unsigned char *data;
	size_t len;
	const char *dirty;
	size_t dirty_len;
	enum fastgit_cache_kind kind;
	int hit;
	int refs;
	uint64_t volume;
	unsigned char token[16];
	const char *root;
	/* Local monotonic durations only. No shared epoch with the daemon. */
	uint64_t client_start, git_ns;
};

void fastgit_bind_index(struct index_state *istate, const char *path,
			int fd, unsigned int entries, const void *data, size_t len);
void fastgit_end_index(void);
int fastgit_verify_index(const struct index_state *istate, int fd);
int fastgit_cache_enabled(struct index_state *istate);
int fastgit_cache_begin(struct index_state *istate, enum fastgit_cache_kind kind,
			const unsigned char *key, size_t key_len, struct fastgit_view *view);
int fastgit_cache_publish(struct fastgit_view *view, const void *data,
			  size_t len, const void *extra, size_t extra_len);
void fastgit_cache_release(struct fastgit_view *view);
void fastgit_seed_index(struct index_state *istate);
int fastgit_lookup_index(struct repository *repo, const char *name,
			 const char *path, int stage, struct object_id *oid,
			 unsigned short *mode);
void fastgit_recheck(void);
void fastgit_wait_interactive(struct repository *repo);
void fastgit_lock_index_before_read(struct repository *repo,
				    struct lock_file *lock, int dry_run);

void fastgit_initialize(void);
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
