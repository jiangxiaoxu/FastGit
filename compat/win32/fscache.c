#include "../../git-compat-util.h"
#include "../../hashmap.h"
#include "../win32.h"
#include "fscache.h"
#include "../../dir.h"
#include "../../abspath.h"
#include "../../trace.h"
#ifdef WITH_FASTGIT
#include "../../trace2.h"
#include "fastgit.h"
#endif
#include "config.h"
#include "../../mem-pool.h"
#include "ntifs.h"
#include "wsl.h"

static volatile long initialized;
static DWORD dwTlsIndex;
CRITICAL_SECTION fscache_cs;

/*
 * Store one fscache per thread to avoid thread contention and locking.
 * This is ok because multi-threaded access is 1) uncommon and 2) always
 * splitting up the cache entries across multiple threads so there isn't
 * any overlap between threads anyway.
 */
struct fscache {
	volatile long enabled;
	struct hashmap map;
#ifdef WITH_FASTGIT
	struct hashmap prefetched;
	struct fscache_watch watch;
	size_t prefetch_remaining, scoped_used;
	size_t prefetch_attempted, prefetch_done;
	uint64_t prefetch_volume;
	uint32_t prefetch_bucket;
	int standalone;
	int collect_file_ids, collect_listings;
	struct fsentry *first_observed, *last_observed;
	HANDLE parent;
	const struct fsentry *parent_list;
#endif
	struct mem_pool mem_pool;
	unsigned int lstat_requests;
	unsigned int opendir_requests;
	unsigned int fscache_requests;
	unsigned int fscache_misses;
	/*
	 * 32k wide characters translates to 64kB, which is the maximum that
	 * Windows 8.1 and earlier can handle. On network drives, not only
	 * the client's Windows version matters, but also the server's,
	 * therefore we need to keep this to 64kB.
	 */
	WCHAR buffer[32 * 1024];
};
static struct trace_key trace_fscache = TRACE_KEY_INIT(FSCACHE);

/*
 * An entry in the file system cache. Used for both entire directory listings
 * and file entries.
 */
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wpedantic"
struct fsentry {
	struct hashmap_entry ent;
	mode_t st_mode;
	ULONG reparse_tag;
	/* Pointer to the directory listing, or NULL for the listing itself. */
	struct fsentry *list;
	/* Pointer to the next file entry of the list. */
	struct fsentry *next;

	union {
		struct {
			volatile long refcnt;
#ifdef WITH_FASTGIT
			/* Only directory headers use this space. */
			struct fsentry *next_observed;
#endif
		} d;
		struct {
			/* More stat members (only used for file entries). */
			off64_t st_size;
			struct timespec st_atim;
			struct timespec st_mtim;
			struct timespec st_ctim;
		} s;
	} u;

	/* Length of name. */
	unsigned short len;
#ifdef WITH_FASTGIT
	unsigned char coherent_directory : 1;
	unsigned char has_file_id : 1;
	unsigned char has_ignore : 1;
	unsigned char observed : 1;
	unsigned char prefetch_used : 1;
	unsigned char prefetch_scope;
#endif
	/*
	 * Name of the entry. For directory listings: relative path of the
	 * directory, without trailing '/' (empty for cwd()). For file entries:
	 * name of the file. Typically points to the end of the structure if
	 * the fsentry is allocated on the heap (see fsentry_alloc), or to a
	 * local variable if on the stack (see fsentry_init).
	 */
	struct dirent dirent;
};
#pragma GCC diagnostic pop

#pragma GCC diagnostic push
#ifdef __clang__
#pragma GCC diagnostic ignored "-Wflexible-array-extensions"
#endif
struct heap_fsentry {
	union {
		struct fsentry ent;
		char dummy[sizeof(struct fsentry) + MAX_LONG_PATH];
	} u;
};
#pragma GCC diagnostic pop

/*
 * Compares the paths of two fsentry structures for equality.
 */
static int fsentry_cmp(void *cmp_data UNUSED,
		       const struct fsentry *fse1, const struct fsentry *fse2,
		       void *keydata UNUSED)
{
	int res;
	if (fse1 == fse2)
		return 0;

	/* compare the list parts first */
	if (fse1->list != fse2->list &&
	    (res = fsentry_cmp(NULL, fse1->list ? fse1->list : fse1,
			       fse2->list ? fse2->list	: fse2, NULL)))
		return res;

	/* if list parts are equal, compare len and name */
	if (fse1->len != fse2->len)
		return fse1->len - fse2->len;
	return fspathncmp(fse1->dirent.d_name, fse2->dirent.d_name, fse1->len);
}

/*
 * Calculates the hash code of an fsentry structure's path.
 */
static unsigned int fsentry_hash(const struct fsentry *fse)
{
	unsigned int hash = fse->list ? fse->list->ent.hash : 0;
	return hash ^ memihash(fse->dirent.d_name, fse->len);
}

/*
 * Initialize an fsentry structure for use by fsentry_hash and fsentry_cmp.
 */
static void fsentry_init(struct fsentry *fse, struct fsentry *list,
			 const char *name, size_t len)
{
	fse->list = list;
	if (len > MAX_LONG_PATH)
		BUG("Trying to allocate fsentry for long path '%.*s'",
		    (int)len, name);
	memcpy(fse->dirent.d_name, name, len);
	fse->dirent.d_name[len] = 0;
	fse->len = len;
	hashmap_entry_init(&fse->ent, fsentry_hash(fse));
}

/*
 * Allocate an fsentry structure on the heap.
 */
static struct fsentry *fsentry_alloc(struct fscache *cache, struct fsentry *list,
				    const char *name, size_t len, const unsigned char *id)
{
	/* Only preload's ordinary files need space for an ID after the name. */
	struct fsentry *fse =
		mem_pool_alloc(&cache->mem_pool, sizeof(*fse) + len + 1 + (id ? 16 : 0));
	/* init the rest of the structure */
	fsentry_init(fse, list, name, len);
	fse->next = NULL;
	fse->u.d.refcnt = 1;
#ifdef WITH_FASTGIT
	fse->has_file_id = !!id;
	if (id)
		memcpy(fse->dirent.d_name + len + 1, id, 16);
#endif
	return fse;
}

/*
 * Add a reference to an fsentry.
 */
inline static void fsentry_addref(struct fsentry *fse)
{
	if (fse->list)
		fse = fse->list;

	InterlockedIncrement(&(fse->u.d.refcnt));
}

/*
 * Release the reference to an fsentry.
 */
static void fsentry_release(struct fsentry *fse)
{
	if (fse->list)
		fse = fse->list;

	InterlockedDecrement(&(fse->u.d.refcnt));
}

static int xwcstoutfn(char *utf, int utflen, const wchar_t *wcs, int wcslen)
{
	if (!wcs || !utf || utflen < 1) {
		errno = EINVAL;
		return -1;
	}
	utflen = WideCharToMultiByte(CP_UTF8, 0, wcs, wcslen, utf, utflen, NULL, NULL);
	if (utflen)
		return utflen;
	errno = ERANGE;
	return -1;
}

#ifdef WITH_FASTGIT
/* FILE_ID_EXTD_DIR_INFORMATION shares the prefix through EaSize.
 * The local ntifs.h lacks this information class and its trailing fields. */
#define FILE_ID_EXTD_CLASS ((FILE_INFORMATION_CLASS)60)
struct file_id_tail {
	ULONG reparse_tag;
	unsigned char id[16];
	WCHAR name[FLEX_ARRAY];
};

static void release_parent(struct fscache *cache)
{
	if (cache->parent) {
		CloseHandle(cache->parent);
		cache->parent = NULL;
		cache->parent_list = NULL;
	}
}
#endif

/* Allocate an entry from either directory information class. */
static struct fsentry *fseentry_create_entry(struct fscache *cache,
					     struct fsentry *list,
					     PFILE_FULL_DIR_INFORMATION fdata,
					     const WCHAR *name, const unsigned char *id)
{
	char buf[MAX_PATH * 3];
	int len;
	struct fsentry *fse;

	len = xwcstoutfn(buf, ARRAY_SIZE(buf), name, fdata->FileNameLength / sizeof(wchar_t));
	if (len < 0)
		return NULL;
	fse = fsentry_alloc(cache, list, buf, len, id);

#ifdef WITH_FASTGIT
	/* Keep the change-time check from the same directory enumeration
	 * as the stat. Restoring LastWriteTime need not restore ChangeTime. */
	fse->coherent_directory = (fdata->FileAttributes & FILE_ATTRIBUTE_DIRECTORY) &&
		!(fdata->FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) &&
		fdata->LastWriteTime.QuadPart > 0 &&
		fdata->ChangeTime.QuadPart == fdata->LastWriteTime.QuadPart;
#endif
	fse->reparse_tag =
		fdata->FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT ?
		fdata->EaSize : 0;

	/*
	 * On certain Windows versions, host directories mapped into
	 * Windows Containers ("Volumes", see https://docs.docker.com/storage/volumes/)
	 * look like symbolic links, but their targets are paths that
	 * are valid only in kernel mode.
	 *
	 * Let's work around this by detecting that situation and
	 * telling Git that these are *not* symbolic links.
	 */
	if (fse->reparse_tag == IO_REPARSE_TAG_SYMLINK &&
	    sizeof(buf) > (size_t)(list ? list->len + 1 : 0) + fse->len + 1 &&
	    is_inside_windows_container()) {
		size_t off = 0;
		if (list) {
			memcpy(buf, list->dirent.d_name, list->len);
			buf[list->len] = '/';
			off = list->len + 1;
		}
		memcpy(buf + off, fse->dirent.d_name, fse->len);
		buf[off + fse->len] = '\0';
	}

	fse->st_mode = file_attr_to_st_mode(fdata->FileAttributes,
					    fdata->EaSize, buf);
	fse->dirent.d_type = S_ISREG(fse->st_mode) ? DT_REG :
			S_ISDIR(fse->st_mode) ? DT_DIR : DT_LNK;
	fse->u.s.st_size = S_ISLNK(fse->st_mode) ? MAX_LONG_PATH :
			fdata->EndOfFile.LowPart |
			(((off_t)fdata->EndOfFile.HighPart) << 32);
	filetime_to_timespec((FILETIME *)&(fdata->LastAccessTime),
			     &(fse->u.s.st_atim));
	filetime_to_timespec((FILETIME *)&(fdata->LastWriteTime),
			     &(fse->u.s.st_mtim));
	filetime_to_timespec((FILETIME *)&(fdata->CreationTime),
			     &(fse->u.s.st_ctim));
	if (fdata->EaSize > 0 &&
	    sizeof(buf) >= (size_t)(list ? list->len+1 : 0) + fse->len+1 &&
	    are_wsl_compatible_mode_bits_enabled()) {
		size_t off = 0;
		wchar_t wpath[MAX_LONG_PATH];
		if (list && list->len) {
			memcpy(buf, list->dirent.d_name, list->len);
			buf[list->len] = '/';
			off = list->len + 1;
		}
		memcpy(buf + off, fse->dirent.d_name, fse->len);
		buf[off + fse->len] = '\0';
		if (xutftowcs_long_path(wpath, buf) >= 0)
			copy_wsl_mode_bits_from_disk(wpath, -1, &fse->st_mode);
	}

	return fse;
}

/*
 * Create an fsentry-based directory listing (similar to opendir / readdir).
 * Dir should not contain trailing '/'. Use an empty string for the current
 * directory (not "."!).
 */
static struct fsentry *fsentry_create_list(struct fscache *cache, const struct fsentry *dir,
					   int *dir_not_found, int speculative)
{
	wchar_t pattern[MAX_LONG_PATH];
	NTSTATUS status;
	IO_STATUS_BLOCK iosb;
	FILE_INFORMATION_CLASS info = FileFullDirectoryInformation;
	BOOLEAN restart = FALSE;
	PFILE_FULL_DIR_INFORMATION di;
	HANDLE h;
	int wlen;
	struct fsentry *list, **phead;
	DWORD err;

	*dir_not_found = 0;

	/* convert name to UTF-16 and check length */
	if ((wlen = xutftowcs_path_ex(pattern, dir->dirent.d_name,
				      MAX_LONG_PATH, dir->len, MAX_PATH - 2,
				      are_long_paths_enabled())) < 0)
		return NULL;

	/* handle CWD */
	if (!wlen) {
#ifdef WITH_FASTGIT
		if (fastgit_rebuild_root) {
			wcscpy(pattern, fastgit_rebuild_root);
			wlen = wcslen(pattern);
		} else
#endif
			wlen = GetCurrentDirectoryW(ARRAY_SIZE(pattern), pattern);
		if (!wlen || wlen >= (ssize_t)ARRAY_SIZE(pattern)) {
			errno = wlen ? ENAMETOOLONG : err_win_to_posix(GetLastError());
			return NULL;
		}
	}

	h = CreateFileW(pattern, FILE_LIST_DIRECTORY,
		FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
		NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
	if (h == INVALID_HANDLE_VALUE) {
		err = GetLastError();
		*dir_not_found = 1; /* or empty directory */
		errno = (err == ERROR_DIRECTORY) ? ENOTDIR : err_win_to_posix(err);
		trace_printf_key(&trace_fscache, "fscache: error(%d) '%s'\n",
						 errno, dir->dirent.d_name);
		return NULL;
	}

	/* allocate object to hold directory listing */
	list = fsentry_alloc(cache, NULL, dir->dirent.d_name, dir->len, NULL);
	list->st_mode = S_IFDIR;
	list->dirent.d_type = DT_DIR;
#ifdef WITH_FASTGIT
	list->has_ignore = list->observed = 0;
	if (!speculative && cache->collect_file_ids)
		info = FILE_ID_EXTD_CLASS;
retry:
#endif

	/* walk directory and build linked list of fsentry structures */
	phead = &list->next;
	status = NtQueryDirectoryFile(h, NULL, 0, 0, &iosb, cache->buffer,
		sizeof(cache->buffer), info, FALSE, NULL, restart);
#ifdef WITH_FASTGIT
	if (info == FILE_ID_EXTD_CLASS && status)
		goto fallback;
	if (restart && !status)
		cache->collect_file_ids = 0;
#endif
	if (!NT_SUCCESS(status)) {
		/*
		 * NtQueryDirectoryFile returns STATUS_INVALID_PARAMETER when
		 * asked to enumerate an invalid directory (ie it is a file
		 * instead of a directory).  Verify that is the actual cause
		 * of the error.
		*/
		if (status == (NTSTATUS)STATUS_INVALID_PARAMETER) {
			DWORD attributes = GetFileAttributesW(pattern);
			if (!(attributes & FILE_ATTRIBUTE_DIRECTORY))
				status = ERROR_DIRECTORY;
		}
		goto Error;
	}
	/* One buffer is enough for most tracked directories. An ignored tree
	 * with a tracked placeholder need not be scanned speculatively.
	 * Probe with a separate buffer on the same handle: a full first page
	 * alone never proves that enumeration has finished. */
	if (speculative) {
		if (status || !iosb.Information ||
		    NtQueryDirectoryFile(h, NULL, 0, 0, &iosb, pattern, sizeof(pattern),
					 FileFullDirectoryInformation, TRUE, NULL, FALSE)
			    != STATUS_NO_MORE_FILES)
			goto discard;
	}
	di = (PFILE_FULL_DIR_INFORMATION)(cache->buffer);
	for (;;) {
		const WCHAR *name = di->FileName;
		const unsigned char *id = NULL;
#ifdef WITH_FASTGIT
		if (info == FILE_ID_EXTD_CLASS) {
			static const unsigned char zero[16];
			const struct file_id_tail *tail = (const void *)di->FileName;
			size_t offset = (PUCHAR)di - (PUCHAR)cache->buffer;
			size_t header = offsetof(FILE_FULL_DIR_INFORMATION, FileName) +
				offsetof(struct file_id_tail, name);

			(void)BUILD_ASSERT_OR_ZERO(offsetof(FILE_FULL_DIR_INFORMATION, FileName) == 68);
			(void)BUILD_ASSERT_OR_ZERO(offsetof(struct file_id_tail, name) == 20);
			if (status || iosb.u.Status || iosb.Information > sizeof(cache->buffer) ||
			    offset + header > iosb.Information ||
			    !di->FileNameLength || di->FileNameLength % sizeof(WCHAR) ||
			    di->FileNameLength > iosb.Information - offset - header ||
			    (di->NextEntryOffset &&
			     (di->NextEntryOffset % 8 ||
			      di->NextEntryOffset < header + di->FileNameLength ||
			      di->NextEntryOffset > iosb.Information - offset - header)))
				goto fallback;
			name = tail->name;
			/* FileFull reports the reparse tag in place of EaSize. */
			if (di->FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)
				di->EaSize = tail->reparse_tag;
			else if (!(di->FileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_DEVICE)) &&
				 memcmp(tail->id, zero, sizeof(zero)))
				id = tail->id;
		}
#endif
		/* Read ignore-file stat and contents together in the foreground. */
		if (di->FileNameLength == 10 * sizeof(WCHAR) &&
		    CompareStringOrdinal(name, 10, L".gitignore", 10, TRUE) == CSTR_EQUAL) {
			if (speculative)
				goto discard;
#ifdef WITH_FASTGIT
			list->has_ignore = 1;
#endif
		}
		*phead = fseentry_create_entry(cache, list, di, name, id);
		if (!*phead) {
#ifdef WITH_FASTGIT
			if (info == FILE_ID_EXTD_CLASS)
				goto fallback;
#endif
			goto discard;
		}
		phead = &(*phead)->next;

		/* If there is no offset in the entry, the buffer has been exhausted. */
		if (di->NextEntryOffset == 0) {
			if (speculative)
				break;
			status = NtQueryDirectoryFile(h, NULL, 0, 0, &iosb, cache->buffer,
				sizeof(cache->buffer), info, FALSE, NULL, FALSE);
			if (!NT_SUCCESS(status)) {
				if (status == STATUS_NO_MORE_FILES)
					break;
#ifdef WITH_FASTGIT
				if (info == FILE_ID_EXTD_CLASS)
					goto fallback;
#endif
				goto Error;
			}

			di = (PFILE_FULL_DIR_INFORMATION)(cache->buffer);
			continue;
		}

		/* Advance to the next entry. */
		di = (PFILE_FULL_DIR_INFORMATION)(((PUCHAR)di) + di->NextEntryOffset);
	}

#ifdef WITH_FASTGIT
	/* The next tracked entries usually share this exact parent. A
	 * background scan must not keep a child open between lookups:
	 * Windows can deny a rename of the entire worktree while it is open.
	 * The worker still queries relative to the shared root handle. */
	if (info == FILE_ID_EXTD_CLASS && !fastgit_rebuild_key) {
		release_parent(cache);
		cache->parent = h;
		cache->parent_list = list;
		return list;
	}
#endif
	CloseHandle(h);
	return list;

#ifdef WITH_FASTGIT
fallback:
	/* Never mix formats or cache a partial listing. Restart once. */
	list->next = NULL;
	info = FileFullDirectoryInformation;
	restart = TRUE;
	goto retry;
#endif
Error:
	trace_printf_key(&trace_fscache,
			 "fscache: status(%ld) unable to query directory "
			 "contents '%s'\n", status, dir->dirent.d_name);
discard:
	CloseHandle(h);
	fsentry_release(list);
	return NULL;
}

#ifdef WITH_FASTGIT
/* The foreground walk chooses the spelling and order of directory names.
 * Keep speculative listings out of its case-folded cache until it asks
 * for that exact name. Only complete, successful enumerations qualify. */
static int compare_prefetch(void *unused UNUSED, const struct fsentry *a,
			    const struct fsentry *b, void *keydata UNUSED)
{
	return strcmp(a->dirent.d_name, b->dirent.d_name);
}

#define PREFETCH_FILTER (FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_DIR_NAME | \
	FILE_NOTIFY_CHANGE_ATTRIBUTES | FILE_NOTIFY_CHANGE_SIZE | FILE_NOTIFY_CHANGE_LAST_WRITE | \
	FILE_NOTIFY_CHANGE_CREATION | FILE_NOTIFY_CHANGE_SECURITY)

struct prefetch_branch {
	size_t first, count, len;
};

static int larger_branch_first(const void *a, const void *b)
{
	const struct prefetch_branch *x = a, *y = b;

	if (x->count != y->count)
		return x->count > y->count ? -1 : 1;
	return (x->first > y->first) - (x->first < y->first);
}

/*
 * A change under an unrelated build or output directory need not waste
 * a whole parallel walk. Protect large top-level branches independently.
 * The non-recursive parent watch covers replacement of the branch itself,
 * which a watch on its contents cannot see. Arm it first and never rearm.
 * Small or inaccessible branches still have the original worktree watch.
 */
int fscache_watch_worktree(struct fscache_watch *watch, struct fscache_path *paths,
			   size_t nr, int sampled, struct fscache_roots *roots)
{
	struct prefetch_branch *branches;
	size_t count = 0, failed = 0;
	size_t minimum = sampled ? 2 : FSCACHE_SCOPE_MIN;
	wchar_t path[MAX_LONG_PATH];
	HANDLE parent;
	DWORD error = 0;

	watch->tree.handle = FindFirstChangeNotificationW(L".", TRUE, PREFETCH_FILTER);
	if (watch->tree.handle == INVALID_HANDLE_VALUE) {
		watch->tree.handle = NULL;
		return 0;
	}
	/* RAW1 samples every half-group of index names before Begin. Local
	 * prefetch already has the full predictions. Keep the largest
	 * branches if there are more than the byte-sized slot can address. */
	if (roots)
		roots->nr = 0;
	ALLOC_ARRAY(branches, nr / minimum);
	for (size_t i = 0, next; i < nr; i = next) {
		const char *name = paths[i].name;
		const char *slash = memchr(name, '/', paths[i].len);
		size_t len = slash ? (size_t)(slash - name) : paths[i].len;

		/* The sorted index puts each directory's descendants together. */
		for (next = i + 1; next < nr; next++)
			if (paths[next].len < len || paths[next].name[len] != '/' ||
			    memcmp(paths[next].name, name, len))
				break;
		for (size_t j = i; j < next; j++)
			paths[j].scope = 0;
		if (roots) {
			if (roots->nr < ARRAY_SIZE(roots->paths))
				roots->paths[roots->nr] = (struct fscache_path){ name, len, 0 };
			roots->nr++;
		}
		if (next - i >= minimum && len && len < MAX_LONG_PATH)
			branches[count++] = (struct prefetch_branch){ i, next - i, len };
	}
	if (!count)
		goto out;
	if (count > UCHAR_MAX) {
		QSORT(branches, count, larger_branch_first);
		count = UCHAR_MAX;
	}
	parent = FindFirstChangeNotificationW(L".", FALSE,
		FILE_NOTIFY_CHANGE_DIR_NAME | FILE_NOTIFY_CHANGE_FILE_NAME |
		FILE_NOTIFY_CHANGE_ATTRIBUTES | FILE_NOTIFY_CHANGE_SECURITY);
	if (parent == INVALID_HANDLE_VALUE) {
		error = GetLastError();
		failed++;
		goto out;
	}
	CALLOC_ARRAY(watch->scopes, count + 1);
	watch->scopes[0].handle = parent;
	for (size_t i = 0; i < count; i++) {
		const struct prefetch_branch *b = branches + i;
		HANDLE branch;

		if (xutftowcs_path_ex(path, paths[b->first].name, MAX_LONG_PATH,
				       b->len, MAX_PATH - 2, are_long_paths_enabled()) <= 0)
			continue;
		branch = FindFirstChangeNotificationW(path, TRUE, PREFETCH_FILTER);
		if (branch == INVALID_HANDLE_VALUE) {
			if (!failed)
				error = GetLastError();
			failed++;
			continue;
		}
		watch->scopes[++watch->scope_nr].handle = branch;
		for (size_t j = 0; j < b->count; j++)
			paths[b->first + j].scope = watch->scope_nr;
	}
out:
	free(branches);
	if (failed && !sampled) {
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_scope_failures", failed);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_scope_error", error);
	}
	return 1;
}

struct fscache *fscache_begin_prefetch(int standalone, struct fscache_path *paths,
				       size_t nr, struct fscache_roots *roots)
{
	struct fscache *cache;
	struct fscache_watch watch = { 0 };

	if (!fscache_watch_worktree(&watch, paths, nr, 0, roots))
		return NULL;
	/* A listing-only reader normally uses the native lstat and opendir.
	 * Do not enable a process-wide FSCache just to lend it enumerations. */
	if (standalone) {
		CALLOC_ARRAY(cache, 1);
		cache->standalone = 1;
		mem_pool_init(&cache->mem_pool, 0);
	} else {
		cache = fscache_getcache();
	}
	cache->watch = watch;
	hashmap_init(&cache->prefetched, (hashmap_cmp_fn)compare_prefetch, NULL, 0);
	return cache;
}

struct fscache_batch {
	struct fscache local;
	struct fsentry **lists;
	size_t count, attempted;
};

/* A failed wait is sticky for every worker using this watch. */
static LONG watch_stopped(struct fscache_notification *watch)
{
	DWORD wait;
	LONG reason = InterlockedCompareExchange(&watch->stopped, 0, 0);

	if (reason)
		return reason;
	wait = WaitForSingleObject(watch->handle, 0);
	if (wait == WAIT_TIMEOUT)
		return 0;
	reason = wait == WAIT_OBJECT_0 ? -1 : (LONG)GetLastError();
	InterlockedCompareExchange(&watch->stopped, reason ? reason : ERROR_GEN_FAILURE, 0);
	return watch->stopped;
}

static int scope_unchanged(struct fscache_watch *watch, unsigned int scope)
{
	return scope && scope <= watch->scope_nr && watch->tree.stopped == -1 &&
		!watch_stopped(&watch->scopes[0]) && !watch_stopped(&watch->scopes[scope]);
}

int fscache_watch_current(struct fscache_watch *watch, unsigned int scope)
{
	return !watch_stopped(&watch->tree) || scope_unchanged(watch, scope);
}

struct fscache_batch *fscache_prefetch(struct fscache *cache,
				      const struct fscache_path *paths, size_t nr)
{
	struct fscache_batch *batch;
	struct heap_fsentry key;
	size_t budget = max(8 * 1024 * 1024, st_mult(nr, 2048));

	CALLOC_ARRAY(batch, 1);
	mem_pool_init(&batch->local.mem_pool, 0);
	ALLOC_ARRAY(batch->lists, nr);
	for (size_t i = 0; i < nr; i++) {
		struct fsentry *list;
		int missing;

		/* Bound speculative storage, including directories Git may ignore. */
		if (batch->local.mem_pool.pool_alloc >= budget)
			break;
		if ((!(i % 64) || paths[i].scope != paths[i - 1].scope) &&
		    !fscache_watch_current(&cache->watch, paths[i].scope)) {
			while (i + 1 < nr && paths[i + 1].scope == paths[i].scope)
				i++;
			continue;
		}
		if (paths[i].len >= MAX_LONG_PATH)
			continue;
		fsentry_init(&key.u.ent, NULL, paths[i].name, paths[i].len);
		batch->attempted++;
		list = fsentry_create_list(&batch->local, &key.u.ent, &missing, 1);
		if (list) {
			list->prefetch_scope = paths[i].scope;
			list->prefetch_used = 0;
			batch->lists[batch->count++] = list;
		}
	}
	return batch;
}

/* Only the joining thread changes the destination or owns the watch. */
size_t fscache_accept_prefetch(struct fscache *cache, struct fscache_batch *batch,
			      size_t *attempted)
{
	size_t count = batch->count, accepted = 0;
	LONG stopped = watch_stopped(&cache->watch.tree);
	int usable = !stopped;
	unsigned int last = 0;

	*attempted += batch->attempted;
	cache->prefetch_remaining += count;
	/* Leave rejected pages out of the map. An entirely invalidated
	 * worker can release its pool before Git starts the native walk. */
	for (size_t i = 0; i < count; i++) {
		struct fsentry *list = batch->lists[i];

		if (stopped && last != list->prefetch_scope) {
			last = list->prefetch_scope;
			usable = scope_unchanged(&cache->watch, last);
		}
		if (!usable)
			continue;
		hashmap_add(&cache->prefetched, &list->ent);
		accepted++;
	}
	if (accepted)
		mem_pool_combine(&cache->mem_pool, &batch->local.mem_pool);
	else if (batch->local.mem_pool.mp_block)
		mem_pool_discard(&batch->local.mem_pool, 0);
	free(batch->lists);
	free(batch);
	return count;
}

/* The last worker has joined. Save this pass's I/O cost before Git
 * consumes any lists. Ignore incomplete samples and sub-ms batches. */
void fscache_measure_prefetch(struct fscache *cache, uint64_t volume, uint32_t bucket,
			      size_t attempted, uint64_t elapsed_ns)
{
	if (!volume || attempted < FSCACHE_PREFETCH_MIN || elapsed_ns < 1000000)
		return;
	cache->prefetch_volume = volume;
	cache->prefetch_bucket = bucket;
	cache->prefetch_attempted = attempted;
	cache->prefetch_done = cache->prefetch_remaining;
}

LONG fscache_close_watch(struct fscache_watch *watch)
{
	LONG error = watch->tree.stopped;

	if (watch->scopes) {
		for (unsigned int i = 0; i <= watch->scope_nr; i++) {
			if (watch->scopes[i].stopped > 0)
				error = watch->scopes[i].stopped;
			FindCloseChangeNotification(watch->scopes[i].handle);
		}
		free(watch->scopes);
	}
	if (watch->tree.handle)
		FindCloseChangeNotification(watch->tree.handle);
	memset(watch, 0, sizeof(*watch));
	return error;
}

size_t fscache_end_prefetch(struct fscache *cache, struct fscache *retry, uint32_t *flags)
{
	struct fscache *sources[] = { cache, retry };
	size_t unused = 0, scopes = 0, scoped_used = 0;
	int changed = 0, scoped = 0;
	LONG error = 0;

	/* A supplementary read has its own watches and pool. Count both
	 * batches once, under the same walk's prefetch totals. */
	for (size_t i = 0; i < ARRAY_SIZE(sources); i++) {
		struct fscache *source = sources[i];
		LONG reason;

		if (!source)
			continue;
		/* Train only on completed walks, separately for the first pass
		 * and any retry. Count failed and invalidated reads as I/O, but
		 * not predictions we never attempted. Reserve zero for unknown. */
		if (flags && source->prefetch_attempted) {
			size_t used = source->prefetch_done - source->prefetch_remaining;

			fastgit_note_scan_cost(source->prefetch_volume, FASTGIT_COST_PREFETCH_USED,
					       source->prefetch_bucket,
					       1 + 1000ULL * used / source->prefetch_attempted);
		}
		source->prefetch_attempted = 0;
		unused += source->prefetch_remaining;
		scopes += source->watch.scope_nr;
		scoped_used += source->scoped_used;
		changed |= source->watch.tree.stopped == -1;
		if (source->watch.scope_nr && !source->watch.scopes[0].stopped &&
		    (!retry || source->watch.tree.stopped == -1))
			scoped = 1;
		reason = fscache_close_watch(&source->watch);
		if (reason > 0)
			error = reason;
		source->scoped_used = 0;
		source->prefetch_remaining = 0;
		hashmap_clear(&source->prefetched);
		if (source->standalone) {
			if (source->mem_pool.mp_block)
				mem_pool_discard(&source->mem_pool, 0);
			free(source);
		}
	}
	if (flags) {
		if (scoped)
			*flags |= FASTGIT_FILL_PREFETCH_SCOPED;
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_scopes", scopes);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_scoped_used", scoped_used);
		if (changed) {
			*flags |= FASTGIT_FILL_PREFETCH_CHANGED;
			trace2_data_intmax("fastgit", NULL, "directory/prefetch_changed", unused);
		}
		if (error > 0) {
			*flags |= FASTGIT_FILL_PREFETCH_ERROR;
			trace2_data_intmax("fastgit", NULL, "directory/prefetch_watch_error", error);
		}
	}
	return unused;
}

static struct fsentry *take_prefetched(struct fscache *cache, struct fsentry *directory,
				      int listing)
{
	struct fsentry *list;
	LONG stopped;

	if (!cache->watch.tree.handle)
		return NULL;
	stopped = watch_stopped(&cache->watch.tree);
	/* An outside name may alias a tracked file. Never serve stat data
	 * on the strength of a branch-local watch. */
	if (stopped && (!listing || !cache->watch.scope_nr || stopped != -1))
		return NULL;
	/* A standalone listing is never inserted into the normal stat map.
	 * Keep its name available for a later .gitignore check, but lend
	 * the directory cursor only once. */
	list = cache->standalone ?
		hashmap_get_entry(&cache->prefetched, directory, ent, NULL) :
		hashmap_remove_entry(&cache->prefetched, directory, ent, NULL);
	if (!list || list->prefetch_used)
		return NULL;
	if (stopped) {
		if (!scope_unchanged(&cache->watch, list->prefetch_scope))
			return NULL;
		cache->scoped_used++;
	}
	list->prefetch_used = 1;
	cache->prefetch_remaining--;
	return list;
}

/* Speculative enumeration rejects every directory containing an ignore
 * file. Recheck this independent watch even if opendir already ran. */
int fscache_prefetched_missing_exclude(struct fscache *cache, const char *path, size_t baselen)
{
	struct heap_fsentry key;
	struct fsentry *list;

	if (baselen < 2 || baselen >= MAX_LONG_PATH || path[baselen - 1] != '/')
		return 0;
	fsentry_init(&key.u.ent, NULL, path, baselen - 1);
	list = hashmap_get_entry(&cache->prefetched, &key.u.ent, ent, NULL);
	return list && fscache_watch_current(&cache->watch, list->prefetch_scope);
}
#endif

/*
 * Adds a directory listing to the cache.
 */
static void fscache_add(struct fscache *cache, struct fsentry *fse)
{
	if (fse->list)
		fse = fse->list;

	for (; fse; fse = fse->next)
		hashmap_add(&cache->map, &fse->ent);
}

/*
 * Clears the cache.
 */
static void fscache_clear(struct fscache *cache)
{
#ifdef WITH_FASTGIT
	release_parent(cache);
	cache->first_observed = cache->last_observed = NULL;
#endif
	mem_pool_discard(&cache->mem_pool, 0);
	mem_pool_init(&cache->mem_pool, 0);
	hashmap_clear(&cache->map);
#ifdef WITH_FASTGIT
	fscache_end_prefetch(cache, NULL, NULL);
#endif
	hashmap_init(&cache->map, (hashmap_cmp_fn)fsentry_cmp, NULL, 0);
	cache->lstat_requests = cache->opendir_requests = 0;
	cache->fscache_misses = cache->fscache_requests = 0;
}

/*
 * Checks if the cache is enabled for the given path.
 */
static int do_fscache_enabled(struct fscache *cache, const char *path)
{
	return cache->enabled > 0 && !is_absolute_path(path);
}

int fscache_enabled(const char *path)
{
	struct fscache *cache = fscache_getcache();

	return cache ? do_fscache_enabled(cache, path) : 0;
}

/*
 * Looks up or creates a cache entry for the specified key.
 */
static struct fsentry *fscache_get(struct fscache *cache, struct fsentry *key)
{
	struct fsentry *fse;
	struct fsentry *directory = key->list ? key->list : key;
	int dir_not_found;

	cache->fscache_requests++;
	/* check if entry is in cache */
	fse = hashmap_get_entry(&cache->map, key, ent, NULL);
	if (fse) {
		if (fse->st_mode)
			fsentry_addref(fse);
		else
			fse = NULL; /* non-existing directory */
		return fse;
	}
	/* if looking for a file, check if directory listing is in cache */
	if (!fse && key->list) {
		fse = hashmap_get_entry(&cache->map, key->list, ent, NULL);
		if (fse) {
			/*
			 * dir entry without file entry, or dir does not
			 * exist -> file doesn't exist
			 */
			errno = ENOENT;
			return NULL;
		}
	}

	/* create the directory listing */
#ifdef WITH_FASTGIT
	fse = take_prefetched(cache, directory, !key->list);
	/* After an unrelated change the page is usable by readdir only.
	 * Keep its file metadata out of the general-purpose stat cache. */
	if (fse && cache->watch.tree.stopped) {
		fsentry_addref(fse);
		return fse;
	}
#endif
	if (!fse)
		fse = fsentry_create_list(cache, directory, &dir_not_found, 0);

	/* leave on error (errno set by fsentry_create_list) */
	if (!fse) {
		if (dir_not_found && key->list) {
			/*
			 * Record that the directory does not exist (or is
			 * empty, which for all practical matters is the same
			 * thing as far as fscache is concerned).
			 */
			fse = fsentry_alloc(cache, key->list->list,
					    key->list->dirent.d_name,
					    key->list->len, NULL);
			fse->st_mode = 0;
			hashmap_add(&cache->map, &fse->ent);
		}
		return NULL;
	}

	/* add directory listing to the cache */
	cache->fscache_misses++;
	fscache_add(cache, fse);

	/* lookup file entry if requested (fse already points to directory) */
	if (key->list)
		fse = hashmap_get_entry(&cache->map, key, ent, NULL);

	if (fse && !fse->st_mode)
		fse = NULL; /* non-existing directory */

	/* return entry or ENOENT */
	if (fse)
		fsentry_addref(fse);
	else
		errno = ENOENT;

	return fse;
}

/*
 * Enables the cache. Note that the cache is read-only, changes to
 * the working directory are NOT reflected in the cache while enabled.
 */
int fscache_enable(size_t initial_size)
{
	int fscache;
	struct fscache *cache;
	int result = 0;

	/* allow the cache to be disabled entirely */
	fscache = git_env_bool("GIT_TEST_FSCACHE", -1);
	if (fscache != -1)
		core_fscache = fscache;
	if (!core_fscache)
		return 0;

	/*
	 * refcount the global fscache initialization so that the
	 * opendir and lstat function pointers are redirected if
	 * any threads are using the fscache.
	 */
	EnterCriticalSection(&fscache_cs);
	if (!initialized) {
		if (!dwTlsIndex) {
			dwTlsIndex = TlsAlloc();
			if (dwTlsIndex == TLS_OUT_OF_INDEXES) {
				LeaveCriticalSection(&fscache_cs);
				return 0;
			}
		}

		/* redirect opendir and lstat to the fscache implementations */
		opendir = fscache_opendir;
		lstat = fscache_lstat;
		win32_is_mount_point = fscache_is_mount_point;
	}
	initialized++;
	LeaveCriticalSection(&fscache_cs);

	/* refcount the thread specific initialization */
	cache = fscache_getcache();
	if (cache) {
		cache->enabled++;
	} else {
		cache = (struct fscache *)xcalloc(1, sizeof(*cache));
		cache->enabled = 1;
		/*
		 * avoid having to rehash by leaving room for the parent dirs.
		 * '4' was determined empirically by testing several repos
		 */
		hashmap_init(&cache->map, (hashmap_cmp_fn)fsentry_cmp, NULL, initial_size * 4);
		mem_pool_init(&cache->mem_pool, 0);
		if (!TlsSetValue(dwTlsIndex, cache))
			BUG("TlsSetValue error");
	}

	trace_printf_key(&trace_fscache, "fscache: enable\n");
	return result;
}

/*
 * Disables the cache.
 */
void fscache_disable(void)
{
	struct fscache *cache;

	if (!core_fscache)
		return;

	/* update the thread specific fscache initialization */
	cache = fscache_getcache();
	if (!cache)
		BUG("fscache_disable() called on a thread where fscache has not been initialized");
	if (!cache->enabled)
		BUG("fscache_disable() called on an fscache that is already disabled");
	cache->enabled--;
	if (!cache->enabled) {
		TlsSetValue(dwTlsIndex, NULL);
#ifdef WITH_FASTGIT
		release_parent(cache);
#endif
		trace_printf_key(&trace_fscache, "fscache_disable: lstat %u, opendir %u, "
			"total requests/misses %u/%u\n",
			cache->lstat_requests, cache->opendir_requests,
			cache->fscache_requests, cache->fscache_misses);
		mem_pool_discard(&cache->mem_pool, 0);
		hashmap_clear(&cache->map);
#ifdef WITH_FASTGIT
		fscache_end_prefetch(cache, NULL, NULL);
#endif
		free(cache);
	}

	/* update the global fscache initialization */
	EnterCriticalSection(&fscache_cs);
	initialized--;
	if (!initialized) {
		/* reset opendir and lstat to the original implementations */
		opendir = dirent_opendir;
		lstat = mingw_lstat;
		win32_is_mount_point = mingw_is_mount_point;
	}
	LeaveCriticalSection(&fscache_cs);

	trace_printf_key(&trace_fscache, "fscache: disable\n");
	return;
}

/*
 * Flush cached stats result when fscache is enabled.
 */
void fscache_flush(void)
{
	struct fscache *cache = fscache_getcache();

	if (cache && cache->enabled) {
		fscache_clear(cache);
	}
}

/*
 * Lstat replacement, uses the cache if enabled, otherwise redirects to
 * mingw_lstat.
 */
static int do_fscache_lstat(const char *filename, struct stat *st,
			    int *coherent MAYBE_UNUSED, unsigned char *id MAYBE_UNUSED,
			    HANDLE *parent MAYBE_UNUSED)
{
	int dirlen, base, len;
#pragma GCC diagnostic push
#ifdef __clang__
#pragma GCC diagnostic ignored "-Wflexible-array-extensions"
#endif
	struct heap_fsentry key[2];
#pragma GCC diagnostic pop
	struct fsentry *fse;
	struct fscache *cache = fscache_getcache();

	if (!cache || !do_fscache_enabled(cache, filename))
		return mingw_lstat(filename, st);

	cache->lstat_requests++;
	/* split filename into path + name */
	len = strlen(filename);
	if (len && is_dir_sep(filename[len - 1]))
		len--;
	base = len;
	while (base && !is_dir_sep(filename[base - 1]))
		base--;
	dirlen = base ? base - 1 : 0;

	/* lookup entry for path + name in cache */
	fsentry_init(&key[0].u.ent, NULL, filename, dirlen);
	fsentry_init(&key[1].u.ent, &key[0].u.ent, filename + base, len - base);
	fse = fscache_get(cache, &key[1].u.ent);
	if (!fse) {
		errno = ENOENT;
		return -1;
	}

	/*
	 * Special case symbolic links: FindFirstFile()/FindNextFile() did not
	 * provide us with the length of the target path.
	 */
	if (fse->u.s.st_size == MAX_LONG_PATH && S_ISLNK(fse->st_mode)) {
		char buf[MAX_LONG_PATH];
		int len = readlink(filename, buf, sizeof(buf) - 1);

		if (len > 0)
			fse->u.s.st_size = len;
	}

	/* copy stat data */
	st->st_ino = 0;
	st->st_gid = 0;
	st->st_uid = 0;
	st->st_dev = 0;
	st->st_rdev = 0;
	st->st_nlink = 1;
	st->st_mode = fse->st_mode;
	st->st_size = fse->u.s.st_size;
	st->st_atim = fse->u.s.st_atim;
	st->st_mtim = fse->u.s.st_mtim;
	st->st_ctim = fse->u.s.st_ctim;

#ifdef WITH_FASTGIT
	/* The normal cache lookup may have folded the case of either key. */
	if ((coherent || id) && fse->list &&
	    !strcmp(fse->list->dirent.d_name, key[0].u.ent.dirent.d_name) &&
	    !strcmp(fse->dirent.d_name, key[1].u.ent.dirent.d_name)) {
		if (coherent && fse->coherent_directory && S_ISDIR(st->st_mode))
			*coherent = 1;
		if (id && cache->collect_file_ids && fse->has_file_id && S_ISREG(st->st_mode)) {
			struct fsentry *list = fse->list;

			memcpy(id, fse->dirent.d_name + fse->len + 1, 16);
			if (list == cache->parent_list)
				*parent = cache->parent;
			/* Earlier lookups have no IDs. Only a fresh, complete
			 * parent with an exact child enters this one-shot chain. */
			if (cache->collect_listings && !list->observed && list->len &&
			    !list->has_ignore) {
				list->observed = 1;
				list->u.d.next_observed = NULL;
				if (cache->last_observed)
					cache->last_observed->u.d.next_observed = list;
				else
					cache->first_observed = list;
				cache->last_observed = list;
			}
		}
	}
#endif
	/* don't forget to release fsentry */
	fsentry_release(fse);
	return 0;
}

int fscache_lstat(const char *filename, struct stat *st)
{
	return do_fscache_lstat(filename, st, NULL, NULL, NULL);
}

#ifdef WITH_FASTGIT
void fscache_collect_file_ids(int collect_listings)
{
	struct fscache *cache = lstat == fscache_lstat ? fscache_getcache() : NULL;

	if (cache) {
		cache->collect_file_ids = 1;
		cache->collect_listings = collect_listings;
	}
}

int fscache_lstat_file(const char *filename, struct stat *st,
		       unsigned char id[16], HANDLE *parent)
{
	memset(id, 0, 16);
	*parent = NULL;
	if (lstat != fscache_lstat)
		return lstat(filename, st);
	return do_fscache_lstat(filename, st, NULL, id, parent);
}

int fscache_lstat_directory(const char *filename, struct stat *st, int *coherent)
{
	*coherent = 0;
	if (lstat != fscache_lstat)
		return lstat(filename, st);
	return do_fscache_lstat(filename, st, coherent, NULL, NULL);
}
#endif

/*
 * is_mount_point() replacement, uses cache if enabled, otherwise falls
 * back to mingw_is_mount_point().
 */
int fscache_is_mount_point(struct strbuf *path)
{
	int dirlen, base, len;
#pragma GCC diagnostic push
#ifdef __clang__
#pragma GCC diagnostic ignored "-Wflexible-array-extensions"
#endif
	struct heap_fsentry key[2];
#pragma GCC diagnostic pop
	struct fsentry *fse;
	struct fscache *cache = fscache_getcache();

	if (!cache || !do_fscache_enabled(cache, path->buf))
		return mingw_is_mount_point(path);

	cache->lstat_requests++;
	/* split path into path + name */
	len = path->len;
	if (len && is_dir_sep(path->buf[len - 1]))
		len--;
	base = len;
	while (base && !is_dir_sep(path->buf[base - 1]))
		base--;
	dirlen = base ? base - 1 : 0;

	/* lookup entry for path + name in cache */
	fsentry_init(&key[0].u.ent, NULL, path->buf, dirlen);
	fsentry_init(&key[1].u.ent, &key[0].u.ent, path->buf + base, len - base);
	fse = fscache_get(cache, &key[1].u.ent);
	if (!fse)
		return mingw_is_mount_point(path);
	return fse->reparse_tag == IO_REPARSE_TAG_MOUNT_POINT;
}

typedef struct fscache_DIR {
	struct DIR base_dir; /* extend base struct DIR */
	struct fsentry *pfsentry;
	struct dirent *dirent;
} fscache_DIR;

/*
 * Readdir replacement.
 */
static struct dirent *fscache_readdir(DIR *base_dir)
{
	fscache_DIR *dir = (fscache_DIR*) base_dir;
	struct fsentry *next = dir->pfsentry->next;
	if (!next)
		return NULL;
	dir->pfsentry = next;
	dir->dirent = &next->dirent;
	return dir->dirent;
}

/*
 * Closedir replacement.
 */
static int fscache_closedir(DIR *base_dir)
{
	fscache_DIR *dir = (fscache_DIR*) base_dir;
	fsentry_release(dir->pfsentry);
	free(dir);
	return 0;
}

static DIR *open_list(struct fsentry *list)
{
	fscache_DIR *dir = xmalloc(sizeof(*dir));

	dir->base_dir.preaddir = fscache_readdir;
	dir->base_dir.pclosedir = fscache_closedir;
	dir->pfsentry = list;
	return (DIR *)dir;
}

#ifdef WITH_FASTGIT
/* Joining the workers transferred both their pools and their lists.
 * Lend each unopened cursor only for the duration of this callback. */
void fscache_visit_listings(int (*visit)(DIR *, const char *, size_t, void *), void *data)
{
	struct fscache *cache = fscache_getcache();
	struct fsentry *list;
	char path[MAX_LONG_PATH];

	if (!cache)
		return;
	list = cache->first_observed;
	cache->first_observed = cache->last_observed = NULL;
	for (; list; list = list->u.d.next_observed) {
		fscache_DIR stream = { .base_dir.preaddir = fscache_readdir, .pfsentry = list };

		if (list->len + 1u >= sizeof(path))
			continue;
		memcpy(path, list->dirent.d_name, list->len);
		path[list->len] = '/';
		path[list->len + 1] = 0;
		if (!visit(&stream.base_dir, path, list->len + 1, data))
			break;
	}
}

/* Only an unopened cursor over a complete FSCache listing can describe
 * all children. In particular, a check-only walk can stop after one file.
 * Never transfer a folded spelling, stats, or a local ignore file. */
int fscache_copy_listing(DIR *dir, const char *path, size_t len,
			 struct strbuf *out, size_t limit)
{
	const struct fsentry *list, *entry;

	if (dir->preaddir != fscache_readdir)
		return 0;
	list = ((fscache_DIR *)dir)->pfsentry;
	if (list->list || list->has_ignore || list->len + 1u != len ||
	    memcmp(list->dirent.d_name, path, list->len))
		return 0;
	for (entry = list->next; entry; entry = entry->next) {
		if (is_dot_or_dotdot(entry->dirent.d_name))
			continue;
		if (entry->len + 2u >= limit - out->len)
			return 0;
		strbuf_addch(out, entry->dirent.d_type);
		strbuf_add(out, entry->dirent.d_name, entry->len + 1);
	}
	strbuf_addch(out, 0);
	return 1;
}

/* A listing key omits the trailing slash. Preserve the current reader's
 * path conversion and wildcard length errors, including core.longPaths. */
int fscache_can_open(const char *dirname)
{
	wchar_t path[MAX_LONG_PATH];

	return xutftowcs_path_ex(path, dirname, MAX_LONG_PATH, -1, MAX_PATH - 2,
				 are_long_paths_enabled()) >= 0;
}

DIR *fscache_open_prefetched(struct fscache *cache, const char *dirname)
{
	struct heap_fsentry key;
	struct fsentry *list;
	size_t len = strlen(dirname);

	if (len && is_dir_sep(dirname[len - 1]))
		len--;
	if (!len || len >= MAX_LONG_PATH || !fscache_can_open(dirname))
		return NULL;
	fsentry_init(&key.u.ent, NULL, dirname, len);
	list = take_prefetched(cache, &key.u.ent, 1);
	if (!list)
		return NULL;
	fsentry_addref(list);
	return open_list(list);
}
#endif

/*
 * Opendir replacement, uses a directory listing from the cache if enabled,
 * otherwise calls original dirent implementation.
 */
DIR *fscache_opendir(const char *dirname)
{
	struct heap_fsentry key;
	struct fsentry *list;
	int len;
	struct fscache *cache = fscache_getcache();

	if (!cache || !do_fscache_enabled(cache, dirname))
		return dirent_opendir(dirname);

	cache->opendir_requests++;
	/* prepare name (strip trailing '/', replace '.') */
	len = strlen(dirname);
	if ((len == 1 && dirname[0] == '.') ||
	    (len && is_dir_sep(dirname[len - 1])))
		len--;

	/* get directory listing from cache */
	fsentry_init(&key.u.ent, NULL, dirname, len);
	list = fscache_get(cache, &key.u.ent);
	if (!list)
		return NULL;

	return open_list(list);
}

struct fscache *fscache_getcache(void)
{
	return (struct fscache *)TlsGetValue(dwTlsIndex);
}

void fscache_merge(struct fscache *dest)
{
	struct hashmap_iter iter;
	struct hashmap_entry *e;
	struct fscache *cache = fscache_getcache();

	/*
	 * Only do the merge if fscache was enabled and we have a dest
	 * cache to merge into.
	 */
	if (!dest) {
		/* A preload worker has no parent cache to take ownership. */
		if (cache)
			fscache_disable();
		return;
	}
	if (!cache)
		BUG("fscache_merge() called on a thread where fscache has not been initialized");

#ifdef WITH_FASTGIT
	release_parent(cache);
#endif
	TlsSetValue(dwTlsIndex, NULL);
	trace_printf_key(&trace_fscache, "fscache_merge: lstat %u, opendir %u, "
		"total requests/misses %u/%u\n",
		cache->lstat_requests, cache->opendir_requests,
		cache->fscache_requests, cache->fscache_misses);

	/*
	 * This is only safe because the primary thread we're merging into
	 * isn't being used so the critical section only needs to prevent
	 * the the child threads from stomping on each other.
	 */
	EnterCriticalSection(&fscache_cs);

	hashmap_iter_init(&cache->map, &iter);
	while ((e = hashmap_iter_next(&iter)))
		hashmap_add(&dest->map, e);

	mem_pool_combine(&dest->mem_pool, &cache->mem_pool);
#ifdef WITH_FASTGIT
	if (cache->first_observed) {
		if (dest->last_observed)
			dest->last_observed->u.d.next_observed = cache->first_observed;
		else
			dest->first_observed = cache->first_observed;
		dest->last_observed = cache->last_observed;
	}
#endif

	dest->lstat_requests += cache->lstat_requests;
	dest->opendir_requests += cache->opendir_requests;
	dest->fscache_requests += cache->fscache_requests;
	dest->fscache_misses += cache->fscache_misses;
	initialized--;
	LeaveCriticalSection(&fscache_cs);

	/* The entries moved into dest, but the worker still owns its buckets. */
	hashmap_clear(&cache->map);
	free(cache);

}
