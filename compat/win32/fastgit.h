#ifndef COMPAT_WIN32_FASTGIT_H
#define COMPAT_WIN32_FASTGIT_H

/* Eligible builtin in this process, with acceleration enabled. */
extern int fastgit_active;
extern char fastgit_dirty_paths[];
struct repository;
void fastgit_recheck(void);

/*
 * Prepare before repository setup changes the environment and directory.
 * Only "git fastgit" runs immediately. Both hooks return -1 to continue in
 * Git, or an exit code when the client handled the command.
 */
int fastgit_prepare(int global_argc, const char **global_argv,
		    int argc, const char **argv, int allow_client);
int fastgit_execute(struct repository *repo, const char *prefix);

#endif
