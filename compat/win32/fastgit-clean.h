#ifndef COMPAT_WIN32_FASTGIT_CLEAN_H
#define COMPAT_WIN32_FASTGIT_CLEAN_H

struct fastgit_clean_watch;
struct strbuf;

/* Start before clean reads the file. A missing or broken watch is a miss. */
struct fastgit_clean_watch *fastgit_clean_begin(int fd);
int fastgit_clean_matches(struct fastgit_clean_watch *watch, const char *path,
			  const char *pointer, size_t len, off_t worktree_size);
struct strbuf *fastgit_clean_buffer(struct fastgit_clean_watch *watch);
void fastgit_clean_release(struct fastgit_clean_watch *watch);

#endif
