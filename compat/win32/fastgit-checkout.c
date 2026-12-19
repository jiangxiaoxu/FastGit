#define USE_THE_REPOSITORY_VARIABLE

#include "../../git-compat-util.h"
#include "../../config.h"
#include "../../entry.h"
#include "../../environment.h"
#include "../../read-cache-ll.h"
#include "../../repository.h"
#include "../../strbuf.h"
#include "../../trace.h"
#include "../../trace2.h"
#include "fastgit-checkout.h"
#include "fastgit-flush.h"
#include "fastgit-lfs.h"
#include "wsl.h"

#define FILE_WORKERS 8
#define CLONE_LANES 6
#define FLUSH_INTERVAL 4800
#define QUEUE_SIZE (FILE_WORKERS * 8)

/* Git checks and creates parent directories before dispatch. Workers
 * create the leaf exclusively and stat after close (Windows mtime). */
struct checkout_job {
	PTP_WORK work;
	HANDLE lanes;
	struct cache_entry *ce;
	struct fastgit_lfs_file file;
	wchar_t *name;
	int name_len;
	int *nr_checkouts;
	int offered, err;
	int64_t cloned;
	struct stat st;
};

struct fastgit_checkout {
	PTP_POOL pool;
	HANDLE lanes;
	struct fastgit_flush *flush;
	struct convert_driver *driver;
	struct checkout_job jobs[QUEUE_SIZE];
	unsigned head, pending, written, local, offered, flushes, since_flush;
	uint64_t cloned, copied;
	int failed;
	struct strbuf store;
	size_t prefix;
	wchar_t *source;
};

/* A later filter can die while other files are being written. Wait
 * for submitted writes on exit without touching the index. */
static struct fastgit_checkout *active_batch;

static void wait_at_exit(void)
{
	struct fastgit_checkout *batch = active_batch;

	if (!batch)
		return;
	for (unsigned i = 0; i < batch->pending; i++)
		WaitForThreadpoolWorkCallbacks(batch->jobs[(batch->head + i) % QUEUE_SIZE].work, FALSE);
}

static int open_source(struct fastgit_checkout *batch, const char *oid,
		       struct fastgit_lfs_file *file)
{
	LARGE_INTEGER actual;

	if (!batch->source)
		ALLOC_ARRAY(batch->source, MAX_LONG_PATH);
	strbuf_setlen(&batch->store, batch->prefix);
	strbuf_addf(&batch->store, "%.2s/%.2s/%.64s", oid, oid + 2, oid);
	if (xutftowcs_long_path(batch->source, batch->store.buf) < 0)
		return 0;
	file->handle = CreateFileW(batch->source, GENERIC_READ, FILE_SHARE_READ |
				   FILE_SHARE_DELETE, NULL, OPEN_EXISTING, 0, NULL);
	if (file->handle == INVALID_HANDLE_VALUE) {
		file->handle = NULL;
		return 0;
	}
	if (!GetFileSizeEx(file->handle, &actual) || actual.QuadPart != file->size) {
		fastgit_lfs_release(file);
		return 0;
	}
	return 1;
}

static void CALLBACK write_file_job(PTP_CALLBACK_INSTANCE instance UNUSED,
				    void *context, PTP_WORK work UNUSED)
{
	struct checkout_job *job = context;
	struct fastgit_lfs_file *file = &job->file;
	int fd;

	job->err = 0;
	fd = open(job->ce->name, O_WRONLY | O_CREAT | O_EXCL | O_NOINHERIT,
		  (job->ce->ce_mode & 0100) ? 0777 : 0666);
	if (fd < 0 || fastgit_lfs_write_bounded(file, fd, job->lanes, &job->cloned))
		job->err = errno ? errno : EIO;
	fastgit_lfs_release(file);
	if (fd >= 0 && close(fd) && !job->err)
		job->err = errno ? errno : EIO;
	/* Do not consult Git's cached directory listing from a worker. */
	if (!job->err && mingw_lstat(job->ce->name, &job->st))
		job->err = errno;
}

static void release_batch(struct fastgit_checkout *batch)
{
	fastgit_flush_end(batch->flush);
	for (size_t i = 0; i < QUEUE_SIZE; i++) {
		if (batch->jobs[i].work)
			CloseThreadpoolWork(batch->jobs[i].work);
		free(batch->jobs[i].name);
	}
	if (batch->pool)
		CloseThreadpool(batch->pool);
	if (batch->lanes)
		CloseHandle(batch->lanes);
	free(batch->source);
	strbuf_release(&batch->store);
	free(batch);
}

static int refs_volume(const char *path, DWORD *serial)
{
	wchar_t name[MAX_LONG_PATH], fs[16];
	HANDLE dir;
	int ok;

	if (xutftowcs_long_path(name, path) < 0)
		return 0;
	dir = CreateFileW(name, FILE_READ_ATTRIBUTES, FILE_SHARE_READ |
			  FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, OPEN_EXISTING,
			  FILE_FLAG_BACKUP_SEMANTICS, NULL);
	if (dir == INVALID_HANDLE_VALUE)
		return 0;
	ok = GetVolumeInformationByHandleW(dir, NULL, 0, serial, NULL, NULL,
					  fs, ARRAY_SIZE(fs)) && !_wcsicmp(fs, L"ReFS");
	CloseHandle(dir);
	return ok;
}

struct fastgit_checkout *fastgit_checkout_begin(void)
{
	static int registered;
	const char *root = repo_get_work_tree(the_repository);
	struct fastgit_checkout *batch;
	DWORD src, dst;

	/* Without NTFS name checks, Win32 may alias distinct index paths
	 * (literal backslashes, trailing dots and spaces). Keep Git's order. */
	if (active_batch || !root || !repo_protect_ntfs(the_repository) ||
	    !fastgit_lfs_capability("git-lfs filter-process") ||
	    !refs_volume(root, &dst))
		return NULL;
	CALLOC_ARRAY(batch, 1);
	if (!fastgit_lfs_store(&batch->store) ||
	    !refs_volume(batch->store.buf, &src) || src != dst) {
		release_batch(batch);
		return NULL;
	}
	batch->prefix = batch->store.len;
	if (!registered) {
		if (atexit(wait_at_exit)) {
			release_batch(batch);
			return NULL;
		}
		registered = 1;
	}
	active_batch = batch;
	/* Initialize lazy Windows path and mode settings on Git's main thread. */
	are_wsl_compatible_mode_bits_enabled();
	return batch;
}

static void complete_one(const struct checkout *state)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;
	struct checkout_job *job = &batch->jobs[batch->head];

	WaitForThreadpoolWorkCallbacks(job->work, FALSE);
	if (job->err) {
		errno = job->err;
		batch->failed = error_errno("unable to check out '%s'", job->ce->name);
	} else {
		update_ce_after_write(state, job->ce, &job->st);
		if (job->nr_checkouts)
			(*job->nr_checkouts)++;
		if (job->offered)
			batch->offered++;
		else
			batch->local++;
		batch->since_flush++;
		batch->cloned += job->cloned;
		batch->copied += job->file.size - job->cloned;
	}
	batch->head = (batch->head + 1) % QUEUE_SIZE;
	batch->pending--;
}

void fastgit_checkout_drain(const struct checkout *state)
{
	while (state->meta.fastgit_checkout->pending)
		complete_one(state);
	flush_fscache();
}

static void flush_batch(struct fastgit_checkout *batch)
{
	if (!batch->flush)
		return;
	if (fastgit_flush_run(batch->flush)) {
		trace_printf("fastgit-lfs: volume flush failed, disabling\n");
		fastgit_flush_end(batch->flush);
		batch->flush = NULL;
	} else {
		batch->flushes++;
	}
}

static struct checkout_job *prepare_job(struct fastgit_checkout *batch)
{
	struct checkout_job *job;

	if (batch->failed)
		return NULL;
	assert(batch->pending < QUEUE_SIZE);
	job = &batch->jobs[(batch->head + batch->pending) % QUEUE_SIZE];
	if (job->name_len < 0)
		return NULL;
	if (!batch->pool) {
		batch->pool = CreateThreadpool(NULL);
		if (!batch->pool)
			return NULL;
		SetThreadpoolThreadMaximum(batch->pool, FILE_WORKERS);
		batch->lanes = CreateSemaphoreW(NULL, CLONE_LANES, CLONE_LANES, NULL);
	}
	if (!batch->lanes)
		return NULL;
	if (!job->work) {
		TP_CALLBACK_ENVIRON env;

		InitializeThreadpoolEnvironment(&env);
		SetThreadpoolCallbackPool(&env, batch->pool);
		job->work = CreateThreadpoolWork(write_file_job, job, &env);
		DestroyThreadpoolEnvironment(&env);
		if (!job->work)
			return NULL;
	}
	return job;
}

static void submit_job(struct fastgit_checkout *batch, struct checkout_job *job)
{
	job->lanes = batch->lanes;
	SubmitThreadpoolWork(job->work);
	batch->pending++;
	batch->written++;
}

/* Use the handle authenticated by the filter after path selection and any
 * storage override. Never reopen it from a path supplied by the filter. */
int fastgit_checkout_offer(struct fastgit_checkout *batch, struct cache_entry *ce,
			   struct fastgit_lfs_file *file)
{
	struct checkout_job *job = prepare_job(batch);

	if (!job)
		return 0;
	job->ce = ce;
	job->offered = 1;
	job->file = *file;
	file->handle = NULL;
	submit_job(batch, job);
	return 1;
}

int fastgit_checkout_local(struct fastgit_checkout *batch,
			   struct fastgit_lfs_file *file, const char *src, size_t len)
{
	int64_t size;
	const char *oid = fastgit_lfs_pointer(src, len, &size);
	struct checkout_job *job;

	if (!file->candidate || !oid)
		return 0;
	job = prepare_job(batch);
	if (!job)
		return 0;
	/* A miss may fail a required filter. Resolve it before Git starts
	 * the next path, even when both destinations are new. */
	job->file.size = size;
	if (!open_source(batch, oid, &job->file))
		return 0;
	job->ce = file->candidate;
	job->offered = 0;
	file->queued = 1;
	submit_job(batch, job);
	return 1;
}

static void checkpoint(const struct checkout *state)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;

	if (batch->since_flush + batch->pending == FLUSH_INTERVAL)
		fastgit_checkout_drain(state);
	if (batch->since_flush == FLUSH_INTERVAL) {
		if (batch->local + batch->offered == FLUSH_INTERVAL && !batch->failed)
			batch->flush = fastgit_flush_begin(repo_get_work_tree(the_repository));
		flush_batch(batch);
		batch->since_flush = 0;
		trace_printf("fastgit-lfs: batch written=%u local=%u flushes=%u\n",
			     batch->written, batch->local, batch->flushes);
	}
}

/* O_EXCL must see case aliases in index order even with core.ignoreCase
 * disabled. Compare the UTF-16 names used on Windows, including prefixes. */
static int pending_collision(struct fastgit_checkout *batch, struct checkout_job *next)
{
	if (next->name_len < 0)
		return 1;
	for (unsigned i = 0; i < batch->pending; i++) {
		struct checkout_job *prev = &batch->jobs[(batch->head + i) % QUEUE_SIZE];
		int n = prev->name_len < next->name_len ? prev->name_len : next->name_len;

		if (prev->name_len != n && !is_dir_sep(prev->name[n]))
			continue;
		if (next->name_len != n && !is_dir_sep(next->name[n]))
			continue;
		if (CompareStringOrdinal(prev->name, n, next->name, n, TRUE) == CSTR_EQUAL)
			return 1;
	}
	return 0;
}

int fastgit_checkout_entry(const struct checkout *state, struct cache_entry *ce,
			   int *nr_checkouts)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;
	struct checkout_job *next;

	checkpoint(state);
	if (!S_ISREG(ce->ce_mode) || ce_stage(ce) || (ce->ce_flags & CE_WT_REMOVE)) {
		struct checkout plain = *state;

		fastgit_checkout_drain(state);
		plain.meta.fastgit_checkout = NULL;
		return checkout_entry(ce, &plain, NULL, nr_checkouts);
	}
	if (batch->pending == QUEUE_SIZE)
		complete_one(state);
	next = &batch->jobs[(batch->head + batch->pending) % QUEUE_SIZE];
	next->nr_checkouts = nr_checkouts;
	if (!next->name)
		ALLOC_ARRAY(next->name, MAX_LONG_PATH);
	next->name_len = xutftowcs(next->name, ce->name, MAX_LONG_PATH);
	/* ie_match_stat can invoke a clean filter for a racy entry. */
	if (batch->pending && (pending_collision(batch, next) ||
			       is_racy_timestamp(state->istate, ce)))
		fastgit_checkout_drain(state);
	return checkout_entry(ce, state, NULL, nr_checkouts);
}

void fastgit_checkout_filter(const struct checkout *state, struct convert_driver *driver)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;

	/* An unrelated smudge program may read the preceding files. */
	if (batch->pending && driver != batch->driver)
		fastgit_checkout_drain(state);
	batch->driver = driver;
}

int fastgit_checkout_finish(struct checkout *state)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;
	int failed;

	fastgit_checkout_drain(state);
	checkpoint(state);
	if (batch->since_flush)
		flush_batch(batch);
	failed = batch->failed;
	if (batch->written) {
		trace_printf("fastgit-lfs: worktree local=%u queued=%u cloned=%" PRIu64
			     " copied=%" PRIu64 " flushes=%u offered=%u\n", batch->local,
			     batch->written, batch->cloned, batch->copied, batch->flushes,
			     batch->offered);
		trace2_data_intmax("fastgit", the_repository, "worktree/local", batch->local);
		trace2_data_intmax("fastgit", the_repository, "worktree/queued", batch->written);
		trace2_data_intmax("fastgit", the_repository, "worktree/offered", batch->offered);
		trace2_data_intmax("fastgit", the_repository, "worktree/flushes", batch->flushes);
	}
	state->meta.fastgit_checkout = NULL;
	active_batch = NULL;
	release_batch(batch);
	return failed;
}
