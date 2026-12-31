#include "../../git-compat-util.h"
#include "../../abspath.h"
#include "../../config.h"
#include "../../dir.h"
#include "../../environment.h"
#include "../../fsmonitor-settings.h"
#include "../../lockfile.h"
#include "../../mem-pool.h"
#include "../../parse.h"
#include "../../path.h"
#include "../../preload-index.h"
#include "../../read-cache-ll.h"
#include "../../repository.h"
#include "../../string-list.h"
#include "../../symlinks.h"
#include "../../thread-utils.h"
#include "../../trace.h"
#include "../../trace2.h"
#include "fastgit.h"
#include "fastgit-preload.h"
#include "wsl.h"

#define DIRECTORY_LIMIT (64 * 1024 * 1024)
#define EXPANDED_LISTING_LIMIT (4u * DIRECTORY_LIMIT)
#define CHECKED_LIMIT (96 * 1024 * 1024)
#define INPUT_LIMIT (4 * 1024 * 1024)
#define DIRECTORY_FORMAT 5
#define LISTING_FORMAT 0x31574152 /* RAW1 in DirectoryCache.cs */
#define LISTING_CHECKPOINT_LIMIT (4 * 1024 * 1024)
#define LISTING_KEY 0x80
#define WALKED_EMPTY (path_untracked + 1)

struct directory_page {
	struct hashmap_entry ent;
	const char *entries;
	size_t bytes;
	unsigned int len, scope;
	char path[FLEX_ARRAY];
};

struct directory_pages {
	struct fscache_watch watch;
	struct fscache_path *branches;
	struct fscache *retry;
	struct hashmap by_name;
	struct mem_pool pool;
	struct strbuf out, previous;
	size_t limit, expanded;
	unsigned int saved, reused, received, scoped_used, covered, expired;
	int capture, ready;
};

struct fastgit_directory {
	int listing, writable, unsafe, begun, borrowed;
	int scoped, matching, reuse_walks;
	struct index_state *index;
	struct fscache *prefetch;
	const struct pathspec *parent_prefetch;
	struct fastgit_view view;
	struct directory_pages pages;
	uint64_t load_start, walk_start, hook_ns;
	struct strbuf inputs;
	struct string_list nested;
	struct string_list checked;
	size_t checked_bytes;
	/* Separately sorted ordinary and ignored names borrowed from view.data. */
	const char **names;
	size_t nr, ignored_nr;
	const char **old_checks;
	size_t old_check_nr;
	const char **old_nested;
	size_t old_nested_nr;
	/* Verified DFS tail, borrowed only until the current walk finishes. */
	struct untracked_cache_dir **children;
	size_t child_nr;
	const unsigned char *child_digests;
	uint32_t child_nodes;
	const char *opened;
	wchar_t **dirty;
	size_t dirty_nr;
	wchar_t *scratch;
	unsigned int reused, reused_checks;
};

/* Only observe exclude inputs and nested repositories within Git's
 * own exclude setup or walk. */
static struct fastgit_directory *observing;
static int simple_pathspec(const struct pathspec *ps);
static void advance_prefetch(struct dir_struct *dir, int finish);
int fastgit_check_others;

void fastgit_enable_directory(struct dir_struct *dir, struct index_state *istate,
			      struct lock_file *status_lock)
{
	struct fastgit_directory *cache;

	/* Preserve the shape of a native walk even if the tracked request
	 * already bypassed the daemon. Do not start an observer for it. */
	dir->internal.fastgit_query = FASTGIT_QUERY_PRESENT |
		(!status_lock ? FASTGIT_QUERY_LISTING :
		 is_lock_file_locked(status_lock) ? FASTGIT_QUERY_WRITABLE : 0);
	if (!fastgit_cache_enabled(istate) ||
	    repo_config_values(istate->repo)->apply_sparse_checkout)
		return;
	CALLOC_ARRAY(cache, 1);
	cache->index = istate;
	cache->listing = !status_lock;
	cache->writable = !!(dir->internal.fastgit_query & FASTGIT_QUERY_WRITABLE);
	strbuf_init(&cache->inputs, 0);
	strbuf_init(&cache->pages.previous, 0);
	strbuf_init(&cache->pages.out, 0);
	string_list_init_dup(&cache->nested);
	string_list_init_dup(&cache->checked);
	dir->internal.fastgit = cache;
}

void fastgit_begin_others(struct dir_struct *dir)
{
	struct fastgit_directory *cache = dir->internal.fastgit;

	if (!cache || cache->unsafe)
		return;
	observing = cache;
	fastgit_check_others = 1;
}

void fastgit_end_others(struct dir_struct *dir)
{
	if (!observing || observing != dir->internal.fastgit)
		return;
	if (!fastgit_check_others)
		observing->unsafe = 1;
	observing = NULL;
	fastgit_check_others = 0;
}

static void clear_dirty(struct fastgit_directory *cache)
{
	for (size_t i = 0; i < cache->dirty_nr; i++)
		free(cache->dirty[i]);
	free(cache->dirty);
	free(cache->scratch);
}

void fastgit_clear_directory(struct dir_struct *dir)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	uint64_t git_ns;

	/* A no-ticket walk can own workers even without a directory view.
	 * Retire them before the view, watches or index names disappear. */
	if (dir->internal.fastgit_pipeline)
		advance_prefetch(dir, 1);
	if (dir->internal.fastgit_listing_prefetch) {
		fscache_end_prefetch(dir->internal.fastgit_listing_prefetch, NULL, NULL);
		dir->internal.fastgit_listing_prefetch = NULL;
		if (cache)
			cache->prefetch = NULL;
	}
	if (!cache)
		return;
	fastgit_end_others(dir);
	if (cache->prefetch)
		fscache_end_prefetch(cache->prefetch, NULL, NULL);
	git_ns = cache->view.fill.git_ns;
	if (cache->begun)
		fastgit_cache_release(&cache->view);
	strbuf_release(&cache->inputs);
	string_list_clear(&cache->nested, 0);
	string_list_clear(&cache->checked, 0);
	clear_dirty(cache);
	fscache_close_watch(&cache->pages.watch);
	free(cache->pages.branches);
	if (cache->pages.retry)
		fscache_end_prefetch(cache->pages.retry, NULL, NULL);
	hashmap_clear(&cache->pages.by_name);
	if (cache->pages.pool.mp_block)
		mem_pool_discard(&cache->pages.pool, 0);
	strbuf_release(&cache->pages.out);
	strbuf_release(&cache->pages.previous);
	free(cache->names);
	free(cache->old_checks);
	free(cache->old_nested);
	free(cache->children);
	/* ls-files -mo may have an outer tracked ticket. Its traversal
	 * includes this walk, but must not count the cache calls as Git. */
	if (cache->listing && cache->begun)
		fastgit_charge_listing(cache->index, getnanotime() - cache->load_start - git_ns);
	FREE_AND_NULL(dir->internal.fastgit);
}

/* Only the inputs discovered during traversal go to IgnoreInputs.Read().
 * Git rereads the earlier -X and global rules before every lookup, so
 * their exact bytes and order are sufficient for the key. */
void fastgit_begin_exclude(int fd, const char *path, size_t size)
{
	HANDLE file = (HANDLE)_get_osfhandle(fd);
	FILE_STANDARD_INFO info;
	FILE_ID_INFO id;
	FILE_BASIC_INFO basic;
	struct strbuf *inputs = &observing->inputs;
	size_t identity = observing->begun ? sizeof(id) + sizeof(basic.ChangeTime) : 0;
	uint64_t start = getnanotime();

	if (identity + GIT_SHA256_RAWSZ + strlen(path) + 1 > INPUT_LIMIT - inputs->len) {
		fastgit_check_others = 0;
		return;
	}
	if (identity) {
		/* mingw_fstat reports one link even for files with other names. */
		if (!GetFileInformationByHandleEx(file, FileStandardInfo, &info, sizeof(info)) ||
		    info.NumberOfLinks != 1 || info.DeletePending || info.Directory ||
		    (uint64_t)info.EndOfFile.QuadPart != size ||
		    !GetFileInformationByHandleEx(file, FileIdInfo, &id, sizeof(id)) ||
		    !GetFileInformationByHandleEx(file, FileBasicInfo, &basic, sizeof(basic))) {
			fastgit_check_others = 0;
			return;
		}
		strbuf_add(inputs, &id, sizeof(id));
		strbuf_add(inputs, &basic.ChangeTime, sizeof(basic.ChangeTime));
	}
	observing->hook_ns += getnanotime() - start;
	if (!size)
		fastgit_finish_exclude(path, "", 0);
}

void fastgit_finish_exclude(const char *path, const char *buf, size_t size)
{
	struct git_hash_ctx ctx;
	unsigned char digest[GIT_SHA256_RAWSZ];
	uint64_t start = getnanotime();

	/* Hash the raw bytes before Git appends LF or skips a BOM. */
	git_hash_init(&ctx, &hash_algos[GIT_HASH_SHA256]);
	git_hash_update(&ctx, buf, size);
	git_hash_final(digest, &ctx);
	strbuf_add(&observing->inputs, digest, sizeof(digest));
	strbuf_add(&observing->inputs, path, strlen(path) + 1);
	observing->hook_ns += getnanotime() - start;
}

void fastgit_record_nested(const char *path, int nested)
{
	uint64_t start = getnanotime();
	struct string_list_item *item = string_list_insert(&observing->nested, path);
	void *value = (void *)(intptr_t)(nested + 1);

	if (item->util && item->util != value)
		fastgit_check_others = 0;
	item->util = value;
	observing->hook_ns += getnanotime() - start;
}

/* Both explicit pathspecs and shared pages must match the watcher's
 * spelling. In particular, worktree metadata is outside its scope. */
static int normalized_prefix(const char *path, size_t len)
{
	if (len && is_ntfs_dotgit(path))
		return 0;
	for (size_t i = 0; i < len; i++)
		if (path[i] == '\\' || path[i] == ':' ||
		    (i && path[i - 1] == '~' && isdigit(path[i])) ||
		    (path[i] == '/' && (!i || strchr("/. ", path[i - 1]))))
			return 0;
	return 1;
}

/* Win32 can open the indexed spelling after a case-only rename, while
 * Git prunes the on-disk name. Check just this root before requesting
 * listings or predicting its descendants. This does not certify a page. */
static int exact_literal_root(const char *name)
{
	wchar_t path[MAX_LONG_PATH];
	char actual[MAX_PATH * 3];
	WIN32_FIND_DATAW data;
	int saved_errno = errno, exact = 0;

	if (xutftowcs_long_path(path, name) > 0) {
		HANDLE find = FindFirstFileW(path, &data);

		if (find != INVALID_HANDLE_VALUE) {
			FindClose(find);
			exact = (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) &&
				xwcstoutf(actual, data.cFileName, sizeof(actual)) > 0 &&
				!strcmp(actual, name);
		}
	}
	errno = saved_errno;
	return exact;
}

struct walk_range {
	unsigned int first, end;
	const char *literal;
};

static int compare_walk_ranges(const void *a, const void *b)
{
	const struct walk_range *x = a, *y = b;

	if (x->first != y->first)
		return x->first < y->first ? -1 : 1;
	return (x->end < y->end) - (x->end > y->end);
}

/* Git prunes globs by their literal bytes. Count only descendants for
 * plain names: "src" must not get credit for "src-" or "src0". Bound
 * the later per-directory simplify_away() work for long argument lists.
 * This estimate never selects an entry or validates a directory page. */
static int majority_walk(struct index_state *istate, const struct pathspec *ps)
{
	struct walk_range ranges[64];
	struct strbuf prefix = STRBUF_INIT;
	unsigned int nr = 0, covered = 0, end = 0, half = istate->cache_nr / 2;

	if (istate->sparse_index || (size_t)ps->nr > ARRAY_SIZE(ranges))
		return 0;
	for (int i = 0; i < ps->nr; i++) {
		const struct pathspec_item *item = &ps->items[i];
		int literal = item->nowildcard_len == item->len, pos;
		unsigned int first, lo, hi = istate->cache_nr;

		/* Only a top-level name can be verified with one spelling
		 * check. A deeper component may have changed case on disk. */
		if (memchr(item->match, '/', item->nowildcard_len))
			continue;
		strbuf_reset(&prefix);
		strbuf_add(&prefix, item->match, item->nowildcard_len);
		if (literal)
			strbuf_addch(&prefix, '/');
		pos = index_name_pos_sparse(istate, prefix.buf, prefix.len);
		first = lo = pos < 0 ? -(pos + 1) : pos;
		while (lo < hi) {
			unsigned int mid = lo + (hi - lo) / 2;

			if (!strncmp(istate->cache[mid]->name, prefix.buf, prefix.len))
				lo = mid + 1;
			else
				hi = mid;
		}
		if (first < lo)
			ranges[nr++] = (struct walk_range){ first, lo, literal ? item->match : NULL };
	}
	strbuf_release(&prefix);

	/* Prefix ranges are either disjoint or nested. Defer disk probes
	 * until the union alone qualifies, even for repeated narrow names. */
	QSORT(ranges, nr, compare_walk_ranges);
	for (unsigned int i = 0; i < nr; i++) {
		if (ranges[i].end <= end) {
			ranges[i].literal = NULL;
			continue;
		}
		covered += ranges[i].end - ranges[i].first;
		end = ranges[i].end;
	}
	if (covered <= half)
		return 0;
	for (unsigned int i = 0; i < nr; i++)
		if (ranges[i].literal && !exact_literal_root(ranges[i].literal))
			return 0;
	trace2_data_intmax("fastgit", istate->repo,
			   ps->has_wildcard ? "directory/broad_glob_min" : "directory/broad_literal_min",
			   half + 1);
	return 1;
}

/* Use the same width decision for RAW1, a normal directory ticket and
 * a local fallback. A leading wildcard defeats Git's early pruning. */
static int broad_walk(struct index_state *istate, const struct pathspec *ps, int scoped)
{
	if (istate->cache_nr < 1000 || !core_fscache)
		return 0;
	if (!ps->nr)
		return 1;
	if (!simple_pathspec(ps))
		return 0;
	for (int i = 0; i < ps->nr; i++)
		if (!ps->items[i].nowildcard_len)
			return 1;
	if (scoped)
		return majority_walk(istate, ps);
	return ps->nr == 1 && ps->has_wildcard &&
		!memchr(ps->items[0].match, '/', ps->items[0].nowildcard_len);
}

static int directory_key(struct dir_struct *dir, struct index_state *istate,
			 const char *path, int len, const struct pathspec *ps,
			 unsigned flags, int writable_untracked, int request_listings,
			 unsigned char key[GIT_SHA256_RAWSZ])
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	struct exclude_list_group *cmd = &dir->internal.exclude_list_group[EXC_CMDL];
	const struct pattern_list *exclude = cmd->nr ? cmd->pl : NULL;
	struct git_hash_ctx ctx;
	/* ls-files prunes the index only with a common prefix. Otherwise
	 * index additions and removals can use the same dirty paths as a
	 * full walk, even for a glob or multiple roots. */
	const uint32_t fields[] = {
		DIRECTORY_FORMAT, flags, repo_ignore_case(istate->repo),
		/* A case-sensitive fscache can miss .GITIGNORE even when
		 * opening .gitignore directly would succeed on Windows. */
		!repo_ignore_case(istate->repo) && is_fscache_enabled(".gitignore"),
		repo_has_symlinks(istate->repo), are_long_paths_enabled(),
		/* A read without the optional lock or a walk in "keep"
		 * mode cannot promise to refresh UNTR on disk. Neither
		 * may consume the dirty paths of a forced update. */
		writable_untracked,
		writable_untracked && should_write_untracked_cache(istate),
		/* A reader using Git's on-disk directory records must not
		 * seed a listing that explicitly disabled that extension. */
		!writable_untracked && !cache->listing && dir->untracked,
		!!dir->exclude_per_dir, len ? istate->cache_nr : 0, cache->listing && ps->nr,
		cache->listing && len && istate->name_hash_initialized,
		exclude ? exclude->nr : 0,
		len, ps->nr, ps->magic, ps->has_wildcard, ps->recursive,
		ps->recurse_submodules, ps->max_depth
	};

	if ((ps->magic & PATHSPEC_ATTR) || dir->nr || dir->ignored_nr || cmd->nr > 1 ||
	    !normalized_prefix(path, len) ||
	    (dir->exclude_per_dir && strcmp(dir->exclude_per_dir, ".gitignore")))
		return 0;

	git_hash_init(&ctx, &hash_algos[GIT_HASH_SHA256]);
	git_hash_update(&ctx, fields, sizeof(fields));
	git_hash_update(&ctx, path, len);
	for (int i = 0; i < ps->nr; i++) {
		const struct pathspec_item *item = &ps->items[i];
		const uint32_t opts[] = { item->magic, item->len, item->prefix,
					  item->nowildcard_len, item->flags };
		git_hash_update(&ctx, opts, sizeof(opts));
		git_hash_update(&ctx, item->match, item->len);
	}
	/* ls-files creates one empty command-line list even without -x. */
	for (int i = 0; exclude && i < exclude->nr; i++) {
		const struct path_pattern *pat = exclude->patterns[i];
		const uint32_t opts[] = { pat->flags, pat->patternlen, pat->nowildcardlen };
		git_hash_update(&ctx, opts, sizeof(opts));
		git_hash_update(&ctx, pat->pattern, pat->patternlen);
	}
	/* Git reads -X and standard global rules anew, including the transition
	 * from absent to present for files outside the worktree. */
	git_hash_update(&ctx, cache->inputs.buf, cache->inputs.len);
	git_hash_final(key, &ctx);
	key[0] = (key[0] & ~LISTING_KEY) | (request_listings ? LISTING_KEY : 0);
	return 1;
}

/* A later --eol or nested repository check can open a restored name. */
static const char *read_name(const char **cursor, const char *end)
{
	const char *name = *cursor, *nul = memchr(name, 0, end - name);

	if (!nul || nul == name || is_absolute_path(name) || strchr(name, '\\') ||
	    strchr(name, ':'))
		return NULL;
	for (const char *p = name; p < nul; ) {
		const char *slash = strchrnul(p, '/');
		if (p == slash || (slash - p == 1 && *p == '.') ||
		    (slash - p == 2 && p[0] == '.' && p[1] == '.'))
			return NULL;
		p = slash + 1;
	}
	*cursor = nul + 1;
	return name;
}

static int compare_dirty(const void *a, const void *b)
{
	const wchar_t *const *left = a, *const *right = b;
	return CompareStringOrdinal(*left, -1, *right, -1, TRUE) - CSTR_EQUAL;
}

/* Both names include a trailing slash. The affected scope includes every
 * ancestor and every descendant, even on a case-insensitive volume. */
static int compare_scope(const wchar_t *left, const wchar_t *right)
{
	int len = min(wcslen(left), wcslen(right));
	return CompareStringOrdinal(left, len, right, len, TRUE) - CSTR_EQUAL;
}

static int prepare_dirty(struct fastgit_directory *cache, const char *cursor,
			 size_t bytes, int folded_only)
{
	const char *end = cursor + bytes;
	size_t alloc = 0, nr = 0;

	while (cursor < end) {
		const char *name = read_name(&cursor, end), *stop;
		wchar_t *wide;
		int len;

		if (!name)
			return 0;
		if (folded_only && cursor[-2] != '/')
			continue;
		stop = cursor - 1;
		for (const char *p = name; p < stop; ) {
			const char *slash = strchrnul(p, '/');
			if ((slash - p == 10 && !strncasecmp(p, ".gitignore", 10)) ||
			    (slash - p == 4 && !strncasecmp(p, ".git", 4))) {
				stop = p;
				break;
			}
			p = slash + 1;
		}
		if (stop == name || stop - name > MAX_LONG_PATH * 3)
			return 0;
		ALLOC_ARRAY(wide, stop - name + 2);
		len = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, name,
					  stop - name, wide, stop - name);
		if (!len) {
			free(wide);
			return 0;
		}
		if (wide[len - 1] != L'/')
			wide[len++] = L'/';
		wide[len] = 0;
		ALLOC_GROW(cache->dirty, cache->dirty_nr + 1, alloc);
		cache->dirty[cache->dirty_nr++] = wide;
	}

	/* Git often sends index changes in order. Check with the same
	 * case folding as the sort, since Git orders the original bytes. */
	for (size_t i = 1; i < cache->dirty_nr; i++) {
		if (compare_dirty(&cache->dirty[i - 1], &cache->dirty[i]) <= 0)
			continue;
		QSORT(cache->dirty, cache->dirty_nr, compare_dirty);
		break;
	}

	/* Remove overlaps so the prefix comparison is monotonic for bsearch. */
	for (size_t i = 0; i < cache->dirty_nr; i++) {
		if (nr && !compare_scope(cache->dirty[nr - 1], cache->dirty[i]))
			free(cache->dirty[i]);
		else
			cache->dirty[nr++] = cache->dirty[i];
	}
	cache->dirty_nr = nr;
	if (nr)
		ALLOC_ARRAY(cache->scratch, MAX_LONG_PATH + 1);
	return nr != 0 || folded_only;
}

static void restore_name(struct dir_entry ***entries, int *nr, int *alloc,
			 const char *name)
{
	struct dir_entry *ent;
	size_t len = strlen(name);
	FLEX_ALLOC_MEM(ent, name, name, len);
	ent->len = len;
	ALLOC_GROW(*entries, *nr + 1, *alloc);
	(*entries)[(*nr)++] = ent;
}

static int clean_scope(struct fastgit_directory *cache, const char *prefix, int bytes)
{
	size_t lo = 0, hi = cache->dirty_nr;
	int len;

	/* An older UNTR can need repair without any new worktree event. */
	if (!hi)
		return 1;
	len = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, prefix, bytes,
				  cache->scratch, MAX_LONG_PATH);
	if (!len)
		return -1;
	cache->scratch[len] = 0;
	while (lo < hi) {
		size_t mid = lo + (hi - lo) / 2;
		int cmp = compare_scope(cache->scratch, cache->dirty[mid]);
		if (!cmp)
			return 0;
		if (cmp < 0)
			hi = mid;
		else
			lo = mid + 1;
	}
	return 1;
}

/* RAW1 pages are observations, not walk decisions. Each page begins
 * with the shared byte prefix of the previous directory and a NUL-
 * terminated suffix. The trailing slash is part of the spelling. */
static int page_path(const char *path, size_t len)
{
	return len >= 2 && len < MAX_LONG_PATH && path[len - 1] == '/' &&
		normalized_prefix(path, len);
}

static int compare_listing_branch(const void *a, const void *b)
{
	const struct fscache_path *x = a, *y = b;
	int cmp = memcmp(x->name, y->name, min(x->len, y->len) + 1);

	return cmp ? cmp : (x->len > y->len) - (x->len < y->len);
}

/* A broad request may yet hit an exact view. Sample the sorted index
 * instead of predicting every directory twice. Each group of at least
 * FSCACHE_SCOPE_MIN names yields at least two samples. Only exact prefix
 * matches below can use these watches, regardless of index spelling. */
static void watch_pages(struct directory_pages *pages, struct index_state *istate)
{
	uint64_t start = getnanotime();
	const size_t step = FSCACHE_SCOPE_MIN / 2;
	struct fscache_path *paths;
	size_t nr = 0;
	int saved_errno = errno;

	ALLOC_ARRAY(paths, istate->cache_nr / step);
	for (size_t i = step - 1; i < istate->cache_nr; i += step) {
		const char *name = istate->cache[i]->name;
		const char *slash = strrchr(name, '/');

		if (!slash || !page_path(name, slash - name + 1))
			continue;
		paths[nr].name = name;
		paths[nr++].len = slash - name;
	}
	if (!fscache_watch_worktree(&pages->watch, istate, paths, nr, 1, NULL)) {
		trace2_data_intmax("fastgit", NULL, "directory/listings_watch_error", GetLastError());
	} else if (pages->watch.scope_nr) {
		/* A parent may have no direct sample or occur on both sides
		 * of a child. Use one key per registered slot, slash included. */
		ALLOC_ARRAY(pages->branches, pages->watch.scope_nr);
		for (unsigned int i = 0; i < pages->watch.scope_nr; i++)
			pages->branches[i] = pages->watch.scopes[i + 1].path;
		QSORT(pages->branches, pages->watch.scope_nr, compare_listing_branch);
	}
	free(paths);
	trace2_data_intmax("fastgit", NULL, "directory/listings_watch_us", (getnanotime() - start) / 1000);
	errno = saved_errno;
}

static unsigned int listing_scope(const struct directory_pages *pages, const char *path)
{
	size_t lo = 0, hi = pages->watch.scope_nr;
	unsigned int scope;

	/* All keys under a matching prefix sort together. Its last key
	 * preceding path is that prefix itself or one of its descendants. */
	while (lo < hi) {
		size_t mid = lo + (hi - lo) / 2;
		const struct fscache_path *branch = &pages->branches[mid];

		if (strncmp(path, branch->name, branch->len + 1) < 0)
			hi = mid;
		else
			lo = mid + 1;
	}
	scope = lo ? pages->branches[lo - 1].scope : 0;
	while (scope) {
		const struct fscache_scope *slot = &pages->watch.scopes[scope];

		if (!strncmp(path, slot->path.name, slot->path.len + 1))
			return scope;
		scope = slot->parent;
	}
	return 0;
}

/* Front coding can fit many long, similar paths into one small frame.
 * Charge the same full key and page header on both sides of the pipe. */
static size_t expanded_page_bytes(size_t len)
{
	return sizeof(struct directory_page) + len + 1;
}

static int compare_page(const void *unused UNUSED, const struct hashmap_entry *a,
			const struct hashmap_entry *b, const void *path)
{
	const struct directory_page *left = container_of(a, const struct directory_page, ent);
	const struct directory_page *right = container_of(b, const struct directory_page, ent);

	return left->len != right->len ||
		memcmp(left->path, path ? path : right->path, left->len);
}

static const struct directory_page *find_page(const struct directory_pages *pages,
					      const char *path, size_t len)
{
	struct directory_page key;

	hashmap_entry_init(&key.ent, memhash(path, len));
	key.len = len;
	return hashmap_get_entry(&pages->by_name, &key, ent, path);
}

/* clean_scope checks both ancestors and descendants of a directory.
 * A complete, unchanged prefix ending in '/' therefore covers its
 * children. Check the entire suffix after that prefix, since a shared
 * byte count can split a UTF-8 character in the previous page. */
static int clean_descendant(const char *path, size_t len, size_t shared, size_t parent)
{
	if (!parent || shared < parent)
		return 0;
	for (size_t i = parent; i < len; i++)
		if (!isascii(path[i]))
			return 0;
	return 1;
}

static int unpack_pages(struct directory_pages *pages, struct fastgit_directory *dirty,
			const char *cursor, const char *end, uint32_t nr, size_t *expanded)
{
	char path[MAX_LONG_PATH];
	size_t len = 0, leaf = 0, clean = 0;
	unsigned int scope = 0, descendants = 0;

	if (!nr || nr > (size_t)(end - cursor) / 4)
		return 0;
	while (nr--) {
		struct directory_page *page;
		const char *nul, *entries;
		uint16_t shared;

		if ((size_t)(end - cursor) < sizeof(shared))
			return 0;
		memcpy(&shared, cursor, sizeof(shared));
		cursor += sizeof(shared);
		nul = memchr(cursor, 0, end - cursor);
		if (!nul || shared > len || nul - cursor >= MAX_LONG_PATH - shared)
			return 0;
		len = shared + (nul - cursor);
		*expanded += expanded_page_bytes(len);
		if (*expanded > EXPANDED_LISTING_LIMIT)
			return 0;
		memcpy(path + shared, cursor, nul - cursor + 1);
		if (!page_path(path, len))
			return 0;
		/* Only a terminal scope can be reused across a front-coded
		 * suffix. A parent can lead to a different child at any time. */
		if (shared < leaf || !leaf) {
			scope = listing_scope(pages, path);
			leaf = scope && !pages->watch.scopes[scope].has_children ?
				pages->watch.scopes[scope].path.len + 1 : 0;
		}
		entries = cursor = nul + 1;
		while (cursor < end && *cursor) {
			const char *name;
			unsigned char type = *cursor++;

			if (type != DT_REG && type != DT_DIR && type != DT_LNK)
				return 0;
			name = read_name(&cursor, end);
			if (!name || strchr(name, '/') || !strcasecmp(name, ".gitignore") ||
			    cursor - name > MAX_PATH * 3 + 1)
				return 0;
		}
		if (cursor == end)
			return 0;
		cursor++;
		if (dirty->dirty_nr) {
			if (clean_descendant(path, len, shared, clean)) {
				descendants++;
			} else {
				clean = 0;
				if (clean_scope(dirty, path, len) != 1)
					continue;
				clean = len;
			}
		}
		page = mem_pool_alloc(&pages->pool, sizeof(*page) + len + 1);
		hashmap_entry_init(&page->ent, memhash(path, len));
		page->entries = entries;
		page->bytes = cursor - entries;
		page->len = len;
		page->scope = scope;
		memcpy(page->path, path, len + 1);
		if (!hashmap_put(&pages->by_name, &page->ent) &&
		    scope && pages->watch.scopes[scope].parent)
			pages->covered++;
	}
	if (cursor != end)
		return 0;
	if (descendants)
		trace2_data_intmax("fastgit", NULL, "directory/listings_clean_descendants",
				   descendants);
	return 1;
}

/* Each batch starts with a complete path and carries its own original
 * observation window. A single stream can use the ordinary dirty field.
 * In a series, each RAW1 payload is followed by that frame's dirty bytes.
 * Later, independently verified batches may refresh the same name. */
static void load_pages(struct fastgit_directory *cache)
{
	struct fastgit_view *view = &cache->view;
	struct directory_pages *pages = &cache->pages;
	uint32_t header[4];
	const char *data = (const char *)view->data;
	size_t remaining = view->len, expanded = 0, invalidations = 0;

	if (!view->hit || view->len < sizeof(uint32_t))
		return;
	memcpy(header, data, sizeof(uint32_t));
	if (header[0] != LISTING_FORMAT)
		return;
	view->hit = 0;
	if (cache->borrowed || !pages->watch.tree.handle || remaining < sizeof(header))
		goto out;
	memcpy(header, data, sizeof(header));
	hashmap_init(&pages->by_name, compare_page, NULL, min(header[3], 1024u * 1024));
	mem_pool_init(&pages->pool, 0);
	while (remaining) {
		struct fastgit_directory dirty = { 0 };
		const char *end;
		size_t bytes;
		int ok;

		if (remaining < sizeof(header))
			goto out;
		memcpy(header, data, sizeof(header));
		if (header[0] != LISTING_FORMAT || header[2] < sizeof(uint32_t) ||
		    header[2] > remaining - 3 * sizeof(uint32_t))
			goto out;
		bytes = 3 * sizeof(uint32_t) + header[2];
		if (header[1] > remaining - bytes ||
		    (view->dirty_len && (header[1] || bytes != remaining)) ||
		    header[1] > 16 * 1024 * 1024 - invalidations)
			goto out;
		invalidations += header[1];
		end = data + bytes;
		ok = (!header[1] || prepare_dirty(&dirty, end, header[1], 0)) &&
			(!view->dirty_len || prepare_dirty(&dirty, view->dirty, view->dirty_len, 0)) &&
			unpack_pages(pages, &dirty, data + sizeof(header), end, header[3], &expanded);
		clear_dirty(&dirty);
		if (!ok)
			goto out;
		data = end + header[1];
		remaining -= bytes + header[1];
	}
	pages->ready = 1;
	pages->received = hashmap_get_size(&pages->by_name);
	trace2_data_intmax("fastgit", NULL, "directory/listings_available", pages->received);
	trace2_data_intmax("fastgit", NULL, "directory/listings_scopes", pages->watch.scope_nr);
out:
	view->dirty_len = 0;
}

static enum fscache_validity pages_current(struct directory_pages *pages, unsigned int scope,
					  const struct directory_page *page)
{
	int first = !pages->watch.tree.stopped;
	enum fscache_validity current = fscache_watch_current(&pages->watch, scope,
							     page ? page->path : NULL,
							     page ? page->len - 1 : 0);

	if (first && pages->watch.tree.stopped)
		trace2_data_intmax("fastgit", NULL, "directory/listings_changed", 1);
	return current;
}

/* RAW1 may have been produced by a different walk or by tracked
 * preload. Use the same present-day index proof as private listings. */
static int can_lend_page(struct directory_pages *pages, const struct directory_page *page,
			 int opening)
{
	const char *child = NULL;

	if (!pages->watch.listing_index)
		return 1;
	for (const char *p = page->entries; *p; p += strlen(p + 1) + 2)
		if (!fscache_tracked_entry(&pages->watch, page->path, page->len - 1,
					    (const struct dirent *)p, &child))
			return 0;
	return !child || fscache_tracked_child(&pages->watch, page->path, page->len - 1,
					      child, opening);
}

/* During a rebuild no exact walk (including its rule evidence) is being
 * recorded. The listing still has its own watch. Recheck here since a
 * rule can appear after opendir. Git checks skip-worktree on ENOENT. */
int fastgit_missing_exclude(struct dir_struct *dir, const char *path, int baselen,
			    int *recheck)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	struct fscache *local = dir->internal.fastgit_listing_prefetch;

	if ((!local && (!cache || !cache->pages.ready)) ||
	    (cache && cache->view.kind != FASTGIT_LISTINGS &&
	     (cache != observing || !fastgit_check_others)) ||
	    baselen <= 0 || strcmp(path + baselen, ".gitignore"))
		return 0;
	/* A listing without Git's stat cache normally calls open_nofollow.
	 * Preserve conversion and length errors for the full rule path. */
	if (!is_fscache_enabled(path) && !fscache_can_open(path))
		return 0;
	if (cache && cache->pages.ready) {
		struct directory_pages *pages = &cache->pages;
		const struct directory_page *page = find_page(pages, path, baselen);

		if (page) {
			if (can_lend_page(pages, page, 0)) {
				if (pages_current(pages, page->scope, page) == FSCACHE_CURRENT)
					return 1;
			} else if (recheck && pages->watch.refs_volume && !pages->retry && !local &&
				   fscache_can_open(page->path)) {
				/* The page itself cannot describe the walk, even before
				 * checking the watch or probing a single child. Have the
				 * rule lookup perform the required fresh enumeration. */
				*recheck = 1;
			}
			if (pages->retry && fscache_prefetched_missing_exclude(
				    pages->retry, path, baselen, 0))
				return 1;
		}
	}
	return local && fscache_prefetched_missing_exclude(local, path, baselen, 1);
}

struct page_reader {
	DIR base;
	const char *next;
};

static struct dirent *read_page(DIR *stream)
{
	struct page_reader *reader = (struct page_reader *)stream;
	struct dirent *entry = (struct dirent *)reader->next;

	(void)BUILD_ASSERT_OR_ZERO(offsetof(struct dirent, d_name) == 1);
	if (!entry->d_type)
		return NULL;
	reader->next += strlen(entry->d_name) + 2;
	return entry;
}

static int close_page(DIR *stream)
{
	free(stream);
	return 0;
}

static int room_for_page(const struct directory_pages *pages)
{
	size_t limit = pages->limit ? pages->limit : DIRECTORY_LIMIT;

	/* The shortest key is "a/". Even a repeated key needs the
	 * prefix length, an empty suffix and a listing terminator. */
	return expanded_page_bytes(2) <= EXPANDED_LISTING_LIMIT - pages->expanded &&
		sizeof(uint16_t) + 2 <= limit - pages->out.len;
}

static void save_page(struct directory_pages *pages, const char *path, size_t len,
		      const struct directory_page *source, DIR *stream)
{
	struct strbuf *out = &pages->out, *previous = &pages->previous;
	size_t start = out->len;
	size_t limit = pages->limit ? pages->limit : DIRECTORY_LIMIT;
	uint16_t shared = 0;

	if (expanded_page_bytes(len) > EXPANDED_LISTING_LIMIT - pages->expanded ||
	    !page_path(path, len))
		return;
	while (shared < len && shared < previous->len && path[shared] == previous->buf[shared])
		shared++;
	if (sizeof(shared) + len - shared + 2 > limit - start)
		return;
	strbuf_add(out, &shared, sizeof(shared));
	strbuf_add(out, path + shared, len - shared + 1);
	if (source) {
		if (source->bytes > limit - out->len) {
			strbuf_setlen(out, start);
			return;
		}
		strbuf_add(out, source->entries, source->bytes);
	} else if (!fscache_copy_listing(stream, path, len, out, limit)) {
		strbuf_setlen(out, start);
		return;
	}
	strbuf_reset(previous);
	strbuf_add(previous, path, len);
	pages->expanded += expanded_page_bytes(len);
	pages->saved++;
}

static int save_preload_page(DIR *stream, const char *path, size_t len, void *data)
{
	struct directory_pages *pages = data;

	if (!pages->out.len) {
		/* No allocation for a late gate or a scan without IDs. */
		char *buffer = malloc(pages->limit + 1);

		if (!buffer)
			return 0;
		strbuf_attach(&pages->out, buffer, 0, pages->limit + 1);
		strbuf_add(&pages->out, &pages->saved, sizeof(uint32_t));
	}
	save_page(pages, path, len, NULL, stream);
	return room_for_page(pages);
}

/* The owner has no directory ticket. Send just the RAW1 body after all
 * workers have joined, leaving room for the daemon's reply header. */
unsigned int fastgit_preload_pages(struct strbuf *raw, size_t limit)
{
	struct directory_pages pages = {
		.limit = min(limit, DIRECTORY_LIMIT - 3 * sizeof(uint32_t)),
		.out = STRBUF_INIT, .previous = STRBUF_INIT
	};

	if (pages.limit < sizeof(uint32_t) + 6)
		return 0;
	fscache_visit_listings(save_preload_page, &pages);
	if (pages.saved) {
		memcpy(pages.out.buf, &pages.saved, sizeof(uint32_t));
		strbuf_swap(raw, &pages.out);
	}
	strbuf_release(&pages.out);
	strbuf_release(&pages.previous);
	return pages.saved;
}

static int can_borrow_page(struct directory_pages *pages, const struct directory_page *page,
			   int *reread)
{
	if (!fscache_can_open(page->path))
		return 0;
	if (!can_lend_page(pages, page, 1)) {
		pages->watch.rechecked++;
		*reread = 1;
		return 0;
	}
	if (pages_current(pages, page->scope, page) == FSCACHE_CURRENT)
		return 1;
	pages->expired++;
	return 0;
}

DIR *fastgit_open_directory(struct dir_struct *dir, const char *path, size_t len,
			    const struct index_state **tracked_files, DIR *fresh)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	const struct directory_page *page = NULL;
	DIR *stream = NULL;
	int reread = 0;

	if (dir->internal.fastgit_pipeline)
		advance_prefetch(dir, 0);
	*tracked_files = NULL;
	if (fresh) {
		/* Like the dirent_opendir fallback, this is a local recheck.
		 * Do not replace the shared RAW1 stream with these pages. */
		cache->pages.watch.rechecked++;
		dir->internal.fastgit_reopen_local++;
		return fresh;
	}
	if (cache && len && (fastgit_check_others || cache->view.kind == FASTGIT_LISTINGS) &&
	    cache->pages.ready &&
	    (page = find_page(&cache->pages, path, len)) &&
	    can_borrow_page(&cache->pages, page, &reread)) {
		struct page_reader *reader = xmalloc(sizeof(*reader));

		reader->base.preaddir = read_page;
		reader->base.pclosedir = close_page;
		reader->next = page->entries;
		stream = &reader->base;
		if (cache->pages.watch.refs_volume)
			*tracked_files = cache->pages.watch.listing_index;
		cache->pages.reused++;
		if (cache->pages.watch.tree.stopped)
			cache->pages.scoped_used++;
	} else {
		if (!reread && page && cache->pages.retry)
			stream = fscache_open_prefetched(cache->pages.retry, path, &reread,
						 tracked_files);
		page = NULL;
		if (!reread && !stream && dir->internal.fastgit_listing_prefetch)
			stream = fscache_open_prefetched(dir->internal.fastgit_listing_prefetch,
						 path, &reread, tracked_files);
		/* A requested reread must reach the directory, even if an
		 * earlier stat populated Git's normal case-folded cache. */
		if (!stream)
			stream = reread ? dirent_opendir(path) : opendir(path);
	}
	if (stream && cache && len && fastgit_check_others &&
	    cache->pages.capture && room_for_page(&cache->pages)) {
		uint64_t start = getnanotime();

		save_page(&cache->pages, path, len, page, stream);
		cache->hook_ns += getnanotime() - start;
	}
	return stream;
}

/* cmp_dir_entry() orders the raw bytes, independently of ignoreCase. */
static size_t first_name(const char **names, size_t nr, const char *prefix)
{
	size_t lo = 0, hi = nr;
	while (lo < hi) {
		size_t mid = lo + (hi - lo) / 2;
		if (strcmp(names[mid], prefix) < 0)
			lo = mid + 1;
		else
			hi = mid;
	}
	return lo;
}

/* Decision arrays borrow the name immediately after its result byte. */
static unsigned char decision(const char *name)
{
	return (unsigned char)name[-1];
}

static void record_walk(struct fastgit_directory *cache, const char *prefix,
			unsigned char result)
{
	size_t bytes = sizeof(*cache->checked.items) + strlen(prefix) + 1;

	/* These records are optional. Crossing their budget must not evict
	 * an otherwise usable full-tree result. */
	if (!fastgit_check_others ||
	    bytes > CHECKED_LIMIT - cache->checked_bytes)
		return;
	string_list_append(&cache->checked, prefix)->util = (void *)(intptr_t)result;
	cache->checked_bytes += bytes;
}

void fastgit_record_walk(struct dir_struct *dir, const char *prefix,
			 enum path_treatment state, int check_only)
{
	struct fastgit_directory *cache = dir->internal.fastgit;

	if (cache->reuse_walks) {
		uint64_t start = getnanotime();

		record_walk(cache, prefix, check_only ? state : WALKED_EMPTY);
		cache->hook_ns += getnanotime() - start;
	}
}

/* The caller already visited the parent and applied its exclusion rules.
 * A previously collapsed directory may have stopped at the first visible
 * child. Its absence from the old name list says nothing about siblings. */
static int reuse_subtree(struct dir_struct *dir, const char *prefix,
			 struct untracked_cache_dir *untracked,
			 enum path_treatment *check)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	const char **ignored = cache->names + cache->nr;
	size_t first, nested, pos = 0, ignored_pos = 0;
	int recorded, checked;

	first = first_name(cache->old_checks, cache->old_check_nr, prefix);
	recorded = first < cache->old_check_nr && !strcmp(cache->old_checks[first], prefix);
	checked = recorded && decision(cache->old_checks[first]) != WALKED_EMPTY;
	nested = first_name(cache->old_nested, cache->old_nested_nr, prefix);
	if (nested < cache->old_nested_nr && decision(cache->old_nested[nested]) &&
	    !strcmp(cache->old_nested[nested], prefix)) {
		/* A new index entry can expose a formerly hidden subtree. */
		cache->opened = cache->old_nested[nested];
		return 0;
	}
	if (check) {
		if (!checked)
			return 0;
	} else {
		pos = first_name(cache->names, cache->nr, prefix);
		if (checked || (pos < cache->nr && !strcmp(cache->names[pos], prefix))) {
			cache->opened = checked ? cache->old_checks[first] : cache->names[pos];
			return 0;
		}
		if (cache->ignored_nr) {
			ignored_pos = first_name(ignored, cache->ignored_nr, prefix);
			/* An explicitly ignored directory says nothing about its
			 * children. Adding an index entry may now expose them. */
			if (ignored_pos < cache->ignored_nr && !strcmp(ignored[ignored_pos], prefix)) {
				cache->opened = ignored[ignored_pos];
				return 0;
			}
		}
		/* A scoped walk may have pruned or folded a parent before
		 * the index changed. Ignored names can survive folding. Require
		 * an ordinary descendant or a walk with no untracked names. */
		if (cache->scoped && !recorded &&
		    (pos == cache->nr || !starts_with(cache->names[pos], prefix)))
			return 0;
	}
	if (clean_scope(cache, prefix, strlen(prefix)) != 1)
		return 0;
	/* A writable UNTR still needs its own child and witness. In particular,
	 * write_one_dir() clears check_only on an invalid node. Reusing such a
	 * node could turn a collapsed directory into an ordinary recursive one
	 * for the next stock Git reader. */
	if (untracked) {
		struct stat st;

		if (!untracked->fastgit_verified || !untracked->valid ||
		    untracked->check_only != !!check)
			return 0;
		if (check && !!untracked->untracked_nr !=
		    (decision(cache->old_checks[first]) == path_untracked))
			return 0;
		if (!dir->untracked->use_fsmonitor &&
		    (lstat(prefix, &st) ||
		     match_stat_data_racy(cache->index, &untracked->stat_data, &st)))
			return 0;
	}
	/* Validate only dependencies of a subtree we are about to reuse.
	 * A dirty parent may no longer visit a previous nested repository. */
	while (nested < cache->old_nested_nr &&
	       starts_with(cache->old_nested[nested], prefix)) {
		const char *name = cache->old_nested[nested++];
		if (is_nested_repository(name) != decision(name) || !fastgit_check_others) {
			fastgit_check_others = 0;
			return 0;
		}
	}
	if (check) {
		*check = decision(cache->old_checks[first]);
		cache->reused_checks++;
	} else {
		while (pos < cache->nr && starts_with(cache->names[pos], prefix))
			restore_name(&dir->entries, &dir->nr, &dir->internal.alloc,
				     cache->names[pos++]);
		while (ignored_pos < cache->ignored_nr && starts_with(ignored[ignored_pos], prefix))
			restore_name(&dir->ignored, &dir->ignored_nr, &dir->internal.ignored_alloc,
				     ignored[ignored_pos++]);
	}
	/* Copy the checks belonging to this reused scope. */
	while (first < cache->old_check_nr &&
	       starts_with(cache->old_checks[first], prefix)) {
		const char *name = cache->old_checks[first++];
		record_walk(cache, name, decision(name));
	}
	if (untracked) {
		untracked->recurse = 1;
		untracked->fastgit_seen = 1;
	}
	cache->reused++;
	return 1;
}

int fastgit_reuse_subtree(struct dir_struct *dir, const char *prefix,
			  struct untracked_cache_dir *untracked,
			  enum path_treatment *check)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	uint64_t prior, start;
	int reused;

	if (!cache || !cache->names || !fastgit_check_others ||
	    (cache->opened && starts_with(prefix, cache->opened)))
		return 0;
	/* A subtree check can itself record a nested repository. */
	prior = cache->hook_ns;
	start = getnanotime();
	reused = reuse_subtree(dir, prefix, untracked, check);
	cache->hook_ns = prior + (getnanotime() - start);
	return reused;
}

/*
 * A writer can restore an older UNTR with identical tracked entries and
 * a valid root. Bind a writable walk to the records Git is about to save,
 * not the index it opened before walking. Match by path so an ordinary
 * add invalidating one branch need not discard every other subtree.
 */
struct untracked_records {
	struct strbuf path;
	struct strbuf *out;
	const unsigned char *saved;
	const struct index_state *check_racy;
	size_t nr, rawsz, visited;
	uint32_t *slots, mask;
};

/* Keep Git's traversal order. Most lookups are sequential even when the
 * root has changed. Insertions can shift entire subtrees, so only build
 * a secondary index on the first out-of-position child. Every match still
 * compares the full record digest, which includes its worktree path. */
static int matches_untracked(struct untracked_records *records, const unsigned char *digest)
{
	size_t pos = records->visited++;
	const size_t size = GIT_SHA256_RAWSZ;
	uint32_t slot;

	if (pos < records->nr && !memcmp(records->saved + pos * size, digest, size))
		return 1;
	if (!pos)
		return 0;
	if (!records->slots) {
		/* nr was checked against the 64 MiB payload before decoding. */
		uint32_t capacity = 2;

		while (capacity < 2 * records->nr)
			capacity *= 2;
		records->mask = capacity - 1;
		CALLOC_ARRAY(records->slots, capacity);
		for (size_t i = 0; i < records->nr; i++) {
			slot = get_be32(records->saved + i * size) & records->mask;
			while (records->slots[slot])
				slot = (slot + 1) & records->mask;
			records->slots[slot] = i + 1;
		}
	}
	slot = get_be32(digest) & records->mask;
	while (records->slots[slot]) {
		size_t i = records->slots[slot] - 1;

		if (!memcmp(records->saved + i * size, digest, size))
			return 1;
		slot = (slot + 1) & records->mask;
	}
	return 0;
}

static int negative_check(int state)
{
	return state == path_none || state == path_excluded;
}

static void hash_untracked_node(const struct untracked_records *records,
				const struct untracked_cache_dir *node,
				unsigned char *digest)
{
	struct git_hash_ctx ctx;
	/* Follow write_one_dir(): omit unused children and the transient
	 * fields of invalid nodes. Never change Git's copy to hash it. */
	uint32_t fields[] = { node->valid, node->valid && node->check_only,
			      node->valid ? node->untracked_nr : 0 };

	git_hash_init(&ctx, &hash_algos[GIT_HASH_SHA256]);
	git_hash_update(&ctx, records->path.buf, records->path.len + 1);
	git_hash_update(&ctx, fields, sizeof(fields));
	git_hash_update(&ctx, node->exclude_oid.hash, records->rawsz);
	if (node->valid) {
		git_hash_update(&ctx, &node->stat_data, sizeof(node->stat_data));
		for (unsigned int i = 0; i < node->untracked_nr; i++)
			git_hash_update(&ctx, node->untracked[i], strlen(node->untracked[i]) + 1);
	}
	for (unsigned int i = 0; i < node->dirs_nr; i++)
		if (node->dirs[i]->recurse)
			git_hash_update(&ctx, node->dirs[i]->name, strlen(node->dirs[i]->name) + 1);
	git_hash_final(digest, &ctx);
}

static int visit_untracked(struct untracked_records *records,
			   struct untracked_cache_dir *node)
{
	unsigned char digest[GIT_SHA256_RAWSZ];
	size_t len = records->path.len;
	int same = 1;

	if (*node->name) {
		strbuf_addstr(&records->path, node->name);
		strbuf_addch(&records->path, '/');
	}
	hash_untracked_node(records, node, digest);
	if (records->out) {
		if (sizeof(digest) > DIRECTORY_LIMIT - records->out->len)
			return 0;
		strbuf_add(records->out, digest, sizeof(digest));
		records->nr++;
	} else {
		same = matches_untracked(records, digest);
		/* The same bytes with an older index timestamp can require
		 * Git to reopen this directory and advance the timestamp. */
		if (records->check_racy && node->valid &&
		    is_racy_stat(records->check_racy, &node->stat_data))
			same = 0;
	}
	for (unsigned int i = 0; i < node->dirs_nr; i++) {
		if (node->dirs[i]->recurse && !visit_untracked(records, node->dirs[i])) {
			if (records->out)
				return 0;
			same = 0;
		}
	}
	strbuf_setlen(&records->path, len);
	if (!records->out)
		node->fastgit_verified = same;
	return same;
}

/* A change at the root often leaves hundreds of thousands of UNTR nodes
 * untouched. Only an aligned match can lend its digests in this order. */
static void remember_children(struct dir_struct *dir, const struct untracked_records *records)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	struct untracked_cache_dir *root = dir->untracked->root;

	if (records->slots || records->visited != records->nr || records->nr < 2 ||
	    dir->untracked->use_fsmonitor || dir->untracked->gitignore_invalidated)
		return;
	ALLOC_ARRAY(cache->children, root->dirs_nr);
	for (unsigned int i = 0; i < root->dirs_nr; i++) {
		struct untracked_cache_dir *child = root->dirs[i];

		if (child->recurse) {
			if (child->fastgit_seen)
				return;
			cache->children[cache->child_nr++] = child;
		}
	}
	cache->child_digests = records->saved + GIT_SHA256_RAWSZ;
	cache->child_nodes = records->nr - 1;
}

static int write_untracked(struct dir_struct *dir, struct untracked_records *records)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	struct untracked_cache_dir *root = dir->untracked->root;
	unsigned char digest[GIT_SHA256_RAWSZ];
	size_t n = 0;

	/* A parent invalidation can clear recurse. Only the exact ordered set
	 * of children skipped by reuse_subtree() can retain their records.
	 * No child walk, exclusion reset or monitor update may have changed
	 * the descendants. Recompute the root itself. */
	if (!cache->child_digests || !cache->names || cache->reused != cache->child_nr ||
	    dir->internal.visited_directories != 1 || dir->internal.fastgit_read_error ||
	    dir->untracked->gitignore_invalidated || dir->untracked->use_fsmonitor)
		goto encode;
	for (unsigned int i = 0; i < root->dirs_nr; i++) {
		struct untracked_cache_dir *child = root->dirs[i];

		if (!child->recurse)
			continue;
		if (n >= cache->child_nr || cache->children[n++] != child ||
		    !child->valid || !child->fastgit_seen || !child->fastgit_verified)
			goto encode;
	}
	if (n != cache->child_nr)
		goto encode;
	hash_untracked_node(records, root, digest);
	strbuf_add(records->out, digest, sizeof(digest));
	strbuf_add(records->out, cache->child_digests, cache->child_nodes * sizeof(digest));
	records->nr = cache->child_nodes + 1;
	cache->view.fill.untracked_copied = cache->child_nodes;
	return 1;

encode:
	return visit_untracked(records, root);
}

/* The shortest name is "a\0". A decision also needs a state and a slash. */
static uint64_t minimum_record_bytes(uint64_t names, uint64_t decisions,
				     uint64_t digests)
{
	return 2 * names + 4 * decisions + GIT_SHA256_RAWSZ * digests;
}

/* Same-build Windows payload: format plus five uint32 counts, optional
 * depth-first UNTR digests, two sorted arrays of NUL-terminated names, then
 * nested and walk decisions as sorted (result byte, directory) pairs.
 * Parse the entire record before touching either output array. */
static int restore_directory(struct dir_struct *dir, int partial, int expand)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	enum fastgit_fill_mode partial_mode = FASTGIT_DIR_PARTIAL;
	uint32_t header[6];
	const char *cursor = (const char *)cache->view.data, *end, *names;
	const char *previous = NULL;
	uint64_t total, decisions;

	cache->view.fill.mode = FASTGIT_DIR_INVALID;
	if (cache->view.len < sizeof(header) || cache->view.len > DIRECTORY_LIMIT)
		return 0;
	memcpy(header, cursor, sizeof(header));
	total = (uint64_t)header[1] + header[2];
	decisions = (uint64_t)header[3] + header[4];
	if (header[0] != DIRECTORY_FORMAT ||
	    (header[2] && (expand || (partial && !cache->matching))) ||
	    minimum_record_bytes(total, decisions, header[5]) >
		    cache->view.len - sizeof(header))
		return 0;
	end = cursor + cache->view.len;
	cursor += sizeof(header);
	if (cache->borrowed) {
		/* A clean writable view also describes the read-only walk.
		 * Only the writer ever certifies or updates its UNTR nodes. */
		if (!header[5])
			return 0;
		cursor += header[5] * GIT_SHA256_RAWSZ;
	} else if (cache->writable && dir->untracked) {
		uint64_t start = getnanotime();
		struct untracked_records records = {
			.path = STRBUF_INIT, .saved = (const unsigned char *)cursor,
			.check_racy = dir->untracked->use_fsmonitor ? NULL : cache->index,
			.nr = header[5], .rawsz = cache->index->repo->hash_algo->rawsz
		};
		struct untracked_cache_dir *root = dir->untracked->root;

		if (!records.nr) {
			cache->view.fill.mode = FASTGIT_DIR_UNTRACKED;
			return 0;
		}
		if (!visit_untracked(&records, root) || !root->valid) {
			partial = 1;
			partial_mode = FASTGIT_DIR_UNTRACKED;
		} else if (partial)
			remember_children(dir, &records);
		free(records.slots);
		strbuf_release(&records.path);
		cache->view.fill.flags |= FASTGIT_FILL_VERIFY;
		cache->view.fill.verified_nodes = records.visited;
		cache->view.fill.verify_ns = getnanotime() - start;
		cursor += records.nr * GIT_SHA256_RAWSZ;
	} else if (header[5]) {
		cache->view.fill.mode = FASTGIT_DIR_UNTRACKED;
		return 0;
	}
	/* The empty list is a usable baseline for a later single-file edit. */
	names = cursor;
	ALLOC_ARRAY(cache->names, total + 1);
	for (size_t i = 0; i < total; i++) {
		const char *name = read_name(&cursor, end);
		if (!name || (i && i != header[1] && strcmp(cache->names[i - 1], name) > 0))
			goto invalid;
		cache->names[i] = name;
	}
	/* A normal walk can stop at the first visible child. Revisit every
	 * such directory in all mode, including f/ when f is tracked. */
	if (expand && !prepare_dirty(cache, names, cursor - names, 1))
		goto invalid;
	if (partial && header[3])
		ALLOC_ARRAY(cache->old_nested, header[3]);
	for (uint32_t i = 0; i < header[3]; i++) {
		const char *name;
		int nested;
		if (cursor == end)
			goto invalid;
		nested = *cursor++;
		name = read_name(&cursor, end);
		if (!name || (nested != 0 && nested != 1) || cursor[-2] != '/' ||
		    (previous && strcmp(previous, name) >= 0))
			goto invalid;
		previous = name;
		if (partial) {
			cache->old_nested[i] = name;
			continue;
		}
		/* An external gitdir or another name of nested/.git/HEAD can
		 * change this decision without a worktree notification. */
		if (is_nested_repository(name) != nested || !fastgit_check_others) {
			cache->view.fill.mode = FASTGIT_DIR_NESTED;
			goto invalid;
		}
	}
	previous = NULL;
	if (partial && header[4])
		ALLOC_ARRAY(cache->old_checks, header[4]);
	for (uint32_t i = 0; i < header[4]; i++) {
		const char *name;
		if (cursor == end ||
		    (unsigned char)*cursor++ > (cache->scoped ? WALKED_EMPTY : path_untracked))
			goto invalid;
		name = read_name(&cursor, end);
		if (!name || cursor[-2] != '/' || (previous && strcmp(previous, name) >= 0))
			goto invalid;
		previous = name;
		if (partial)
			cache->old_checks[i] = name;
	}
	if (cursor != end)
		goto invalid;
	cache->nr = header[1];
	cache->ignored_nr = header[2];
	if (cache->borrowed)
		trace2_data_intmax("fastgit", cache->index->repo, "directory/borrowed", 1);
	if (partial) {
		cache->old_nested_nr = header[3];
		cache->old_check_nr = header[4];
		cache->view.fill.mode = partial_mode;
		return 0;
	}
	/* All nested inputs were checked above. A normal check-only walk
	 * cannot supply the contents of a directory for an all-mode walk. */
	if (expand && cache->dirty_nr)
		return 0;
	for (size_t i = 0; i < cache->nr; i++)
		restore_name(&dir->entries, &dir->nr, &dir->internal.alloc,
			     cache->names[i]);
	for (size_t i = cache->nr; i < total; i++)
		restore_name(&dir->ignored, &dir->ignored_nr, &dir->internal.ignored_alloc,
			     cache->names[i]);
	cache->view.fill.mode = FASTGIT_DIR_RESTORED;
	return 1;

invalid:
	FREE_AND_NULL(cache->names);
	string_list_clear(&cache->nested, 0);
	return 0;
}

int fastgit_directory_refreshing(struct dir_struct *dir)
{
	return dir->internal.fastgit && dir->internal.fastgit->begun &&
		dir->internal.fastgit->view.kind == FASTGIT_DIRECTORY;
}

static int can_reuse_subtrees(struct dir_struct *dir)
{
	unsigned collapse = DIR_SHOW_OTHER_DIRECTORIES | DIR_HIDE_EMPTY_DIRECTORIES;

	/* In matching mode dir.c keeps walks whose parent observes
	 * dir_state or discards children out of this path. */
	return !(dir->flags & ~(collapse | DIR_COLLECT_KILLED_ONLY)) ||
		dir->flags == DIR_SHOW_IGNORED || dir->internal.fastgit->matching;
}

static int simple_pathspec(const struct pathspec *ps)
{
	/* An exact view key already includes the ordered positive and
	 * negative patterns and their magic. A subtree is reusable only
	 * after Git has selected its current spelling under that same key. */
	return ps->nr &&
		!(ps->magic & ~(PATHSPEC_FROMTOP | PATHSPEC_LITERAL | PATHSPEC_GLOB |
				PATHSPEC_ICASE | PATHSPEC_EXCLUDE));
}

/* The common prefix can point into a longer pathspec item. Only the first
 * len bytes delimit the directory Git selected for this exact query. */
static int clean_prefix(struct fastgit_directory *cache, const char *path,
			int len, const struct pathspec *ps)
{
	const char *slash;

	/* Reusing an entire prefix needs a literal, unambiguous parent.
	 * A scoped walk can still reuse individual descendants below it. */
	if (len < 2 || path[len - 1] != '/' || !simple_pathspec(ps) ||
	    (ps->magic & (PATHSPEC_ICASE | PATHSPEC_EXCLUDE)))
		return 0;

	/* A sibling index change can turn a leading directory into a nested
	 * repository. A tracked path under the prefix keeps every ancestor
	 * tracked. Otherwise require the entire top-level tree to be clean. */
	slash = memchr(path, '/', len - 1);
	if (slash) {
		struct index_state *istate = cache->index;
		int pos = index_name_pos_sparse(istate, path, len);

		if (pos < 0)
			pos = -1 - pos;
		if ((unsigned int)pos >= istate->cache_nr ||
		    ce_namelen(istate->cache[pos]) <= (unsigned int)len ||
		    memcmp(istate->cache[pos]->name, path, len))
			len = slash - path + 1;
	}
	return clean_scope(cache, path, len) == 1;
}

struct prefetch_worker {
	pthread_t thread;
	struct fscache *cache;
	const struct fscache_path *paths;
	size_t nr;
	struct fscache_batch *batch;
	struct fscache_progress progress;
	volatile LONG *completed;
	uint64_t end;
	int share;
};

static void *prefetch_worker(void *arg)
{
	struct prefetch_worker *worker = arg;

	worker->batch = fscache_prefetch(worker->cache, worker->paths, worker->nr,
					 worker->share ? &worker->progress : NULL);
	worker->end = getnanotime();
	if (worker->completed) {
		InterlockedIncrement(worker->completed);
		SetEvent(worker->progress.event);
	}
	return NULL;
}

/* A checkpoint consists entirely of directories this standalone prefetch
 * enumerated after its own ticket. Borrowed pages and the ordinary stat
 * cache are never sources. Each complete stream resets its path prefix. */
struct listing_batch {
	struct fastgit_view *ticket;
	struct directory_pages pages;
};

static void offer_listings(struct listing_batch *batch)
{
	struct directory_pages *pages = &batch->pages;
	int accepted;

	if (!pages->saved)
		return;
	memcpy(pages->out.buf, &pages->saved, sizeof(uint32_t));
	accepted = fastgit_listing_checkpoint(batch->ticket, pages->out.buf, pages->out.len);
	trace2_data_intmax("fastgit", NULL, "directory/listings_checkpoint",
			   accepted ? pages->saved : 0);
	strbuf_reset(&pages->out);
	strbuf_reset(&pages->previous);
	pages->saved = 0;
	pages->expanded = 0;
}

static int checkpoint_page(DIR *stream, const char *path, size_t len, void *data)
{
	struct listing_batch *batch = data;
	struct directory_pages *pages = &batch->pages;
	unsigned int before = pages->saved;

	if (!pages->out.len)
		strbuf_add(&pages->out, &pages->saved, sizeof(uint32_t));
	save_page(pages, path, len, NULL, stream);
	/* A page crossing the byte limit belongs wholly to the next
	 * stream. save_page only copies a cursor, never consumes it. */
	if (before && before == pages->saved && page_path(path, len)) {
		offer_listings(batch);
		strbuf_add(&pages->out, &pages->saved, sizeof(uint32_t));
		save_page(pages, path, len, NULL, stream);
	}
	return 1;
}

struct prefetch_work {
	struct pattern_list *exclude;
	struct fastgit_view *ticket;
	struct dir_struct *walk;
	int require_clean, middle;
	size_t candidates, planned, attempted, done;
};

/* The walk owns everything reachable by a running worker, including the
 * sorted predictions. Only its thread touches the ticket and private map. */
struct fastgit_pipeline {
	struct prefetch_worker workers[16];
	struct fastgit_scan_budget budget;
	struct listing_batch batch;
	struct fscache *cache;
	struct fscache_path *paths;
	struct repository *repo;
	struct fastgit_fill *fill;
	struct prefetch_work work;
	HANDLE reader, ready;
	volatile LONG completed;
	size_t nr, started, polls, populated;
	uint64_t start, walk_start, volume;
	uint32_t bucket;
};

static size_t share_prefetch(struct fastgit_pipeline *job, int accept)
{
	struct listing_batch *batch = &job->batch;
	size_t ready = 0;

	for (size_t i = 0; i < job->started; i++) {
		struct fscache_progress *p = &job->workers[i].progress;

		fscache_visit_prefetch(job->cache, p, batch->ticket ? checkpoint_page : NULL, batch);
		ready += p->consumed;
	}
	/* A later publication cannot cross the captured watermarks. Finish
	 * the checkpoint before a cursor can be opened by this same walk. */
	if (batch->ticket)
		offer_listings(batch);
	if (accept)
		for (size_t i = 0; i < job->started; i++)
			job->populated += fscache_accept_ready(job->cache, &job->workers[i].progress);
	return ready;
}

static uint64_t join_prefetch(struct fastgit_pipeline *job, struct prefetch_work *work)
{
	uint64_t end = job->start;
	size_t attempted = 0;

	for (size_t i = 0; i < job->started; i++) {
		struct prefetch_worker *worker = job->workers + i;

		if (job->ready && job->batch.ticket) {
			HANDLE handles[] = { worker->thread.handle, job->ready };

			while (WaitForMultipleObjects(2, handles, FALSE, INFINITE) == WAIT_OBJECT_0 + 1)
				share_prefetch(job, 0);
		}
		if (pthread_join(worker->thread, NULL))
			die("unable to join directory prefetch");
		end = max(end, worker->end);
	}
	fastgit_release_workers(&job->budget);
	fastgit_end_foreground_scan(job->reader);
	if (job->ready)
		CloseHandle(job->ready);
	if (job->batch.ticket) {
		share_prefetch(job, 0);
		strbuf_release(&job->batch.pages.out);
		strbuf_release(&job->batch.pages.previous);
	}
	for (size_t i = 0; i < job->started; i++)
		work->done += fscache_accept_prefetch(job->cache, job->workers[i].batch, &attempted);
	work->attempted += attempted;
	fscache_measure_prefetch(job->cache, job->volume, job->bucket, job->paths,
				 job->nr, attempted, end - job->start);
	return end;
}

static void report_prefetch(struct repository *repo, struct fastgit_fill *fill,
			    const struct prefetch_work *work)
{
	trace2_data_intmax("fastgit", repo, "directory/prefetch_attempted", work->attempted);
	trace2_data_intmax("fastgit", repo, "directory/prefetched", work->done);
	if (work->candidates <= INT_MAX) {
		fill->flags |= FASTGIT_FILL_PREFETCH;
		fill->prefetch_candidates = work->candidates;
		fill->prefetch_planned = work->planned;
		fill->prefetch_attempted = work->attempted;
		fill->prefetched = (uint32_t)work->done;
	}
}

/* Never wait for a missing directory. Amortize the nonblocking poll and
 * let the normal opendir below handle anything not yet in the map. */
static void advance_prefetch(struct dir_struct *dir, int finish)
{
	struct fastgit_pipeline *job = dir->internal.fastgit_pipeline;
	int saved_errno = errno;
	uint64_t start;

	if (!finish) {
		if (++job->polls % 64)
			return;
		/* The last wake may have been consumed during preparation. */
		finish = (size_t)InterlockedCompareExchange(&job->completed, 0, 0) == job->started;
		if (!finish && WaitForSingleObject(job->ready, 0) != WAIT_OBJECT_0)
			return;
	}
	start = getnanotime();
	if (!finish) {
		share_prefetch(job, 1);
	} else {
		uint64_t end = join_prefetch(job, &job->work);
		uint64_t overlap = min(start, end);

		trace2_data_intmax("fastgit", job->repo, "directory/prefetch_overlap_us",
				   overlap > job->walk_start ? (overlap - job->walk_start) / 1000 : 0);
		trace2_data_intmax("fastgit", job->repo, "directory/prefetch_tail_us",
				   end > start ? (end - start) / 1000 : 0);
		report_prefetch(job->repo, job->fill, &job->work);
		free(job->paths);
		FREE_AND_NULL(dir->internal.fastgit_pipeline);
	}
	dir->internal.fastgit_untracked_ns += getnanotime() - start;
	errno = saved_errno;
}

/* Only a scheduling hint. A retry often covers different branches and
 * observes different writes from the first pass in the very same walk. */
static uint32_t prefetch_bucket(struct repository *repo, uint32_t query, int retry)
{
	const char *root = repo_get_work_tree(repo);
	const uint32_t fields[] = { root ? strhash(root) : 0, query, retry };

	return memhash(fields, sizeof(fields));
}

/* The same broad query can now need every previously unused directory.
 * Only cut speculative reads if the current command-line rules cover
 * every candidate branch. Use the groups already found when arming the
 * watches, including small groups with only the worktree watch. Bound
 * matching work and leave the full plan intact if the evidence runs out.
 * DT_DIR makes this a pure pattern lookup, without a stat or index probe. */
static int excluded_roots(struct index_state *istate, struct pattern_list *exclude,
			  const struct fscache_roots *roots)
{
	char prefix[MAX_PATH * 3 + 1];

	if (!roots->nr || roots->nr > ARRAY_SIZE(roots->paths) ||
	    exclude->use_cone_patterns || exclude->nr <= 0 ||
	    (size_t)exclude->nr > 8192 / roots->nr)
		return 0;
	for (size_t i = 0; i < roots->nr; i++) {
		const struct fscache_path *root = roots->paths + i;
		int dtype = DT_DIR;

		if (!root->len || root->len >= sizeof(prefix))
			return 0;
		memcpy(prefix, root->name, root->len);
		prefix[root->len] = 0;
		if (path_matches_pattern_list(prefix, root->len, prefix, &dtype,
					      exclude, istate) != MATCHED)
			return 0;
	}
	return 1;
}

/* After repeated use below 1/8, sample a quarter of the sorted predictions
 * across the whole tree. Keep at least one parallel batch to measure
 * recovery. These paths already carry the original branch watch slots.
 * Git opens omitted directories on demand, just as for an I/O miss. */
static size_t sample_prefetch(struct fscache_path *paths, size_t nr, uint64_t volume,
			      uint32_t bucket)
{
	size_t planned, step, rem, offset[2], first = 0, carry = 0;
	uint32_t phase;

	planned = max(FSCACHE_PREFETCH_MIN, nr / 4);
	step = nr / planned;
	rem = nr % planned;
	/* Rotate within each interval [floor(i*nr/planned), floor((i+1)*nr/planned)).
	 * A fixed stride could miss the same useful directories indefinitely.
	 * Distribute the remainder without multiplying large path counts. */
	phase = fastgit_prefetch_phase(volume, bucket);
	offset[0] = phase % step;
	offset[1] = phase % (step + 1);
	for (size_t i = 0; i < planned; i++) {
		int wider;

		carry += rem;
		wider = carry >= planned;
		if (wider)
			carry -= planned;
		paths[i] = paths[first + offset[wider]];
		first += step + wider;
	}
	return planned;
}

static struct fscache *prefetch_paths(struct index_state *istate, const struct fastgit_view *view,
				      struct fastgit_fill *fill, struct prefetch_work *work,
				      struct fscache_path *paths, size_t nr, int retry)
{
	struct fastgit_pipeline *job;
	struct fscache_roots roots;
	struct fscache *prefetch;
	size_t count, candidates = nr, stride = 0, initial = 0;
	uint64_t volume;
	uint32_t bucket, history;
	int pipeline;

	count = min(nr / FSCACHE_PREFETCH_PER_WORKER, ARRAY_SIZE(job->workers));
	/* Round a half-full second batch up on a cold ReFS status -uall.
	 * A missing tracked directory can otherwise serialize the whole walk. */
	if (count == 1 && nr % FSCACHE_PREFETCH_PER_WORKER >= FSCACHE_PREFETCH_PER_WORKER / 2 &&
	    work->require_clean && !work->middle && !retry && view && view->refs &&
	    view->kind == FASTGIT_DIRECTORY && !view->len &&
	    (fill->query & ~FASTGIT_QUERY_UNTRACKED) == FASTGIT_QUERY_PRESENT)
		count = 2;
	/* A parent batch covers at least two leaves per path. Once the
	 * minimum batch is met, use the full status budget even at its
	 * lower edge. The volume still limits concurrent walks below. */
	if (work->middle && count >= 2)
		count = 4;
	/* Preserve the existing ReFS and full-status I/O budget. Broad
	 * listing and scoped reads missed the native parallel preload. */
	if (work->require_clean || (view && view->refs) || fastgit_rebuild_bypass)
		count = min(count, 4);
	else
		count = min(count, (size_t)online_cores());
	if (count < 2)
		return NULL;
	/* Resolve lazy Windows settings on the calling thread. */
	are_long_paths_enabled();
	are_wsl_compatible_mode_bits_enabled();
	is_inside_windows_container();
	/* A fallback has either a listings ticket or no ticket at all.
	 * Neither may supply stat data, even outside a rebuild. */
	prefetch = fscache_begin_prefetch(istate, retry || !view || work->ticket ||
					  (fill->query & FASTGIT_QUERY_LISTING),
					  paths, nr, work->exclude ? &roots : NULL);
	if (!prefetch) {
		fill->flags |= FASTGIT_FILL_PREFETCH_ERROR;
		trace2_data_intmax("fastgit", istate->repo, "directory/prefetch_watch_error",
				   GetLastError());
		return NULL;
	}
	/* Checking a child leaf needs stat data, never a names-only loan. */
	if (work->middle && fscache_listing_only(prefetch)) {
		fscache_end_prefetch(prefetch, NULL, NULL);
		return NULL;
	}
	/* With no pathspec, a plain listing rejects an excluded top-level
	 * directory before descending. If the command-line rules exclude
	 * every predicted root, even a first pass or retry has no work. */
	if (!fill->pathspec_items && work->exclude &&
	    excluded_roots(istate, work->exclude, &roots)) {
		fscache_end_prefetch(prefetch, NULL, NULL);
		trace2_data_intmax("fastgit", istate->repo, "directory/prefetch_excluded", nr);
		return NULL;
	}
	if (retry) {
		fill->flags |= FASTGIT_FILL_LISTINGS_RETRY;
		trace2_data_intmax("fastgit", NULL, "directory/listings_prefetch_retry", nr);
	}
	trace2_region_enter("fastgit", "directory-prefetch", istate->repo);
	volume = fastgit_worktree_volume(view ? view->volume : 0);
	bucket = prefetch_bucket(istate->repo, fill->query, retry);
	history = fastgit_scan_cost(volume, FASTGIT_COST_PREFETCH_USED, bucket);
	trace2_data_intmax("fastgit", istate->repo, "directory/prefetch_candidates", nr);
	if (history && history <= 1001)
		trace2_data_intmax("fastgit", istate->repo, "directory/prefetch_previous_permille",
				   history - 1);
	/* Preserve the concurrency of the original batch. Cutting worker
	 * count in proportion to directory count can cost the entire saving. */
	if (fill->pathspec_items && history && history - 1 < 125 && nr > FSCACHE_PREFETCH_MIN &&
	    work->exclude && excluded_roots(istate, work->exclude, &roots))
		nr = sample_prefetch(paths, nr, volume, bucket);
	trace2_data_intmax("fastgit", istate->repo, "directory/prefetch_planned", nr);
	work->candidates += candidates;
	work->planned += nr;
	CALLOC_ARRAY(job, 1);
	job->cache = prefetch;
	job->paths = paths;
	job->nr = nr;
	job->bucket = bucket;
	job->repo = istate->repo;
	job->fill = fill;
	job->batch.ticket = work->ticket;
	job->batch.pages.limit = LISTING_CHECKPOINT_LIMIT;
	strbuf_init(&job->batch.pages.out, 0);
	strbuf_init(&job->batch.pages.previous, 0);
	job->reader = fastgit_foreground_scan(volume);
	count = fastgit_scan_workers(&job->budget, volume, count, nr < candidates);
	/* Require two full rounds for the actual worker grant. A single
	 * round has no sustained lead over the foreground walk. */
	pipeline = work->walk && !istate->sparse_index && nr == candidates &&
		nr >= 2 * count * FSCACHE_PREFETCH_BLOCK && fscache_can_overlap(prefetch);
	if (work->ticket || pipeline)
		job->ready = CreateEventW(NULL, FALSE, FALSE, NULL);
	pipeline = pipeline && job->ready;
	/* Give all workers adjacent blocks of the predicted traversal. */
	if (pipeline)
		stride = count * FSCACHE_PREFETCH_BLOCK;
	job->start = getnanotime();
	for (; job->started < count; job->started++) {
		struct prefetch_worker *worker = job->workers + job->started;
		size_t begin = nr * job->started / count;

		worker->cache = prefetch;
		worker->nr = nr * (job->started + 1) / count - begin;
		if (stride) {
			begin = job->started * FSCACHE_PREFETCH_BLOCK;
			worker->nr = nr / stride * FSCACHE_PREFETCH_BLOCK;
			if (nr % stride > begin)
				worker->nr += min(nr % stride - begin, FSCACHE_PREFETCH_BLOCK);
			worker->progress.stride = stride;
		}
		worker->paths = paths + begin;
		worker->share = !!work->ticket || pipeline;
		worker->progress.event = job->ready;
		worker->completed = pipeline ? &job->completed : NULL;
		if (pthread_create(&worker->thread, NULL, prefetch_worker, worker))
			break;
	}
	job->volume = job->started == count ? volume : 0;
	if (pipeline && job->started == count) {
		/* Git can consume a hot page much faster than a worker can
		 * enumerate it. Give the readers a lead before starting DFS.
		 * A skipped or failed read may leave the target unreachable. */
		do {
			size_t completed = InterlockedCompareExchange(&job->completed, 0, 0);

			initial = share_prefetch(job, 1);
			if (initial >= nr / 2 || completed == count)
				break;
		} while (WaitForSingleObject(job->ready, INFINITE) == WAIT_OBJECT_0);
	}
	/* Empty directories are cheap to consume and can leave Git opening
	 * the next block while a worker is still reading those same paths. */
	pipeline = pipeline && initial >= nr / 2 && job->populated >= DIV_ROUND_UP(initial, 2);
	if (!pipeline)
		join_prefetch(job, work);
	trace2_data_intmax("fastgit", istate->repo, "directory/prefetch_workers", job->started);
	trace2_region_leave("fastgit", "directory-prefetch", istate->repo);
	if (pipeline) {
		trace2_data_intmax("fastgit", job->repo, "directory/prefetch_initial", initial);
		job->work = *work;
		work->walk->internal.fastgit_pipeline = job;
	} else {
		free(job);
	}
	return prefetch;
}

struct skipped_range {
	size_t first, count;
	unsigned int scope;
};

static int prefetch_entry(const struct cache_entry *ce, int require_clean)
{
	return (!require_clean || ce_uptodate(ce)) && S_ISREG(ce->ce_mode) && !ce_stage(ce) &&
		!(ce->ce_flags & (CE_VALID | CE_SKIP_WORKTREE | CE_INTENT_TO_ADD |
				  CE_REMOVE | CE_UPDATE | CE_ADDED));
}

/* A cold UNTR walk already skips most leaves. Predict just their direct
 * parents, where checking .gitignore first needs a fresh FSCache listing.
 * Require two clean indexed children to avoid prefetching entire chains.
 * UNTR suggests groups only; every path we open comes from the index. */
static void predict_leaf_parents(struct index_state *istate,
				 const struct untracked_cache_dir *node,
				 struct strbuf *path, struct fscache_path **paths,
				 size_t *nr, size_t *alloc)
{
	size_t len = path->len;
	const struct cache_entry *ce;
	int candidate = len && node->dirs_nr >= 2 && !node->untracked_nr &&
		is_null_oid(&node->exclude_oid);

	if (!node->valid || !node->recurse || node->check_only || len >= MAX_LONG_PATH)
		return;
	for (unsigned int i = 0; i < node->dirs_nr; i++) {
		const struct untracked_cache_dir *child = node->dirs[i];

		if (!child->dirs_nr) {
			if (candidate && (!child->valid || !child->recurse || child->check_only ||
					  child->untracked_nr || !is_null_oid(&child->exclude_oid)))
				candidate = 0;
			continue;
		}
		candidate = 0;
		strbuf_addf(path, "%s/", child->name);
		predict_leaf_parents(istate, child, path, paths, nr, alloc);
		strbuf_setlen(path, len);
	}
	/* Even the shortest FileFull entries must fit in one 64 KiB page. */
	if (!candidate || node->dirs_nr > 65536 / 72)
		return;
	for (unsigned int i = 0; i < 2; i++) {
		int pos;

		strbuf_addf(path, "%s/", node->dirs[i]->name);
		pos = index_name_pos_sparse(istate, path->buf, path->len);
		if (pos >= 0 || (unsigned int)(-1 - pos) >= istate->cache_nr)
			return;
		ce = istate->cache[-1 - pos];
		if (ce_namelen(ce) <= path->len || memcmp(ce->name, path->buf, path->len) ||
		    !prefetch_entry(ce, 1))
			return;
		strbuf_setlen(path, len);
	}
	ALLOC_GROW(*paths, *nr + 1, *alloc);
	(*paths)[(*nr)++] = (struct fscache_path){ ce->name, len - 1, 0 };
}

/* Use the sorted index only to predict directories. Git still decides
 * which ones to visit and reads the ignore files during its own walk.
 * With no ticket, lend raw directory pages to this one walk only. */
static struct fscache *prefetch_directories(struct index_state *istate, const struct pathspec *ps,
					    struct fastgit_fill *fill, struct dir_struct *dir)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	struct exclude_list_group *cmd = &dir->internal.exclude_list_group[EXC_CMDL];
	const struct fastgit_view *view = cache ? &cache->view : NULL;
	struct fscache_path *paths = NULL;
	struct fscache *prefetch;
	const char *previous = "";
	size_t alloc = 0, nr = 0;
	int preload = 1, saved_errno = errno;
	int listing = !!(fill->query & FASTGIT_QUERY_LISTING);
	struct prefetch_work work = {
		.ticket = view && view->kind == FASTGIT_LISTINGS ? &cache->view : NULL,
		.require_clean = !listing && !ps->nr,
		.middle = dir->internal.fastgit_use_untracked
	};
	uint64_t start = getnanotime();

	/* A plain listing need not parse preload settings. An invalid value
	 * must not introduce a diagnostic that the builtin wouldn't emit. */
	if (!HAVE_THREADS || istate->cache_nr < 1000 || !core_fscache ||
	    (listing ? git_parse_maybe_bool(getenv("GIT_TEST_FSCACHE")) != 1 :
	     !is_fscache_enabled(".") || (!(fill->query & FASTGIT_QUERY_WRITABLE) && use_optional_locks())))
		return NULL;
	/* broad_walk() already limited the plan. An unconstrained item
	 * makes simplify_away() accept every name. */
	for (int i = 0; i < ps->nr; i++)
		if (!ps->items[i].nowildcard_len) {
			ps = NULL;
			break;
		}
	if (repo_config_get_maybe_bool(istate->repo, "core.preloadindex", &preload) < 0 ||
	    !preload)
		return NULL;
	if (work.middle) {
		struct strbuf path = STRBUF_INIT;

		predict_leaf_parents(istate, dir->untracked->root, &path, &paths, &nr, &alloc);
		strbuf_release(&path);
		goto plan;
	}
	if (listing && !(fill->query & (FASTGIT_QUERY_IGNORED | FASTGIT_QUERY_KILLED)) &&
	    cmd->nr == 1 && cmd->pl->nr)
		work.exclude = cmd->pl;
	for (unsigned int i = 0; i < istate->cache_nr; i++) {
		const struct cache_entry *ce = istate->cache[i];
		const char *p = ce->name;
		unsigned int len = ce_namelen(ce);

		/* A listing doesn't stat tracked files. Use their names only
		 * to predict directories, never as evidence of a clean file. */
		if (!prefetch_entry(ce, work.require_clean))
			continue;
		while (*p && *p == *previous) {
			p++;
			previous++;
		}
		previous = ce->name;
		for (; (p = strchr(p, '/')); p++) {
			if (ps && ps->nr && !fastgit_may_visit(ce->name, p - ce->name, ps))
				break;
			ALLOC_GROW(paths, nr + 1, alloc);
			paths[nr].name = ce->name;
			paths[nr++].len = p - ce->name;
		}
		/* FSCache always discards a prediction containing .gitignore.
		 * In index order only descendants (e.g. !src/) can follow
		 * this parent before its ignore file. Keep those predictions. */
		if (len > 11 && ce->name[len - 10] == '.' &&
		    !strcasecmp(ce->name + len - 11, "/.gitignore")) {
			size_t pos = nr;

			len -= 11;
			/* A pruned parent has no prediction to remove. Do not
			 * search back through a previous, unrelated subtree. */
			if (ps && ps->nr && !fastgit_may_visit(ce->name, len, ps))
				continue;
			while (pos && paths[pos - 1].len > len)
				pos--;
			if (pos && paths[pos - 1].len == len &&
			    !memcmp(paths[pos - 1].name, ce->name, len)) {
				MOVE_ARRAY(paths + pos - 1, paths + pos, nr - pos);
				nr--;
			}
		}
	}
plan:
	if (cache && cache->pages.ready && cache->pages.received) {
		struct directory_pages *pages = &cache->pages;
		struct fscache_path *missing;
		struct skipped_range *ranges = NULL;
		size_t skipped = 0, needed = 0, groups = 0, capacity = 0;
		unsigned int last = UINT_MAX;
		enum fscache_validity current = FSCACHE_STALE;

		/* Group the excluded predictions in place. Recheck one guard
		 * per range after the workers join, without a second pass over
		 * either the index or the hash table of received pages. */
		ALLOC_ARRAY(missing, nr);
		for (size_t i = 0; i < nr; i++) {
			const struct directory_page *page =
				find_page(pages, paths[i].name, paths[i].len + 1);

			if (page && last != page->scope) {
				last = page->scope;
				current = pages_current(pages, last, NULL);
			}
			if (!page || current == FSCACHE_STALE ||
			    (current == FSCACHE_BY_PATH &&
			     !fscache_page_disjoint(&pages->watch, last, paths[i].name, paths[i].len))) {
				missing[needed++] = paths[i];
				continue;
			}
			if (!groups || ranges[groups - 1].scope != last) {
				ALLOC_GROW(ranges, groups + 1, capacity);
				ranges[groups++] = (struct skipped_range){ skipped, 0, last };
			}
			ranges[groups - 1].count++;
			paths[skipped++] = paths[i];
		}
		prefetch = prefetch_paths(istate, view, fill, &work, missing, needed, 0);
		/* At most one extra parallel pass, only over previously omitted
		 * names whose protection expired. Its fresh watches can lend
		 * listings to opendir, never stat data to the original cache. */
		needed = 0;
		for (size_t i = 0; i < groups; i++) {
			const struct skipped_range *range = &ranges[i];

			current = pages_current(pages, range->scope, NULL);
			if (current == FSCACHE_STALE) {
				COPY_ARRAY(missing + needed, paths + range->first, range->count);
				needed += range->count;
			} else if (current == FSCACHE_BY_PATH) {
				for (size_t j = range->first; j < range->first + range->count; j++)
					if (!fscache_page_disjoint(&pages->watch, range->scope,
								   paths[j].name, paths[j].len))
						missing[needed++] = paths[j];
			}
		}
		if (needed)
			pages->retry = prefetch_paths(istate, view, fill, &work, missing, needed, 1);
		free(ranges);
		free(missing);
	} else {
		if (!work.middle && !dir->untracked)
			work.walk = dir;
		prefetch = prefetch_paths(istate, view, fill, &work, paths, nr, 0);
	}
	if (!dir->internal.fastgit_pipeline) {
		if (prefetch || (cache && cache->pages.retry))
			report_prefetch(istate->repo, fill, &work);
		free(paths);
	}
	errno = saved_errno;
	fill->prefetch_ns = getnanotime() - start;
	return prefetch;
}

/* Git has checked the root's stat and ignore rules. An invalid root never
 * reaches this point, so changed rules cannot schedule an obsolete tree. */
void fastgit_prefetch_leaf_parents(struct dir_struct *dir)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	const struct pathspec *ps = cache->parent_prefetch;
	struct fastgit_fill *fill = &cache->view.fill;

	if (!ps || !fastgit_check_others)
		return;
	cache->parent_prefetch = NULL;
	cache->prefetch = prefetch_directories(cache->index, ps, fill, dir);
	/* The delayed batch is preparation. Keep Git's root validation
	 * in the walk and charge the batch to preparation exactly once. */
	fill->prepare_ns += fill->prefetch_ns;
	cache->walk_start += fill->prefetch_ns;
}

static void finish_prefetch(struct dir_struct *dir, struct fscache *prefetch,
			    struct fscache *retry, struct fastgit_fill *fill)
{
	size_t unused = fscache_end_prefetch(prefetch, retry, fill);

	dir->internal.fastgit_listing_prefetch = NULL;
	fill->prefetch_unused = unused;
	trace2_data_intmax("fastgit", NULL, "directory/prefetch_unused", unused);
	trace2_data_intmax("fastgit", NULL, "directory/prefetch_us", fill->prefetch_ns / 1000);
}

static int can_use_untracked_leaves(struct index_state *istate)
{
	struct key_value_info info;
	const char *value;
	struct stat st;

	/* UNTR identifies the machine and worktree, but not ignoreCase.
	 * A temporary override or a newer config file can expose names
	 * without touching either the directory or its ignore rules. */
	if (!is_fscache_enabled(".") || !istate->repo->config ||
	    git_configset_get_value(istate->repo->config, "core.ignorecase", &value, &info) ||
	    (info.scope != CONFIG_SCOPE_LOCAL && info.scope != CONFIG_SCOPE_WORKTREE) ||
	    (fastgit_rebuild_key &&
	     git_config_bool("core.ignorecase", value) != repo_ignore_case(istate->repo)) ||
	    !info.filename || mingw_lstat(info.filename, &st) ||
	    st.st_mtime > istate->timestamp.sec ||
	    (st.st_mtime == istate->timestamp.sec &&
	     ST_MTIME_NSEC(st) >= istate->timestamp.nsec))
		return 0;
	/* A skipped ignore file can come from the object database even if
	 * its parent directory has not changed. */
	for (unsigned int i = 0; i < istate->cache_nr; i++) {
		const struct cache_entry *ce = istate->cache[i];
		const char *sep;

		if (!ce_skip_worktree(ce))
			continue;
		sep = find_last_dir_sep(ce->name);
		if (!strcasecmp(sep ? sep + 1 : ce->name, ".gitignore"))
			return 0;
	}
	return 1;
}

unsigned int fastgit_pathspec_flags(const struct pathspec *ps)
{
	unsigned int query = 0;

	if (ps->nr && !simple_pathspec(ps))
		query |= FASTGIT_QUERY_EXOTIC;
	if (ps->magic & PATHSPEC_EXCLUDE)
		query |= FASTGIT_QUERY_EXCLUDE;
	if (ps->magic & PATHSPEC_ICASE)
		query |= FASTGIT_QUERY_ICASE;
	if (ps->magic & PATHSPEC_GLOB || ps->has_wildcard)
		query |= FASTGIT_QUERY_GLOB;
	if (ps->magic & PATHSPEC_LITERAL)
		query |= FASTGIT_QUERY_LITERAL;
	return query;
}

static unsigned int describe_query(const struct dir_struct *dir, int len,
				   const struct pathspec *ps)
{
	unsigned int query = dir->internal.fastgit_query;

	if (!query || !ps)
		return 0;
	if (dir->untracked)
		query |= FASTGIT_QUERY_UNTRACKED;
	if (dir->flags & (DIR_SHOW_IGNORED | DIR_SHOW_IGNORED_TOO))
		query |= FASTGIT_QUERY_IGNORED;
	if (dir->flags & DIR_SHOW_IGNORED_TOO_MODE_MATCHING)
		query |= FASTGIT_QUERY_MATCHING;
	if (dir->flags & DIR_SHOW_OTHER_DIRECTORIES)
		query |= FASTGIT_QUERY_COLLAPSED;
	if (dir->flags & DIR_COLLECT_KILLED_ONLY)
		query |= FASTGIT_QUERY_KILLED;
	if (len)
		query |= FASTGIT_QUERY_PREFIX;
	return query | fastgit_pathspec_flags(ps);
}

static void finish_prepare(struct fastgit_directory *cache, uint64_t now)
{
	struct fastgit_fill *fill = &cache->view.fill;

	fill->flags |= FASTGIT_FILL_PREPARE;
	fill->prepare_ns = now - cache->view.client_start;
}

/* The exact view can be declined after Git already opened the watch.
 * Keep that uninterrupted observation, or establish a new one before
 * borrowing anything. No rule observer or stat cache is needed. */
static int begin_listings(struct dir_struct *dir, struct index_state *istate,
			  const struct pathspec *ps, struct fastgit_fill *fallback)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	struct fastgit_fill *fill;

	if (fallback->query & FASTGIT_QUERY_WRITABLE)
		return 0;
	if (!cache) {
		CALLOC_ARRAY(cache, 1);
		dir->internal.fastgit = cache;
		cache->index = istate;
		cache->listing = !!(fallback->query & FASTGIT_QUERY_LISTING);
	}
	fastgit_end_others(dir);
	if (!cache->load_start)
		cache->load_start = getnanotime();
	if (!cache->pages.watch.tree.handle)
		watch_pages(&cache->pages, istate);
	if (!cache->pages.watch.tree.handle ||
	    !fastgit_cache_begin(istate, FASTGIT_LISTINGS, NULL, 0, &cache->view, 0))
		return 0;
	cache->begun = 1;
	trace2_data_intmax("fastgit", NULL, "directory/listings_ticket", 1);
	load_pages(cache);
	FREE_AND_NULL(cache->pages.branches);
	if (!cache->pages.ready)
		fscache_close_watch(&cache->pages.watch);
	fill = &cache->view.fill;
	fill->query = fallback->query;
	fill->pathspec_items = ps->nr;
	fill->mode = FASTGIT_DIR_COLD;
	fill->fallback = fallback->fallback;
	cache->prefetch = prefetch_directories(istate, ps, fill, dir);
	dir->internal.fastgit_listing_prefetch = cache->prefetch;
	cache->hook_ns = 0;
	dir->internal.fastgit_untracked_ns = 0;
	cache->walk_start = getnanotime();
	if (dir->internal.fastgit_pipeline)
		dir->internal.fastgit_pipeline->walk_start = cache->walk_start;
	finish_prepare(cache, cache->walk_start);
	return 1;
}

int fastgit_load_directory(struct dir_struct *dir, struct index_state *istate,
			   const char *path, int len, const struct pathspec *ps,
			   struct fastgit_fill *fallback)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	struct fastgit_fill *fill;
	static const unsigned char no_ticket[sizeof(cache->view.token)];
	const unsigned normal = DIR_SHOW_OTHER_DIRECTORIES | DIR_HIDE_EMPTY_DIRECTORIES;
	const unsigned matching = DIR_SHOW_IGNORED_TOO | DIR_SHOW_IGNORED_TOO_MODE_MATCHING;
	unsigned char key[2 * GIT_SHA256_RAWSZ + sizeof(no_ticket)];
	size_t key_len = GIT_SHA256_RAWSZ;
	int partial, cold_ntfs, reuse = 0, expand = 0, preloaded = 0;
	int scoped, broad, request_listings;

	fallback->query = describe_query(dir, len, ps);
	fallback->pathspec_items = ps ? ps->nr : 0;
	/* Case folding and exclusions cannot use bytewise range estimates.
	 * Leave them on the existing wildcard paths, including RAW1 reuse. */
	scoped = fallback->pathspec_items && !len && !dir->untracked &&
		(fallback->query & FASTGIT_QUERY_PRESENT) &&
		!(fallback->query & (FASTGIT_QUERY_LISTING | FASTGIT_QUERY_ICASE | FASTGIT_QUERY_EXCLUDE)) &&
		(!dir->flags || dir->flags == matching || dir->flags == (matching | normal)) &&
		((fallback->query & FASTGIT_QUERY_WRITABLE) || !use_optional_locks()) &&
		core_fscache && is_fscache_enabled(".");
	broad = ps && !len && (cache || fastgit_rebuild_bypass) && broad_walk(istate, ps, scoped);
	/* The request bit belongs to both keys, independent of whether
	 * this process already has a local preload. */
	request_listings = broad && git_parse_maybe_bool(getenv("GIT_TEST_FSCACHE")) == 1;
	if (fastgit_rebuild_bypass || !cache || cache->unsafe || !ps) {
		fallback->fallback = cache && cache->unsafe ?
			FASTGIT_FALLBACK_UNSAFE : FASTGIT_FALLBACK_UNSUPPORTED;
		goto native;
	}
	if (cache->listing)
		cache->load_start = getnanotime();
	if (!directory_key(dir, istate, path, len, ps, dir->flags,
			   cache->writable && dir->untracked, request_listings, key)) {
		fallback->fallback = FASTGIT_FALLBACK_UNSUPPORTED;
		goto unavailable;
	}
	/* Ask for a second key in the same observation. Both hashes must
	 * include exactly the same global ignore inputs. */
	if (!cache->listing && !cache->writable && !len && !ps->nr) {
		/* An explicit -uall can bypass an otherwise active normal UNTR. */
		expand = !dir->flags && !dir->untracked && istate->untracked &&
			istate->untracked->dir_flags == normal &&
			!git_env_bool("GIT_DISABLE_UNTRACKED_CACHE", 0);
		if ((dir->untracked || expand) && should_write_untracked_cache(istate) &&
		    directory_key(dir, istate, path, len, ps, expand ? normal : dir->flags,
				  1, request_listings, key + key_len))
			key_len = 2 * GIT_SHA256_RAWSZ;
	}
	strbuf_reset(&cache->inputs);
	/* Git can always use its own preload. Publishing from that listing
	 * requires uninterrupted observation from before the workers ran. */
	if (!cache->listing && !len && !ps->nr)
		preloaded = fastgit_take_preload_fscache(istate, key + key_len);
	/* Cover the transfer and the subsequent walk without a gap. The
	 * daemon has already fenced everything through Begin. */
	if ((key[0] & LISTING_KEY) && !preloaded && !fastgit_rebuild_key)
		watch_pages(&cache->pages, istate);
	if ((preloaded && !memcmp(key + key_len, no_ticket, sizeof(no_ticket))) ||
	    !fastgit_cache_begin(istate, FASTGIT_DIRECTORY, key,
				 key_len + (preloaded ? sizeof(no_ticket) : 0), &cache->view, 0)) {
		fallback->fallback = FASTGIT_FALLBACK_UNAVAILABLE;
		if (fastgit_rebuild_bypass)
			goto native;
		if (preloaded)
			trace2_data_intmax("fastgit", istate->repo, "directory/preload_local", 1);
		goto unavailable;
	}
	cache->begun = 1;
	cache->borrowed = !memcmp(cache->view.token, no_ticket, sizeof(no_ticket));
	/* load_pages can turn a RAW1 hit into a miss and retire the watch.
	 * Only a successful worktree volume check clears listing_index. */
	cold_ntfs = cache->pages.watch.tree.handle && !cache->pages.watch.listing_index &&
		!cache->view.refs && !cache->view.hit && !cache->view.len;
	load_pages(cache);
	FREE_AND_NULL(cache->pages.branches);
	if (!cache->pages.ready)
		fscache_close_watch(&cache->pages.watch);
	cache->pages.capture = !cache->view.hit && !cache->borrowed && (key[0] & LISTING_KEY);
	fill = &cache->view.fill;
	fill->query = fallback->query;
	fill->pathspec_items = ps->nr;
	fill->mode = cache->view.hit ? FASTGIT_DIR_SCOPE : FASTGIT_DIR_COLD;
	if (preloaded)
		fill->flags |= FASTGIT_FILL_PRELOADED;
	cache->matching = (dir->flags == matching || dir->flags == (matching | normal)) &&
		(!ps->nr || simple_pathspec(ps));
	cache->scoped = cache->matching ||
		((!dir->flags || dir->flags == normal) && simple_pathspec(ps));
	cache->reuse_walks = cache->scoped || (!len && !ps->nr);
	if (preloaded)
		trace2_data_intmax("fastgit", istate->repo, "directory/preload_fscache", 1);
	else
		flush_fscache();
	invalidate_lstat_cache();
	fastgit_begin_others(dir);
	partial = cache->view.dirty_len != 0;
	if (cache->borrowed && (key_len != 2 * GIT_SHA256_RAWSZ || !cache->view.hit || partial)) {
		fill->fallback = FASTGIT_FALLBACK_BORROWED;
		goto reread;
	}
	if (!cache->view.hit)
		fill->fallback = FASTGIT_FALLBACK_COLD;
	else if (partial) {
		if (!can_reuse_subtrees(dir))
			fill->fallback = FASTGIT_FALLBACK_DISPLAY;
		else if (!len && !cache->reuse_walks)
			fill->fallback = simple_pathspec(ps) ?
				FASTGIT_FALLBACK_DISPLAY : FASTGIT_FALLBACK_PATHSPEC;
		else if (!prepare_dirty(cache, cache->view.dirty, cache->view.dirty_len, 0))
			fill->fallback = FASTGIT_FALLBACK_DIRTY;
		else if (len && clean_prefix(cache, path, len, ps))
			partial = 0;
		else if (cache->reuse_walks)
			reuse = 1;
		else
			fill->fallback = FASTGIT_FALLBACK_PREFIX;
	}
	if (cache->view.hit && (!partial || reuse) &&
	    restore_directory(dir, partial, cache->borrowed && expand)) {
		fastgit_end_others(dir);
		finish_prepare(cache, getnanotime());
		trace2_data_intmax("fastgit", istate->repo, "directory/hit", 1);
		if (cache->view.dirty_len) {
			/* Retire disjoint paths without losing changes that arrived
			 * since begin. The daemon keeps the existing rule evidence. */
			int ok = fastgit_cache_publish(&cache->view, cache->view.data,
						       cache->view.len, NULL, 0);
			trace2_data_intmax("fastgit", istate->repo, "directory/published", ok);
		}
		return 1;
	}
	switch (fill->mode) {
	case FASTGIT_DIR_INVALID: fill->fallback = FASTGIT_FALLBACK_INVALID; break;
	case FASTGIT_DIR_UNTRACKED: fill->fallback = FASTGIT_FALLBACK_UNTRACKED; break;
	case FASTGIT_DIR_NESTED: fill->fallback = FASTGIT_FALLBACK_NESTED; break;
	}
reread:
	/* Recover a cold view during Git's own UNTR walk. Pre-enumerating
	 * every tracked directory here would defeat the leaf checks. A
	 * partial hit still uses the daemon's verified subtree decisions. */
	if (!cache->view.hit && !cache->listing && !len && !ps->nr &&
	    dir->untracked && dir->untracked->root->dirs_nr &&
	    can_use_untracked_leaves(istate)) {
		dir->internal.fastgit_use_untracked = 1;
		dir->internal.fastgit_native_untracked = preloaded && !dir->untracked->use_fsmonitor;
		if (cold_ntfs && !cache->borrowed && !partial && !cache->writable &&
		    !dir->flags && !preloaded && !istate->sparse_index &&
		    !dir->untracked->use_fsmonitor && !dir->untracked->fsmonitor_gap &&
		    !istate->fsmonitor_last_update && !fastgit_native_preload(istate) &&
		    fsm_settings__get_mode(istate->repo) == FSMONITOR_MODE_DISABLED)
			cache->parent_prefetch = ps;
		goto walk;
	}
	if (dir->untracked && !cache->writable)
		dir->untracked = NULL;
	/* Switching between normal and all can replace UNTR with an empty
	 * root even on a daemon hit. Git must populate the new nodes itself.
	 * A matching glob also walks indexed directories even if none of
	 * their files matched preload. Git still decides which ignored
	 * directories to descend into and which to report as a unit. */
	if (!fastgit_rebuild_key && !preloaded && broad &&
	    (!(dir->flags & DIR_SHOW_IGNORED_TOO) || cache->matching) &&
	    (dir->untracked ?
	     !dir->untracked->root->valid && !dir->untracked->root->dirs_nr :
	     !cache->view.hit || (cache->borrowed && !cache->names))) {
		cache->prefetch = prefetch_directories(istate, ps, fill, dir);
		if (fscache_listing_only(cache->prefetch))
			dir->internal.fastgit_listing_prefetch = cache->prefetch;
	}
walk:
	/* Only the caller's recursive walk and sorting can be Git time.
	 * A batch deferred until root validation adjusts both clocks. */
	cache->hook_ns = 0;
	dir->internal.fastgit_untracked_ns = 0;
	cache->walk_start = getnanotime();
	if (dir->internal.fastgit_pipeline)
		dir->internal.fastgit_pipeline->walk_start = cache->walk_start;
	finish_prepare(cache, cache->walk_start);
	return 0;

unavailable:
	/* The fallback walk is Git's. The failed lookup can include a pipe
	 * timeout and still belongs to the outer listing's FastGit time. */
	if (cache->listing)
		fastgit_charge_listing(istate, getnanotime() - cache->load_start);

native:
	/* A worker without a ticket has no consumer for its walk. */
	if (fastgit_rebuild_key)
		return 1;
	if (fastgit_rebuild_bypass)
		fallback->fallback = FASTGIT_FALLBACK_REBUILD;
	if (dir->untracked && (cache || fastgit_rebuild_bypass || fastgit_direct_stat(istate))) {
		if (dir->untracked->use_fsmonitor) {
			/* Do not re-enable stale bits ignored during refresh. */
			dir->untracked = NULL;
		} else {
			/* Keep the UNTR reconciliation inside this one native walk.
			 * No Begin, observer, rule collection or publication. */
			if (!cache)
				CALLOC_ARRAY(dir->internal.fastgit, 1);
			if (can_use_untracked_leaves(istate)) {
				dir->internal.fastgit_use_untracked = 1;
				dir->internal.fastgit_native_untracked =
					preloaded || fastgit_native_preload(istate);
			}
		}
	} else if (fastgit_rebuild_bypass || fallback->fallback == FASTGIT_FALLBACK_UNAVAILABLE) {
		unsigned int query = fallback->query;
		int listing = ps && fastgit_rebuild_bypass && ((query & FASTGIT_QUERY_LISTING) ||
			((query & FASTGIT_QUERY_MATCHING) && ps->has_wildcard));
		/* A tracked hit or direct preload can leave every directory
		 * cold. A merged full native preload already warmed its parents.
		 * A scoped preload may have matched none of the visited names. */
		int status = ps && !ps->nr && (query == FASTGIT_QUERY_PRESENT ||
			query == (FASTGIT_QUERY_PRESENT | FASTGIT_QUERY_COLLAPSED)) &&
			!preloaded && !fastgit_native_preload(istate) &&
			!use_optional_locks() && is_fscache_enabled(".");

		/* Without a valid observation use the same standalone prefetch
		 * locally. It cannot seed another command or Git's stat cache. */
		if (broad && (listing || status || scoped) &&
		    !repo_config_values(istate->repo)->apply_sparse_checkout) {
			if (request_listings && begin_listings(dir, istate, ps, fallback))
				return 0;
			fastgit_clear_directory(dir);
			dir->internal.fastgit_listing_prefetch =
				prefetch_directories(istate, ps, fallback, dir);
			if (fallback->prefetch_ns) {
				fallback->flags |= FASTGIT_FILL_PREPARE;
				fallback->prepare_ns = fallback->prefetch_ns;
			}
		} else
			fastgit_clear_directory(dir);
	}
	if (fallback->query)
		fallback->client_ns = getnanotime();
	if (dir->internal.fastgit_pipeline)
		dir->internal.fastgit_pipeline->walk_start = fallback->client_ns;
	return 0;
}

/* A folded directory stops at the first visible child. Do not throw
 * away previously checked, untouched siblings when that child appears:
 * deleting it would otherwise cause a full walk of an ignored tree.
 * Keep only negative checks without an external nested-repository input.
 * Fresh decisions always supersede older ones, including ambiguous runs. */
static void store_checks(struct fastgit_directory *cache, struct strbuf *data,
			 uint32_t *header)
{
	size_t i = 0, j = 0;
	size_t old_nr = cache->dirty_nr ? cache->old_check_nr : 0;
	const char *stopped = NULL;

	while (i < cache->checked.nr || j < old_nr) {
		const struct string_list_item *item = i < cache->checked.nr ?
			&cache->checked.items[i] : NULL;
		const char *old = j < old_nr ? cache->old_checks[j] : NULL;
		int cmp = !item ? -1 : !old ? 1 : strcmp(old, item->string);
		const char *name;
		int state;
		size_t len;

		if (cmp < 0) {
			size_t nested;

			j++;
			if (!stopped || !starts_with(old, stopped) ||
			    !negative_check(decision(old)) ||
			    clean_scope(cache, old, strlen(old)) != 1)
				continue;
			nested = first_name(cache->old_nested, cache->old_nested_nr, old);
			if (nested < cache->old_nested_nr && starts_with(cache->old_nested[nested], old))
				continue;
			name = old;
			state = decision(old);
		} else {
			if (!cmp)
				j++;
			name = item->string;
			state = (intptr_t)item->util;
			i++;
			if ((i > 1 && !strcmp(name, item[-1].string)) ||
			    (i < cache->checked.nr && !strcmp(name, item[1].string)))
				continue;
			/* A formerly empty scoped walk need not have checked
			 * all the children of a newly folded directory. */
			if (!cmp && decision(old) != WALKED_EMPTY && state == path_untracked &&
			    (!stopped || !starts_with(name, stopped)) &&
			    !clean_scope(cache, name, strlen(name)))
				stopped = name;
		}
		len = strlen(name) + 1;
		if (len + 1 > DIRECTORY_LIMIT - data->len)
			break;
		strbuf_addch(data, state);
		strbuf_add(data, name, len);
		header[4]++;
	}
}

/* A helper can reuse most UNTR leaves without reopening them. Its own
 * observed preload may have a much larger set of complete listings.
 * Keep one front-coded stream intact and always leave room for the
 * exact directory result, the RAW1 header and the page count. */
static void prefer_preload_pages(struct dir_struct *dir, struct fastgit_directory *cache,
				 size_t exact)
{
	struct directory_pages *pages = &cache->pages;
	struct strbuf raw = STRBUF_INIT;
	size_t limit;
	unsigned int nr;

	if (!fastgit_rebuild_key || !fastgit_rebuild_key[0] || !cache->view.refs ||
	    !(cache->view.fill.flags & FASTGIT_FILL_PRELOADED) ||
	    !pages->capture || pages->received || cache->listing || cache->writable ||
	    dir->flags || !dir->internal.fastgit_native_untracked ||
	    dir->internal.fastgit_leaf_hits < FSCACHE_PREFETCH_MIN ||
	    dir->internal.fastgit_leaf_hits <= dir->internal.visited_directories / 2 ||
	    exact >= DIRECTORY_LIMIT - 4 * sizeof(uint32_t))
		return;
	limit = min(128ULL * cache->index->cache_nr,
		    DIRECTORY_LIMIT - exact - 3 * sizeof(uint32_t));
	nr = fastgit_preload_pages(&raw, limit);
	if (nr >= FSCACHE_PREFETCH_MIN && nr > 2ULL * pages->saved) {
		/* store_pages writes the count itself. */
		strbuf_remove(&raw, 0, sizeof(uint32_t));
		strbuf_swap(&pages->out, &raw);
		pages->saved = nr;
	}
	strbuf_release(&raw);
}

/* Keep the exact record intact. Only when the combined frame exceeds
 * the transfer budget, find the last complete page that fits. These are
 * our own freshly encoded records, not untrusted wire input. */
static void store_pages(struct directory_pages *pages, struct strbuf *data)
{
	struct strbuf *out = &pages->out;
	uint32_t nr = pages->saved;
	uint32_t frame[] = { LISTING_FORMAT, data->len, 0 };
	size_t prefix = data->len + sizeof(frame) + sizeof(nr);

	if (nr <= pages->received || prefix >= DIRECTORY_LIMIT)
		return;
	if (out->len > DIRECTORY_LIMIT - prefix) {
		const char *p = out->buf, *limit = p + DIRECTORY_LIMIT - prefix;
		size_t bytes = 0;

		nr = 0;
		while (p < limit) {
			p += sizeof(uint16_t);
			p += strlen(p) + 1;
			while (*p)
				p += strlen(p) + 1;
			if (++p > limit)
				break;
			bytes = p - out->buf;
			nr++;
		}
		if (nr <= pages->received)
			return;
		strbuf_setlen(out, bytes);
	}
	frame[2] = sizeof(nr) + out->len;
	strbuf_insert(data, 0, frame, sizeof(frame));
	strbuf_add(data, &nr, sizeof(nr));
	/* Grow the larger buffer and release the other before IPC. */
	if (out->len > data->len) {
		strbuf_insert(out, 0, data->buf, data->len);
		strbuf_swap(out, data);
	} else {
		strbuf_addbuf(data, out);
	}
	strbuf_release(out);
	trace2_data_intmax("fastgit", NULL, "directory/listings_saved", nr);
	trace2_data_intmax("fastgit", NULL, "directory/listings_bytes", frame[2]);
}

void fastgit_store_directory(struct dir_struct *dir)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	struct fastgit_fill *fill;
	struct strbuf data = STRBUF_INIT;
	uint32_t header[6];
	uint64_t total, walk, hooks, encode;
	int published;

	if (dir->internal.fastgit_pipeline)
		advance_prefetch(dir, 1);
	if (!cache || !cache->begun)
		return;
	walk = getnanotime() - cache->walk_start;
	hooks = cache->hook_ns + dir->internal.fastgit_untracked_ns;
	fill = &cache->view.fill;
	if (hooks <= walk) {
		fill->flags |= FASTGIT_FILL_WALK | FASTGIT_FILL_HOOKS;
		fill->git_ns = walk - hooks;
		fill->hooks_ns = hooks;
	}
	fill->checked = dir->internal.visited_directories;
	fill->reused = cache->reused;
	fill->reused_checks = cache->reused_checks;
	fastgit_end_others(dir);
	if (cache->prefetch || cache->pages.retry) {
		finish_prefetch(dir, cache->prefetch, cache->pages.retry, fill);
		cache->prefetch = NULL;
		cache->pages.retry = NULL;
	}
	trace2_data_intmax("fastgit", NULL, "directory/reused", cache->reused);
	trace2_data_intmax("fastgit", NULL, "directory/checks", cache->reused_checks);
	if (cache->pages.received) {
		LONG error;

		fill->flags |= FASTGIT_FILL_LISTINGS;
		fill->listings_covered = cache->pages.covered;
		fill->listings_scopes = cache->pages.watch.scope_nr;
		fill->listings_invalidated = fscache_invalidated_scopes(&cache->pages.watch);
		fill->listings_expired = cache->pages.expired;
		fill->listings_rechecked = cache->pages.watch.rechecked <= INT_MAX ?
			(uint32_t)cache->pages.watch.rechecked : UINT32_MAX;
		if (cache->pages.watch.tree.stopped)
			fill->flags |= FASTGIT_FILL_LISTINGS_CHANGED;
		if (cache->pages.scoped_used)
			fill->flags |= FASTGIT_FILL_LISTINGS_SCOPED;
		trace2_data_intmax("fastgit", NULL, "directory/listings_scoped_used",
				   cache->pages.scoped_used);
		trace2_data_intmax("fastgit", NULL, "directory/listings_covered", fill->listings_covered);
		trace2_data_intmax("fastgit", NULL, "directory/listings_expired", fill->listings_expired);
		trace2_data_intmax("fastgit", NULL, "directory/listings_invalidated", fill->listings_invalidated);
		trace2_data_intmax("fastgit", NULL, "directory/listings_subscopes", cache->pages.watch.subscopes);
		trace2_data_intmax("fastgit", NULL, "directory/listings_rechecked", cache->pages.watch.rechecked);
		trace2_data_intmax("fastgit", NULL, "directory/listings_child_probes",
				   cache->pages.watch.child_probes);
		fill->reused = cache->pages.received;
		fill->reused_checks = cache->pages.reused;
		error = fscache_close_watch(&cache->pages.watch);
		if (error > 0)
			trace2_data_intmax("fastgit", NULL, "directory/listings_watch_error", error);
	}
	if (cache->pages.capture || cache->view.kind == FASTGIT_LISTINGS)
		trace2_data_intmax("fastgit", NULL, "directory/listings_reused", cache->pages.reused);
	if (cache->view.kind == FASTGIT_LISTINGS)
		return;
	if (dir->internal.fastgit_use_untracked) {
		fill->flags |= FASTGIT_FILL_UNTRACKED;
		fill->untracked_candidates = dir->internal.fastgit_leaf_candidates;
		fill->untracked_hits = dir->internal.fastgit_leaf_hits;
		if (dir->internal.fastgit_native_untracked) {
			fill->flags |= FASTGIT_FILL_NATIVE_UNTRACKED;
			fill->untracked_nodes = dir->internal.fastgit_untracked_nodes;
			trace2_data_intmax("fastgit", NULL, "directory/untracked_nodes",
					   dir->internal.fastgit_untracked_nodes);
		}
		trace2_data_intmax("fastgit", NULL, "directory/untracked_candidates",
				   dir->internal.fastgit_leaf_candidates);
		trace2_data_intmax("fastgit", NULL, "directory/untracked_cache",
				   dir->internal.fastgit_leaf_hits);
	}
	if (cache->borrowed || cache->unsafe || !dir->internal.visited_directories ||
	    dir->nr < 0 || dir->ignored_nr < 0 || cache->nested.nr > UINT32_MAX)
		goto abandon;
	encode = getnanotime();
	total = (uint64_t)dir->nr + dir->ignored_nr;
	if (minimum_record_bytes(total, cache->nested.nr, 0) >
	    DIRECTORY_LIMIT - sizeof(header))
		goto abandon;

	header[0] = DIRECTORY_FORMAT;
	header[1] = dir->nr;
	header[2] = dir->ignored_nr;
	header[3] = cache->nested.nr;
	header[4] = 0;
	header[5] = 0;
	strbuf_add(&data, header, sizeof(header));
	string_list_sort(&cache->checked);
	if (cache->writable && dir->untracked) {
		uint64_t writing = getnanotime();
		struct untracked_records records = {
			.path = STRBUF_INIT, .out = &data,
			.rawsz = cache->index->repo->hash_algo->rawsz
		};
		int ok = write_untracked(dir, &records);

		strbuf_release(&records.path);
		if (!ok)
			goto abandon;
		header[5] = records.nr;
		fill->flags |= FASTGIT_FILL_WRITE;
		fill->encoded_nodes = records.nr;
		fill->write_ns = getnanotime() - writing;
	}
	for (size_t i = 0; i < total; i++) {
		const struct dir_entry *ent = i < header[1] ?
			dir->entries[i] : dir->ignored[i - header[1]];
		if (ent->len >= DIRECTORY_LIMIT - data.len)
			goto abandon;
		strbuf_add(&data, ent->name, ent->len + 1);
	}
	for (size_t i = 0; i < cache->nested.nr; i++) {
		struct string_list_item *item = &cache->nested.items[i];
		size_t len = strlen(item->string) + 1;
		if (len + 1 > DIRECTORY_LIMIT - data.len)
			goto abandon;
		strbuf_addch(&data, (intptr_t)item->util - 1);
		strbuf_add(&data, item->string, len);
	}
	store_checks(cache, &data, header);
	memcpy(data.buf, header, sizeof(header));
	prefer_preload_pages(dir, cache, data.len);
	store_pages(&cache->pages, &data);
	fill->flags |= FASTGIT_FILL_ENCODE;
	fill->encode_ns = getnanotime() - encode;
	published = fastgit_cache_publish(&cache->view, data.buf, data.len,
					  cache->inputs.buf, cache->inputs.len);
	trace2_data_intmax("fastgit", NULL, "directory/published", published);
	strbuf_release(&data);
	return;

abandon:
	if (cache->unsafe)
		fill->fallback = FASTGIT_FALLBACK_UNSAFE;
	else if (cache->borrowed)
		fill->fallback = FASTGIT_FALLBACK_BORROWED;
	strbuf_release(&data);
}

/* Both native fallbacks and clean hits can finish without a Publish.
 * Keep the query and its own durations on the exit sample either way. */
void fastgit_finish_directory(struct dir_struct *dir, int restored, struct fastgit_fill *fallback)
{
	struct fastgit_directory *cache = dir->internal.fastgit;
	struct fastgit_fill *fill = fallback;

	if (cache && cache->begun) {
		fill = &cache->view.fill;
		if (!fill->client_ns)
			fill->client_ns = getnanotime() - cache->view.client_start;
	} else if (fill->query && fill->client_ns) {
		fill->client_ns = getnanotime() - fill->client_ns;
		if (dir->internal.fastgit_untracked_ns <= fill->client_ns) {
			fill->flags |= FASTGIT_FILL_WALK | FASTGIT_FILL_HOOKS;
			fill->hooks_ns = dir->internal.fastgit_untracked_ns;
			fill->git_ns = fill->client_ns - fill->hooks_ns;
		}
		if (dir->internal.fastgit_listing_prefetch)
			finish_prefetch(dir, dir->internal.fastgit_listing_prefetch, NULL, fill);
		fill->client_ns += fill->prepare_ns;
	}
	if (trace2_is_enabled() && fill->query) {
		trace2_data_intmax("fastgit", NULL, "directory/fallback", fill->fallback);
		if (fill->flags & FASTGIT_FILL_PREPARE)
			trace2_data_intmax("fastgit", NULL, "directory/prepare_us", fill->prepare_ns / 1000);
		if (fill->flags & FASTGIT_FILL_VERIFY) {
			trace2_data_intmax("fastgit", NULL, "directory/untracked_verify_us", fill->verify_ns / 1000);
			trace2_data_intmax("fastgit", NULL, "directory/untracked_verified", fill->verified_nodes);
		}
		if (fill->flags & FASTGIT_FILL_HOOKS)
			trace2_data_intmax("fastgit", NULL, "directory/hooks_us", fill->hooks_ns / 1000);
		if (fill->flags & FASTGIT_FILL_ENCODE)
			trace2_data_intmax("fastgit", NULL, "directory/encode_us", fill->encode_ns / 1000);
		if (fill->flags & FASTGIT_FILL_WRITE) {
			trace2_data_intmax("fastgit", NULL, "directory/untracked_encode_us", fill->write_ns / 1000);
			trace2_data_intmax("fastgit", NULL, "directory/untracked_encoded", fill->encoded_nodes);
			trace2_data_intmax("fastgit", NULL, "directory/untracked_copied", fill->untracked_copied);
		}
	}
	fastgit_note_directory(dir->internal.visited_directories, restored, fill);
	fastgit_clear_directory(dir);
}
