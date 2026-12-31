#define USE_THE_REPOSITORY_VARIABLE

#include "../../git-compat-util.h"
#include "../../environment.h"
#include "../../ewah/ewok.h"
#include "../../fsmonitor.h"
#include "../../hashmap.h"
#include "../../khash.h"
#include "../../preload-index.h"
#include "../../pretty.h"
#include "../../read-cache.h"
#include "../../repository.h"
#include "../../revision.h"
#include "../../strbuf.h"
#include "../../symlinks.h"
#include "../../trace.h"
#include "../../trace2.h"
#include "../win32.h"
#include "fastgit.h"
#include "fastgit-preload.h"
#include "lazyload.h"
#include "wsl.h"
#include <winternl.h>
#include <ntstatus.h>

typedef BOOL (WINAPI *stat_by_name_fn)(LPCWSTR, int, void *, ULONG);
typedef NTSTATUS (NTAPI *relative_stat_fn)(POBJECT_ATTRIBUTES, PIO_STATUS_BLOCK,
					   PVOID, ULONG, FILE_INFORMATION_CLASS);

/* Also the wire format. A zero ID revokes an earlier clean bit. */
struct tracked_entry {
	uint32_t pos;
	unsigned char id[16];
};

/* A Git worker owns each range. For deferred checks it releases the
 * scanned prefix to one spare verifier at a time. Only "ready" is
 * immutable (a suffix on direct reverse scans). The coordinator alone
 * advances "sent". The final fill retains the complete local results. */
struct preload_range {
	unsigned int offset, nr, scanned, ready, sent;
	SRWLOCK verifier;
};

struct tracked_refresh {
	uint32_t generation;
	const unsigned char *bits;
};

struct preload_exchange {
	HANDLE tick, mapping;
	/* Rebuilds use their own service-managed gate. Other readers
	 * share only a progress counter and an arrival count. */
	const uint32_t *signal;
	uint32_t *shared;
	unsigned int workers, reverse, reverse_workers, stride;
	unsigned int completed, verified, next_probe, next_offer, probes, observed, own;
	struct tracked_refresh replies[8];
	const struct tracked_refresh *latest;
	struct preload_range ranges[FLEX_ARRAY];
};

struct fastgit_listing {
	struct index_state *index;
	struct fastgit_view view;
	uint64_t git_start, fastgit_ns;
	stat_by_name_fn stat_by_name;
	relative_stat_fn relative_stat;
	HANDLE root;
	volatile LONG by_name, unverified;
	SRWLOCK progress_lock;
	SRWLOCK background_io;
	int parallel_rebuild;
	int progress_sent, progress_failed;
	struct tracked_entry *entries;
	size_t alloc;
	unsigned int full_nr, next_pos, finished_workers;
	unsigned int nr, hits, checked;
	int filtered, use_fscache, warm_fscache, collect_pages, passive;
	struct {
		struct preload_exchange *exchange;
		unsigned int pending, parents, bucket, late_hits;
		int deferred, probed;
	} route;
	struct cache_def leading;
};

static struct repository *requested;
static int status_requested, status_walk;
static struct {
	struct index_state *index;
	struct cache_entry **entries;
	struct cache_entry **native_entries;
	unsigned char token[16];
} preloaded;
static const struct index_state *direct;
static struct cache_entry **direct_entries;
static struct fastgit_listing *serial;
static struct {
	const struct rev_info *revs;
	struct index_state *index;
	struct cache_entry **entries;
	struct bitmap *matches;
	unsigned int nr;
} literal;
static struct {
	struct cache_entry **entries;
	unsigned int nr;
	unsigned char *bits;
} notified;

void fastgit_enable_preload(struct repository *repo)
{
	if (fastgit_active) {
		requested = repo;
		status_requested = status_walk = 0;
	}
}

void fastgit_enable_status_preload(struct repository *repo, int untracked)
{
	fastgit_enable_preload(repo);
	status_requested = fastgit_active ? untracked : 0;
	status_walk = fastgit_active;
	memset(&preloaded, 0, sizeof(preloaded));
}

/* A fallback can use Git's own merged FSCache locally. This is never
 * a ticket for publishing directory records from an earlier preload. */
int fastgit_native_preload(const struct index_state *istate)
{
	return istate->cache && (istate->cache == preloaded.native_entries ||
				 (preloaded.index == istate && preloaded.entries == istate->cache));
}

/* Only a successful tracked publication can extend its observation
 * to the directory fill. A zero token leaves the cache local to Git. */
int fastgit_take_preload_fscache(struct index_state *istate, unsigned char token[16])
{
	if (preloaded.index != istate || preloaded.entries != istate->cache)
		return 0;
	memcpy(token, preloaded.token, sizeof(preloaded.token));
	preloaded.index = NULL;
	return 1;
}

void fastgit_enable_diff_files(const struct rev_info *revs)
{
	fastgit_enable_preload(revs->repo);
	if (fastgit_active)
		fastgit_note_diff_pathspec(&revs->diffopt.pathspec);
	/* setup_revisions() copies prune_data for preload unless --full-diff. */
	if (fastgit_active && !revs->full_diff && !revs->ps_matched)
		literal.revs = revs;
}

/* A negative insertion point can be the first unmerged stage. */
static unsigned int lower_bound_pos(struct index_state *istate,
				    const char *name, int len)
{
	int pos = index_name_pos_sparse(istate, name, len);

	return pos < 0 ? -(pos + 1) : pos;
}

/* Literal matches are the union of exact names and directory prefixes.
 * "a.txt" sorts between "a" and "a/", so look up both independently.
 * Keep original index positions, including every unmerged stage. */
struct bitmap *fastgit_literal_matches(struct index_state *istate,
				       const struct pathspec *ps)
{
	struct strbuf dir = STRBUF_INIT;
	unsigned int *ends = NULL, nr = istate->cache_nr;
	struct bitmap *matches;

	if (!fastgit_active || !nr || istate->sparse_index ||
	    ps->nr < 2 || ps->magic != PATHSPEC_LITERAL)
		return NULL;
	/* Aggregate magic alone would accept a mixture with plain globs. */
	for (int i = 0; i < ps->nr; i++) {
		const struct pathspec_item *item = ps->items + i;

		if (item->magic != PATHSPEC_LITERAL ||
		    item->len <= 0 || item->len == INT_MAX)
			return NULL;
	}

	matches = bitmap_word_alloc(DIV_ROUND_UP((size_t)nr, BITS_IN_EWORD));
	for (int i = 0; i < ps->nr; i++) {
		const struct pathspec_item *item = ps->items + i;
		int len = item->len - (item->match[item->len - 1] == '/');
		unsigned int pos = lower_bound_pos(istate, item->match, len);

		for (; pos < nr; pos++) {
			const struct cache_entry *ce = istate->cache[pos];

			if (ce_namelen(ce) != (unsigned int)len ||
			    memcmp(ce->name, item->match, len))
				break;
			if (len == item->len || S_ISDIR(ce->ce_mode) ||
			    S_ISGITLINK(ce->ce_mode))
				bitmap_set(matches, pos);
		}

		strbuf_reset(&dir);
		strbuf_add(&dir, item->match, len);
		strbuf_addch(&dir, '/');
		pos = lower_bound_pos(istate, dir.buf, len + 1);
		if (pos < nr && starts_with(istate->cache[pos]->name, dir.buf)) {
			unsigned int end;

			/* One past this prefix in the bytewise index order. */
			dir.buf[len]++;
			end = lower_bound_pos(istate, dir.buf, len + 1);
			if (!ends)
				CALLOC_ARRAY(ends, nr);
			if (ends[pos] < end)
				ends[pos] = end;
		}
	}
	strbuf_release(&dir);
	/* Sweep overlapping or repeated subtrees only once. */
	if (ends) {
		unsigned int end = 0;

		for (unsigned int i = 0; i < nr; i++) {
			if (ends[i] > end)
				end = ends[i];
			if (i < end)
				bitmap_set(matches, i);
		}
		free(ends);
	}
	trace2_data_intmax("fastgit", istate->repo, "pathspec/literals", ps->nr);
	return matches;
}

struct bitmap *fastgit_take_diff_files_matches(const struct rev_info *revs)
{
	struct index_state *istate = revs->diffopt.repo->index;
	struct bitmap *matches;

	if (revs != literal.revs)
		return NULL;
	matches = literal.matches;
	if (matches && (revs->full_diff || revs->ps_matched ||
			literal.index != istate || literal.entries != istate->cache ||
			literal.nr != istate->cache_nr || istate->sparse_index)) {
		bitmap_free(matches);
		matches = NULL;
	}
	if (matches)
		trace2_data_intmax("fastgit", istate->repo, "pathspec/diff_literals",
				   revs->diffopt.pathspec.nr);
	memset(&literal, 0, sizeof(literal));
	return matches;
}

int fastgit_direct_stat(const struct index_state *istate)
{
	return istate && istate == direct && istate->cache == direct_entries;
}

/* Win32 also resolves short aliases, which a directory listing does
 * not expose as a separate entry. Let Git verify those spellings. */
static int needs_spelling_check(const char *path)
{
	return has_non_ascii(path) || strchr(path, '~');
}

int fastgit_recheck_lstat(const char *path, struct stat *st)
{
	/* Ignore a stale FSMN bit without losing Git's spelling check.
	 * Opening the old name directly can find its case-only replacement. */
	if (core_fscache && (!repo_ignore_case(the_repository) || needs_spelling_check(path)))
		return lstat(path, st);
	return mingw_lstat(path, st);
}

/* A clean filter can change another file before Git reaches its entry. */
void fastgit_before_filter(void)
{
	if (serial)
		serial->filtered = 1;
}

/* An explicit notification wins even if our observer still has a hit.
 * An unset FSMN bit alone is common without an on-disk extension. */
void fastgit_note_fsmonitor(struct index_state *istate, unsigned int pos)
{
	if (istate != the_repository->index || !fastgit_cache_enabled(istate) ||
	    pos >= istate->cache_nr)
		return;
	if (notified.entries != istate->cache || notified.nr != istate->cache_nr) {
		free(notified.bits);
		CALLOC_ARRAY(notified.bits, DIV_ROUND_UP((size_t)istate->cache_nr, 8));
		notified.entries = istate->cache;
		notified.nr = istate->cache_nr;
	}
	notified.bits[pos / 8] |= 1u << (pos % 8);
}

static int regular_entry(const struct cache_entry *ce)
{
	return (ce->ce_mode == 0100644 || ce->ce_mode == 0100755) && !ce_stage(ce) &&
		!(ce->ce_flags & (CE_VALID | CE_SKIP_WORKTREE | CE_INTENT_TO_ADD |
				  CE_REMOVE | CE_UPDATE | CE_ADDED));
}

static int bit_set(const struct fastgit_listing *scan, unsigned int pos)
{
	return scan->view.hit && (scan->view.data[pos / 8] & (1u << (pos % 8)));
}

static int reusable_slot(const struct fastgit_listing *scan, unsigned int pos,
			 const struct cache_entry *ce)
{
	struct index_state *istate = scan->index;

	if (scan->filtered || is_racy_timestamp(istate, ce) ||
	    (!ce->ce_stat_data.sd_size &&
	     !is_empty_blob_oid(&ce->oid, istate->repo->hash_algo)) ||
	    (notified.entries == istate->cache && pos < notified.nr &&
	     (notified.bits[pos / 8] & (1u << (pos % 8)))))
		return 0;
	return 1;
}

static int verified_hit(const struct fastgit_listing *scan, unsigned int pos,
			const struct cache_entry *ce)
{
	return bit_set(scan, pos) && reusable_slot(scan, pos, ce);
}

static int clean_hit(struct fastgit_listing *scan, unsigned int pos,
		     const struct cache_entry *ce)
{
	if (!verified_hit(scan, pos, ce))
		return 0;
	scan->hits++;
	return 1;
}

/* Git's first lstat in a parent loads the whole directory. Keep one
 * lookup per thread and parent when a directory walk still follows. */
int fastgit_first_in_parent(const struct cache_entry *ce, struct fastgit_lookup *lookup)
{
	unsigned int len = ce_namelen(ce);

	while (len && ce->name[len - 1] != '/')
		len--;
	if (lookup->warm_parent && lookup->warm_len == len &&
	    !memcmp(lookup->warm_parent, ce->name, len))
		return 0;
	lookup->warm_parent = ce->name;
	lookup->warm_len = len;
	return 1;
}

/* Git owns the pathspec check and each thread counts its own hits. */
int fastgit_borrow_clean(const struct fastgit_listing *scan, unsigned int pos,
			 const struct cache_entry *ce, struct fastgit_lookup *lookup)
{
	if (!regular_entry(ce) || !verified_hit(scan, pos, ce))
		return 0;
	return !scan->warm_fscache || !fastgit_first_in_parent(ce, lookup);
}

static struct fastgit_listing *begin_scan(struct index_state *istate, int use_fscache,
					 int untracked, unsigned int flags)
{
	static const unsigned char no_ticket[16];
	DECLARE_PROC_ADDR(kernel32.dll, BOOL, WINAPI, GetFileInformationByName,
			  LPCWSTR, int, void *, ULONG);
	int saved_errno = errno;
	const struct repo_config_values *cfg = repo_config_values(istate->repo);
	unsigned char key[32] = {
		/* Version 2 requires a single-link check even after enumeration. */
		2, !!cfg->check_stat, !!cfg->trust_ctime, !!cfg->trust_executable_bit,
		!!cfg->ignore_case, !!cfg->has_symlinks, !!are_long_paths_enabled(),
		!!are_wsl_compatible_mode_bits_enabled(), !!use_fscache,
		/* An insensitive Win32 lookup cannot prove an exact FSCache name. */
		use_fscache && !cfg->ignore_case,
		/* Rebuild plan, then the spelling rules of the caller. */
		untracked, cfg->ignore_case && !core_fscache
	};
	struct fastgit_listing *scan;
	struct fastgit_view view;

	(void)BUILD_ASSERT_OR_ZERO(sizeof(struct file_stat_by_name) == 104);
	(void)BUILD_ASSERT_OR_ZERO(offsetof(struct file_stat_by_name, id) == 88);
	(void)BUILD_ASSERT_OR_ZERO(sizeof(struct tracked_entry) == 20);
	/* No ticket means Git owns the entire preload, including its thread
	 * count and FSCache. A directory request may still succeed on NTFS. */
	/* A direct Win32 stat can open a differently cased name that Git's
	 * FSCache reports missing. Only its exact-name preload can certify
	 * this configuration, including when a worker enables FSCache later. */
	if ((!cfg->ignore_case && core_fscache && !use_fscache) ||
	    are_wsl_compatible_mode_bits_enabled() || cfg->apply_sparse_checkout ||
	    (istate->cache_changed & (CE_ENTRY_CHANGED | CE_ENTRY_ADDED | CE_ENTRY_REMOVED)) ||
	    !INIT_PROC_ADDR(GetFileInformationByName) ||
	    !fastgit_cache_begin(istate, FASTGIT_TRACKED, key, sizeof(key), &view, flags))
		goto native;
	if (view.hit &&
	    (!view.data || view.len != DIV_ROUND_UP((size_t)istate->cache_nr, 8))) {
		fastgit_cache_release(&view);
		goto native;
	}
	if (view.supplement || (view.hit && !memcmp(view.token, no_ticket, sizeof(no_ticket)))) {
		/* A preview cannot provide a directory or writer ticket. */
		fastgit_rebuild_bypass = 1;
		fastgit_active = fastgit_lfs_preview = 0;
		trace2_data_intmax("fastgit", istate->repo, "rebuild_partial", 1);
	}
	CALLOC_ARRAY(scan, 1);
	scan->index = istate;
	scan->full_nr = istate->cache_nr;
	strbuf_init(&scan->leading.path, 0);
	scan->view = view;
	scan->stat_by_name = GetFileInformationByName;
	scan->use_fscache = use_fscache &&
		(fastgit_rebuild_key || !scan->view.hit || !cfg->ignore_case);
	scan->warm_fscache = use_fscache && !scan->use_fscache;
	/* No leading-path result from before the ticket can certify a file. */
	if (!fastgit_rebuild_bypass || view.supplement) {
		flush_fscache();
		invalidate_lstat_cache();
	}
	errno = saved_errno;
	return scan;

native:
	/* Never trust stale FSMonitor valid bits in refresh, diff or ls-files.
	 * Otherwise Git can also keep using its own lstat implementation. */
	direct = fsm_settings__get_mode(istate->repo) > FSMONITOR_MODE_DISABLED ? istate : NULL;
	direct_entries = istate->cache;
	errno = saved_errno;
	return NULL;
}

static int has_id(const struct tracked_entry *entry)
{
	static const unsigned char zero[16];
	return memcmp(entry->id, zero, sizeof(zero)) != 0;
}

static int use_stat(const struct fastgit_listing *scan, const char *path,
		    struct file_stat_by_name *info, struct stat *st, unsigned char *id)
{
	if ((info->attributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) ||
	    info->links != 1 || info->volume != scan->view.volume)
		return 0;

	/* A raw Win32 match on an ambiguous name is only reusable by
	 * raw readers. To share with FSCache, also prove that Git can
	 * find this spelling. Preload already supplied the exact ID. */
	if (core_fscache && !scan->use_fscache && needs_spelling_check(path) &&
	    repo_ignore_case(scan->index->repo) &&
	    (!is_fscache_enabled(path) || lstat(path, st)))
		return 0;

	/* Match mingw_lstat, including creation time as ctime. */
	memset(st, 0, sizeof(*st));
	st->st_nlink = 1;
	st->st_mode = file_attr_to_st_mode(info->attributes, 0, path);
	st->st_size = info->size.QuadPart;
	filetime_to_timespec(&info->accessed, &st->st_atim);
	filetime_to_timespec(&info->written, &st->st_mtim);
	filetime_to_timespec(&info->created, &st->st_ctim);
	memcpy(id, info->id, sizeof(info->id));
	return 1;
}

static int query_by_name(const struct fastgit_listing *scan, const char *path,
			 struct file_stat_by_name *info)
{
	wchar_t name[MAX_LONG_PATH];

	return xutftowcs_long_path(name, path) >= 0 &&
		scan->stat_by_name(name, 3, info, sizeof(*info));
}

static int read_stat(const struct fastgit_listing *scan, const char *path,
		     struct stat *st, unsigned char *id)
{
	struct file_stat_by_name info;

	if (query_by_name(scan, path, &info) && use_stat(scan, path, &info, st, id))
		return 0;
	return fastgit_recheck_lstat(path, st);
}

static void prepare_relative_stat(struct fastgit_listing *scan)
{
	DECLARE_PROC_ADDR(ntdll.dll, NTSTATUS, NTAPI, NtQueryInformationByName,
			  POBJECT_ATTRIBUTES, PIO_STATUS_BLOCK, PVOID, ULONG,
			  FILE_INFORMATION_CLASS);
	int saved_errno = errno;

	if (scan->nr > 1 && scan->stat_by_name && repo_protect_ntfs(scan->index->repo) &&
	    INIT_PROC_ADDR(NtQueryInformationByName)) {
		scan->root = CreateFileW(fastgit_rebuild_root ? fastgit_rebuild_root : L".",
					 FILE_TRAVERSE | FILE_READ_ATTRIBUTES,
					 FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
					 NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
		if (scan->root != INVALID_HANDLE_VALUE)
			scan->relative_stat = NtQueryInformationByName;
	}
	errno = saved_errno;
}

/* Each thread crosses this boundary once. The service first establishes
 * observation and arms the mapping. Never wait for startup or use a root
 * handle acquired before that point to certify a later lookup. */
int fastgit_preload_ready(struct fastgit_listing *scan)
{
	if (scan->passive)
		return 0;
	if (!scan->view.gate)
		return 1;
	if (__atomic_load_n(scan->view.gate, __ATOMIC_ACQUIRE) != 1)
		return 0;
	AcquireSRWLockExclusive(&scan->progress_lock);
	if (!scan->root)
		prepare_relative_stat(scan);
	ReleaseSRWLockExclusive(&scan->progress_lock);
	return 1;
}

/* FSCache already checked the leading path and can lend its directory
 * handle. Direct scans resolve the entire path from the worktree root. */
static int query_relative(const struct fastgit_listing *scan,
			  struct fastgit_lookup *lookup, const struct cache_entry *ce,
			  struct file_stat_by_name *info)
{
	OBJECT_ATTRIBUTES attrs = { 0 };
	IO_STATUS_BLOCK io = { 0 };
	NTSTATUS status;
	UNICODE_STRING name;
	wchar_t buf[MAX_PATH];
	int len, base = 0;

	if (!scan->relative_stat || lookup->unsupported)
		return 0;
	/* This name stays relative to an open directory handle. Apply
	 * the same MAX_PATH test as the foreground's Win32 lookup. */
	if (fastgit_rebuild_root) {
		len = xutftowcs(buf, ce->name, ARRAY_SIZE(buf));
		if (len <= 0 || wcslen(fastgit_rebuild_root) + 1 + len >= MAX_PATH)
			return 0;
	} else
		len = xutftowcs_path(buf, ce->name);
	/* Leave long paths and Win32 name translation to the regular path. */
	if (len <= 0 || is_dir_sep(buf[0]) || buf[1] == L':' ||
	    !verify_path(ce->name, ce->ce_mode))
		return 0;
	for (int i = 0; i < len; i++) {
		if (buf[i] == L'/') {
			buf[i] = L'\\';
			if (lookup->parent)
				base = i + 1;
		}
		/* Win32 also recognizes COM/LPT with superscript digits. */
		else if (buf[i] == 0xb9 || buf[i] == 0xb2 || buf[i] == 0xb3)
			return 0;
	}
	name.Buffer = buf + base;
	name.Length = (len - base) * sizeof(*buf);
	name.MaximumLength = sizeof(buf) - base * sizeof(*buf);
	InitializeObjectAttributes(&attrs, &name, OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE,
				   lookup->parent ? lookup->parent : scan->root, NULL);
	/* FileStatBasicInformation postdates the API. Stop probing unsupported
	 * systems in this worker, but keep trying after path-specific errors. */
	status = scan->relative_stat(&attrs, &io, info, sizeof(*info), (FILE_INFORMATION_CLASS)77);
	if (!status)
		status = io.Status;
	if (status || io.Information != sizeof(*info)) {
		if (!status || status == STATUS_INVALID_PARAMETER ||
		    status == STATUS_INVALID_INFO_CLASS || status == STATUS_INFO_LENGTH_MISMATCH ||
		    status == STATUS_NOT_IMPLEMENTED || status == STATUS_NOT_SUPPORTED ||
		    status == STATUS_INVALID_DEVICE_REQUEST)
			lookup->unsupported = 1;
		return 0;
	}
	return 1;
}

static int match_entry(struct fastgit_listing *scan, const struct cache_entry *ce,
		       struct tracked_entry *entry,
		       struct stat *st, int err)
{
	if (err || ie_match_stat(scan->index, ce, st,
				 CE_MATCH_RACY_IS_DIRTY | CE_MATCH_IGNORE_FSMONITOR)) {
		memset(entry->id, 0, sizeof(entry->id));
		return 0;
	}
	return 1;
}

static void append_entry(struct fastgit_listing *scan, const struct tracked_entry *entry)
{
	ALLOC_GROW(scan->entries, scan->nr + 1, scan->alloc);
	scan->entries[scan->nr++] = *entry;
}

static struct fastgit_listing *begin_serial(struct index_state *istate,
					   unsigned int pathspec_items, int untracked)
{
	serial = begin_scan(istate, 0, untracked, 0);
	if (!serial)
		return NULL;
	serial->view.fill.mode = FASTGIT_TRACKED_SERIAL;
	serial->view.fill.pathspec_items = pathspec_items;
	serial->git_start = getnanotime();
	return serial;
}

/* ls-files -m -o can fill the directory cache inside the tracked scan. */
void fastgit_charge_listing(struct index_state *istate, uint64_t fastgit_ns)
{
	if (serial && serial->index == istate && serial->git_start)
		serial->fastgit_ns += fastgit_ns;
}

static void finish_traversal(struct fastgit_listing *scan, uint64_t fastgit_ns)
{
	if (scan->git_start) {
		uint64_t elapsed = getnanotime() - scan->git_start;

		if (elapsed > fastgit_ns)
			scan->view.fill.git_ns = elapsed - fastgit_ns;
	}
}

static void start_exchange(struct fastgit_listing *scan, unsigned int workers);

HANDLE fastgit_parallel_preload(struct fastgit_listing *scan, unsigned int minimum,
			       int native_limit, struct fastgit_scan_budget *budget, int *workers)
{
	uint64_t volume;

	/* A contributor still has one private FSCache per worker. A wide
	 * parent must not be enumerated more often just to stage a frame. */
	if (scan && scan->view.gate && scan->use_fscache)
		*workers = min(*workers, native_limit);
	/* Direct scans already have a filtered queue. With exact-name
	 * FSCache the threads still cover the entire index, even on hits. */
	if (!fastgit_rebuild_key && scan && scan->use_fscache &&
	    scan->full_nr - scan->hits < minimum)
		return NULL;
	volume = fastgit_worktree_volume(scan ? scan->view.volume : 0);
	if (!volume)
		return NULL;
	/* Splitting one large parent across many private caches can make
	 * every worker enumerate all of its children. */
	if (scan && scan->route.deferred && scan->route.parents < (unsigned int)*workers)
		*workers = scan->route.parents;
	/* Keep Git's full parallelism for directory enumerations. */
	*workers = fastgit_scan_workers(budget, volume, *workers,
					scan && scan->view.supplement && !scan->use_fscache);
	if (fastgit_rebuild_key) {
		scan->parallel_rebuild = 1;
		return NULL;
	}
	if (scan && scan->entries && fastgit_preload_reader())
		start_exchange(scan, *workers);
	return fastgit_foreground_scan(volume);
}

void fastgit_end_foreground_scan(HANDLE reader)
{
	if (!reader)
		return;
	if (WaitForSingleObject(reader, 0) == WAIT_OBJECT_0)
		trace2_data_intmax("fastgit", NULL, "scan/rebuild_yield", 1);
	CloseHandle(reader);
}

#define EARLY_PROGRESS 1024u
#define MIN_PROGRESS (16u * 1024)
#define MAX_PROGRESS (128u * 1024)

static void close_exchange(struct preload_exchange *exchange)
{
	if (!exchange)
		return;
	if (exchange->tick)
		CloseHandle(exchange->tick);
	if (exchange->shared) {
		__atomic_sub_fetch(exchange->shared + 2, 1, __ATOMIC_RELAXED);
		UnmapViewOfFile(exchange->shared);
	}
	if (exchange->mapping)
		CloseHandle(exchange->mapping);
	for (unsigned int i = 0; i < exchange->probes; i++)
		if (exchange->replies[i].bits)
			fastgit_free_refresh(exchange->replies[i].bits);
	free(exchange);
}

/* There is no service-managed gate for ordinary Begin tickets. Scope
 * the notification to the root and index. A collision only prompts a
 * probe under this reader's own ticket, never a positive result. */
static uint32_t *shared_progress(struct fastgit_listing *scan, HANDLE *mapping)
{
	FILE_ID_INFO id;
	uint64_t halves[2];
	char name[128];

	if (!scan->relative_stat || !core_fscache ||
	    !GetFileInformationByHandleEx(scan->root, FileIdInfo, &id, sizeof(id)) ||
	    id.VolumeSerialNumber != scan->view.volume)
		return NULL;
	memcpy(halves, id.FileId.Identifier, sizeof(halves));
	xsnprintf(name, sizeof(name), "Local\\FastGit.refresh.v2.%016" PRIX64
		  ".%016" PRIX64 "%016" PRIX64 ".%08X.%08X.%08X",
		  scan->view.volume, halves[1], halves[0], scan->full_nr,
		  oidhash(&scan->index->oid),
		  memhash(&scan->index->timestamp, sizeof(scan->index->timestamp)));
	*mapping = CreateFileMappingA(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE,
				      0, 3 * sizeof(uint32_t), name);
	if (!*mapping)
		return NULL;
	return MapViewOfFile(*mapping, FILE_MAP_WRITE, 0, 0, 3 * sizeof(uint32_t));
}

static void start_exchange(struct fastgit_listing *scan, unsigned int workers)
{
	unsigned int pending = scan->use_fscache ? scan->full_nr - scan->hits : scan->nr;
	struct preload_exchange *exchange;

	/* Preserve the service's bitmap bound. Direct and FSCache scans
	 * use the same protocol even when Begin had no usable results. */
	if (!workers || !pending || scan->view.fill.pathspec_items || !repo_ignore_case(scan->index->repo) ||
	    scan->full_nr > 32u * 1024 * 1024 || (!scan->view.gate && pending < MIN_PROGRESS))
		return;
	exchange = calloc(1, st_add(sizeof(*exchange), st_mult(workers, sizeof(*exchange->ranges))));
	if (!exchange)
		return;
	exchange->workers = workers;
	/* Worker offsets count physical slots with FSCache, including hits.
	 * A short pending list must not exhaust all probes at the front. */
	exchange->stride = max(64u, DIV_ROUND_UP(scan->nr, ARRAY_SIZE(exchange->replies)));
	exchange->next_offer = min(EARLY_PROGRESS, exchange->stride / 4);
	if (scan->passive)
		exchange->next_probe = min(4 * EARLY_PROGRESS, exchange->stride);
	exchange->signal = scan->view.gate;
	if (exchange->signal) {
		/* The trigger scans forward. Walk a follower's direct queue
		 * from the other end so early proofs cover unchecked slots. */
		exchange->reverse = scan->view.supplement && !scan->use_fscache;
	} else {
		exchange->signal = exchange->shared = shared_progress(scan, &exchange->mapping);
		if (!exchange->signal)
			goto fail;
		/* Preserve the second direct reader's reverse traversal.
		 * FSCache workers always follow Git's index order. */
		__atomic_add_fetch(exchange->shared + 2, 1, __ATOMIC_RELAXED);
		exchange->reverse = __atomic_add_fetch(exchange->shared, 1, __ATOMIC_RELAXED) == 2 &&
			!scan->use_fscache;
	}
	exchange->tick = CreateEventA(NULL, FALSE, FALSE, NULL);
	if (!exchange->tick)
		goto fail;
	scan->route.exchange = exchange;
	if (!scan->view.gate && !scan->route.pending)
		fastgit_note_preload_route(scan->use_fscache);
	return;

fail:
	close_exchange(exchange);
}

static int has_peers(const struct preload_exchange *exchange)
{
	return __atomic_load_n(exchange->signal + 2, __ATOMIC_ACQUIRE) >
		(exchange->shared ? 1u : 0u);
}

/* Rebuild gates count peer notifications directly. Ordinary readers
 * share one counter. Don't invalidate a fresh view on our own offer. */
static unsigned int peer_progress(const struct preload_exchange *exchange)
{
	/* Read in reverse publication order. Racing our own offer can
	 * transiently overcount progress, never hide a peer's new one. */
	unsigned int own = __atomic_load_n(&exchange->own, __ATOMIC_ACQUIRE);

	return __atomic_load_n(exchange->signal + 1, __ATOMIC_ACQUIRE) - own;
}

static int spare_checks(const struct fastgit_listing *scan)
{
	return scan->use_fscache && (scan->view.gate || scan->route.deferred);
}

static unsigned int range_step(unsigned int count)
{
	return min(EARLY_PROGRESS, max(32u, DIV_ROUND_UP(count, 32)));
}

static void verified_prefix(struct preload_exchange *exchange, struct preload_range *range,
			    unsigned int done, unsigned int added)
{
	unsigned int verified;

	__atomic_store_n(&range->ready, done, __ATOMIC_RELEASE);
	verified = __atomic_add_fetch(&exchange->verified, added, __ATOMIC_RELAXED);
	if (verified >= __atomic_load_n(&exchange->next_offer, __ATOMIC_RELAXED) &&
	    has_peers(exchange))
		SetEvent(exchange->tick);
}

/* A directory ID alone isn't ready: it can still be replaced in the
 * spare pass. The worker never waits for that pass or a peer. */
unsigned int fastgit_preload_boundary(struct fastgit_listing *scan, unsigned int rank,
				      unsigned int offset, unsigned int count,
				      unsigned int done)
{
	struct preload_exchange *exchange = scan->route.exchange;
	unsigned int step, completed;
	struct preload_range *range;

	if (!exchange)
		return count;
	range = exchange->ranges + rank;
	step = range_step(count);
	if (!done) {
		range->offset = offset;
		range->nr = count;
		return step;
	}
	/* Only a trigger lends unfinished ranges. A supplement can walk
	 * backwards, so its scan count need not describe a prefix. */
	if (!spare_checks(scan))
		verified_prefix(exchange, range, done, step);
	else if (!scan->view.supplement)
		__atomic_store_n(&range->scanned, done, __ATOMIC_RELEASE);
	completed = __atomic_add_fetch(&exchange->completed, step, __ATOMIC_RELAXED);
	if (completed >= __atomic_load_n(&exchange->next_probe, __ATOMIC_RELAXED) &&
	    (peer_progress(exchange) != __atomic_load_n(&exchange->observed, __ATOMIC_RELAXED) ||
	     (scan->view.supplement && !__atomic_load_n(exchange->signal, __ATOMIC_ACQUIRE))))
		SetEvent(exchange->tick);
	return step;
}

static void signal_publication(struct preload_exchange *exchange)
{
	if (exchange && exchange->shared) {
		__atomic_add_fetch(exchange->shared + 1, 1, __ATOMIC_RELEASE);
		__atomic_add_fetch(&exchange->own, 1, __ATOMIC_RELEASE);
	}
}

static void offer_proofs(struct fastgit_listing *scan, struct preload_exchange *exchange)
{
	struct tracked_entry *records;
	unsigned int nr = 0, capacity = min(MAX_PROGRESS, scan->nr);

	records = malloc(sizeof(*records) * capacity);
	if (!records)
		return;
	for (unsigned int i = 0; i < exchange->workers && nr < capacity; i++) {
		struct preload_range *range = exchange->ranges + i;
		unsigned int ready = __atomic_load_n(&range->ready, __ATOMIC_ACQUIRE);
		unsigned int start, end;

		if (ready == range->sent)
			continue;
		ready = min(ready, range->sent + capacity - nr);
		start = exchange->reverse ? range->nr - ready : range->sent;
		end = exchange->reverse ? range->nr - range->sent : ready;
		range->sent = ready;
		for (unsigned int j = start; j < end; j++) {
			const struct tracked_entry *entry = scan->entries + range->offset + j;

			if (entry->pos < scan->full_nr && !bit_set(scan, entry->pos) && has_id(entry))
				records[nr++] = *entry;
		}
	}
	/* Sparse spare ranges can have only a handful of checked IDs.
	 * Keep those for the final frame rather than opening a pipe. */
	if (nr && (!spare_checks(scan) || nr >= min(256u, exchange->stride / 4))) {
		int ready;

		trace2_data_intmax("fastgit", scan->index->repo, "tracked/checkpoint_entries", nr);
		ready = fastgit_cache_checkpoint(&scan->view, records, nr * sizeof(*records));
		if (ready)
			signal_publication(exchange);
		trace2_data_intmax("fastgit", scan->index->repo, "tracked/checkpoint_ready", ready);
	}
	free(records);
}

/* Only use the coordinator's existing wait for Git's own threads.
 * Every probe takes an idle pipe. Never wait on another process or its
 * publication. All replies survive the joins; never union two views. */
void fastgit_wait_preload_worker(struct fastgit_listing *scan, HANDLE thread)
{
	struct preload_exchange *exchange = scan->route.exchange;
	HANDLE handles[2];

	if (!exchange)
		return;
	handles[0] = thread;
	handles[1] = exchange->tick;
	while (WaitForMultipleObjects(2, handles, FALSE, INFINITE) == WAIT_OBJECT_0 + 1) {
		unsigned int done = __atomic_load_n(&exchange->completed, __ATOMIC_RELAXED);
		unsigned int ready = __atomic_load_n(&exchange->verified, __ATOMIC_RELAXED);
		uint32_t state = exchange->shared ? 1 :
			__atomic_load_n(exchange->signal, __ATOMIC_ACQUIRE);
		uint32_t generation = peer_progress(exchange);
		int joining = !state && scan->view.supplement;

		if ((joining || (state == 1 && generation != exchange->observed)) &&
		    done >= exchange->next_probe && exchange->probes < ARRAY_SIZE(exchange->replies)) {
			struct tracked_refresh *reply = exchange->replies + exchange->probes++;
			unsigned int stride = exchange->stride;

			__atomic_store_n(&exchange->observed, generation, __ATOMIC_RELAXED);
			__atomic_store_n(&exchange->latest, NULL, __ATOMIC_RELEASE);
			reply->generation = generation;
			reply->bits = fastgit_refresh_tracked(&scan->view);
			/* Workers kept scanning during IPC. Once a passive reader
			 * has joined, pace new notifications by the remaining work:
			 * one slow range may be smaller than the original stride. */
			done = __atomic_load_n(&exchange->completed, __ATOMIC_RELAXED);
			if (scan->passive && __atomic_load_n(exchange->signal, __ATOMIC_ACQUIRE) == 1)
				stride = max(64u, DIV_ROUND_UP(scan->nr - done, ARRAY_SIZE(exchange->replies)));
			__atomic_store_n(&exchange->next_probe, exchange->probes == ARRAY_SIZE(exchange->replies) ?
					 UINT_MAX : done + stride, __ATOMIC_RELAXED);
			if (reply->bits)
				__atomic_store_n(&exchange->latest, reply, __ATOMIC_RELEASE);
			scan->route.probed = 1;
			trace2_data_intmax("fastgit", scan->index->repo, "tracked/refresh", !!reply->bits);
		}
		if (state == 1 && ready && has_peers(exchange) && ready >= exchange->next_offer &&
		    WaitForSingleObject(thread, 0) == WAIT_TIMEOUT) {
			offer_proofs(scan, exchange);
			__atomic_store_n(&exchange->next_offer,
					 __atomic_load_n(&exchange->verified, __ATOMIC_RELAXED) +
					 min(MAX_PROGRESS, exchange->stride), __ATOMIC_RELAXED);
		}
	}
}

/* Estimate only the work left after the ordinary hit/racy/path checks.
 * A parent that occurs in several runs is counted more than once: Git
 * may split the runs between workers with independent directory caches.
 * These prices are advisory. Neither the history nor this loop can
 * create a hit, a file ID or a directory observation. */
static int prefer_fscache(struct fastgit_listing *scan)
{
	struct repository *repo = scan->index->repo;
	struct fastgit_lookup lookup = { 0 };
	unsigned int parents = 0, density, bucket = strihash(scan->view.root);
	uint32_t direct_ns, parent_ns;
	uint64_t direct_us, fscache_us, volume = scan->view.volume;
	int prefer;

	for (unsigned int i = 0; i < scan->nr; i++) {
		unsigned int pos = scan->entries[i].pos;

		parents += fastgit_first_in_parent(scan->index->cache[pos], &lookup);
	}
	/* Separate sparse, dense and very dense groups on the same volume.
	 * Only stable recent observations can replace the cold estimates. */
	for (density = scan->nr / parents; density > 1; density >>= 1)
		bucket++;
	direct_ns = fastgit_scan_cost(volume, FASTGIT_COST_DIRECT_NS, bucket);
	parent_ns = fastgit_scan_cost(volume, FASTGIT_COST_PARENT_NS, bucket);
	/* Cold priors allow 16 direct checks per listing. Also charge for
	 * walking the whole physical index, including skip-worktree slots.
	 * Require a twofold margin before changing the existing route. */
	direct_us = (uint64_t)scan->nr * (direct_ns ? direct_ns : 8000) / 1000;
	fscache_us = max((uint64_t)parents * (parent_ns ? parent_ns : 128000) / 1000,
			 (uint64_t)scan->full_nr * 64 / 1000);
	prefer = direct_us > 2 * fscache_us;
	if (prefer) {
		uint32_t prior = fastgit_scan_cost(volume, FASTGIT_COST_DEFERRED, bucket);

		/* A lone worker has no spare time to verify a dense listing.
		 * After repeated deferrals with nearly the same queue, spend
		 * one scan on direct checks. Consume the hint even if this
		 * scan later contends or the publication is rejected. */
		if (prior >= scan->nr - scan->nr / 16 && prior <= scan->nr + scan->nr / 16) {
			fastgit_note_scan_cost(volume, FASTGIT_COST_DEFERRED, bucket, 1);
			trace2_data_intmax("fastgit", repo, "tracked/route_stalled", prior);
			prefer = 0;
		}
	}
	scan->route.pending = scan->nr;
	scan->route.parents = parents;
	scan->route.bucket = bucket;
	trace2_data_intmax("fastgit", repo, "tracked/route_pending", scan->nr);
	trace2_data_intmax("fastgit", repo, "tracked/route_parents", parents);
	trace2_data_intmax("fastgit", repo, "tracked/route_direct_us", direct_us);
	trace2_data_intmax("fastgit", repo, "tracked/route_fscache_us", fscache_us);
	trace2_data_intmax("fastgit", repo, "tracked/route_fscache", prefer);
	fastgit_note_preload_route(prefer);
	return prefer;
}

struct fastgit_listing *fastgit_begin_preload(struct index_state *istate,
					     const struct pathspec *pathspec,
					     int preload, unsigned int minimum,
					     unsigned int *pending,
					     struct fastgit_listing **borrowed,
					     struct bitmap **native_matches)
{
	struct fastgit_listing *scan;
	struct bitmap *matches = NULL;
	int use_fscache, local_fscache, warm_walk, untracked = status_requested;

	if (direct == istate)
		direct = NULL;
	if (!requested || requested != istate->repo || requested->index != istate)
		return NULL;
	requested = NULL;
	warm_walk = status_walk && core_fscache && is_fscache_enabled(".");
	local_fscache = core_fscache && preload &&
		fsm_settings__get_mode(istate->repo) == FSMONITOR_MODE_DISABLED;
	use_fscache = warm_walk && local_fscache && untracked && (!pathspec || !pathspec->nr) &&
		(!fastgit_rebuild_key || fastgit_rebuild_key[8]);
	status_requested = status_walk = 0;
	if (!istate->cache_nr)
		return NULL;

	direct = istate;
	direct_entries = istate->cache;
	refresh_fsmonitor(istate);
	/* Attribute lookups can diagnose invalid rules. Leave their number
	 * and order, including --quiet early exits, to the native traversal. */
	if (pathspec && (pathspec->magic & PATHSPEC_ATTR)) {
		if (fsm_settings__get_mode(istate->repo) <= FSMONITOR_MODE_DISABLED)
			direct = NULL;
		return NULL;
	}
	/* A monitoring gap can disable the client during Begin. Membership
	 * in this pathspec depends only on Git's in-memory index order. */
	if (literal.revs && pathspec == &literal.revs->diffopt.pathspec &&
	    pathspec->nr > 1 && fastgit_cache_enabled(istate) &&
	    !repo_config_values(istate->repo)->apply_sparse_checkout &&
	    !(istate->cache_changed & (CE_ENTRY_CHANGED | CE_ENTRY_ADDED | CE_ENTRY_REMOVED))) {
		literal.index = istate;
		literal.entries = istate->cache;
		literal.nr = istate->cache_nr;
		literal.matches = matches = fastgit_literal_matches(istate, pathspec);
	}
	if (!preload) {
		/* Preserve Git's ordering and early exits when it would not
		 * have started any preload workers. */
		scan = begin_serial(istate, pathspec ? pathspec->nr : 0, untracked);
	} else {
		unsigned int flags = 0;

		if (!fastgit_rebuild_key && fastgit_preload_reader()) {
			flags |= FASTGIT_ALLOW_PROGRESS;
			/* A local directory walk still needs its parallel warmup
			 * when it has no shareable directory rebuild plan. */
			if ((!pathspec || !pathspec->nr) && (!warm_walk || local_fscache)) {
				flags |= FASTGIT_ALLOW_HANDOFF;
				if (local_fscache)
					flags |= FASTGIT_LOCAL_FSCACHE;
			}
		}
		scan = begin_scan(istate, use_fscache, untracked, flags);
	}
	if (scan && fastgit_rebuild_bypass && !scan->view.gate) {
		*borrowed = scan;
		if (fsm_settings__get_mode(istate->repo) <= FSMONITOR_MODE_DISABLED) {
			direct = NULL;
			/* A pathspec or ignored listing is local to this Git.
			 * Its rebuild plan intentionally has no directory key. */
			scan->warm_fscache = warm_walk;
		}
		scan = NULL;
	}
	if (!scan) {
		if (preload)
			*native_matches = matches;
		if (use_fscache && !fastgit_rebuild_key)
			preloaded.native_entries = istate->cache;
		return NULL;
	}
	if (!preload)
		return NULL;
	/* The key describes a future helper's directory plan. Even without
	 * that plan, a cold reader should retain its native parallel FSCache. */
	if (scan->view.gate) {
		/* Git enables FSCache on each preload worker even when the
		 * caller has no cache to merge into (e.g. diff-files). Keep
		 * that path instead of scheduling direct checks to extend a
		 * preview. Only a later directory walk needs all-hit parents. */
		scan->use_fscache = local_fscache;
		scan->warm_fscache = warm_walk;
		scan->collect_pages = !scan->view.supplement && local_fscache &&
			!untracked && is_fscache_enabled(".");
		fastgit_note_preload_route(scan->use_fscache);
	}
	scan->view.fill.mode = scan->use_fscache ? FASTGIT_TRACKED_FSCACHE : FASTGIT_TRACKED_DIRECT;
	scan->view.fill.pathspec_items = pathspec ? pathspec->nr : 0;
	if (scan->use_fscache) {
		/* Native workers own disjoint index slots. Refresh and diff
		 * can keep using their merged FSCache as in ordinary Git. */
		direct = NULL;
		scan->nr = scan->alloc = istate->cache_nr;
		CALLOC_ARRAY(scan->entries, scan->nr);
		if (!scan->view.gate)
			prepare_relative_stat(scan);
		if (scan->view.hit) {
			struct fastgit_lookup warm = { 0 };

			/* Leave the first hit in each parent to Git when the
			 * foreground still needs its listing. That lstat counts
			 * as a check and cannot contribute a new proof. */
			for (unsigned int i = 0; i < scan->nr; i++) {
				struct cache_entry *ce = istate->cache[i];

				if (fastgit_borrow_clean(scan, i, ce, &warm)) {
					scan->hits++;
					ce_mark_uptodate(ce);
					scan->entries[i].pos = UINT_MAX;
				} else {
					scan->entries[i].pos = i;
				}
			}
		}
		/* Cold followers only borrow later proofs. They don't compete
		 * for extra file stats or submit any results. */
		scan->passive = scan->view.supplement && !scan->hits;
		scan->git_start = getnanotime();
		return scan;
	}
	/* Direct verification replaces Git's preload, so leave git_ns zero. */
	if (!scan->view.hit && (!pathspec || !pathspec->nr)) {
		scan->alloc = istate->cache_nr;
		ALLOC_ARRAY(scan->entries, scan->alloc);
	}
	for (unsigned int i = 0; i < istate->cache_nr; i++) {
		struct cache_entry *ce = istate->cache[i];
		struct tracked_entry entry = { .pos = i };

		if (!regular_entry(ce) || ce_uptodate(ce) ||
		    (matches ? !bitmap_get(matches, i) :
		     pathspec && pathspec->nr && !ce_path_match(istate, ce, pathspec, NULL)))
			continue;
		if (clean_hit(scan, i, ce)) {
			ce_mark_uptodate(ce);
			mark_fsmonitor_valid(istate, ce);
			continue;
		}
		append_entry(scan, &entry);
	}
	if (!scan->view.gate)
		prepare_relative_stat(scan);
	if (scan->nr >= minimum && scan->hits && scan->relative_stat &&
	    local_fscache && (!pathspec || !pathspec->nr) && !fastgit_rebuild_key &&
	    fastgit_preload_reader() && is_fscache_enabled(".") && prefer_fscache(scan)) {
		/* Keep the already marked hits. Git's enumerator needs physical
		 * index slots, not our compact queue. Unverified IDs are never
		 * eligible for publication, even on a successful directory read. */
		scan->use_fscache = scan->route.deferred = 1;
		scan->view.fill.mode = FASTGIT_TRACKED_FSCACHE;
		direct = NULL;
		scan->nr = scan->full_nr;
		ALLOC_GROW(scan->entries, scan->nr, scan->alloc);
		for (unsigned int i = 0; i < scan->nr; i++)
			scan->entries[i] = (struct tracked_entry){
				.pos = ce_uptodate(istate->cache[i]) ? UINT_MAX : i
			};
		scan->git_start = getnanotime();
	}
	*pending = scan->nr;
	return scan;
}

int fastgit_preload_uses_fscache(const struct fastgit_listing *scan)
{
	return scan->use_fscache;
}

/* FSCache keys directories by folded path. Its first spelling wins,
 * even on a case-sensitive tree. The index groups each exact prefix
 * (including its slash) contiguously. Two runs with the same folded
 * prefix keep this worker in native order. */
struct preload_parent {
	const char *name;
	unsigned int len, hash;
};

static unsigned int parent_hash(struct preload_parent key)
{
	return key.hash;
}

static int parent_equal(struct preload_parent a, struct preload_parent b)
{
	return a.len == b.len && !fspathncmp(a.name, b.name, a.len);
}

KHASH_INIT(preload_parents, struct preload_parent, int, 0, parent_hash, parent_equal)

int fastgit_reverse_preload(const struct fastgit_listing *scan, unsigned int offset,
			    unsigned int count)
{
	kh_preload_parents_t parents = { 0 };
	const char *previous = "";
	int reverse = 1;

	/* Leave early proofs for last on passive or tracked-only reads.
	 * A contributing reader with a walk still needs a listing per
	 * parent, so keep its warmup in the original index order. */
	if (!scan->view.supplement || !scan->route.exchange ||
	    (scan->warm_fscache && !scan->passive))
		return 0;
	for (unsigned int i = offset; reverse && i < offset + count; i++) {
		const char *name = scan->index->cache[i]->name, *p = name;

		while (*p && *p == previous[p - name])
			p++;
		while ((p = strchr(p, '/'))) {
			struct preload_parent key = { name, p - name, memihash(name, p - name) };

			kh_put_preload_parents(&parents, key, &reverse);
			if (!reverse)
				break;
			p++;
		}
		previous = name;
	}
	kh_release_preload_parents(&parents);
	if (reverse)
		__atomic_add_fetch(&scan->route.exchange->reverse_workers, 1, __ATOMIC_RELAXED);
	return reverse;
}

void fastgit_collect_preload_ids(const struct fastgit_listing *scan)
{
	const unsigned char *key = fastgit_rebuild_key;

	/* Only the automatic ReFS helper can lend observed pages to its
	 * own following UNTR walk. */
	fscache_collect_file_ids(scan->collect_pages ||
				 (key && key[0] && key[4] && key[8] && key[10] &&
				  !key[11] && scan->view.refs && scan->index->untracked));
}

/* Each worker thread reports only its own completed, contiguous range.
 * Coalesce busy ranges up to one bounded frame. The final publication
 * includes all records and uses the original observation window. */
static unsigned int progress_preload(struct fastgit_listing *scan, unsigned int start,
				     unsigned int end, int early)
{
	struct tracked_entry *batch;
	unsigned int added = 0;
	int saved_errno = errno;

	if (!TryAcquireSRWLockExclusive(&scan->progress_lock))
		return start;
	/* Only the first nonempty cold 1K prefix gets an early frame.
	 * Other threads retain theirs for the next report. */
	if (!scan->progress_failed && !(early && scan->progress_sent)) {
		if (end - start > MAX_PROGRESS)
			start = end - MAX_PROGRESS;
		ALLOC_ARRAY(batch, end - start);
		for (unsigned int i = start; i < end; i++)
			if (scan->entries[i].pos != UINT_MAX && has_id(scan->entries + i))
				batch[added++] = scan->entries[i];
		if (added) {
			size_t len = st_mult(added, sizeof(*batch));

			scan->progress_sent = 1;
			scan->progress_failed = !fastgit_rebuild_progress(&scan->view, batch, len);
		}
		free(batch);
		start = end;
	}
	ReleaseSRWLockExclusive(&scan->progress_lock);
	errno = saved_errno;
	return start;
}

void fastgit_end_rebuild_batch(struct fastgit_listing *scan, struct fastgit_rebuild_batch *batch)
{
	if (batch->limited)
		ReleaseSRWLockExclusive(&scan->background_io);
}

/* Workers retain their disjoint ranges and local FSCache. Limit only
 * their I/O, never the reader or the progress pipe.
 * Size each batch by observed throughput: grow while several batches
 * fit in one system clock tick, shrink when a batch spans a tick. */
unsigned int fastgit_rebuild_batch(struct fastgit_listing *scan,
				   struct fastgit_rebuild_batch *batch, unsigned int pos)
{
	unsigned int step = min(MAX_PROGRESS, max(MIN_PROGRESS, scan->nr / 32));

	fastgit_end_rebuild_batch(scan, batch);
	if (!batch->size) {
		batch->size = 64;
		batch->reported = pos;
		/* A borrowed bitmap is already readable. On a cold rebuild,
		 * don't wait for a full batch on a slow or shared volume. */
		batch->until_report = !scan->view.hit && scan->nr >= MIN_PROGRESS ?
			EARLY_PROGRESS : step;
	} else {
		if (GetTickCount() == batch->started)
			batch->size = min(step, batch->size * 2);
		else
			batch->size = max(1u, batch->size / 2);
		if (!batch->until_report) {
			/* Only the first checkpoint is this short. Keep later
			 * boundaries aligned even when another sender won. */
			int early = pos - batch->reported == EARLY_PROGRESS;

			batch->reported = progress_preload(scan, batch->reported, pos, early);
			batch->until_report = early ? step - EARLY_PROGRESS : step;
		} else if (batch->limited && !batch->tried_short_report &&
			   scan->nr >= MIN_PROGRESS && batch->until_report >= step / 8 &&
			   pos - batch->reported >= max(step / 8, 32 * batch->size)) {
			/* After yielding, a reader may finish before the next
			 * regular boundary. Try once per worker after about 32
			 * I/O batches. Leave at least an eighth of a step for
			 * the regular report, distinct from the cold 1K prefix. */
			batch->tried_short_report = 1;
			batch->reported = progress_preload(scan, batch->reported, pos, 0);
		}
	}
	if (scan->parallel_rebuild) {
		/* Probe after taking the local gate. Workers queued behind a
		 * reader's last batch can all resume as soon as it leaves. */
		AcquireSRWLockExclusive(&scan->background_io);
		batch->limited = fastgit_yield_scan();
		if (!batch->limited)
			ReleaseSRWLockExclusive(&scan->background_io);
	} else {
		/* A serial worker needs publication checkpoints only. */
		batch->size = step;
	}
	batch->started = GetTickCount();
	batch->size = min(batch->size, batch->until_report);
	batch->until_report -= batch->size;
	return batch->size;
}

static void verify_preload_entry(struct fastgit_listing *scan, unsigned int pos,
				 const unsigned char id[16], struct fastgit_lookup *lookup, int spare)
{
	const struct cache_entry *ce = scan->index->cache[pos];
	struct tracked_entry entry = { .pos = pos };
	struct file_stat_by_name info;
	struct stat st;

	/* A directory entry can lag a write through another name. Its ID
	 * alone cannot establish the link count, even if unique in the index.
	 * Keep Git's result for this command, but publish only a fresh match
	 * for the same single-link file, checked in the preload worker. */
	if (query_relative(scan, lookup, ce, &info)) {
		if (lookup->parent || spare)
			lookup->by_name++;
	} else if (scan->view.gate || scan->route.deferred ||
		   !query_by_name(scan, ce->name, &info)) {
		/* An earlier local listing may have supplied a leading path.
		 * Only a fresh non-reparsing lookup from the observed root
		 * independently certifies every component of a handoff. */
		return;
	}
	if (!memcmp(id, info.id, sizeof(info.id)) &&
	    use_stat(scan, ce->name, &info, &st, entry.id) &&
	    match_entry(scan, ce, &entry, &st, 0))
		scan->entries[pos] = entry;
}

/* A rejected Begin bit may need a revocation. Keep those checks and all
 * ambiguous spellings, even if a later reader got a positive match. */
static int new_pending_bit(const struct fastgit_listing *scan, unsigned int pos,
			   const unsigned char *bits)
{
	const struct cache_entry *ce;

	if (!bits || !(bits[pos / 8] & (1u << (pos % 8))) || bit_set(scan, pos))
		return 0;
	ce = scan->index->cache[pos];
	return reusable_slot(scan, pos, ce) && !needs_spelling_check(ce->name);
}

static int skip_pending_check(const struct fastgit_listing *scan, unsigned int pos)
{
	return new_pending_bit(scan, pos,
			       __atomic_load_n(&scan->view.progress_hints, __ATOMIC_ACQUIRE));
}

/* The index is bounded by INT_MAX. Retain the physical slot for the
 * coordinator's FSMonitor update, distinct from the UINT_MAX sentinel. */
#define LATE_HIT (1u << 31)

int fastgit_borrow_late(struct fastgit_listing *scan, unsigned int i,
			struct cache_entry *ce, struct fastgit_lookup *lookup)
{
	struct preload_exchange *exchange = scan->route.exchange;
	const struct tracked_refresh *reply;
	unsigned int pos;

	if (!exchange)
		return 0;
	reply = __atomic_load_n(&exchange->latest, __ATOMIC_ACQUIRE);
	if (!reply || (scan->view.gate && __atomic_load_n(scan->view.gate, __ATOMIC_ACQUIRE) != 1) ||
	    reply->generation != peer_progress(exchange))
		return 0;
	pos = scan->use_fscache ? i : scan->entries[i].pos;
	if (!regular_entry(ce) || !new_pending_bit(scan, pos, reply->bits) ||
	    (scan->use_fscache && scan->warm_fscache && fastgit_first_in_parent(ce, lookup)))
		return 0;
	ce_mark_uptodate(ce);
	scan->entries[i].pos = pos | LATE_HIT;
	return 1;
}

void fastgit_record_preload(struct fastgit_listing *scan, unsigned int pos,
			    const unsigned char id[16], struct fastgit_lookup *lookup)
{
	static const unsigned char zero[16];

	if (!regular_entry(scan->index->cache[pos]) || !memcmp(id, zero, sizeof(zero)) ||
	    (scan->view.supplement && bit_set(scan, pos)))
		return;
	if (fastgit_rebuild_key && skip_pending_check(scan, pos)) {
		/* Git already warmed the parent and matched this exact entry.
		 * Omit only our extra by-name verification. Neither the listing
		 * ID nor the hint is a proof we can send back to the service. */
		scan->entries[pos].pos = UINT_MAX;
		return;
	}
	if (scan->view.gate ||
	    (scan->route.deferred && !bit_set(scan, pos) &&
	     !fastgit_first_in_parent(scan->index->cache[pos], lookup))) {
		/* On a dense partial hit, verify the first candidate per parent
		 * now, plus every prior bit that may have to be revoked. Defer
		 * the rest exactly like handoff candidates: the ID from a
		 * directory alone must never become publishable. */
		scan->entries[pos].pos = UINT_MAX;
		memcpy(scan->entries[pos].id, id, sizeof(scan->entries[pos].id));
	} else {
		verify_preload_entry(scan, pos, id, lookup, 0);
	}
}

/* With two simultaneous scans the fastest ranges tend to finish first
 * in both. Prefer a released prefix of a still active range, where a
 * reverse reader is most likely to have work left. A verifier only
 * touches slots below "scanned", never another thread's FSCache. */
static struct preload_range *claim_spare_range(struct fastgit_listing *scan,
					       unsigned int rank, unsigned int *next)
{
	struct preload_exchange *exchange = scan->route.exchange;
	struct preload_range *own = exchange->ranges + rank;

	if (scan->view.gate && !scan->view.supplement && has_peers(exchange)) {
		for (unsigned int i = 0; i < exchange->workers; i++) {
			struct preload_range *range = exchange->ranges + *next;
			unsigned int scanned = __atomic_load_n(&range->scanned, __ATOMIC_ACQUIRE);

			if (++*next == exchange->workers)
				*next = 0;
			if (scanned && scanned < range->nr &&
			    TryAcquireSRWLockExclusive(&range->verifier)) {
				if (__atomic_load_n(&range->ready, __ATOMIC_RELAXED) < scanned)
					return range;
				ReleaseSRWLockExclusive(&range->verifier);
			}
		}
	}
	return TryAcquireSRWLockExclusive(&own->verifier) ? own : NULL;
}

/* Never spend more than the original range's budget. The last Git
 * worker stops all verifiers after at most their current lookup. */
void fastgit_finish_preload_worker(struct fastgit_listing *scan, unsigned int offset,
				   unsigned int count, unsigned int workers, unsigned int rank)
{
	struct fastgit_lookup lookup = { 0 };
	struct preload_exchange *exchange = scan->route.exchange;
	unsigned int next = rank;

	if (scan->passive) {
		/* Boundaries precede their runs. Count the last run too, so
		 * finished ranges don't inflate the next probe interval. */
		if (exchange && count)
			__atomic_add_fetch(&exchange->completed, (count - 1) % range_step(count) + 1,
					   __ATOMIC_RELAXED);
		return;
	}
	if (!spare_checks(scan))
		return;
	if (exchange)
		__atomic_store_n(&exchange->ranges[rank].scanned, count, __ATOMIC_RELEASE);
	if (__atomic_add_fetch(&scan->finished_workers, 1, __ATOMIC_RELEASE) == workers)
		return;
	/* A walk still needs one listing per parent. When some ranges
	 * have many more parents, faster followers can spend the entire
	 * tail verifying the same IDs by name. Budget one refresh stride
	 * per range (at least one batch) for that optional pass only. */
	if (exchange && scan->view.supplement && scan->warm_fscache)
		count = max(range_step(count), DIV_ROUND_UP(count, 8));
	while (count && __atomic_load_n(&scan->finished_workers, __ATOMIC_ACQUIRE) < workers) {
		struct preload_range *range = NULL;
		unsigned int first = 0, nr = count, done = 0;

		if (exchange) {
			unsigned int scanned;

			range = claim_spare_range(scan, rank, &next);
			if (!range)
				break;
			scanned = __atomic_load_n(&range->scanned, __ATOMIC_ACQUIRE);
			first = __atomic_load_n(&range->ready, __ATOMIC_RELAXED);
			offset = range->offset + first;
			nr = min(count, min(scanned - first, range_step(range->nr)));
		}
		for (; done < nr; done++) {
			struct tracked_entry *entry = scan->entries + offset + done;

			if (__atomic_load_n(&scan->finished_workers, __ATOMIC_ACQUIRE) == workers)
				break;
			if (entry->pos == UINT_MAX && has_id(entry)) {
				verify_preload_entry(scan, offset + done, entry->id, &lookup, 1);
				/* An unsuccessful check is not deferred work. */
				if (entry->pos == UINT_MAX)
					memset(entry->id, 0, sizeof(entry->id));
			}
		}
		if (range) {
			if (done)
				verified_prefix(exchange, range, first + done, done);
			ReleaseSRWLockExclusive(&range->verifier);
		}
		if (!done)
			break;
		count -= done;
	}
	if (lookup.by_name)
		InterlockedExchangeAdd(&scan->by_name, lookup.by_name);
}

static int check_entry(struct fastgit_listing *scan, struct cache_def *cache,
		       struct tracked_entry *entry, struct fastgit_lookup *lookup)
{
	struct cache_entry *ce = scan->index->cache[entry->pos];
	struct file_stat_by_name info;
	struct stat st;
	int relative = lookup && query_relative(scan, lookup, ce, &info);
	int err = 0;

	if (relative && use_stat(scan, ce->name, &info, &st, entry->id)) {
		lookup->by_name++;
	} else {
		if (threaded_has_symlink_leading_path(cache, ce->name, ce_namelen(ce)))
			return 0;
		err = relative ? fastgit_recheck_lstat(ce->name, &st) :
			read_stat(scan, ce->name, &st, entry->id);
		/* A directory can still list a name too long for a direct lookup.
		 * Keep direct refresh for missing paths and dirty single links. */
		if (scan->warm_fscache && !has_id(entry) &&
		    (!err || (errno != ENOENT && errno != ENOTDIR))) {
			InterlockedExchange(&scan->unverified, 1);
			return 1;
		}
	}
	if (match_entry(scan, ce, entry, &st, err))
		ce_mark_uptodate(ce);
	return 1;
}

static void update_monitor(struct fastgit_listing *scan, struct cache_entry *ce)
{
	if (ce_uptodate(ce))
		mark_fsmonitor_valid(scan->index, ce);
	else if (ce->ce_flags & CE_FSMONITOR_VALID)
		mark_fsmonitor_invalid(scan->index, ce);
}

void fastgit_check_serial(struct index_state *istate, const struct cache_entry *ce,
			  int pos)
{
	struct tracked_entry entry;
	struct cache_entry *actual;

	if (!serial || serial->index != istate || !fastgit_direct_stat(istate) ||
	    !regular_entry(ce) || ce_uptodate(ce))
		return;
	/* diff-index walks a tree as well. Only an actual index entry can
	 * claim a position in the bitmap, never a synthetic tree entry. */
	if (pos < 0) {
		if (serial->next_pos < istate->cache_nr &&
		    istate->cache[serial->next_pos] == ce)
			pos = serial->next_pos;
		else
			pos = index_name_pos_sparse(istate, ce->name, ce_namelen(ce));
	}
	if (pos < 0 || (unsigned int)pos < serial->next_pos ||
	    (unsigned int)pos >= serial->full_nr ||
	    (unsigned int)pos >= istate->cache_nr || istate->cache[pos] != ce)
		return;

	serial->next_pos = (unsigned int)pos + 1;
	actual = istate->cache[pos];
	if (clean_hit(serial, pos, ce)) {
		ce_mark_uptodate(actual);
	} else {
		uint64_t start;

		serial->checked++;
		start = getnanotime();
		entry = (struct tracked_entry){ .pos = pos };
		check_entry(serial, &serial->leading, &entry, NULL);
		if (has_id(&entry) || bit_set(serial, pos))
			append_entry(serial, &entry);
		serial->fastgit_ns += getnanotime() - start;
	}
	update_monitor(serial, actual);
}

void fastgit_end_serial(struct index_state *istate)
{
	if (serial && serial->index == istate && fastgit_direct_stat(istate))
		fastgit_end_listing(serial);
}

/* Incremental and direct lookups have no directory listings to merge. */
int fastgit_verify_preload(struct fastgit_listing *scan, unsigned int offset,
			   unsigned int count, unsigned int rank)
{
	struct fastgit_rebuild_batch batch = { 0 };
	struct preload_exchange *exchange = scan->route.exchange;
	unsigned int next = fastgit_rebuild_key ? offset : UINT_MAX;
	unsigned int share = exchange ? 0 : UINT_MAX;
	struct cache_def cache = CACHE_DEF_INIT;
	struct fastgit_lookup lookup = { 0 };
	int checked = 0, local_fscache = 0;
	int reverse = exchange && exchange->reverse;
	int capture = !scan->view.gate;
	int tracked_only = fastgit_rebuild_key &&
		!fastgit_rebuild_key[8] && !fastgit_rebuild_key[10];

	if (offset >= scan->nr)
		return 0;
	if (count > scan->nr - offset)
		count = scan->nr - offset;
	for (unsigned int step = 0; step < count; step++) {
		unsigned int i = offset + (reverse ? count - 1 - step : step);

		if (step == share)
			share += fastgit_preload_boundary(scan, rank, offset, count, step);
		if (i == next)
			next += fastgit_rebuild_batch(scan, &batch, i);
		if (tracked_only && skip_pending_check(scan, scan->entries[i].pos)) {
			/* The queue may be compact. Suppress both publication and
			 * the final monitor update for this physical index slot. */
			scan->entries[i].pos = UINT_MAX;
			continue;
		}
		if (exchange && fastgit_borrow_late(scan, i,
						 scan->index->cache[scan->entries[i].pos], &lookup))
			continue;
		if (!capture && fastgit_preload_ready(scan)) {
			/* Spelling and leading-path checks can both be cached. */
			if (core_fscache && is_fscache_enabled("."))
				flush_fscache();
			cache_def_clear(&cache);
			cache = (struct cache_def)CACHE_DEF_INIT;
			capture = 1;
		}
		/* Direct workers normally need no cache. Create a thread-local
		 * one only when a pending name requires Git's spelling check. */
		if (core_fscache && !local_fscache &&
		    needs_spelling_check(scan->index->cache[scan->entries[i].pos]->name) &&
		    !is_fscache_enabled(".")) {
			enable_fscache(0);
			local_fscache = 1;
		}
		if (capture) {
			checked += check_entry(scan, &cache, scan->entries + i, &lookup);
		} else {
			/* Git can use this result, but neither the file ID nor
			 * a handle from before observation may reach the fill. */
			struct tracked_entry local = { .pos = scan->entries[i].pos };

			checked += check_entry(scan, &cache, &local, NULL);
		}
	}
	fastgit_end_rebuild_batch(scan, &batch);
	if (local_fscache)
		disable_fscache();
	if (lookup.by_name)
		InterlockedExchangeAdd(&scan->by_name, lookup.by_name);
	cache_def_clear(&cache);
	return checked;
}

void fastgit_end_preload(struct fastgit_listing *scan, unsigned int nr_lstat,
			 uint64_t verify_ns, uint64_t sample_ns)
{
	unsigned int added = 0, deferred = 0, late_hits = 0;

	finish_traversal(scan, verify_ns);
	if (scan->unverified)
		direct = NULL;
	if (scan->relative_stat)
		CloseHandle(scan->root);

	if (scan->view.gate)
		trace2_data_intmax("fastgit", scan->index->repo, "tracked/armed",
				   __atomic_load_n(scan->view.gate, __ATOMIC_ACQUIRE) == 1);
	if (scan->use_fscache) {
		if (scan->view.supplement && scan->route.exchange)
			trace2_data_intmax("fastgit", scan->index->repo, "tracked/reverse_workers",
					   scan->route.exchange->reverse_workers);
		if (spare_checks(scan)) {
			preloaded.native_entries = scan->index->cache;
		} else if (!scan->view.hit || fastgit_rebuild_key) {
			preloaded.index = scan->index;
			preloaded.entries = scan->index->cache;
		}
		trace2_data_intmax("fastgit", scan->index->repo, "tracked/fscache", nr_lstat);
	}
	scan->checked = scan->use_fscache ? nr_lstat : scan->nr;
	for (unsigned int i = 0; i < scan->nr; i++) {
		struct tracked_entry *entry = scan->entries + i;

		if (entry->pos != UINT_MAX && (entry->pos & LATE_HIT)) {
			late_hits++;
			if (!scan->use_fscache) {
				update_monitor(scan, scan->index->cache[entry->pos & ~LATE_HIT]);
				scan->checked--;
			}
			continue;
		}
		if (entry->pos == UINT_MAX) {
			if (!scan->use_fscache) {
				scan->view.fill.reused_checks++;
				scan->checked--;
			} else if (fastgit_rebuild_key && !bit_set(scan, i)) {
				/* Exclude initial hits. Git's lstat still counts. */
				scan->view.fill.reused_checks++;
			} else if (scan->route.deferred && has_id(entry))
				deferred++;
			continue;
		}
		/* Native preload is enabled only with FSMN disabled. */
		if (!scan->use_fscache)
			update_monitor(scan, scan->index->cache[entry->pos]);
		/* A rejected preview bit can still require a local check. Its
		 * slot belongs to the original observer, never this transfer. */
		if (scan->view.supplement ?
		    has_id(entry) && !bit_set(scan, entry->pos) :
		    has_id(entry) || bit_set(scan, entry->pos))
			scan->entries[added++] = *entry;
	}
	if (scan->route.probed) {
		scan->hits += late_hits;
		scan->route.late_hits = late_hits;
		trace2_data_intmax("fastgit", scan->index->repo, "tracked/late_hits", late_hits);
	}
	if (scan->relative_stat && (!scan->use_fscache || scan->by_name))
		trace2_data_intmax("fastgit", scan->index->repo, "tracked/by_name", scan->by_name);
	if (scan->route.pending && !scan->route.probed && sample_ns && nr_lstat) {
		enum fastgit_scan_metric metric = scan->route.deferred ?
			FASTGIT_COST_PARENT_NS : FASTGIT_COST_DIRECT_NS;
		unsigned int units = scan->route.deferred ? scan->route.parents : scan->route.pending;

		fastgit_note_scan_cost(scan->view.volume, metric, scan->route.bucket,
				       sample_ns / units);
		/* Store comparable queue sizes only if most of the work could
		 * still be verified. Dirty files and failed checks do not count.
		 * A sample of one resets the history of large deferrals. */
		fastgit_note_scan_cost(scan->view.volume, FASTGIT_COST_DEFERRED,
				       scan->route.bucket,
				       deferred > scan->route.pending / 2 ? scan->route.pending : 1);
	}
	scan->nr = added;
	fastgit_end_listing(scan);
}

struct fastgit_listing *fastgit_begin_listing(struct index_state *istate)
{
	if (!fastgit_active || istate != the_repository->index || !istate->cache_nr)
		return NULL;
	refresh_fsmonitor(istate);
	/* ls-files selects its entries itself. The scope is unknown here. */
	return begin_serial(istate, UINT_MAX, 0);
}

int fastgit_listing_clean(struct fastgit_listing *scan, unsigned int pos,
			  const struct cache_entry *ce,
			  const char *path, struct stat *st, int *stat_err)
{
	struct tracked_entry entry = { .pos = pos };
	int clean, saved_errno;
	uint64_t start;

	if (!scan || fastgit_rebuild_bypass) {
		*stat_err = lstat(path, st);
		return 0;
	}
	if (pos >= scan->full_nr || !regular_entry(ce) || strcmp(path, ce->name)) {
		*stat_err = mingw_lstat(path, st);
		return 0;
	}
	if (clean_hit(scan, pos, ce))
		return 1;
	scan->checked++;
	start = getnanotime();
	*stat_err = read_stat(scan, path, st, entry.id);
	clean = match_entry(scan, ce, &entry, st, *stat_err);
	saved_errno = errno;
	/* ls-files checks the leaf directly. Only export matches which
	 * would also pass the worktree diff's leading path check. */
	if (has_id(&entry) && threaded_has_symlink_leading_path(&scan->leading,
							      ce->name, ce_namelen(ce)))
		memset(entry.id, 0, sizeof(entry.id));
	if (has_id(&entry) || bit_set(scan, pos))
		append_entry(scan, &entry);
	scan->fastgit_ns += getnanotime() - start;
	errno = saved_errno;
	return clean;
}

/* A pathspec can exclude a notified file. Git may still save its newer
 * FSMonitor token, so withdraw that proof without stat'ing the file. */
static void revoke_skipped(struct fastgit_listing *scan, unsigned int skipped)
{
	unsigned int src = scan->nr, dst = src + skipped;

	/* Merge backwards so the publication stays in index order. */
	ALLOC_GROW(scan->entries, dst, scan->alloc);
	scan->nr = dst;
	for (unsigned int i = notified.nr; i && dst > src; ) {
		unsigned int pos = --i;
		if (!(notified.bits[pos / 8] & (1u << (pos % 8))))
			continue;
		while (src && scan->entries[src - 1].pos > pos)
			scan->entries[--dst] = scan->entries[--src];
		scan->entries[--dst] = (struct tracked_entry){ .pos = pos };
	}
}

/* Return the number of revocations sent separately from the records. */
static unsigned int fit_frame(struct fastgit_listing *scan,
			      unsigned char **revoked)
{
	const unsigned int limit = (64u * 1024 * 1024) / sizeof(*scan->entries);
	unsigned int nr = scan->nr > limit ? limit : scan->nr;
	unsigned int removed = 0, skipped = 0;
	unsigned char *bits = NULL;

	/* Cold scans and supplements only add entries. Never export even
	 * a skipped FSMonitor revocation under a preview transfer. */
	if (!scan->view.hit || scan->view.supplement) {
		scan->nr = nr;
		return 0;
	}
	if (notified.entries == scan->index->cache &&
	    notified.nr == scan->full_nr)
		bits = notified.bits;
	for (unsigned int i = 0; i < scan->nr; i++) {
		const struct tracked_entry *entry = scan->entries + i;
		unsigned int pos = entry->pos;

		if (bits)
			bits[pos / 8] &= ~(1u << (pos % 8));
		if (!has_id(entry)) {
			removed++;
			if (i < nr)
				nr = i;
		}
	}
	if (bits) {
		for (size_t i = 0; i < scan->view.len; i++) {
			unsigned int byte = bits[i] &= scan->view.data[i];

			for (; byte; byte &= byte - 1)
				skipped++;
		}
	}
	if (scan->nr + skipped <= limit &&
	    removed + skipped <= scan->view.len / sizeof(*scan->entries)) {
		if (skipped)
			revoke_skipped(scan, skipped);
		return 0;
	}

	/* The first nr records are already positive and fit. Compact the
	 * rest in place, reusing the notification bitmap when available. */
	for (unsigned int i = nr; i < scan->nr; i++) {
		const struct tracked_entry *entry = scan->entries + i;
		unsigned int pos = entry->pos;

		if (has_id(entry)) {
			if (nr < limit) {
				scan->entries[nr++] = *entry;
				continue;
			}
			/* The replacement ID won't reach the cache. */
			if (!bit_set(scan, pos))
				continue;
			removed++;
		}
		if (!bits)
			CALLOC_ARRAY(bits, scan->view.len);
		bits[pos / 8] |= 1u << (pos % 8);
	}
	scan->nr = nr;
	if (removed || skipped)
		*revoked = bits;
	return removed + skipped;
}

void fastgit_end_listing(struct fastgit_listing *scan)
{
	int saved_errno = errno;

	if (!scan)
		return;
	if (scan == serial) {
		finish_traversal(scan, scan->fastgit_ns);
		serial = NULL;
	}
	if (!fastgit_rebuild_bypass || scan->view.gate) {
		unsigned char *bits = NULL;
		unsigned int revoked;
		int handoff = scan->view.gate && !scan->view.supplement;
		int supplement = scan->view.supplement;

		fastgit_note_tracked(scan->hits, scan->checked);
		if (scan->route.probed)
			fastgit_note_late_hits(scan->route.late_hits);
		trace2_data_intmax("fastgit", scan->index->repo, "tracked/hits", scan->hits);
		trace2_data_intmax("fastgit", scan->index->repo, "tracked/checked", scan->checked);
		scan->view.fill.reused = scan->hits;
		scan->view.fill.checked = scan->checked;
		revoked = fit_frame(scan, &bits);
		/* Even an empty frame closes the handoff or the helper's
		 * final ticket. The helper may already have all clean bits. */
		if (scan->nr || revoked || fastgit_rebuild_key || handoff || supplement) {
			size_t len = st_mult(scan->nr, sizeof(*scan->entries));
			size_t extra = bits ? scan->view.len : 0;
			struct strbuf pages = STRBUF_INIT;
			unsigned int count = 0;
			int ok;

			if (handoff && scan->collect_pages) {
				/* Keep every proved tracked record. Only the unused
				 * part of this one-shot mapping can carry listings. */
				size_t capacity = min(64u * 1024 * 1024, 128ULL * scan->full_nr);

				if (capacity > len)
					count = fastgit_preload_pages(&pages, capacity - len);
			}
			ok = fastgit_cache_publish(&scan->view, scan->entries, len,
						    count ? (void *)pages.buf : bits,
						    count ? pages.len : extra);
			if (ok)
				signal_publication(scan->route.exchange);
			if (scan->collect_pages) {
				trace2_data_intmax("fastgit", scan->index->repo,
						   "tracked/handoff_listings", ok ? count : 0);
				trace2_data_intmax("fastgit", scan->index->repo,
						   "tracked/handoff_listing_bytes", ok ? pages.len : 0);
			}
			strbuf_release(&pages);

			if (ok && scan->use_fscache && !handoff && !supplement && !scan->route.deferred)
				memcpy(preloaded.token, scan->view.token, sizeof(preloaded.token));
			trace2_data_intmax("fastgit", scan->index->repo,
					   handoff ? "tracked/handoff" :
					   supplement ? "tracked/supplement" : "tracked/published",
					   ok ? scan->nr + revoked : 0);
			if (extra)
				trace2_data_intmax("fastgit", scan->index->repo,
						   "tracked/revoked_bytes",
						   extra);
		}
		if (bits != notified.bits)
			free(bits);
	}
	close_exchange(scan->route.exchange);
	fastgit_cache_release(&scan->view);
	cache_def_clear(&scan->leading);
	free(scan->entries);
	free(scan);
	free(notified.bits);
	memset(&notified, 0, sizeof(notified));
	errno = saved_errno;
}
