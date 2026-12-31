#ifndef COMPAT_WIN32_FASTGIT_PRELOAD_H
#define COMPAT_WIN32_FASTGIT_PRELOAD_H

struct index_state;
struct pathspec;
struct fastgit_listing;
struct fastgit_scan_budget;
struct cache_entry;
struct bitmap;

struct fastgit_lookup {
	HANDLE parent;
	int unsupported, by_name;
	const char *warm_parent;
	unsigned int warm_len;
};

struct fastgit_rebuild_batch {
	unsigned int size, reported, until_report;
	DWORD started;
	int limited, tried_short_report;
};

HANDLE fastgit_foreground_scan(uint64_t volume);
HANDLE fastgit_parallel_preload(struct fastgit_listing *scan, unsigned int minimum,
			       int native_limit, struct fastgit_scan_budget *budget, int *workers);
void fastgit_end_foreground_scan(HANDLE reader);
unsigned int fastgit_rebuild_batch(struct fastgit_listing *scan,
				   struct fastgit_rebuild_batch *batch, unsigned int pos);
void fastgit_end_rebuild_batch(struct fastgit_listing *scan, struct fastgit_rebuild_batch *batch);
void fastgit_note_fsmonitor(struct index_state *istate, unsigned int pos);
void fastgit_before_filter(void);
struct fastgit_listing *fastgit_begin_preload(struct index_state *istate,
					     const struct pathspec *pathspec,
					     int preload, unsigned int minimum,
					     unsigned int *pending,
					     struct fastgit_listing **borrowed,
					     struct bitmap **native_matches);
int fastgit_borrow_clean(const struct fastgit_listing *scan, unsigned int pos,
			 const struct cache_entry *ce, struct fastgit_lookup *lookup);
int fastgit_first_in_parent(const struct cache_entry *ce, struct fastgit_lookup *lookup);
int fastgit_preload_uses_fscache(const struct fastgit_listing *scan);
int fastgit_reverse_preload(const struct fastgit_listing *scan, unsigned int offset,
			    unsigned int count);
int fastgit_preload_ready(struct fastgit_listing *scan);
unsigned int fastgit_preload_boundary(struct fastgit_listing *scan, unsigned int rank,
				      unsigned int offset, unsigned int count,
				      unsigned int done);
int fastgit_borrow_late(struct fastgit_listing *scan, unsigned int i,
			struct cache_entry *ce, struct fastgit_lookup *lookup);
void fastgit_collect_preload_ids(const struct fastgit_listing *scan);
unsigned int fastgit_preload_pages(struct strbuf *raw, size_t limit);
void fastgit_record_preload(struct fastgit_listing *scan, unsigned int pos,
			    const unsigned char id[16], struct fastgit_lookup *lookup);
void fastgit_finish_preload_worker(struct fastgit_listing *scan, unsigned int offset,
				   unsigned int count, unsigned int workers, unsigned int rank);
int fastgit_verify_preload(struct fastgit_listing *scan, unsigned int offset,
			   unsigned int count, unsigned int rank);
void fastgit_wait_preload_worker(struct fastgit_listing *scan, HANDLE thread);
void fastgit_end_preload(struct fastgit_listing *scan, unsigned int nr_lstat,
			 uint64_t verify_ns, uint64_t sample_ns);
void fastgit_charge_listing(struct index_state *istate, uint64_t fastgit_ns);
int fastgit_native_preload(const struct index_state *istate);
int fastgit_take_preload_fscache(struct index_state *istate, unsigned char token[16]);

#endif
