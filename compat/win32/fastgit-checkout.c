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
	wchar_t *source;
	wchar_t *name;
	int name_len;
	int *nr_checkouts;
	int offered, speculative, retry, err;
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
	unsigned speculative;
	bool initial;
	int overwrite;
	uint64_t cloned, copied;
	int failed;
	struct strbuf store;
	size_t prefix;
};

/* A later filter can die while other files are being written. Only wait
 * for submitted writes on exit, never start retries or touch the index. */
static struct fastgit_checkout *active_batch;

static void wait_at_exit(void)
{
	if (active_batch)
		fastgit_checkout_wait(active_batch);
}

static int open_source(struct checkout_job *job)
{
	struct fastgit_lfs_file *file = &job->file;
	LARGE_INTEGER actual;

	file->handle = CreateFileW(job->source, GENERIC_READ, FILE_SHARE_READ |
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

	/* A miss is retried through the filter before any output was created. */
	job->retry = job->speculative && !open_source(job);
	if (job->retry)
		return;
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
		free(batch->jobs[i].source);
		free(batch->jobs[i].name);
	}
	if (batch->pool)
		CloseThreadpool(batch->pool);
	if (batch->lanes)
		CloseHandle(batch->lanes);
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

struct fastgit_checkout *fastgit_checkout_begin(bool initial)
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
	batch->initial = initial;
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

/* This is deliberately a subset of the Git LFS pointer grammar. Every
 * other input, including an extension or a delayed retry, stays with LFS. */
static const char *local_pointer(const char *src, size_t len, int64_t *size)
{
	static const char header[] = "version https://git-lfs.github.com/spec/v1\noid sha256:";
	static const char empty[] = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
	const size_t fixed = sizeof(header) - 1 + GIT_SHA256_HEXSZ + 6;
	const char *oid, *p;
	int64_t n = 0;

	if (!src || len < fixed + 2 || len > fixed + 20 ||
	    memcmp(src, header, sizeof(header) - 1) || src[len - 1] != '\n' ||
	    memcmp(src + fixed - 6, "\nsize ", 6))
		return NULL;
	oid = src + sizeof(header) - 1;
	if (strspn(oid, "0123456789abcdef") != GIT_SHA256_HEXSZ ||
	    !memcmp(oid, empty, GIT_SHA256_HEXSZ))
		return NULL;
	p = src + fixed;
	if (*p == '0')
		return NULL;
	for (; p != src + len - 1; p++) {
		if (*p < '0' || *p > '9' || n > (INT64_MAX - (*p - '0')) / 10)
			return NULL;
		n = n * 10 + (*p - '0');
	}
	*size = n;
	return oid;
}

static void complete_one(const struct checkout *state)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;
	struct checkout_job *job = &batch->jobs[batch->head];

	WaitForThreadpoolWorkCallbacks(job->work, FALSE);
	if (job->retry) {
		struct checkout retry = *state;

		/* Git already cleared the path. Do not overwrite a new file
		 * that appeared during the lookup. */
		retry.meta.fastgit_checkout = NULL;
		retry.force = 0;
		flush_fscache();
		batch->failed |= checkout_entry(job->ce, &retry, NULL, job->nr_checkouts);
	} else if (job->err) {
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
	batch->speculative -= job->speculative;
	batch->pending--;
}

void fastgit_checkout_wait(struct fastgit_checkout *batch)
{
	for (unsigned i = 0; i < batch->pending; i++)
		WaitForThreadpoolWorkCallbacks(batch->jobs[(batch->head + i) % QUEUE_SIZE].work, FALSE);
}

int fastgit_checkout_overwrite(const struct checkout *state)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;

	batch->overwrite = 1;
	/* Resolve earlier lookups before touching a pre-existing path. An
	 * immediate required-filter failure must leave later edits intact. */
	if (!batch->speculative)
		return 0;
	fastgit_checkout_drain(state);
	return 1;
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
	batch->speculative += job->speculative;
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
	job->speculative = 0;
	job->file = *file;
	file->handle = NULL;
	submit_job(batch, job);
	return 1;
}

int fastgit_checkout_local(struct fastgit_checkout *batch,
			   struct fastgit_lfs_file *file, const char *src, size_t len)
{
	int64_t size;
	const char *oid = local_pointer(src, len, &size);
	struct checkout_job *job;

	if (!file->candidate || !oid)
		return 0;
	job = prepare_job(batch);
	if (!job)
		return 0;
	if (!job->source)
		ALLOC_ARRAY(job->source, MAX_LONG_PATH);
	strbuf_setlen(&batch->store, batch->prefix);
	strbuf_addf(&batch->store, "%.2s/%.2s/%.64s", oid, oid + 2, oid);
	if (xutftowcs_long_path(job->source, batch->store.buf) < 0)
		return 0;
	job->ce = file->candidate;
	job->offered = 0;
	job->file.size = size;
	/* Only a new leaf during initial checkout can defer the lookup.
	 * Otherwise resolve filter failures before touching the next path. */
	job->speculative = batch->initial && !batch->overwrite;
	if (!job->speculative && !open_source(job))
		return 0;
	file->queued = 1;
	submit_job(batch, job);
	return 1;
}

/* Retire work outside checkout_entry_ca: a missing source may need a
 * normal delayed smudge, and that code owns a reusable path buffer. */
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
	batch->overwrite = 0;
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

int fastgit_checkout_filter(const struct checkout *state, struct convert_driver *driver)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;
	int changed = batch->pending && driver != batch->driver;

	/* An unrelated smudge program may read the preceding files. */
	if (changed)
		fastgit_checkout_drain(state);
	batch->driver = driver;
	return changed;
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
