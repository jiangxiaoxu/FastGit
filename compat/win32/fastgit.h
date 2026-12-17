#ifndef COMPAT_WIN32_FASTGIT_H
#define COMPAT_WIN32_FASTGIT_H

/* Eligible builtin in this process, with acceleration enabled. */
extern int fastgit_active;
extern char fastgit_dirty_paths[];
extern int fastgit_check_others;
void fastgit_begin_others(void);
void fastgit_begin_exclude(int fd, const char *path, size_t size);
void fastgit_finish_exclude(const char *path, const char *buf, size_t size);
void fastgit_end_others(int complete);
struct lock_file;
struct object_id;
struct repository;
struct index_state;
struct rev_info;
void fastgit_read_worktree_paths(struct index_state *istate, const char *bytes);
const char *fastgit_diff_paths(int *argc, const char **argv);
void fastgit_preload_diff(struct rev_info *rev, const char *bytes);
int fastgit_lookup_index(struct repository *repo, const char *name,
			 const char *path, int stage, struct object_id *oid,
			 unsigned short *mode);
void fastgit_recheck(void);
void fastgit_wait_interactive(struct repository *repo);
void fastgit_lock_index_before_read(struct repository *repo,
				    struct lock_file *lock, int dry_run);

void fastgit_initialize(void);
HANDLE fastgit_index_owner(const char *path);

/*
 * Prepare before repository setup changes the environment and directory.
 * Only "git fastgit" runs immediately. Both hooks return -1 to continue in
 * Git, or an exit code when the client handled the command.
 */
int fastgit_prepare(int global_argc, const char **global_argv,
		    int argc, const char **argv, int allow_client);
int fastgit_writer_pending(void);
int fastgit_execute(struct repository *repo, const char *prefix,
		    const char **status_args);

#endif
