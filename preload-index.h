#ifndef PRELOAD_INDEX_H
#define PRELOAD_INDEX_H

struct index_state;
struct pathspec;
struct repository;

void preload_index(struct index_state *index,
		   const struct pathspec *pathspec,
		   unsigned int refresh_flags);
int repo_read_index_preload(struct repository *,
			    const struct pathspec *pathspec,
			    unsigned refresh_flags);

#ifdef WITH_FASTGIT
struct bitmap;
struct cache_entry;
struct rev_info;

/* Opt in just the next worktree preload, never a later writer's read. */
void fastgit_enable_preload(struct repository *repo);
void fastgit_enable_status_preload(struct repository *repo, int untracked);
void fastgit_enable_diff_files(const struct rev_info *revs);
struct bitmap *fastgit_take_diff_files_matches(const struct rev_info *revs);
struct bitmap *fastgit_literal_matches(struct index_state *istate,
				       const struct pathspec *ps);
int fastgit_direct_stat(const struct index_state *istate);
int fastgit_recheck_lstat(const char *path, struct stat *st);
void fastgit_check_serial(struct index_state *istate, const struct cache_entry *ce,
			  int pos);
void fastgit_end_serial(struct index_state *istate);

/* ls-files also exposes the in-memory flags. Do not change them here. */
struct fastgit_listing;
struct fastgit_listing *fastgit_begin_listing(struct index_state *istate);
int fastgit_listing_clean(struct fastgit_listing *listing, unsigned int pos,
			  const struct cache_entry *ce,
			  const char *path, struct stat *st, int *stat_err);
void fastgit_end_listing(struct fastgit_listing *listing);
#endif

#endif /* PRELOAD_INDEX_H */
