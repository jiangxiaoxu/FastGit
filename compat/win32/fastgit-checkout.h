#ifndef COMPAT_WIN32_FASTGIT_CHECKOUT_H
#define COMPAT_WIN32_FASTGIT_CHECKOUT_H

struct cache_entry;
struct checkout;
struct convert_driver;
struct fastgit_checkout;
struct fastgit_lfs_file;

struct fastgit_checkout *fastgit_checkout_begin(bool initial);
int fastgit_checkout_entry(const struct checkout *state, struct cache_entry *ce,
			   int *nr_checkouts);
void fastgit_checkout_drain(const struct checkout *state);
int fastgit_checkout_filter(const struct checkout *state, struct convert_driver *driver);
int fastgit_checkout_offer(struct fastgit_checkout *batch, struct cache_entry *ce,
			   struct fastgit_lfs_file *file);
int fastgit_checkout_local(struct fastgit_checkout *batch,
			   struct fastgit_lfs_file *file, const char *src, size_t len);
void fastgit_checkout_wait(struct fastgit_checkout *batch);
int fastgit_checkout_overwrite(const struct checkout *state);
int fastgit_checkout_finish(struct checkout *state);

#endif
