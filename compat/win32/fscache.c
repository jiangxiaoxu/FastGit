#include "../../git-compat-util.h"
#include "../../hashmap.h"
#include "../win32.h"
#include "fscache.h"
#include "../../dir.h"
#include "../../abspath.h"
#include "../../trace.h"
#ifdef WITH_FASTGIT
#include "../../environment.h"
#include "../../name-hash.h"
#include "../../read-cache-ll.h"
#include "../../strmap.h"
#include "../../trace2.h"
#include "../../utf8.h"
#include "fastgit.h"
#include "lazyload.h"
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
	size_t prefetch_remaining, scoped_used, missing_excludes;
	size_t prefetch_attempted, prefetch_done;
	size_t prefetch_covered, prefetch_skipped, prefetch_accepted, prefetch_expired;
	unsigned int prefetch_stage;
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
#ifdef WITH_FASTGIT
	/* These private lists serve readdir only, never stat. */
	if (cache->standalone)
		return fse;
#endif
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
		/* dir.c always discards . and .., and standalone lists cannot
		 * enter the stat cache. Avoid allocating both in every leaf. */
		if (cache->standalone &&
		    ((di->FileNameLength == sizeof(WCHAR) && name[0] == L'.') ||
		     (di->FileNameLength == 2 * sizeof(WCHAR) && name[0] == L'.' && name[1] == L'.')))
			goto next_entry;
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

#ifdef WITH_FASTGIT
next_entry:
#endif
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
	size_t first, count;
	unsigned int len, parent_len;
};

struct branch_plan {
	struct prefetch_branch *branches;
	size_t nr, alloc, minimum;
	struct fscache_roots *roots;
};

static int larger_branch_first(const void *a, const void *b)
{
	const struct prefetch_branch *x = a, *y = b;

	if (x->count != y->count)
		return x->count > y->count ? -1 : 1;
	if (x->first != y->first)
		return x->first < y->first ? -1 : 1;
	/* A single child can account for every sample in its parent. */
	return (x->len > y->len) - (x->len < y->len);
}

/*
 * The index orders directory prefixes including their slash. A parent
 * can be absent from the predictions (e.g. it has a .gitignore), or
 * sampled repeatedly between child groups. Count only the names below
 * each exact prefix. Split groups of at least 1024 predictions, bounding
 * both the passes over the index and the number of nested prefixes.
 */
static void plan_branches(struct branch_plan *plan, const struct fscache_path *paths,
			  size_t first, size_t end, unsigned int parent_len, int depth)
{
	unsigned int start = parent_len ? parent_len + 1 : 0;

	for (size_t i = first, next; i < end; i = next) {
		const char *name = paths[i].name, *slash;
		unsigned int len;
		size_t slot;

		next = i + 1;
		if (paths[i].len <= parent_len)
			continue;
		slash = memchr(name + start, '/', paths[i].len - start);
		len = slash ? (unsigned int)(slash - name) : paths[i].len;
		for (; next < end; next++)
			if (paths[next].len < len || memcmp(paths[next].name, name, len + 1))
				break;
		if (!parent_len && plan->roots) {
			struct fscache_roots *roots = plan->roots;

			if (roots->nr < ARRAY_SIZE(roots->paths))
				roots->paths[roots->nr] = (struct fscache_path){ name, len, 0 };
			roots->nr++;
		}
		if (!len || len >= MAX_LONG_PATH || next - i < plan->minimum)
			continue;
		ALLOC_GROW(plan->branches, plan->nr + 1, plan->alloc);
		slot = plan->nr++;
		plan->branches[slot] = (struct prefetch_branch){ i, next - i, len, parent_len };
		if (depth < 4 && next - i >= 16 * plan->minimum)
			plan_branches(plan, paths, i, next, len, depth + 1);
		/* A leaf identical to its parent adds no isolation. */
		if (parent_len && i == first && next == end && plan->nr == slot + 1)
			plan->nr--;
	}
}

/*
 * Watching a child directory by handle can prevent renaming its parent
 * on NTFS. Keep the handles at the original top level and subdivide a
 * large branch by its notifications instead. The operation and buffer
 * must stay put when the watch is transferred to the foreground cache.
 */
#define BRANCH_READ_LIMIT 16
struct branch_dirty {
	int len;
	wchar_t name[FLEX_ARRAY];
};

struct branch_changes {
	HANDLE directory;
	OVERLAPPED read;
	SRWLOCK lock;
	struct fscache_scope *children;
	int pending, seen, renames, refs;
	struct branch_dirty **dirty;
	size_t nr, alloc, bytes, moved;
	int coarse;
	DWORD error;
	DWORD buffer[512 * 1024 / sizeof(DWORD)];
};

static int arm_changes(struct branch_changes *changes)
{
	HANDLE event = changes->read.hEvent;

	if (!ResetEvent(event))
		return 0;
	memset(&changes->read, 0, sizeof(changes->read));
	changes->read.hEvent = event;
	changes->pending = ReadDirectoryChangesW(changes->directory, changes->buffer,
		sizeof(changes->buffer), TRUE, PREFETCH_FILTER, NULL, &changes->read, NULL);
	return changes->pending;
}

static void close_changes(struct branch_changes *changes)
{
	if (changes->pending) {
		DWORD bytes;

		CancelIoEx(changes->directory, &changes->read);
		GetOverlappedResult(changes->directory, &changes->read, &bytes, TRUE);
	}
	if (changes->read.hEvent)
		CloseHandle(changes->read.hEvent);
	if (changes->directory != INVALID_HANDLE_VALUE)
		CloseHandle(changes->directory);
	for (size_t i = 0; i < changes->nr; i++)
		free(changes->dirty[i]);
	free(changes->dirty);
	free(changes);
}

static int branch_path(wchar_t *path, const struct fscache_path *branch)
{
	if (xutftowcs_path_ex(path, branch->name, MAX_LONG_PATH,
			       branch->len, MAX_PATH - 2, are_long_paths_enabled()) <= 0) {
		SetLastError(ERROR_INVALID_NAME);
		return 0;
	}
	return 1;
}

static struct branch_changes *open_changes(const struct fscache_path *branch)
{
	wchar_t path[MAX_LONG_PATH], fs[32];
	struct branch_changes *changes;
	DWORD error;

	if (!branch_path(path, branch))
		return NULL;
	changes = calloc(1, sizeof(*changes));
	if (!changes) {
		SetLastError(ERROR_NOT_ENOUGH_MEMORY);
		return NULL;
	}
	InitializeSRWLock(&changes->lock);
	changes->directory = CreateFileW(path, FILE_LIST_DIRECTORY,
		FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
		OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED, NULL);
	if (changes->directory != INVALID_HANDLE_VALUE) {
		changes->refs = GetVolumeInformationByHandleW(changes->directory, NULL, 0,
			NULL, NULL, NULL, fs, ARRAY_SIZE(fs)) && !_wcsicmp(fs, L"ReFS");
		changes->read.hEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
		if (changes->read.hEvent && arm_changes(changes))
			return changes;
	}
	error = GetLastError();
	close_changes(changes);
	SetLastError(error);
	return NULL;
}

/* Compare normalized separators, but don't silently normalize a name
 * component. Apply the same restriction in both directions. */
static int relative_name(wchar_t *name, int len)
{
	for (int i = 0; i < len; i++) {
		if (name[i] == '\\')
			name[i] = '/';
		if (!name[i] || name[i] == ':' || name[i] == '*' || name[i] == '?' ||
		    (name[i] == '/' && (!i || name[i - 1] == '/' ||
				       name[i - 1] == '.' || name[i - 1] == ' ')))
			return 0;
	}
	return len && name[len - 1] != '.' && name[len - 1] != ' ' && name[len - 1] != '/';
}

/*
 * An NTFS notification may contain only the DOS alias, even for a
 * removed name. Check each selected component once, after its stream
 * is armed. A custom alias need not contain a tilde. Keep such names
 * and index entries that are themselves aliases under a coarser guard.
 * ReFS has no DOS alternate names.
 */
static int unambiguous_component(const struct fscache_scope *scope)
{
	wchar_t path[MAX_LONG_PATH];
	WIN32_FIND_DATAW data = { 0 };
	int start = scope->relative_len;
	HANDLE find;

	if (!branch_path(path, &scope->path))
		return 0;
	find = FindFirstFileW(path, &data);
	if (find == INVALID_HANDLE_VALUE)
		return 0;
	FindClose(find);
	while (start && scope->relative[start - 1] != '/')
		start--;
	return (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) &&
		CompareStringOrdinal(scope->relative + start, scope->relative_len - start,
				     data.cFileName, -1, TRUE) == CSTR_EQUAL &&
		(!data.cAlternateFileName[0] || wcschr(data.cAlternateFileName, '~') ||
		 CompareStringOrdinal(data.cFileName, -1, data.cAlternateFileName, -1, TRUE) == CSTR_EQUAL);
}

static int add_subscope(struct fscache_scope *root, struct fscache_scope *scope)
{
	unsigned int start = root->path.len + 1;
	int bytes = scope->path.len - start;
	const char *name = scope->path.name + start;

	if (bytes <= 0 || memchr(name, '\\', bytes)) {
		SetLastError(ERROR_INVALID_NAME);
		return 0;
	}
	ALLOC_ARRAY(scope->relative, bytes);
	scope->relative_len = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS,
						  name, bytes, scope->relative, bytes);
	if (!relative_name(scope->relative, scope->relative_len) ||
	    (!root->changes->refs && !unambiguous_component(scope))) {
		FREE_AND_NULL(scope->relative);
		SetLastError(ERROR_INVALID_NAME);
		return 0;
	}
	scope->next = root->changes->children;
	root->changes->children = scope;
	return 1;
}

/* A ticket may be absent, and the index can be on a different volume.
 * Check the directory Git is about to walk, including for small groups
 * without a branch monitor. An unknown volume needs the stricter rule. */
static void check_listing_volume(struct fscache_watch *watch, struct index_state *istate)
{
	wchar_t fs[32];
	HANDLE dir = CreateFileW(L".", FILE_READ_ATTRIBUTES,
		FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
		OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
	FILE_ID_INFO id;

	watch->listing_index = istate;
	if (dir == INVALID_HANDLE_VALUE)
		return;
	if (GetVolumeInformationByHandleW(dir, NULL, 0, NULL, NULL, NULL, fs, ARRAY_SIZE(fs))) {
		if (!_wcsicmp(fs, L"NTFS"))
			watch->listing_index = NULL;
		else if (!_wcsicmp(fs, L"ReFS") &&
			 GetFileInformationByHandleEx(dir, FileIdInfo, &id, sizeof(id)))
			watch->refs_volume = id.VolumeSerialNumber;
	}
	CloseHandle(dir);
}

/*
 * Arm the nonrecursive parent first to catch top-level replacement.
 * Every source, including the optional relative-name stream, is live
 * before the first speculative read or RAW1 Begin. Small, inaccessible
 * and over-budget groups retain their coarser guard.
 */
int fscache_watch_worktree(struct fscache_watch *watch, struct index_state *istate,
			   struct fscache_path *paths, size_t nr, int sampled,
			   struct fscache_roots *roots)
{
	struct branch_plan plan = { .minimum = sampled ? 2 : FSCACHE_SCOPE_MIN, .roots = roots };
	size_t failed = 0;
	wchar_t path[MAX_LONG_PATH];
	int streams = 0;
	DWORD error = 0;

	watch->tree.handle = FindFirstChangeNotificationW(L".", TRUE, PREFETCH_FILTER);
	if (watch->tree.handle == INVALID_HANDLE_VALUE) {
		watch->tree.handle = NULL;
		return 0;
	}
	check_listing_volume(watch, istate);
	if (roots)
		roots->nr = 0;
	for (size_t i = 0; i < nr; i++)
		paths[i].scope = 0;
	plan_branches(&plan, paths, 0, nr, 0, 1);
	/* A larger group always precedes its children, including when
	 * the byte-sized slot in fsentry forces us to drop the tail. */
	if (plan.nr) {
		HANDLE parent = FindFirstChangeNotificationW(L".", FALSE,
			FILE_NOTIFY_CHANGE_DIR_NAME | FILE_NOTIFY_CHANGE_FILE_NAME |
			FILE_NOTIFY_CHANGE_ATTRIBUTES | FILE_NOTIFY_CHANGE_SECURITY);

		if (parent == INVALID_HANDLE_VALUE) {
			error = GetLastError();
			failed++;
			goto out;
		}
		QSORT(plan.branches, plan.nr, larger_branch_first);
		plan.nr = min(plan.nr, UCHAR_MAX);
		CALLOC_ARRAY(watch->scopes, plan.nr + 1);
		watch->scopes[0].tree.handle = parent;
	}
	for (size_t i = 0; i < plan.nr; i++) {
		const struct prefetch_branch *b = plan.branches + i;
		const struct fscache_path *first = &paths[b->first];
		unsigned int parent = first->scope;
		struct fscache_scope *ancestor = &watch->scopes[parent];
		struct fscache_scope *scope = &watch->scopes[watch->scope_nr + 1];

		/* Never step across an unguarded component. A failed setup
		 * leaves every descendant at its previous, coarser scope. */
		if (ancestor->path.len != b->parent_len)
			continue;
		scope->path = (struct fscache_path){ first->name, b->len, watch->scope_nr + 1 };
		scope->root = parent ? ancestor->root : scope->path.scope;
		if (parent) {
			struct fscache_scope *root = &watch->scopes[scope->root];

			if (!root->changes) {
				if (root->detail_attempted || streams >= BRANCH_READ_LIMIT)
					continue;
				root->detail_attempted = 1;
				streams++;
				root->changes = open_changes(&root->path);
				if (!root->changes)
					goto failed_watch;
				root->changes->coarse = !root->changes->refs ||
					!watch->refs_volume || !watch->listing_index;
			}
			if (!add_subscope(root, scope))
				goto failed_watch;
			ancestor->has_children = 1;
			watch->subscopes++;
		} else {
			if (!branch_path(path, &scope->path))
				goto failed_watch;
			scope->tree.handle = FindFirstChangeNotificationW(path, TRUE, PREFETCH_FILTER);
			if (scope->tree.handle == INVALID_HANDLE_VALUE) {
				scope->tree.handle = NULL;
				goto failed_watch;
			}
		}
		scope->parent = parent;
		watch->scope_nr++;
		for (size_t j = 0; j < b->count; j++)
			paths[b->first + j].scope = watch->scope_nr;
		continue;
failed_watch:
		if (!failed)
			error = GetLastError();
		failed++;
	}
out:
	free(plan.branches);
	if (failed) {
		trace2_data_intmax("fastgit", NULL, sampled ? "directory/listings_scope_failures" :
				   "directory/prefetch_scope_failures", failed);
		trace2_data_intmax("fastgit", NULL, sampled ? "directory/listings_scope_error" :
				   "directory/prefetch_scope_error", error);
	}
	return 1;
}

struct fscache *fscache_begin_prefetch(struct index_state *istate, int standalone,
				       struct fscache_path *paths, size_t nr,
				       struct fscache_roots *roots)
{
	struct fscache *cache;
	struct fscache_watch watch = { 0 };

	if (!fscache_watch_worktree(&watch, istate, paths, nr, 0, roots))
		return NULL;
	/* A tracked list is safe only for dir.c's own enumeration. Never
	 * lend its metadata to stat or put it in the ordinary FSCache. */
	if (standalone || watch.listing_index) {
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

int fscache_listing_only(const struct fscache *cache)
{
	return cache && cache->standalone;
}

int fscache_can_overlap(const struct fscache *cache)
{
	/* The worktree watch checked the actual volume even without a ticket.
	 * Limit overlap to the measured ReFS tracked-name verification path. */
	return fscache_listing_only(cache) && cache->watch.refs_volume;
}

struct fscache_batch {
	struct fscache local;
	struct fsentry **lists;
	size_t count, attempted, skipped;
	/* Only the foreground thread updates these two cursors. */
	size_t processed, accepted;
};

enum prefetch_stage {
	PREFETCH_READ = 1,
	PREFETCH_ACCEPT,
	PREFETCH_BORROW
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

/* Both names have a trailing slash. Disjoint prefixes stay sorted, so
 * all ancestors or descendants of a new name form a single interval. */
static int dirty_position(const struct branch_changes *changes, const wchar_t *path,
			  int len, size_t *position)
{
	size_t lo = 0, hi = changes->nr;
	int matched = 0;

	while (lo < hi) {
		size_t mid = lo + (hi - lo) / 2;
		const struct branch_dirty *key = changes->dirty[mid];
		int n = min(len, key->len);
		int cmp = CompareStringOrdinal(path, n, key->name, n, TRUE);

		if (!cmp)
			return -1;
		if (cmp == CSTR_GREATER_THAN)
			lo = mid + 1;
		else {
			matched = cmp == CSTR_EQUAL;
			hi = mid;
		}
	}
	*position = lo;
	return matched;
}

/* A per-stream budget, independent of the notification buffer. If the
 * detail is too expensive to retain, keep the original group decision. */
static int remember_change(struct branch_changes *changes, const wchar_t *name, int len)
{
	struct branch_dirty *key;
	size_t pos, end, move, bytes = sizeof(*key) + (len + 1) * sizeof(*name);
	int overlap;

	if (len >= MAX_LONG_PATH ||
	    !WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, name, len, NULL, 0, NULL, NULL))
		return 0;
	for (int i = 0, start = 0; i <= len; i++) {
		if (i != len && name[i] != '/')
			continue;
		if (name[start] == '.') {
			int n = i - start;
			const wchar_t *rule = n == 4 ? L".git" : n == 10 ? L".gitignore" : NULL;

			if (rule) {
				int cmp = CompareStringOrdinal(name + start, n, rule, n, TRUE);

				if (!cmp || cmp == CSTR_EQUAL)
					return 0;
			}
		}
		start = i + 1;
	}
	key = malloc(bytes);
	if (!key)
		return 0;
	key->len = len + 1;
	memcpy(key->name, name, len * sizeof(*name));
	key->name[len] = '/';
	overlap = dirty_position(changes, key->name, key->len, &pos);
	if (overlap < 0)
		goto fail;
	if (overlap && changes->dirty[pos]->len <= key->len) {
		free(key);
		return 1;
	}
	end = pos;
	if (overlap) {
		while (end < changes->nr) {
			const struct branch_dirty *other = changes->dirty[end];
			int cmp;

			if (other->len < key->len)
				break;
			cmp = CompareStringOrdinal(other->name, key->len, key->name, key->len, TRUE);
			if (!cmp)
				goto fail;
			if (cmp != CSTR_EQUAL)
				break;
			end++;
		}
	}
	move = end == pos + 1 ? 0 : (changes->nr - end) * sizeof(*changes->dirty);
	if (changes->bytes + bytes > sizeof(changes->buffer) ||
	    changes->moved + move > 16 * sizeof(changes->buffer))
		goto fail;
	if (changes->nr == changes->alloc && end == pos) {
		size_t alloc = changes->alloc ? changes->alloc * 2 : 8;
		void *next = realloc(changes->dirty, alloc * sizeof(*changes->dirty));

		if (!next)
			goto fail;
		changes->dirty = next;
		changes->alloc = alloc;
	}
	for (size_t i = pos; i < end; i++)
		free(changes->dirty[i]);
	if (move)
		memmove(changes->dirty + pos + 1, changes->dirty + end, move);
	changes->dirty[pos] = key;
	changes->nr = changes->nr - (end - pos) + 1;
	changes->bytes += bytes;
	changes->moved += move;
	return 1;
fail:
	free(key);
	return 0;
}

/* Invalidate the affected listing's branch and every branch whose
 * ancestor may have been replaced. Match all case variants, even in
 * a case-sensitive directory. Actual loans always use exact bytes. */
static int mark_changes(struct branch_changes *changes, DWORD bytes)
{
	DWORD header = offsetof(FILE_NOTIFY_INFORMATION, FileName);
	unsigned char *cursor = (unsigned char *)changes->buffer;

	while (bytes >= header) {
		FILE_NOTIFY_INFORMATION *info = (void *)cursor;
		DWORD next = info->NextEntryOffset, size = info->FileNameLength;
		wchar_t *name = info->FileName;
		int len = size / sizeof(*name);

		if (info->Action < FILE_ACTION_ADDED || info->Action > FILE_ACTION_RENAMED_NEW_NAME ||
		    size > bytes - header || size % sizeof(*name) || !relative_name(name, len))
			return 0;
		if (!changes->coarse &&
		    ((changes->renames && info->Action != FILE_ACTION_RENAMED_NEW_NAME) ||
		     !remember_change(changes, name, len)))
			changes->coarse = 1;
		if (info->Action == FILE_ACTION_RENAMED_OLD_NAME)
			changes->renames++;
		if (info->Action == FILE_ACTION_RENAMED_NEW_NAME && --changes->renames < 0)
			return 0;
		/* An old short name need not be resolvable anymore. Only
		 * trust the parent preceding the first ambiguous component.
		 * For a temporary file below a leaf this is still specific. */
		if (!changes->refs) {
			for (int i = 0, parent = 0; i < len; i++) {
				if (name[i] == '~') {
					len = parent;
					break;
				}
				if (name[i] == '/')
					parent = i;
			}
		}
		for (struct fscache_scope *s = changes->children; s; s = s->next) {
			int n = min(s->relative_len, len), cmp;

			if (!len) {
				s->tree.stopped = -1;
				continue;
			}
			if (s->tree.stopped || (len > n && name[n] != '/') ||
			    (s->relative_len > n && s->relative[n] != '/'))
				continue;
			cmp = CompareStringOrdinal(name, n, s->relative, n, TRUE);
			if (!cmp)
				return 0;
			if (cmp == CSTR_EQUAL)
				s->tree.stopped = -1;
		}
		if (!next)
			return bytes - header - size < 8;
		if (next % sizeof(DWORD) || next < header + size || next > bytes)
			return 0;
		cursor += next;
		bytes -= next;
	}
	return 0;
}

/* Both the local list and the RAW1 lookup have already matched the
 * exact branch prefix. The stream carries names relative to its root. */
static int page_disjoint(struct branch_changes *changes, size_t start,
			 const char *path, size_t len)
{
	wchar_t local[MAX_PATH + 1], *wide = local;
	size_t pos;
	int n, clear = 0;

	if (len <= start || len >= MAX_LONG_PATH || memchr(path + start, '\\', len - start))
		return 0;
	if (len - start > MAX_PATH && !(wide = malloc((len - start + 1) * sizeof(*wide))))
		return 0;
	n = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path + start, len - start,
				wide, len - start);
	if (relative_name(wide, n)) {
		int overlap;

		wide[n++] = '/';
		overlap = dirty_position(changes, wide, n, &pos);
		if (overlap < 0)
			changes->coarse = 1;
		clear = !overlap;
	}
	if (wide != local)
		free(wide);
	return clear;
}

/* For a BY_PATH range, use its existing snapshot without polling per
 * prediction. Loans always drain again, including the ignore check. */
int fscache_page_disjoint(struct fscache_watch *watch, unsigned int scope,
			  const char *path, size_t len)
{
	struct fscache_scope *root = &watch->scopes[watch->scopes[scope].root];
	struct branch_changes *changes = root->changes;
	int clear;

	AcquireSRWLockExclusive(&changes->lock);
	clear = !changes->coarse && !changes->error && !changes->renames &&
		page_disjoint(changes, root->path.len + 1, path, len);
	ReleaseSRWLockExclusive(&changes->lock);
	return clear;
}

/*
 * Keep a single owner of each completion. Workers may use the first
 * batch to avoid wasted reads. Only the joining thread reissues I/O so
 * a worker's exit cannot cancel a pending request. The same handle
 * buffers intervening changes. Drain it before accepting or lending.
 */
static enum fscache_validity subscope_current(struct fscache_scope *root,
					      struct fscache_scope *scope, int speculative,
					      const char *path, size_t len)
{
	struct branch_changes *changes = root->changes;
	DWORD remaining = 2 * sizeof(changes->buffer);
	enum fscache_validity state = FSCACHE_STALE;

	AcquireSRWLockExclusive(&changes->lock);
	/* A touched ReFS group can still lend disjoint pages. Keep draining
	 * all later batches, even for a group marked by the first record. */
	for (int batch = 0; !changes->error && (!scope->tree.stopped || !changes->coarse); batch++) {
		DWORD bytes, wait;

		if (!changes->pending) {
			if (speculative)
				break;
			if (!arm_changes(changes))
				goto failed;
		}
		wait = WaitForSingleObject(changes->read.hEvent, 0);
		if (wait == WAIT_TIMEOUT) {
			/* The recursive guard fired. Missing detail or half a
			 * rename is insufficient evidence of disjoint changes. */
			if (!speculative && (!changes->seen || changes->renames))
				changes->error = ERROR_NOTIFY_ENUM_DIR;
			break;
		}
		if (wait != WAIT_OBJECT_0 ||
		    !GetOverlappedResult(changes->directory, &changes->read, &bytes, FALSE))
			goto failed;
		changes->pending = 0;
		if (!bytes || batch >= 32 || bytes > remaining || bytes > sizeof(changes->buffer)) {
			changes->error = ERROR_NOTIFY_ENUM_DIR;
			break;
		}
		if (!mark_changes(changes, bytes)) {
			changes->error = ERROR_INVALID_DATA;
			break;
		}
		changes->seen = 1;
		remaining -= bytes;
	}
	if (!changes->error) {
		if (!scope->tree.stopped)
			state = FSCACHE_CURRENT;
		else if (!changes->coarse && changes->nr && !changes->renames) {
			if (!path)
				state = FSCACHE_BY_PATH;
			else if (page_disjoint(changes, root->path.len + 1, path, len))
				state = FSCACHE_CURRENT;
		}
	}
	ReleaseSRWLockExclusive(&changes->lock);
	return state;
failed:
	changes->error = GetLastError();
	if (!changes->error)
		changes->error = ERROR_GEN_FAILURE;
	ReleaseSRWLockExclusive(&changes->lock);
	return FSCACHE_STALE;
}

static enum fscache_validity check_scope(struct fscache_watch *watch, unsigned int scope,
					 int speculative, const char *path, size_t len)
{
	struct fscache_scope *slot, *root;
	enum fscache_validity state;
	LONG stopped;

	if (!scope || scope > watch->scope_nr || watch->tree.stopped != -1 ||
	    watch_stopped(&watch->scopes[0].tree))
		return FSCACHE_STALE;
	slot = &watch->scopes[scope];
	root = &watch->scopes[slot->root];
	stopped = watch_stopped(&root->tree);
	if (!stopped)
		return FSCACHE_CURRENT;
	if (stopped != -1 || !slot->parent)
		return FSCACHE_STALE;
	state = subscope_current(root, slot, speculative, path, len);
	if (state != FSCACHE_STALE && watch_stopped(&watch->scopes[0].tree))
		return FSCACHE_STALE;
	return state;
}

enum fscache_validity fscache_watch_current(struct fscache_watch *watch, unsigned int scope,
					    const char *path, size_t len)
{
	return !watch_stopped(&watch->tree) ? FSCACHE_CURRENT :
		check_scope(watch, scope, 0, path, len);
}

/* Count touched groups, including those with disjoint pages. Do not
 * poll at teardown: writes after the last loan do not explain misses. */
unsigned int fscache_invalidated_scopes(const struct fscache_watch *watch)
{
	unsigned int invalidated = 0;

	for (unsigned int i = 1; i <= watch->scope_nr; i++) {
		const struct fscache_scope *slot = &watch->scopes[i];
		const struct fscache_scope *root = &watch->scopes[slot->root];

		if (watch->tree.stopped > 0 || watch->scopes[0].tree.stopped ||
		    slot->tree.stopped || root->tree.stopped > 0 ||
		    (root->changes && root->changes->error))
			invalidated++;
	}
	return invalidated;
}

static void publish_prefetch(struct fscache_progress *progress, size_t count)
{
	/* The batch pointer, list array and completed entries are immutable
	 * below this watermark until the joining thread accepts the batch. */
	__atomic_store_n(&progress->ready, count, __ATOMIC_RELEASE);
	if (progress->event)
		SetEvent(progress->event);
}

static void prefetch_run(struct fscache *cache, struct fscache_batch *batch,
			 const struct fscache_path *paths, size_t nr, size_t budget,
			 struct fscache_progress *progress)
{
	struct heap_fsentry key;
	enum fscache_validity state = FSCACHE_CURRENT;

	for (size_t i = 0; i < nr; i++) {
		struct fsentry *list;
		int missing;

		/* Bound speculative storage, including directories Git may ignore. */
		if (batch->local.mem_pool.pool_alloc >= budget)
			break;
		if ((!(i % 64) || paths[i].scope != paths[i - 1].scope) &&
		    watch_stopped(&cache->watch.tree))
			state = check_scope(&cache->watch, paths[i].scope, 1, NULL, 0);
		if (state == FSCACHE_STALE) {
			size_t first = i;

			while (i + 1 < nr && paths[i + 1].scope == paths[i].scope)
				i++;
			batch->skipped += i - first + 1;
			continue;
		}
		if (state == FSCACHE_BY_PATH &&
		    !fscache_page_disjoint(&cache->watch, paths[i].scope, paths[i].name, paths[i].len)) {
			batch->skipped++;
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
			if (progress && !(batch->count % FSCACHE_PREFETCH_BLOCK))
				publish_prefetch(progress, batch->count);
		}
	}
}

struct fscache_batch *fscache_prefetch(struct fscache *cache,
				      const struct fscache_path *paths, size_t nr,
				      struct fscache_progress *progress)
{
	struct fscache_batch *batch;
	size_t budget = max(8 * 1024 * 1024, st_mult(nr, 2048));

	CALLOC_ARRAY(batch, 1);
	batch->local.standalone = cache->standalone;
	mem_pool_init(&batch->local.mem_pool, 0);
	ALLOC_ARRAY(batch->lists, nr);
	if (!cache->standalone)
		progress = NULL;
	if (progress)
		progress->batch = batch;
	/* A striped pass still has one fixed list array and one pool per
	 * worker. Never move either while the walk can see a prefix. */
	while (nr) {
		size_t run = progress && progress->stride ? min(nr, FSCACHE_PREFETCH_BLOCK) : nr;

		prefetch_run(cache, batch, paths, run, budget, progress);
		nr -= run;
		if (!nr || batch->local.mem_pool.pool_alloc >= budget)
			break;
		paths += progress->stride;
	}
	if (progress && batch->count % FSCACHE_PREFETCH_BLOCK)
		publish_prefetch(progress, batch->count);
	return batch;
}

/* Check a run of completed directories against the same watch snapshot.
 * The foreground walk still rechecks its watch before borrowing a list. */
struct prefetch_filter {
	LONG stopped;
	unsigned int scope;
	enum fscache_validity state;
};

static int prefetch_current(struct fscache_watch *watch, struct prefetch_filter *filter,
			    const struct fsentry *list)
{
	if (!filter->stopped)
		return 1;
	if (filter->scope != list->prefetch_scope) {
		filter->scope = list->prefetch_scope;
		filter->state = check_scope(watch, filter->scope, 0, NULL, 0);
	}
	return filter->state == FSCACHE_CURRENT ||
		(filter->state == FSCACHE_BY_PATH &&
		 fscache_page_disjoint(watch, filter->scope, list->dirent.d_name, list->len));
}

/* Accept exactly the immutable prefix visited for the checkpoint. More
 * lists may already be ready, but those belong to the next handoff. */
static size_t accept_prefix(struct fscache *cache, struct fscache_batch *batch, size_t end)
{
	size_t count = end - batch->processed, accepted = 0, populated = 0;
	struct prefetch_filter filter = { .stopped = watch_stopped(&cache->watch.tree) };

	cache->prefetch_done += count;
	cache->prefetch_remaining += count;
	while (batch->processed < end) {
		struct fsentry *list = batch->lists[batch->processed++];

		if (!prefetch_current(&cache->watch, &filter, list))
			continue;
		hashmap_add(&cache->prefetched, &list->ent);
		accepted++;
		populated += !!list->next;
	}
	batch->accepted += accepted;
	cache->prefetch_accepted += accepted;
	/* With overlapping phases, report the earliest rejection stage in
	 * the pipeline even when a later borrow failed first in wall time. */
	if (count > accepted && cache->prefetch_stage != PREFETCH_READ)
		cache->prefetch_stage = PREFETCH_ACCEPT;
	return populated;
}

/* Private lists omit dot and dot-dot. Count only newly accepted pages
 * containing children, without inspecting the filesystem a second time. */
size_t fscache_accept_ready(struct fscache *cache, struct fscache_progress *progress)
{
	if (progress->consumed && progress->batch->processed < progress->consumed)
		return accept_prefix(cache, progress->batch, progress->consumed);
	return 0;
}

/* Join before reading any worker counters or taking ownership of its pool.
 * An invalid tail cannot discard storage loaned by an earlier prefix. */
size_t fscache_accept_prefetch(struct fscache *cache, struct fscache_batch *batch,
			      size_t *attempted)
{
	size_t count = batch->count;

	*attempted += batch->attempted;
	if (batch->processed < count)
		accept_prefix(cache, batch, count);
	cache->prefetch_skipped += batch->skipped;
	if (batch->skipped)
		cache->prefetch_stage = PREFETCH_READ;
	if (batch->accepted)
		mem_pool_combine(&cache->mem_pool, &batch->local.mem_pool);
	else if (batch->local.mem_pool.mp_block)
		mem_pool_discard(&batch->local.mem_pool, 0);
	free(batch->lists);
	free(batch);
	return count;
}

/* The last worker has joined. Some pages may already have been used.
 * Ignore incomplete samples and sub-ms batches. */
void fscache_measure_prefetch(struct fscache *cache, uint64_t volume, uint32_t bucket,
			      const struct fscache_path *paths, size_t nr,
			      size_t attempted, uint64_t elapsed_ns)
{
	if (cache->watch.subscopes)
		for (size_t i = 0; i < nr; i++)
			if (cache->watch.scopes[paths[i].scope].parent)
				cache->prefetch_covered++;
	if (!volume || attempted < FSCACHE_PREFETCH_MIN || elapsed_ns < 1000000)
		return;
	cache->prefetch_volume = volume;
	cache->prefetch_bucket = bucket;
	cache->prefetch_attempted = attempted;
}

LONG fscache_close_watch(struct fscache_watch *watch)
{
	LONG error = watch->tree.stopped;

	if (watch->scopes) {
		for (unsigned int i = 0; i <= watch->scope_nr; i++) {
			struct fscache_scope *scope = &watch->scopes[i];

			if (scope->tree.stopped > 0)
				error = scope->tree.stopped;
			if (scope->tree.handle)
				FindCloseChangeNotification(scope->tree.handle);
			if (scope->changes) {
				if (scope->changes->error)
					error = scope->changes->error;
				close_changes(scope->changes);
			}
			free(scope->relative);
		}
		free(watch->scopes);
	}
	if (watch->tree.handle)
		FindCloseChangeNotification(watch->tree.handle);
	free(watch->entry_path);
	memset(watch, 0, sizeof(*watch));
	return error;
}

size_t fscache_end_prefetch(struct fscache *cache, struct fscache *retry,
			    struct fastgit_fill *fill)
{
	struct fscache *sources[] = { cache, retry };
	size_t unused = 0, scoped_used = 0, probes = 0, missing_excludes = 0;
	size_t covered = 0, skipped = 0, accepted = 0, expired = 0, rechecked = 0;
	unsigned int scopes = 0, subscopes = 0, invalidated = 0, stage = 0;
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
		if (fill && source->prefetch_attempted) {
			size_t used = source->prefetch_done - source->prefetch_remaining;

			fastgit_note_scan_cost(source->prefetch_volume, FASTGIT_COST_PREFETCH_USED,
					       source->prefetch_bucket,
					       1 + 1000ULL * used / source->prefetch_attempted);
		}
		source->prefetch_attempted = 0;
		unused += source->prefetch_remaining;
		scopes += source->watch.scope_nr;
		subscopes += source->watch.subscopes;
		invalidated += fscache_invalidated_scopes(&source->watch);
		covered += source->prefetch_covered;
		skipped += source->prefetch_skipped;
		accepted += source->prefetch_accepted;
		expired += source->prefetch_expired;
		rechecked += source->watch.rechecked;
		probes += source->watch.child_probes;
		if (source->prefetch_stage && (!stage || source->prefetch_stage < stage))
			stage = source->prefetch_stage;
		scoped_used += source->scoped_used;
		missing_excludes += source->missing_excludes;
		changed |= source->watch.tree.stopped == -1;
		if (source->watch.scope_nr && !source->watch.scopes[0].tree.stopped &&
		    (!retry || source->watch.tree.stopped == -1))
			scoped = 1;
		reason = fscache_close_watch(&source->watch);
		if (reason > 0)
			error = reason;
		source->scoped_used = source->missing_excludes = 0;
		source->prefetch_remaining = source->prefetch_done = 0;
		source->prefetch_covered = source->prefetch_skipped = 0;
		source->prefetch_accepted = source->prefetch_expired = 0;
		source->prefetch_stage = 0;
		hashmap_clear(&source->prefetched);
		if (source->standalone) {
			if (source->mem_pool.mp_block)
				mem_pool_discard(&source->mem_pool, 0);
			free(source);
		}
	}
	if (fill) {
		if ((fill->flags & FASTGIT_FILL_PREFETCH) && expired <= INT_MAX) {
			fill->prefetch_covered = covered;
			fill->prefetch_skipped = skipped;
			fill->prefetch_accepted = accepted;
			fill->prefetch_expired = expired;
			fill->prefetch_rechecked = rechecked <= INT_MAX ? (uint32_t)rechecked : UINT32_MAX;
			fill->prefetch_scopes = scopes;
			fill->prefetch_invalidated = invalidated;
			fill->prefetch_stage = stage;
		} else {
			fill->flags &= ~FASTGIT_FILL_PREFETCH;
		}
		if (scoped)
			fill->flags |= FASTGIT_FILL_PREFETCH_SCOPED;
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_scopes", scopes);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_scoped_used", scoped_used);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_covered", covered);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_skipped", skipped);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_accepted", accepted);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_expired", expired);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_invalidated", invalidated);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_stage", stage);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_subscopes", subscopes);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_rechecked", rechecked);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_child_probes", probes);
		trace2_data_intmax("fastgit", NULL, "directory/prefetch_missing_exclude", missing_excludes);
		if (changed) {
			fill->flags |= FASTGIT_FILL_PREFETCH_CHANGED;
			trace2_data_intmax("fastgit", NULL, "directory/prefetch_changed", unused);
		}
		if (error > 0) {
			fill->flags |= FASTGIT_FILL_PREFETCH_ERROR;
			trace2_data_intmax("fastgit", NULL, "directory/prefetch_watch_error", error);
		}
	}
	return unused;
}

/* The directory prefix has no trailing slash. Reserve an extra byte
 * for the slash when looking up an implicit directory in the index. */
static int listing_path(struct fscache_watch *watch, const char *directory,
			size_t len, const char *name)
{
	size_t bytes = strlen(name);

	if (len + 1 + bytes >= MAX_LONG_PATH)
		return 0;
	ALLOC_GROW(watch->entry_path, len + 3 + bytes, watch->path_alloc);
	memcpy(watch->entry_path, directory, len);
	watch->entry_path[len] = '/';
	memcpy(watch->entry_path + len + 1, name, bytes + 1);
	return len + 1 + bytes;
}

/*
 * ReFS can remove the name of an open file or directory without
 * notifying either watch. An exact tracked regular file is immaterial
 * to treat_path() in dir.c whether present or absent. Check the
 * borrower's index on the foreground thread. Defer the physical probe
 * until we know the whole page needs at most one named lookup.
 */
int fscache_tracked_entry(struct fscache_watch *watch, const char *directory,
			  size_t len, const struct dirent *entry, const char **child)
{
	struct cache_entry *ce;
	int bytes;

	if (is_dot_or_dotdot(entry->d_name))
		return 1;
	if (watch->listing_index->sparse_index != INDEX_EXPANDED)
		return 0;
	if (entry->d_type == DT_DIR && watch->refs_volume && !*child) {
		*child = entry->d_name;
		return 1;
	}
	if (entry->d_type != DT_REG ||
	    !(bytes = listing_path(watch, directory, len, entry->d_name)))
		return 0;
	ce = index_file_exists(watch->listing_index, watch->entry_path, bytes, 0);
	return ce && !ce_stage(ce) && S_ISREG(ce->ce_mode);
}

static int current_child(struct fscache_watch *watch)
{
	DECLARE_PROC_ADDR(kernel32.dll, BOOL, WINAPI, GetFileInformationByName,
			  LPCWSTR, int, void *, ULONG);
	struct file_stat_by_name info;
	wchar_t path[MAX_LONG_PATH];

	if (!INIT_PROC_ADDR(GetFileInformationByName) ||
	    xutftowcs_long_path(path, watch->entry_path) <= 0)
		return 0;
	watch->child_probes++;
	return GetFileInformationByName(path, 3, &info, sizeof(info)) &&
		info.volume == watch->refs_volume &&
		(info.attributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) ==
			FILE_ATTRIBUTE_DIRECTORY;
}

/* An indexed directory still triggers recursion. Prove its exact
 * slash-delimited prefix and its current presence before readdir, then
 * let the caller recheck the watches for replacement and ACL changes.
 * A negative .gitignore check does not expose its sibling's name. */
int fscache_tracked_child(struct fscache_watch *watch, const char *directory,
			  size_t len, const char *child, int opening)
{
	struct index_state *istate = watch->listing_index;
	const struct cache_entry *ce;
	int bytes = listing_path(watch, directory, len, child), pos;
	char *path = watch->entry_path;

	if (!bytes || !repo_protect_ntfs(istate->repo) || strchr(path, '\\') ||
	    !verify_path(path, S_IFDIR) || !is_utf8(path) ||
	    index_file_exists(istate, path, bytes, 1))
		return 0;
	path[bytes] = '/';
	path[bytes + 1] = 0;
	pos = index_name_pos_sparse(istate, path, bytes + 1);
	if (pos >= 0 || (unsigned int)(-1 - pos) >= istate->cache_nr)
		return 0;
	ce = istate->cache[-1 - pos];
	if (ce_stage(ce) || !S_ISREG(ce->ce_mode) || ce_namelen(ce) <= (unsigned int)bytes + 1 ||
	    memcmp(ce->name, path, bytes + 1))
		return 0;
	path[bytes] = 0;
	return !opening || current_child(watch);
}

static int can_lend_list(struct fscache_watch *watch, const struct fsentry *list, int opening)
{
	const char *child = NULL;

	if (!watch->listing_index)
		return 1;
	for (const struct fsentry *entry = list->next; entry; entry = entry->next)
		if (!fscache_tracked_entry(watch, list->dirent.d_name, list->len,
					    &entry->dirent, &child))
			return 0;
	return !child || fscache_tracked_child(watch, list->dirent.d_name, list->len,
					      child, opening);
}

static struct fsentry *take_prefetched(struct fscache *cache, struct fsentry *directory,
				      int listing, int *reread)
{
	struct fsentry *list;

	if (!cache->watch.tree.handle)
		return NULL;
	/* An outside name may alias a tracked file. Never serve stat data
	 * on the strength of a branch-local watch. */
	if (!listing && (cache->watch.listing_index || watch_stopped(&cache->watch.tree)))
		return NULL;
	/* A standalone listing is never inserted into the normal stat map.
	 * Keep its name available for a later .gitignore check, but lend
	 * the directory cursor only once. */
	list = cache->standalone ?
		hashmap_get_entry(&cache->prefetched, directory, ent, NULL) :
		hashmap_remove_entry(&cache->prefetched, directory, ent, NULL);
	if (!list || list->prefetch_used)
		return NULL;
	if (cache->watch.listing_index) {
		if (!reread)
			return NULL;
		if (!can_lend_list(&cache->watch, list, 1)) {
			cache->watch.rechecked++;
			*reread = 1;
			return NULL;
		}
	}
	if (listing && watch_stopped(&cache->watch.tree)) {
		if (check_scope(&cache->watch, list->prefetch_scope, 0,
				list->dirent.d_name, list->len) != FSCACHE_CURRENT) {
			cache->prefetch_expired++;
			if (!cache->prefetch_stage)
				cache->prefetch_stage = PREFETCH_BORROW;
			return NULL;
		}
		cache->scoped_used++;
	}
	list->prefetch_used = 1;
	cache->prefetch_remaining--;
	return list;
}

/* Speculative enumeration rejects every directory containing an ignore
 * file. Recheck this independent watch even if opendir already ran. */
int fscache_prefetched_missing_exclude(struct fscache *cache, const char *path,
				       size_t baselen, int borrowed_only)
{
	struct heap_fsentry key;
	struct fsentry *list;

	if ((borrowed_only && (!cache->standalone ||
			       (cache->watch.listing_index && !cache->watch.refs_volume))) ||
	    baselen < 2 || baselen >= MAX_LONG_PATH || path[baselen - 1] != '/')
		return 0;
	fsentry_init(&key.u.ent, NULL, path, baselen - 1);
	list = hashmap_get_entry(&cache->prefetched, &key.u.ent, ent, NULL);
	if (!list || (borrowed_only ? !list->prefetch_used : !can_lend_list(&cache->watch, list, 0)))
		return 0;
	if (fscache_watch_current(&cache->watch, list->prefetch_scope,
				  list->dirent.d_name, list->len) == FSCACHE_CURRENT) {
		cache->missing_excludes++;
		return 1;
	}
	if (!cache->prefetch_stage)
		cache->prefetch_stage = PREFETCH_BORROW;
	return 0;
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
static struct fsentry *fscache_get(struct fscache *cache, struct fsentry *key,
				   struct fsentry **fresh)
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
	fse = take_prefetched(cache, directory, !key->list, NULL);
	/* After an unrelated change the page is usable by readdir only.
	 * Keep its file metadata out of the general-purpose stat cache. */
	if (fse && cache->watch.tree.stopped) {
		fsentry_addref(fse);
		return fse;
	}
#endif
	if (!fse) {
		fse = fsentry_create_list(cache, directory, &dir_not_found, 0);
		if (fresh)
			*fresh = fse;
	}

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

#ifdef WITH_FASTGIT
/* Only the coordinating thread builds or clears the set. Copy the exact
 * names before Git starts its workers. Refresh and diff can ask again
 * after their thread-local listings have been merged. */
static struct strset recheck_paths = STRSET_INIT;
static unsigned int recheck_lstat;

void fastgit_prepare_rechecks(struct index_state *istate, const unsigned char *bits)
{
	for (unsigned int i = 0; i < istate->cache_nr; i += 8) {
		unsigned int mask = bits[i / 8];

		while (mask) {
			unsigned int pos = i + __builtin_ctz(mask);

			if (pos < istate->cache_nr)
				strset_add(&recheck_paths, istate->cache[pos]->name);
			mask &= mask - 1;
		}
	}
	trace2_data_intmax("fastgit", istate->repo, "tracked/recheck_paths",
			   strset_get_size(&recheck_paths));
}

void fastgit_end_rechecks(int exiting)
{
	if (strset_empty(&recheck_paths))
		return;
	trace2_data_intmax("fastgit", NULL, "tracked/recheck_lstat",
			   __atomic_load_n(&recheck_lstat, __ATOMIC_RELAXED));
	/* A fatal thread-creation error can exit with other workers still
	 * reading the set. Only an index rebind needs to reclaim it. */
	if (exiting)
		return;
	recheck_lstat = 0;
	strset_clear(&recheck_paths);
	strset_init(&recheck_paths);
}
#endif

/*
 * Lstat replacement, uses the cache if enabled, otherwise redirects to
 * mingw_lstat.
 */
static int do_fscache_lstat(const char *filename, struct stat *st,
			    int *coherent MAYBE_UNUSED, unsigned char *id MAYBE_UNUSED,
			    HANDLE *parent MAYBE_UNUSED, struct fsentry **fresh)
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
	fse = fscache_get(cache, &key[1].u.ent, fresh);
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
	if ((coherent || id || !strset_empty(&recheck_paths)) && fse->list &&
	    !strcmp(fse->list->dirent.d_name, key[0].u.ent.dirent.d_name) &&
	    !strcmp(fse->dirent.d_name, key[1].u.ent.dirent.d_name)) {
		/* A write through an alias can leave directory metadata stale
		 * even after close. Preserve Git's spelling and missing-path
		 * decisions, including names too long for a direct lookup. */
		if (!strset_empty(&recheck_paths) && S_ISREG(st->st_mode) &&
		    strset_contains(&recheck_paths, filename)) {
			int saved_errno = errno;
			struct stat current;

			if (!mingw_lstat(filename, &current) && S_ISREG(current.st_mode)) {
				*st = current;
				__atomic_add_fetch(&recheck_lstat, 1, __ATOMIC_RELAXED);
			}
			errno = saved_errno;
		}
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
	return do_fscache_lstat(filename, st, NULL, NULL, NULL, NULL);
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
	return do_fscache_lstat(filename, st, NULL, id, parent, NULL);
}

int fscache_lstat_directory(const char *filename, struct stat *st, int *coherent)
{
	*coherent = 0;
	if (lstat != fscache_lstat)
		return lstat(filename, st);
	return do_fscache_lstat(filename, st, coherent, NULL, NULL, NULL);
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
	fse = fscache_get(cache, &key[1].u.ent, NULL);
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
/* Only the directory read by this very lookup can also serve as the
 * foreground walk's new cursor. Never reopen an older case-folded entry,
 * a speculative list or a negative cache record. */
int fscache_lstat_exclude(const char *filename, size_t baselen, struct stat *st, DIR **stream)
{
	struct fsentry *fresh = NULL;
	int ret;

	if (lstat != fscache_lstat)
		return lstat(filename, st);
	ret = do_fscache_lstat(filename, st, NULL, NULL, NULL, &fresh);
	if (ret < 0 && fresh && !fresh->has_ignore && fresh->len + 1u == baselen &&
	    !memcmp(fresh->dirent.d_name, filename, fresh->len)) {
		int saved_errno = errno;

		fsentry_addref(fresh);
		*stream = open_list(fresh);
		errno = saved_errno;
	}
	return ret;
}

/* Lend each unopened cursor only for the duration of this callback. */
static int visit_listing(struct fsentry *list, char *path,
			 int (*visit)(DIR *, const char *, size_t, void *), void *data)
{
	fscache_DIR stream = { .base_dir.preaddir = fscache_readdir, .pfsentry = list };

	if (list->len + 1u >= MAX_LONG_PATH)
		return 1;
	memcpy(path, list->dirent.d_name, list->len);
	path[list->len] = '/';
	path[list->len + 1] = 0;
	return visit(&stream.base_dir, path, list->len + 1, data);
}

void fscache_visit_prefetch(struct fscache *cache, struct fscache_progress *progress,
			    int (*visit)(DIR *, const char *, size_t, void *), void *data)
{
	char path[MAX_LONG_PATH];
	size_t ready;

	if (!progress || !fscache_listing_only(cache))
		return;
	/* Events may coalesce. Recheck the watch for each published block,
	 * never reading the worker's mutable count, pool or unfinished lists. */
	ready = __atomic_load_n(&progress->ready, __ATOMIC_ACQUIRE);
	if (!visit) {
		progress->consumed = ready;
		return;
	}
	while (progress->consumed < ready) {
		struct prefetch_filter filter = { .stopped = watch_stopped(&cache->watch.tree) };
		size_t end = progress->consumed +
			min(ready - progress->consumed, FSCACHE_PREFETCH_BLOCK);

		while (progress->consumed < end) {
			struct fsentry *list = progress->batch->lists[progress->consumed++];

			if (prefetch_current(&cache->watch, &filter, list) &&
			    !visit_listing(list, path, visit, data))
				return;
		}
	}
}

void fscache_visit_listings(int (*visit)(DIR *, const char *, size_t, void *), void *data)
{
	struct fscache *cache = fscache_getcache();
	struct fsentry *list;
	char path[MAX_LONG_PATH];

	if (!cache)
		return;
	list = cache->first_observed;
	cache->first_observed = cache->last_observed = NULL;
	for (; list; list = list->u.d.next_observed)
		if (!visit_listing(list, path, visit, data))
			break;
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

DIR *fscache_open_prefetched(struct fscache *cache, const char *dirname, int *reread,
			     const struct index_state **tracked_files)
{
	struct heap_fsentry key;
	struct fsentry *list;
	size_t len = strlen(dirname);

	*tracked_files = NULL;
	if (len && is_dir_sep(dirname[len - 1]))
		len--;
	if (!len || len >= MAX_LONG_PATH || !fscache_can_open(dirname))
		return NULL;
	fsentry_init(&key.u.ent, NULL, dirname, len);
	list = take_prefetched(cache, &key.u.ent, 1, reread);
	if (!list)
		return NULL;
	/* On ReFS take_prefetched verified every regular name in this list. */
	if (cache->watch.refs_volume)
		*tracked_files = cache->watch.listing_index;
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
	list = fscache_get(cache, &key.u.ent, NULL);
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
