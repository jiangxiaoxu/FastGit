#ifndef COMPAT_WIN32_FASTGIT_LFS_H
#define COMPAT_WIN32_FASTGIT_LFS_H

struct child_process;
struct index_state;
struct strbuf;

/* The writer takes ownership only after the filter's final success. */
struct fastgit_lfs_file {
	HANDLE handle;
	int64_t size;
	struct cache_entry *candidate;
	int queued;
};

const char *fastgit_lfs_capability(const char *cmd);
/* Convert a whole-file mapping and close its descriptor. */
int fastgit_convert_mapped(struct index_state *istate, const char *path,
			   const char *src, size_t len, int fd,
			   struct strbuf *dst, int conv_flags);
/* Return 1 for a file request, 0 for ordinary framing, -1 on error. */
int fastgit_lfs_flush_headers(struct child_process *process, int *fd,
			      size_t *mapped_len,
			      const struct fastgit_lfs_file *dest);
int fastgit_lfs_read_status(int fd, struct strbuf *status);
int fastgit_lfs_receive(struct child_process *process,
			struct fastgit_lfs_file *dest,
			struct strbuf *body, struct strbuf *status);
int fastgit_lfs_write(const struct fastgit_lfs_file *file, int fd);
int fastgit_lfs_write_bounded(const struct fastgit_lfs_file *file, int fd,
			      HANDLE lanes, int64_t *cloned);
void fastgit_lfs_release(struct fastgit_lfs_file *file);

#endif
