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
	int retry, err;
	int64_t cloned;
	struct stat st;
};

struct fastgit_checkout {
	PTP_POOL pool;
	HANDLE lanes;
	struct fastgit_flush *flush;
	PTP_WORK flush_work;
	int flush_pending, flush_error;
	struct convert_driver *driver;
	struct checkout_job jobs[QUEUE_SIZE];
	unsigned head, pending, written, local, flushes, since_flush;
	uint64_t cloned, copied;
	uint64_t flush_ns, flush_wait_ns, flush_setup_ns;
	int failed;
	struct strbuf store;
	size_t prefix;
};

static void CALLBACK write_file_job(PTP_CALLBACK_INSTANCE instance UNUSED,
				    void *context, PTP_WORK work UNUSED)
{
	struct checkout_job *job = context;
	struct fastgit_lfs_file *file = &job->file;
	LARGE_INTEGER actual;
	int fd;

	/* A miss is retried through the filter before any output was created. */
	job->retry = 1;
	file->handle = CreateFileW(job->source, GENERIC_READ, FILE_SHARE_READ |
				   FILE_SHARE_DELETE, NULL, OPEN_EXISTING, 0, NULL);
	if (file->handle == INVALID_HANDLE_VALUE)
		return;
	if (!GetFileSizeEx(file->handle, &actual) || actual.QuadPart != file->size) {
		fastgit_lfs_release(file);
		return;
	}
	job->retry = job->err = 0;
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
	assert(!batch->flush_pending);
	if (batch->flush_work)
		CloseThreadpoolWork(batch->flush_work);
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

struct fastgit_checkout *fastgit_checkout_begin(void)
{
	const char *root = repo_get_work_tree(the_repository);
	const char *storage;
	struct fastgit_checkout *batch;
	DWORD src, dst;

	if (!root || !fastgit_lfs_capability("git-lfs filter-process") ||
	    !repo_config_get_value(the_repository, "lfs.storage", &storage) ||
	    !refs_volume(root, &dst))
		return NULL;
	CALLOC_ARRAY(batch, 1);
	strbuf_addf(&batch->store, "%s/lfs/objects/", repo_get_common_dir(the_repository));
	batch->prefix = batch->store.len;
	if (!refs_volume(batch->store.buf, &src) || src != dst) {
		release_batch(batch);
		return NULL;
	}
	/* Initialize lazy Windows path and mode settings on Git's main thread. */
	are_wsl_compatible_mode_bits_enabled();
	repo_protect_ntfs(the_repository);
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

		retry.meta.fastgit_checkout = NULL;
		batch->failed |= checkout_entry(job->ce, &retry, NULL, NULL);
	} else if (job->err) {
		errno = job->err;
		batch->failed = error_errno("unable to check out '%s'", job->ce->name);
	} else {
		update_ce_after_write(state, job->ce, &job->st);
		batch->local++;
		batch->since_flush++;
		batch->cloned += job->cloned;
		batch->copied += job->file.size - job->cloned;
	}
	batch->head = (batch->head + 1) % QUEUE_SIZE;
	batch->pending--;
}

void fastgit_checkout_wait(const struct checkout *state)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;

	for (unsigned i = 0; i < batch->pending; i++)
		WaitForThreadpoolWorkCallbacks(batch->jobs[(batch->head + i) % QUEUE_SIZE].work, FALSE);
}

static void drain(const struct checkout *state)
{
	while (state->meta.fastgit_checkout->pending)
		complete_one(state);
}

static void CALLBACK run_flush(PTP_CALLBACK_INSTANCE instance UNUSED,
			       void *context, PTP_WORK work UNUSED)
{
	struct fastgit_checkout *batch = context;
	uint64_t start = getnanotime();

	batch->flush_error = fastgit_flush_run(batch->flush);
	batch->flush_ns += getnanotime() - start;
}

/* Keep elevation and all Git state on the checkout thread. The separate
 * work item cannot consume one of the eight file workers. */
static void start_flushing(struct fastgit_checkout *batch)
{
	uint64_t start = getnanotime();
	const char *mode;

	batch->flush = fastgit_flush_begin(repo_get_work_tree(the_repository));
	mode = getenv("FASTGIT_LFS_FLUSH");
	if (batch->flush && (!mode || strcmp(mode, "sync")))
		batch->flush_work = CreateThreadpoolWork(run_flush, batch, NULL);
	batch->flush_setup_ns = getnanotime() - start;
}

static void finish_flush(struct fastgit_checkout *batch)
{
	uint64_t start;

	if (!batch->flush_pending)
		return;
	start = getnanotime();
	if (batch->flush_work)
		WaitForThreadpoolWorkCallbacks(batch->flush_work, FALSE);
	else
		run_flush(NULL, batch, NULL);
	batch->flush_wait_ns += getnanotime() - start;
	batch->flush_pending = 0;
	if (batch->flush_error) {
		trace_printf("fastgit-lfs: volume flush failed, disabling\n");
		fastgit_flush_end(batch->flush);
		batch->flush = NULL;
	} else {
		batch->flushes++;
	}
}

static void flush_batch(struct fastgit_checkout *batch)
{
	/* At most one further batch can be written before this barrier. */
	finish_flush(batch);
	if (!batch->flush)
		return;
	batch->flush_pending = 1;
	if (batch->flush_work)
		SubmitThreadpoolWork(batch->flush_work);
	else
		finish_flush(batch);
}

int fastgit_checkout_local(struct fastgit_checkout *batch,
			   struct fastgit_lfs_file *file, const char *src, size_t len)
{
	int64_t size;
	const char *oid = local_pointer(src, len, &size);
	struct checkout_job *job;

	if (!file->candidate || !oid || batch->failed)
		return 0;
	assert(batch->pending < QUEUE_SIZE);
	job = &batch->jobs[(batch->head + batch->pending) % QUEUE_SIZE];
	if (job->name_len < 0)
		return 0;
	if (!batch->pool) {
		batch->pool = CreateThreadpool(NULL);
		if (!batch->pool)
			return 0;
		SetThreadpoolThreadMaximum(batch->pool, FILE_WORKERS);
		batch->lanes = CreateSemaphoreW(NULL, CLONE_LANES, CLONE_LANES, NULL);
	}
	if (!batch->lanes)
		return 0;
	if (!job->work) {
		TP_CALLBACK_ENVIRON env;

		InitializeThreadpoolEnvironment(&env);
		SetThreadpoolCallbackPool(&env, batch->pool);
		job->work = CreateThreadpoolWork(write_file_job, job, &env);
		DestroyThreadpoolEnvironment(&env);
		if (!job->work)
			return 0;
		ALLOC_ARRAY(job->source, MAX_LONG_PATH);
	}
	strbuf_setlen(&batch->store, batch->prefix);
	strbuf_addf(&batch->store, "%.2s/%.2s/%.64s", oid, oid + 2, oid);
	if (xutftowcs_long_path(job->source, batch->store.buf) < 0)
		return 0;
	job->ce = file->candidate;
	job->file.size = size;
	job->lanes = batch->lanes;
	file->queued = 1;
	SubmitThreadpoolWork(job->work);
	batch->pending++;
	batch->written++;
	return 1;
}

/* Retire work outside checkout_entry_ca: a missing source may need a
 * normal delayed smudge, and that code owns a reusable path buffer. */
static void checkpoint(const struct checkout *state)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;

	if (batch->since_flush + batch->pending == FLUSH_INTERVAL)
		drain(state);
	if (batch->since_flush == FLUSH_INTERVAL) {
		if (batch->local == FLUSH_INTERVAL && !batch->failed)
			start_flushing(batch);
		flush_batch(batch);
		batch->since_flush = 0;
		trace_printf("fastgit-lfs: batch written=%u local=%u flushes=%u pending=%d\n",
			     batch->written, batch->local, batch->flushes, batch->flush_pending);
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

int fastgit_checkout_entry(const struct checkout *state, struct cache_entry *ce)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;
	struct checkout_job *next;
	struct conv_attrs ca;

	checkpoint(state);
	if (!S_ISREG(ce->ce_mode)) {
		drain(state);
		return checkout_entry(ce, state, NULL, NULL);
	}
	if (batch->pending == QUEUE_SIZE)
		complete_one(state);
	next = &batch->jobs[(batch->head + batch->pending) % QUEUE_SIZE];
	if (!next->name)
		ALLOC_ARRAY(next->name, MAX_LONG_PATH);
	next->name_len = xutftowcs(next->name, ce->name, MAX_LONG_PATH);
	if (pending_collision(batch, next))
		drain(state);
	convert_attrs(state->istate, &ca, ce->name);
	if (batch->pending && ca.drv != batch->driver) {
		/* An unrelated smudge program may read the preceding files. */
		drain(state);
		convert_attrs(state->istate, &ca, ce->name);
	}
	batch->driver = ca.drv;
	return checkout_entry_ca(ce, &ca, state, NULL, NULL);
}

int fastgit_checkout_finish(struct checkout *state)
{
	struct fastgit_checkout *batch = state->meta.fastgit_checkout;
	int failed;

	drain(state);
	checkpoint(state);
	if (batch->since_flush)
		flush_batch(batch);
	/* The last full batch may still be in flight even without a tail. */
	finish_flush(batch);
	failed = batch->failed;
	if (batch->written) {
		trace_printf("fastgit-lfs: worktree local=%u queued=%u cloned=%" PRIu64
			     " copied=%" PRIu64 " flushes=%u\n", batch->local,
			     batch->written, batch->cloned, batch->copied, batch->flushes);
		trace2_data_intmax("fastgit", the_repository, "worktree/local", batch->local);
		trace2_data_intmax("fastgit", the_repository, "worktree/flushes", batch->flushes);
		trace2_data_intmax("fastgit", the_repository, "worktree/flush_us", batch->flush_ns / 1000);
		trace2_data_intmax("fastgit", the_repository, "worktree/flush_wait_us", batch->flush_wait_ns / 1000);
		trace2_data_intmax("fastgit", the_repository, "worktree/flush_setup_us", batch->flush_setup_ns / 1000);
		trace2_data_intmax("fastgit", the_repository, "worktree/flush_async", !!batch->flush_work);
	}
	state->meta.fastgit_checkout = NULL;
	release_batch(batch);
	return failed;
}
