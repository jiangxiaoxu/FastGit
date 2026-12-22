#ifndef COMPAT_WIN32_FASTGIT_PRELOAD_H
#define COMPAT_WIN32_FASTGIT_PRELOAD_H

struct index_state;
struct pathspec;
struct fastgit_listing;
struct cache_entry;

struct fastgit_lookup {
	HANDLE parent;
	int unsupported, by_name;
	const char *warm_parent;
	unsigned int warm_len;
};

void fastgit_note_fsmonitor(struct index_state *istate, unsigned int pos);
void fastgit_before_filter(void);
struct fastgit_listing *fastgit_begin_preload(struct index_state *istate,
					     const struct pathspec *pathspec,
					     int preload,
					     unsigned int *pending,
					     struct fastgit_listing **borrowed);
int fastgit_borrow_clean(const struct fastgit_listing *scan, unsigned int pos,
			 const struct cache_entry *ce, struct fastgit_lookup *lookup);
unsigned int fastgit_progress_step(const struct fastgit_listing *scan);
unsigned int fastgit_progress_preload(struct fastgit_listing *scan, unsigned int start,
				      unsigned int end);
int fastgit_preload_uses_fscache(const struct fastgit_listing *scan);
void fastgit_record_preload(struct fastgit_listing *scan, unsigned int pos,
			    const unsigned char id[16], struct fastgit_lookup *lookup);
int fastgit_verify_preload(struct fastgit_listing *scan, unsigned int offset,
			   unsigned int count);
void fastgit_end_preload(struct fastgit_listing *scan, unsigned int nr_lstat,
			 uint64_t verify_ns);
void fastgit_charge_listing(struct index_state *istate, uint64_t fastgit_ns);
int fastgit_native_preload(const struct index_state *istate);
int fastgit_take_preload_fscache(struct index_state *istate, unsigned char token[16]);

#endif
