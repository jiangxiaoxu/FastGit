#ifndef COMPAT_WIN32_FASTGIT_FLUSH_H
#define COMPAT_WIN32_FASTGIT_FLUSH_H

/* One session per large local checkout. NULL or a nonzero run result
 * disables this optimization without changing checkout success. */
struct fastgit_flush;
struct fastgit_flush *fastgit_flush_begin(const char *worktree);
int fastgit_flush_run(struct fastgit_flush *flush);
void fastgit_flush_end(struct fastgit_flush *flush);

#endif
