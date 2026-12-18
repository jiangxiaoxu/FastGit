#ifndef COMPAT_WIN32_FASTGIT_PRELOAD_H
#define COMPAT_WIN32_FASTGIT_PRELOAD_H

struct index_state;
struct pathspec;
struct fastgit_listing;

void fastgit_note_fsmonitor(struct index_state *istate, unsigned int pos);
void fastgit_before_filter(void);
struct fastgit_listing *fastgit_begin_preload(struct index_state *istate,
					     const struct pathspec *pathspec,
					     int preload,
					     unsigned int *pending, int *limit);
int fastgit_verify_preload(struct fastgit_listing *scan, unsigned int offset,
			   unsigned int count);
void fastgit_end_preload(struct fastgit_listing *scan);

#endif
