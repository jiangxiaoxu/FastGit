#ifndef COPY_H
#define COPY_H

struct repository;

#define COPY_READ_ERROR (-2)
#define COPY_WRITE_ERROR (-3)
int copy_fd(int ifd, int ofd);

/* Copy a whole file to a newly created, exclusive file. Both descriptors
 * start at offset zero and advance as for copy_fd(). */
#ifdef WITH_FASTGIT
int copy_file_fd(int ifd, int ofd);
#else
static inline int copy_file_fd(int ifd, int ofd)
{
	return copy_fd(ifd, ofd);
}
#endif

int copy_file(struct repository *repo,
	      const char *dst, const char *src, int mode);
int copy_file_with_time(struct repository *repo,
			const char *dst, const char *src, int mode);

#endif /* COPY_H */
