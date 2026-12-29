#include "../../git-compat-util.h"
#include "../../trace2.h"
#include "fastgit.h"
#include "fastgit-preload.h"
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

/* Local mappings store exact lane counts and timings. Global events
 * require no SeCreateGlobalPrivilege and carry only live pressure.
 * Prepare their identity on the coordinator before starting workers. */
static struct {
	TOKEN_USER user;
	unsigned char data[SECURITY_MAX_SID_SIZE];
} account;
static char user_sid[192], owner_class;
static SECURITY_DESCRIPTOR descriptor;
static SECURITY_ATTRIBUTES attributes = { sizeof(attributes), &descriptor, FALSE };
static DWORD acl[(sizeof(ACL) + sizeof(ACCESS_ALLOWED_ACE) + SECURITY_MAX_SID_SIZE) / sizeof(DWORD)];
static uint64_t event_volume;
static char reader_name[240], local_reader[64];

#define SCAN_ACCESS (SYNCHRONIZE | EVENT_MODIFY_STATE | READ_CONTROL)

static int scan_account(void)
{
	struct {
		TOKEN_OWNER owner;
		unsigned char data[SECURITY_MAX_SID_SIZE];
	} info;
	HANDLE token;
	DWORD size;
	char *sid;
	PSID user;

	if (user_sid[0])
		return 1;
	if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
		return 0;
	if (GetTokenInformation(token, TokenUser, &account, sizeof(account), &size) &&
	    ConvertSidToStringSidA(account.user.User.Sid, &sid)) {
		xsnprintf(user_sid, sizeof(user_sid), "%s", sid);
		LocalFree(sid);
	}
	if (!user_sid[0] || !GetTokenInformation(token, TokenOwner, &info, sizeof(info), &size)) {
		CloseHandle(token);
		return !!user_sid[0];
	}
	CloseHandle(token);

	/* An elevated token can default to the Administrators group.
	 * Partition by token owner, but always grant and verify the user. */
	user = account.user.User.Sid;
	if (InitializeSecurityDescriptor(&descriptor, SECURITY_DESCRIPTOR_REVISION) &&
	    SetSecurityDescriptorOwner(&descriptor, user, FALSE) &&
	    InitializeAcl((PACL)acl, sizeof(acl), ACL_REVISION) &&
	    AddAccessAllowedAce((PACL)acl, ACL_REVISION, SCAN_ACCESS, user) &&
	    SetSecurityDescriptorDacl(&descriptor, TRUE, (PACL)acl, FALSE)) {
		if (EqualSid(info.owner.Owner, user))
			owner_class = 'u';
		else if (IsWellKnownSid(info.owner.Owner, WinBuiltinAdministratorsSid))
			owner_class = 'a';
	}
	return 1;
}

static void prepare_events(uint64_t volume)
{
	if (event_volume == volume)
		return;
	event_volume = volume;
	xsnprintf(local_reader, sizeof(local_reader), "Local\\FastGit.scan.v1.%016" PRIX64, volume);
	reader_name[0] = 0;
	if (scan_account() && owner_class)
		xsnprintf(reader_name, sizeof(reader_name), "Global\\FastGit.scan.v2.%016" PRIX64 ".%s.%c",
			  volume, user_sid, owner_class);
}

/* A name containing our SID does not prove who created the event. */
static int own_event(HANDLE event)
{
	struct {
		SECURITY_DESCRIPTOR descriptor;
		unsigned char data[SECURITY_MAX_SID_SIZE];
	} info;
	PSID owner;
	BOOL defaulted;
	DWORD size;

	return GetKernelObjectSecurity(event, OWNER_SECURITY_INFORMATION,
				       &info, sizeof(info), &size) &&
		GetSecurityDescriptorOwner(&info, &owner, &defaulted) &&
		owner && EqualSid(owner, account.user.User.Sid);
}

static HANDLE create_event(const char *name, int *exists)
{
	HANDLE event = CreateEventExA(&attributes, name, CREATE_EVENT_MANUAL_RESET, SCAN_ACCESS);

	if (event) {
		*exists = GetLastError() == ERROR_ALREADY_EXISTS;
		if (*exists && !own_event(event)) {
			CloseHandle(event);
			return NULL;
		}
	}
	return event;
}

/* Never retain another reader's lifetime marker while doing I/O. */
static int signal_event(const char *name)
{
	HANDLE event = OpenEventA(READ_CONTROL | EVENT_MODIFY_STATE, FALSE, name);
	int signaled;

	if (!event)
		return 0;
	signaled = own_event(event) && SetEvent(event);
	CloseHandle(event);
	return signaled;
}

HANDLE fastgit_foreground_scan(uint64_t volume)
{
	HANDLE event;
	int exists;

	if (!volume)
		return NULL;
	prepare_events(volume);
	if (!*reader_name)
		return CreateEventA(NULL, TRUE, FALSE, local_reader);
	event = create_event(reader_name, &exists);
	return event ? event : create_event(local_reader, &exists);
}

int fastgit_yield_scan(void)
{
	HANDLE reader;

	if (*reader_name)
		return signal_event(reader_name) || signal_event(local_reader);
	reader = OpenEventA(EVENT_MODIFY_STATE, FALSE, local_reader);
	if (!reader)
		return 0;
	SetEvent(reader);
	CloseHandle(reader);
	return 1;
}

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
	(void)BUILD_ASSERT_OR_ZERO(sizeof(*hints) <= VOLUME_BYTES);
	if (!volume || mapped_volume)
		return hints && mapped_volume == volume;
	mapped_volume = volume;
	if (!scan_account())
		return 0;
	xsnprintf(volume_name, sizeof(volume_name), "Local\\FastGit.volume.v1.%016" PRIX64 ".%s",
		  volume, user_sid);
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

/* Observe peers before registering, including holes left by scans that
 * finished out of order. The first two slots have one owner each. Any
 * further scans share the last slot so overflow cannot look idle.
 * A later scan sets its predecessors' events even if it exits first. */
static int join_scans(struct fastgit_scan_budget *budget, unsigned int requested)
{
	char names[3][MAX_PATH];
	int seen[ARRAY_SIZE(names)], peers = 0, live = 0;
	int background = !!fastgit_rebuild_key;

	if (!*reader_name)
		return 0;
	for (unsigned int i = 0; i < ARRAY_SIZE(names); i++) {
		xsnprintf(names[i], sizeof(names[i]), "%s.%c%u", reader_name, background ? 'b' : 'f', i);
		seen[i] = signal_event(names[i]);
	}
	for (unsigned int i = 0; requested > 1 && i < ARRAY_SIZE(names); i++) {
		int exists, overflow = i == ARRAY_SIZE(names) - 1;
		HANDLE slot;

		if (seen[i] && !overflow)
			continue;
		slot = create_event(names[i], &exists);
		if (!slot)
			continue;
		seen[i] = exists;
		if (exists)
			SetEvent(slot);
		if (!exists || overflow) {
			budget->slot = slot;
			break;
		}
		CloseHandle(slot);
	}
	for (unsigned int i = 0; i < ARRAY_SIZE(names); i++)
		peers += seen[i];
	if (peers) {
		budget->contended = 1;
		if (peers > 1) {
			/* A successor to a departing peer needn't be a second
			 * scan. Only lower a budget on two live observations. */
			for (unsigned int i = 0; i < ARRAY_SIZE(names); i++)
				if (seen[i] && signal_event(names[i]) && ++live == 2)
					return 1;
		}
	} else {
		/* Other-class I/O affects timing, never the worker count. */
		for (unsigned int i = 0; i < ARRAY_SIZE(names); i++) {
			xsnprintf(names[i], sizeof(names[i]), "%s.%c%u", reader_name, background ? 'f' : 'b', i);
			if (signal_event(names[i])) {
				budget->contended = 1;
				break;
			}
		}
	}
	return 0;
}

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
static unsigned int worker_target(unsigned int requested, const struct scan_pressure *pressure,
				  int crowded)
{
	unsigned int occupied = pressure->occupied;
	unsigned int reduction = fastgit_rebuild_key ? occupied / 4 : DIV_ROUND_UP(occupied, 4);
	unsigned int minimum = max(2u, DIV_ROUND_UP(requested, 2));

	/* A global slot is a scan, not a count of extra workers. Apply a
	 * one-worker hint only when local lanes don't already cover a pair. */
	if (!pressure->multiple || requested < 2)
		return requested - (crowded && requested > 2);
	return requested - min(reduction, requested - minimum);
}

static unsigned int reserve_workers(struct fastgit_scan_budget *budget,
				    unsigned int requested, int can_limit, int crowded)
{
	struct scan_pressure pressure = { 0 };
	char name[MAX_PATH];
	unsigned int available[ARRAY_SIZE(hints->lanes[0])], nr = 0;
	unsigned int target = worker_target(requested, &pressure, crowded), acquired = 1;

	/* Background workers already yield to a foreground event. Charging
	 * their lanes against readers too would slow both sides. */
	budget->lanes = hints->lanes[!!fastgit_rebuild_key];
	budget->ticket = (uint64_t)now_seconds() << 32 |
		__atomic_add_fetch(&hints->sequence, 1, __ATOMIC_RELAXED);
	xsnprintf(name, sizeof(name), "%s.%016" PRIX64, volume_name, budget->ticket);
	budget->owner = CreateEventA(NULL, TRUE, FALSE, name);
	if (!budget->owner)
		return target;
	if (GetLastError() == ERROR_ALREADY_EXISTS || !budget->ticket) {
		CloseHandle(budget->owner);
		budget->owner = NULL;
		return target;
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
	if (can_limit)
		target = worker_target(requested, &pressure, crowded);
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
			target = max(acquired, worker_target(requested, &pressure, crowded));
		}
	}
	budget->contended |= !!pressure.occupied;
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
	int can_limit = speculative || fastgit_rebuild_key;
	int crowded;
	int saved_errno = errno;

	*budget = (struct fastgit_scan_budget){ 0 };
	if (!volume || !requested || (!fastgit_rebuild_key && !fastgit_preload_reader()))
		return requested;
	prepare_events(volume);
	crowded = join_scans(budget, requested) && can_limit;
	granted = map_hints(volume) ? reserve_workers(budget, requested, can_limit, crowded) :
		requested - (crowded && requested > 2);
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
	if (budget->slot) {
		if (WaitForSingleObject(budget->slot, 0) == WAIT_OBJECT_0)
			budget->contended = 1;
		CloseHandle(budget->slot);
		budget->slot = NULL;
	}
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
