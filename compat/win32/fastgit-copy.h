#ifndef COMPAT_WIN32_FASTGIT_COPY_H
#define COMPAT_WIN32_FASTGIT_COPY_H

int fastgit_cow_enabled(void);

/*
 * The caller holds a stable source of exactly size bytes and a fresh
 * destination. Return the cloned byte count, leaving both offsets alone.
 * The destination may have been extended to size even on a short clone.
 */
int64_t fastgit_clone_prefix(HANDLE src, HANDLE dst, int64_t size, HANDLE lanes);

#endif
