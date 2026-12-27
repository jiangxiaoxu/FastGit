/*
 * Copyright (C) 2008 Linus Torvalds
 */

#define DISABLE_SIGN_COMPARE_WARNINGS

#include "git-compat-util.h"
#include "pathspec.h"
#include "dir.h"
#include "environment.h"
#include "fsmonitor.h"
#include "gettext.h"
#include "parse.h"
#include "preload-index.h"
#include "progress.h"
#include "read-cache.h"
#include "thread-utils.h"
#include "repository.h"
#include "symlinks.h"
#include "trace2.h"
#include "config.h"
#ifdef WITH_FASTGIT
#include "compat/win32/fastgit.h"
#include "compat/win32/fastgit-preload.h"
#include "ewah/ewok.h"
#include "trace.h"
#endif

static struct fscache *fscache;

/*
 * By default we cap the parallelism to 20 threads, and we want
 * to have at least 500 lstat's per thread for it to
 * be worth starting a thread.
 */
#define MAX_PARALLEL (20)
#define THREAD_COST (500)

struct progress_data {
	unsigned long n;
	struct progress *progress;
	pthread_mutex_t mutex;
};

struct thread_data {
	pthread_t pthread;
	struct index_state *index;
	struct pathspec pathspec;
	struct progress_data *progress;
	int offset, nr;
	int t2_nr_lstat;
#ifdef WITH_FASTGIT
	struct fastgit_listing *scan, *borrowed;
	struct bitmap *matches;
	unsigned int borrowed_hits, workers, rank;
	struct fastgit_lookup lookup;
	uint64_t verify_ns, finished;
#endif
};

static void *preload_thread(void *_data)
{
	int nr, last_nr;
	struct thread_data *p = _data;
	struct index_state *index = p->index;
	struct cache_entry **cep = index->cache + p->offset;
	struct cache_def cache = CACHE_DEF_INIT;

#ifdef WITH_FASTGIT
	/* A rejected FSMN baseline still needs verification. Do that in
	 * Git's preload workers instead of leaving every bit to refresh. */
	int recheck = !p->scan && fastgit_direct_stat(index);
	struct fastgit_rebuild_batch batch = { 0 };
	int next = fastgit_rebuild_key ? p->nr : -1;
	int next_share = p->scan && !fastgit_rebuild_key ? p->nr : -1;
	int capture;

	if (p->scan && !fastgit_preload_uses_fscache(p->scan)) {
		p->t2_nr_lstat = fastgit_verify_preload(p->scan, p->offset, p->nr, p->rank);
		return NULL;
	}
	capture = p->scan && fastgit_preload_ready(p->scan);
#endif
	nr = p->nr;
	if (nr + p->offset > index->cache_nr)
		nr = index->cache_nr - p->offset;
	last_nr = nr;

	enable_fscache(nr);
#ifdef WITH_FASTGIT
	if (capture)
		fastgit_collect_preload_ids(p->scan);
#endif
	do {
		struct cache_entry *ce = *cep++;
		struct stat st;
#ifdef WITH_FASTGIT
		unsigned char id[16];

		if (nr == next_share)
			next_share -= (int)fastgit_preload_boundary(p->scan, p->rank, p->offset,
								     p->nr, p->nr - nr, 0);

		if (nr == next) {
			uint64_t start = getnanotime();

			next -= (int)fastgit_rebuild_batch(p->scan, &batch, cep - index->cache - 1);
			p->verify_ns += getnanotime() - start;
		}
#endif

		if (ce_stage(ce))
			continue;
		if (S_ISGITLINK(ce->ce_mode))
			continue;
		if (ce_uptodate(ce)) {
#ifdef WITH_FASTGIT
			/* Even an all-hit parent needs a directory listing for
			 * the helper's subsequent walk. Keep that work parallel. */
			if (fastgit_rebuild_key && fastgit_first_in_parent(ce, &p->lookup) &&
			    !threaded_has_symlink_leading_path(&cache, ce->name, ce_namelen(ce)))
				lstat(ce->name, &st);
#endif
			continue;
		}
		if (ce_skip_worktree(ce))
			continue;
		if ((ce->ce_flags & CE_FSMONITOR_VALID)
#ifdef WITH_FASTGIT
		    && !recheck
#endif
		    )
			continue;
		if (p->progress && !(nr & 31)) {
			struct progress_data *pd = p->progress;

			pthread_mutex_lock(&pd->mutex);
			pd->n += last_nr - nr;
			display_progress(pd->progress, pd->n);
			pthread_mutex_unlock(&pd->mutex);
			last_nr = nr;
		}
#ifdef WITH_FASTGIT
		if (p->matches) {
			if (!bitmap_get(p->matches, cep - index->cache - 1))
				continue;
		} else
#endif
		if (!ce_path_match(index, ce, &p->pathspec, NULL))
			continue;
#ifdef WITH_FASTGIT
		if (p->borrowed && fastgit_borrow_clean(p->borrowed, cep - index->cache - 1,
						      ce, &p->lookup)) {
			ce_mark_uptodate(ce);
			mark_fsmonitor_valid(index, ce);
			p->borrowed_hits++;
			continue;
		}
		if (p->scan && fastgit_borrow_late(p->scan, cep - index->cache - 1, ce, &p->lookup))
			continue;
		if (p->scan && !capture && fastgit_preload_ready(p->scan)) {
			/* Earlier listings have no IDs and stay local to Git.
			 * Only new, exact-name listings can supply candidates. */
			fastgit_collect_preload_ids(p->scan);
			cache_def_clear(&cache);
			cache = (struct cache_def)CACHE_DEF_INIT;
			capture = 1;
		}
#endif
		if (threaded_has_symlink_leading_path(&cache, ce->name, ce_namelen(ce)))
			continue;
		p->t2_nr_lstat++;
#ifdef WITH_FASTGIT
		if (capture) {
			if (fscache_lstat_file(ce->name, &st, id, &p->lookup.parent))
				continue;
		} else if (recheck) {
			if (fastgit_recheck_lstat(ce->name, &st))
				continue;
		} else
#endif
		if (lstat(ce->name, &st))
			continue;
		if (ie_match_stat(index, ce, &st, CE_MATCH_RACY_IS_DIRTY|CE_MATCH_IGNORE_FSMONITOR))
			continue;
		ce_mark_uptodate(ce);
#ifdef WITH_FASTGIT
		if (capture) {
			uint64_t start = getnanotime();

			fastgit_record_preload(p->scan, cep - index->cache - 1, id, &p->lookup);
			p->verify_ns += getnanotime() - start;
		}
#endif
		mark_fsmonitor_valid(index, ce);
	} while (--nr > 0);
#ifdef WITH_FASTGIT
	fastgit_end_rebuild_batch(p->scan, &batch);
#endif
	if (p->progress) {
		struct progress_data *pd = p->progress;

		pthread_mutex_lock(&pd->mutex);
		display_progress(pd->progress, pd->n + last_nr);
		pthread_mutex_unlock(&pd->mutex);
	}
	cache_def_clear(&cache);
	merge_fscache(fscache);
#ifdef WITH_FASTGIT
	if (p->scan) {
		p->finished = getnanotime();
		fastgit_finish_preload_worker(p->scan, p->offset, p->nr, p->workers, p->rank);
	}
#endif
	return NULL;
}

void preload_index(struct index_state *index,
		   const struct pathspec *pathspec,
		   unsigned int refresh_flags)
{
	int threads = 0, i, offset;
	struct thread_data stack[MAX_PARALLEL], *data = stack;
	struct progress_data pd;
	int t2_sum_lstat = 0;
	int core_preload_index = 1;
	unsigned int entries = index->cache_nr;
#ifdef WITH_FASTGIT
	struct fastgit_listing *scan, *borrowed = NULL;
	struct bitmap *matches = NULL;
	struct fastgit_scan_budget budget = { 0 };
	HANDLE reader = NULL;
	unsigned int by_parent = 0;
	unsigned int borrowed_hits = 0;
	uint64_t last_finished = 0, verify_ns = 0;
	uint64_t started, elapsed_ns;
#endif

	repo_config_get_bool(index->repo, "core.preloadindex", &core_preload_index);

	if (HAVE_THREADS && core_preload_index) {
		threads = entries / THREAD_COST;
		if (entries > 1 && threads < 2 && git_env_bool("GIT_TEST_PRELOAD_INDEX", 0))
			threads = 2;
	}
#ifdef WITH_FASTGIT
	/* Even a serial foreground command can request a stat-only rebuild.
	 * Never fall through to a second, unpublishable walk in the worker. */
	scan = fastgit_begin_preload(index, pathspec, threads >= 2 || fastgit_rebuild_key,
				     2 * THREAD_COST, &entries, &borrowed, &matches);
	if (fastgit_rebuild_key) {
		if (!scan)
			return;
		threads = max(threads, 2);
	}
	if (scan && !fastgit_preload_uses_fscache(scan)) {
		/* The queue contains only matching entries without a proof. */
		pathspec = NULL;
		threads = entries / THREAD_COST;
		if (threads < 2) {
			started = getnanotime();
			t2_sum_lstat = fastgit_verify_preload(scan, 0, entries, 0);
			elapsed_ns = getnanotime() - started;
			fastgit_end_preload(scan, t2_sum_lstat, 0, elapsed_ns);
			fastgit_note_preload(t2_sum_lstat, elapsed_ns);
			trace2_data_intmax("index", NULL, "preload/sum_lstat", t2_sum_lstat);
			return;
		}
	}
#endif
	if (threads < 2)
		return;

	fscache = getcache_fscache();
	trace2_region_enter("index", "preload", NULL);

	trace_performance_enter();
#ifdef WITH_FASTGIT
	if (scan) {
		int cores = online_cores();

		threads = min(threads, cores);
		/* The worker can read a smaller index than its caller did. */
		if (fastgit_rebuild_key)
			threads = min(threads, min((int)entries, 4));
	} else
#endif
	if (threads > MAX_PARALLEL)
		threads = MAX_PARALLEL;
#ifdef WITH_FASTGIT
	if (threads > 1 && (scan || fastgit_rebuild_bypass) &&
	    (!pathspec || !pathspec->nr) && entries >= 2 * THREAD_COST)
		reader = fastgit_parallel_preload(scan ? scan : borrowed, 2 * THREAD_COST,
						 MAX_PARALLEL, &budget, &threads);
	if (scan)
		trace2_data_intmax("fastgit", index->repo, "tracked/workers", threads);
	if (matches) {
		/* Keep the scope above for worker budgeting. The threads can
		 * share this read-only bitmap until run_diff_files takes it. */
		trace2_data_intmax("fastgit", index->repo, "pathspec/preload_literals",
				   pathspec->nr);
		pathspec = NULL;
	}
#endif
	offset = 0;
	if (threads > MAX_PARALLEL)
		ALLOC_ARRAY(data, threads);
	memset(data, 0, sizeof(*data) * threads);

	memset(&pd, 0, sizeof(pd));
	if (refresh_flags & REFRESH_PROGRESS && isatty(2)) {
		pd.progress = start_delayed_progress(index->repo,
						     _("Refreshing index"),
						     index->cache_nr);
		pthread_mutex_init(&pd.mutex, NULL);
	}

#ifdef WITH_FASTGIT
	started = getnanotime();
#endif
	for (i = 0; i < threads; i++) {
		struct thread_data *p = data+i;
		int err;

		p->index = index;
#ifdef WITH_FASTGIT
		p->scan = scan;
		p->borrowed = borrowed;
		p->matches = matches;
		p->workers = threads;
		p->rank = i;
#endif
		if (pathspec)
			copy_pathspec(&p->pathspec, pathspec);
		p->offset = offset;
		p->nr = DIV_ROUND_UP(entries - offset, threads - i);
		if (pd.progress)
			p->progress = &pd;
		offset += p->nr;
		err = pthread_create(&p->pthread, NULL, preload_thread, p);

		if (err)
			die(_("unable to create threaded lstat: %s"), strerror(err));
	}
	for (i = 0; i < threads; i++) {
		struct thread_data *p = data+i;
#if defined(WITH_FASTGIT) && !defined(NO_PTHREADS)
		if (scan)
			fastgit_wait_preload_worker(scan, p->pthread.handle);
#endif
		if (pthread_join(p->pthread, NULL))
			die("unable to join threaded lstat");
		t2_sum_lstat += p->t2_nr_lstat;
#ifdef WITH_FASTGIT
		by_parent += p->lookup.by_name;
		borrowed_hits += p->borrowed_hits;
		/* Worker checks overlap. Charge only the checks on the last
		 * worker to finish, preserving the wall time of the preload. */
		if (p->finished > last_finished) {
			last_finished = p->finished;
			verify_ns = p->verify_ns;
		}
#endif
	}
#ifdef WITH_FASTGIT
	elapsed_ns = getnanotime() - started;
	fastgit_release_workers(&budget);
#endif
	stop_progress(&pd.progress);
#ifdef WITH_FASTGIT
	fastgit_end_foreground_scan(reader);
	if (by_parent)
		trace2_data_intmax("fastgit", index->repo, "tracked/by_parent", by_parent);
	/* Keep the full wall time for diagnostics. Only an uncontended
	 * scan can teach the planner what this route normally costs. */
	if (scan)
		fastgit_end_preload(scan, t2_sum_lstat, verify_ns,
				    budget.contended ? 0 : elapsed_ns);
	if (borrowed) {
		fastgit_note_tracked(borrowed_hits, t2_sum_lstat);
		trace2_data_intmax("fastgit", index->repo, "tracked/hits", borrowed_hits);
		trace2_data_intmax("fastgit", index->repo, "tracked/checked", t2_sum_lstat);
		fastgit_end_listing(borrowed);
	}
	fastgit_note_preload(t2_sum_lstat, elapsed_ns);
#endif

	if (pathspec) {
		/* earlier we made deep copies for each thread to work with */
		for (i = 0; i < threads; i++)
			clear_pathspec(&data[i].pathspec);
	}

	if (data != stack)
		free(data);
	trace_performance_leave("preload index");

	trace2_data_intmax("index", NULL, "preload/sum_lstat", t2_sum_lstat);
	trace2_region_leave("index", "preload", NULL);
}

int repo_read_index_preload(struct repository *repo,
			    const struct pathspec *pathspec,
			    unsigned int refresh_flags)
{
	int retval = repo_read_index(repo);

	preload_index(repo->index, pathspec, refresh_flags);
	return retval;
}
