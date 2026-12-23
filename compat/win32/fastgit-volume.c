#include "../../git-compat-util.h"
#include "../../trace2.h"
#include "fastgit.h"
#include <sddl.h>

/*
 * Page-file backed, kept alive between commands by Service.KeepScanHints.
 * No paths, identities of files, cache results or publication rights live
 * here. A lost update or an unavailable mapping only changes the cost of
 * doing the scan. Only the coordinating thread accesses this process's
 * view, once per large batch, never from the per-entry loop.
 */
#define VOLUME_BYTES (16 * 1024)
#define MAX_AGE_SECONDS 300
#define BUCKET_BITS 7
#define STABLE (1u << 31)

struct scan_cost {
	uint64_t observed, estimate;
};

struct volume_hints {
	uint64_t lanes[2][256];
	uint32_t sequence;
	struct scan_cost cost[FASTGIT_COST_DEFERRED + 1][1 << BUCKET_BITS];
	uint32_t phase[1 << BUCKET_BITS];
};

static struct volume_hints *hints;
static uint64_t mapped_volume;
static HANDLE mapping;
static char volume_name[240];

uint64_t fastgit_worktree_volume(uint64_t volume)
{
	if (!volume) {
		/* A rebuild bypass has no reply. Use the directory Git is
		 * scanning, never the possibly remote linked-worktree index. */
		FILE_ID_INFO id;
		int saved_errno = errno;

		if (fastgit_index_parent_id(".", 1, &id, NULL))
			volume = id.VolumeSerialNumber;
		errno = saved_errno;
	}
	return volume;
}

static void unmap_hints(void)
{
	if (hints)
		UnmapViewOfFile(hints);
	CloseHandle(mapping);
	hints = NULL;
}

static int map_hints(uint64_t volume)
{
	struct {
		TOKEN_USER user;
		unsigned char data[SECURITY_MAX_SID_SIZE];
	} info;
	HANDLE token;
	DWORD size;
	char *sid;
	int ok;

	(void)BUILD_ASSERT_OR_ZERO(sizeof(*hints) <= VOLUME_BYTES);
	if (!volume || mapped_volume)
		return hints && mapped_volume == volume;
	mapped_volume = volume;
	if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
		return 0;
	ok = GetTokenInformation(token, TokenUser, &info, sizeof(info), &size);
	CloseHandle(token);
	if (!ok || !ConvertSidToStringSidA(info.user.User.Sid, &sid))
		return 0;
	xsnprintf(volume_name, sizeof(volume_name), "Local\\FastGit.volume.v1.%016" PRIX64 ".%s",
		  volume, sid);
	LocalFree(sid);
	mapping = CreateFileMappingA(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0,
				     VOLUME_BYTES, volume_name);
	if (!mapping)
		return 0;
	hints = MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, VOLUME_BYTES);
	if (!hints || atexit(unmap_hints)) {
		unmap_hints();
		return 0;
	}
	return 1;
}

static uint32_t now_seconds(void)
{
	return (uint32_t)(GetTickCount64() / 1000);
}

/* Only the owner holds this event. A killed reader's lanes can be
 * reclaimed immediately without interpreting a possibly recycled PID.
 * Also expire suspended owners. Late releases compare the entire ticket. */
static int active_scan(uint64_t ticket)
{
	char name[MAX_PATH];
	HANDLE owner;

	if (now_seconds() - (uint32_t)(ticket >> 32) >= MAX_AGE_SECONDS)
		return 0;
	xsnprintf(name, sizeof(name), "%s.%016" PRIX64, volume_name, ticket);
	owner = OpenEventA(SYNCHRONIZE, FALSE, name);
	if (!owner)
		return GetLastError() != ERROR_FILE_NOT_FOUND;
	CloseHandle(owner);
	return 1;
}

struct scan_pressure {
	uint64_t first, checked;
	unsigned int occupied;
	int live, multiple;
};

/* Several lanes can belong to the same scan. Check the first owner
 * again before treating a successor as a concurrent second owner. */
static int observe_lane(struct scan_pressure *pressure, uint64_t ticket)
{
	if (!ticket)
		return 0;
	if (ticket != pressure->checked) {
		pressure->checked = ticket;
		pressure->live = active_scan(ticket);
	}
	if (!pressure->live)
		return 0;
	if (!pressure->first) {
		pressure->first = ticket;
	} else if (!pressure->multiple && pressure->first != ticket) {
		if (active_scan(pressure->first)) {
			pressure->multiple = 1;
		} else {
			pressure->first = ticket;
			pressure->occupied = 0;
		}
	}
	pressure->occupied++;
	return 1;
}

/* A late starter cannot grow when its peers finish. Leave the first
 * pair at full speed and retain at least half of each later scan. */
static unsigned int worker_target(unsigned int requested, const struct scan_pressure *pressure)
{
	unsigned int occupied = pressure->occupied;
	unsigned int reduction = fastgit_rebuild_key ? occupied / 4 : DIV_ROUND_UP(occupied, 4);
	unsigned int minimum = max(2u, DIV_ROUND_UP(requested, 2));

	if (!pressure->multiple || requested < 2)
		return requested;
	return requested - min(reduction, requested - minimum);
}

static unsigned int reserve_workers(struct fastgit_scan_budget *budget,
				    unsigned int requested, int can_limit)
{
	struct scan_pressure pressure = { 0 };
	char name[MAX_PATH];
	unsigned int available[ARRAY_SIZE(hints->lanes[0])], nr = 0;
	unsigned int target, acquired = 1;

	/* Background workers already yield to a foreground event. Charging
	 * their lanes against readers too would slow both sides. */
	budget->lanes = hints->lanes[!!fastgit_rebuild_key];
	budget->ticket = (uint64_t)now_seconds() << 32 |
		__atomic_add_fetch(&hints->sequence, 1, __ATOMIC_RELAXED);
	xsnprintf(name, sizeof(name), "%s.%016" PRIX64, volume_name, budget->ticket);
	budget->owner = CreateEventA(NULL, TRUE, FALSE, name);
	if (!budget->owner)
		return requested;
	if (GetLastError() == ERROR_ALREADY_EXISTS || !budget->ticket) {
		CloseHandle(budget->owner);
		budget->owner = NULL;
		return requested;
	}

	/* Even the extra workers guaranteed to a late reader share the
	 * table. If the first scan finishes, a third reader still sees
	 * the second. Keep the original parallelism on an idle volume. */
	for (unsigned int i = 0; i < ARRAY_SIZE(available); i++) {
		uint64_t *lane = budget->lanes + i;
		uint64_t old = __atomic_load_n(lane, __ATOMIC_RELAXED);

		if (observe_lane(&pressure, old))
			continue;
		if (!old || __atomic_compare_exchange_n(lane, &old, 0, 0,
							__ATOMIC_RELAXED, __ATOMIC_RELAXED))
			available[nr++] = i;
		else
			observe_lane(&pressure, old);
	}
	/* Register all scans, including required reads. Concurrency alone
	 * does not mean that doing necessary work serially is cheaper. */
	target = can_limit ? worker_target(requested, &pressure) : requested;
	/* Competing starters try the same free lanes in order. Losing a
	 * race counts just like observing a busy lane, never a wait. */
	for (unsigned int i = 0; i < nr && acquired < target; i++) {
		uint64_t *lane = budget->lanes + available[i];
		uint64_t old = 0;

		if (__atomic_compare_exchange_n(lane, &old, budget->ticket, 0,
						__ATOMIC_RELAXED, __ATOMIC_RELAXED)) {
			acquired++;
			budget->nr = available[i] + 1;
		} else if (observe_lane(&pressure, old) && can_limit) {
			/* A second peer can appear after we already own lanes. */
			target = max(acquired, worker_target(requested, &pressure));
		}
	}
	budget->contended = !!pressure.occupied;
	/* An earlier helper affects foreground timing even when it yields.
	 * Older helpers with no extra workers hold no lanes to observe. */
	if (!fastgit_rebuild_key && !budget->contended) {
		for (unsigned int i = 0; i < ARRAY_SIZE(hints->lanes[1]); i++) {
			uint64_t old = __atomic_load_n(&hints->lanes[1][i], __ATOMIC_RELAXED);

			if (observe_lane(&pressure, old)) {
				budget->contended = 1;
				break;
			}
		}
	}
	return target;
}

unsigned int fastgit_scan_workers(struct fastgit_scan_budget *budget,
				  uint64_t volume, unsigned int requested,
				  int speculative)
{
	unsigned int granted;
	int saved_errno = errno;

	*budget = (struct fastgit_scan_budget){ 0 };
	if (!volume || !requested || (!fastgit_rebuild_key && !fastgit_preload_reader()))
		return requested;
	granted = map_hints(volume) ?
		reserve_workers(budget, requested, speculative || fastgit_rebuild_key) :
		requested;
	/* Single-parent scans can observe contention but need no extra lanes. */
	if (requested == 1) {
		errno = saved_errno;
		return granted;
	}
	if (granted < requested)
		fastgit_note_limited_scan();
	trace2_data_intmax("fastgit", NULL, "scan/requested_workers", requested);
	trace2_data_intmax("fastgit", NULL, "scan/granted_workers", granted);
	trace2_data_intmax("fastgit", NULL, "scan/contention", granted < requested);
	errno = saved_errno;
	return granted;
}

void fastgit_release_workers(struct fastgit_scan_budget *budget)
{
	if (!budget->owner)
		return;
	/* A later starter may already have finished. Do not train a normal
	 * scan's latency from either side of an observed overlap. */
	if (__atomic_load_n(&hints->sequence, __ATOMIC_RELAXED) != (uint32_t)budget->ticket)
		budget->contended = 1;
	for (unsigned int i = 0; i < budget->nr; i++) {
		uint64_t *lane = budget->lanes + i;
		uint64_t old = __atomic_load_n(lane, __ATOMIC_RELAXED);

		if (old == budget->ticket)
			__atomic_compare_exchange_n(lane, &old, 0, 0,
						    __ATOMIC_RELAXED, __ATOMIC_RELAXED);
	}
	CloseHandle(budget->owner);
	budget->owner = NULL;
}

static unsigned int bucket_index(uint32_t bucket)
{
	return (bucket * 2654435769u) >> (32 - BUCKET_BITS);
}

/* Advance only when reducing an actual batch. A collision just changes
 * the starting offset within each group of candidates. */
uint32_t fastgit_prefetch_phase(uint64_t volume, uint32_t bucket)
{
	if (!map_hints(volume))
		return 0;
	return __atomic_fetch_add(&hints->phase[bucket_index(bucket)], 1, __ATOMIC_RELAXED);
}

/* Repeat the bucket tag in both atomic words. A collision or concurrent
 * replacement may discard a sample without locking a reader or writer.
 * Zero reads the current estimate. An outlier restarts the two-sample
 * warmup instead of imposing a slow route on the next request. */
static uint32_t scan_cost(uint64_t volume, enum fastgit_scan_metric metric,
			  uint32_t bucket, uint64_t value)
{
	struct scan_cost *slot;
	uint32_t now, previous = 0, limit = metric == FASTGIT_COST_PREFETCH_USED ? 1001 : INT_MAX;
	uint64_t observed, estimate, tag = (uint64_t)bucket << 32;

	if (!map_hints(volume))
		return 0;
	slot = &hints->cost[metric][bucket_index(bucket)];
	now = now_seconds();
	observed = __atomic_load_n(&slot->observed, __ATOMIC_ACQUIRE);
	estimate = __atomic_load_n(&slot->estimate, __ATOMIC_RELAXED);
	if ((observed >> 32) == bucket && (estimate >> 32) == bucket &&
	    now - (uint32_t)observed < MAX_AGE_SECONDS) {
		previous = (uint32_t)estimate & ~STABLE;
		if (previous > limit)
			previous = 0;
	}
	if (!value)
		return (estimate & STABLE) ? previous : 0;
	/* Even a single very slow directory must inform the next estimate.
	 * Round toward the new sample so a one-unit change can cross a
	 * decision threshold in either direction. */
	if (value > limit) {
		if (metric == FASTGIT_COST_PREFETCH_USED)
			return 0;
		value = limit;
	}
	if (previous && max(previous, value) <= 2 * min(previous, value))
		value = STABLE | ((previous + value + (value > previous)) / 2);
	__atomic_store_n(&slot->estimate, tag | value, __ATOMIC_RELAXED);
	__atomic_store_n(&slot->observed, tag | now, __ATOMIC_RELEASE);
	return 0;
}

uint32_t fastgit_scan_cost(uint64_t volume, enum fastgit_scan_metric metric,
			   uint32_t bucket)
{
	return scan_cost(volume, metric, bucket, 0);
}

void fastgit_note_scan_cost(uint64_t volume, enum fastgit_scan_metric metric,
			    uint32_t bucket, uint64_t value)
{
	if (value)
		scan_cost(volume, metric, bucket, value);
}
