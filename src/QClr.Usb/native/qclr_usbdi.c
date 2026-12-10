/*
 * qclr_usbdi.c: QClr.Usb's native shim over QNX's libusbdi (task 0022, docs/internal/agent/tasks/0022-uvc-camera.md).
 *
 * Tier 0 C# can't take a callback from another thread, so everything libusbdi's event thread touches lives here: the
 * connection and attach, and for isochronous streams the URB ring, its callback, the storm guard and the stop
 * protocol. C# calls in from one thread; the callback and C# meet under the stream's mutex, and C# hears about new
 * data through a pulse on a channel the stream owns (the "doorbell").
 *
 * Memory: devices and streams sit in fixed static slot tables, addressed by handles (slot + generation) so a stale or
 * double close is EBADF. The shim allocates only in two calls, both at start-up: open (libusbdi's connection, attach,
 * control pipe and 8 KiB of control DMA memory) and reserve (one DMA pool of a size the caller fixes, the URBs and their
 * packet lists, the doorbell channel). Stream start and stop carve and return pieces of that reservation and allocate
 * nothing; close frees it all. Frame memory isn't the shim's: C# passes its own storage to each Next. Errors are errno
 * values, plus the QCLR_USB_* codes below.
 */
#include <errno.h>
#include <pthread.h>
#include <stdint.h>
#include <string.h>
#include <time.h>
#include <sys/neutrino.h>
#include <sys/usbdi.h>

#define QCLR_USB_NO_DEVICE 0x2000
#define QCLR_USB_STREAM_FAILED 0x2003

#define MAX_DEVICES 4
#define MAX_STREAMS 4
#define MAX_SEEN 8
#define MAX_BUFFERS 64
#define MIN_BUFFERS 4
#define MAX_POOL (16u << 20)
#define MAX_PACKET_SIZE 3072u
#define MAX_PACKETS_PER_URB 1024u
#define CONFIG_MAX 8192u
#define CONTROL_MAX 256u
#define STATE_SIZE 256
#define LOST_RING 128
#define GEN_MAX ((1u << 23) - 1)
#define MAX_URB_NS 10000000000LL /* 10 s: keeps the deadline sums far from overflow */
#define DOORBELL_CODE 1
#define STORM_BAD_RUN 16
#define STORM_BURST 8 /* more than this many completions within a quarter URB duration */

typedef struct qclr_usb_stats {
    uint64_t urbs, packets, erroredPackets, overruns, stormStops, busLosses, submitErrors, reorderLosses;
    uint32_t maxDepth, inflight;
} qclr_usb_stats_t;

enum { B_FREE, B_INFLIGHT, B_READY, B_TAKEN };

struct stream;

typedef struct buffer {
    struct stream *stream;
    struct usbd_urb *urb;
    uint8_t *data;
    usbd_isoch_frame_request_t *frames;
    int state, afterGap;
    uint64_t seq;
    int64_t completedNs;
} buffer_t;

typedef struct stream {
    int used, zombie, retired, device;
    uint32_t gen;
    pthread_mutex_t mtx;
    pthread_cond_t cv;
    struct usbd_pipe *pipe;
    uint8_t iface;
    uint32_t packetSize, packetsPerUrb;
    int nbuf;
    buffer_t buf[MAX_BUFFERS];
    int stopping, failed, inflight, doorbell, depth, badRun, recentAt;
    int chid, coid;
    uint64_t nextSeq, nextExpected, lost[LOST_RING];
    int64_t urbNs, lastCompletion, recent[STORM_BURST];
    qclr_usb_stats_t stats;
    _Alignas(16) uint8_t state[STATE_SIZE];
} stream_t;

typedef struct device {
    int used, zombie, retired, stream;
    uint32_t gen;
    struct usbd_connection *conn;
    struct usbd_device *dev;
    struct usbd_pipe *control;
    struct usbd_urb *controlUrb;
    uint8_t *controlDma, *configDma;
    usbd_device_instance_t inst;
    uint8_t speed;
    uint32_t configLen;
    uint8_t config[CONFIG_MAX];
    /* the reservation: the DMA pool, URBs, packet lists and doorbell; reserved is 0 until qclr_usb_reserve */
    int reserved, nurb, chid, coid;
    uint8_t *pool;
    uint32_t poolBytes, maxPackets;
    struct usbd_urb *urbs[MAX_BUFFERS];
    usbd_isoch_frame_request_t *lists[MAX_BUFFERS];
} device_t;

static device_t devices[MAX_DEVICES];
static stream_t streams[MAX_STREAMS];

/* opening: the device slot an open is collecting insertions for (insertion callbacks carry no user pointer) */
static pthread_mutex_t openMtx = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t openCv;
static pthread_once_t once = PTHREAD_ONCE_INIT;
static device_t *opening;
static usbd_device_instance_t seen[MAX_SEEN];
static int seenCount;

static int64_t now_ns(void)
{
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (int64_t)t.tv_sec * 1000000000 + t.tv_nsec;
}

static void to_timespec(int64_t ns, struct timespec *t)
{
    t->tv_sec = ns / 1000000000;
    t->tv_nsec = ns % 1000000000;
}

static void init_once(void)
{
    pthread_condattr_t a;
    pthread_condattr_init(&a);
    pthread_condattr_setclock(&a, CLOCK_MONOTONIC);
    pthread_cond_init(&openCv, &a);
    for (int i = 0; i < MAX_STREAMS; i++) {
        pthread_mutex_init(&streams[i].mtx, NULL);
        pthread_cond_init(&streams[i].cv, &a);
    }
    pthread_condattr_destroy(&a);
}

static int handle_of(int slot, uint32_t gen) { return (int)(gen << 8 | (uint32_t)slot); }

static device_t *device_of(int h)
{
    if (h <= 0 || (h & 0xFF) >= MAX_DEVICES) return NULL;
    device_t *d = &devices[h & 0xFF];
    return d->used && !d->zombie && d->gen == (uint32_t)h >> 8 ? d : NULL;
}

static stream_t *stream_of(int h)
{
    if (h <= 0 || (h & 0xFF) >= MAX_STREAMS) return NULL;
    stream_t *s = &streams[h & 0xFF];
    return s->used && !s->zombie && s->gen == (uint32_t)h >> 8 ? s : NULL;
}

/* ---- connection ---- */

static void on_insertion(struct usbd_connection *c, usbd_device_instance_t *in)
{
    pthread_mutex_lock(&openMtx);
    if (opening && (opening->conn == NULL || opening->conn == c)) {
        int known = 0;
        for (int i = 0; i < seenCount; i++)
            if (seen[i].devno == in->devno && seen[i].generation == in->generation && seen[i].iface == in->iface) known = 1;
        if (!known && seenCount < MAX_SEEN) {
            seen[seenCount++] = *in;
            pthread_cond_broadcast(&openCv);
        }
    }
    pthread_mutex_unlock(&openMtx);
}

static void on_removal(struct usbd_connection *c, usbd_device_instance_t *in) { (void)c; (void)in; }

static void device_release(device_t *d)
{
    /* DMA memory and URBs first: they belong to the connection */
    for (int i = 0; i < d->nurb; i++) {
        if (d->urbs[i]) usbd_free_urb(d->urbs[i]);
        if (d->lists[i]) usbd_free_isochronous_frame_list(d->lists[i]);
        d->urbs[i] = NULL; d->lists[i] = NULL;
    }
    if (d->pool) usbd_free(d->pool);
    if (d->controlUrb) usbd_free_urb(d->controlUrb);
    if (d->controlDma) usbd_free(d->controlDma);
    if (d->configDma) usbd_free(d->configDma);
    if (d->control) usbd_close_pipe(d->control);
    if (d->dev) usbd_detach(d->dev);
    if (d->conn) usbd_disconnect(d->conn);
    if (d->coid >= 0) ConnectDetach(d->coid);
    if (d->chid >= 0) ChannelDestroy(d->chid);
    d->control = NULL; d->dev = NULL; d->conn = NULL; d->controlDma = NULL; d->configDma = NULL; d->pool = NULL;
    d->controlUrb = NULL;
    d->reserved = d->nurb = 0; d->poolBytes = d->maxPackets = 0; d->chid = d->coid = -1;
    d->used = 0;
    if (d->gen >= GEN_MAX) d->retired = 1;
}

/* Waits up to timeoutMs for the index-th distinct interface of class cls/sub (one deadline for the whole call) and
   attaches to it. QCLR_USB_NO_DEVICE if usbd_connect fails or none appears in time; EBUSY if another client holds it. */
int qclr_usb_open_class(int cls, int sub, int index, int timeoutMs, int evtprio, int *handle)
{
    if (index < 0 || index >= MAX_SEEN || timeoutMs < 0 || evtprio < 1 || evtprio > 254 || !handle) return EINVAL;
    pthread_once(&once, init_once);
    int64_t deadline = now_ns() + (int64_t)timeoutMs * 1000000;
    device_t *d = NULL;
    int slot = -1;
    for (int i = 0; i < MAX_DEVICES && !d; i++)
        if (!devices[i].used && !devices[i].zombie && !devices[i].retired) { d = &devices[i]; slot = i; }
    if (!d) return EMFILE;
    memset(&d->inst, 0, sizeof d->inst);
    d->used = 1; d->gen++; d->stream = -1; d->configLen = 0; d->chid = d->coid = -1;

    pthread_mutex_lock(&openMtx);
    opening = d; seenCount = 0;
    pthread_mutex_unlock(&openMtx);

    usbd_device_ident_t id = { USBD_CONNECT_WILDCARD, USBD_CONNECT_WILDCARD, (uint32_t)cls, (uint32_t)sub,
                               USBD_CONNECT_WILDCARD };
    usbd_funcs_t funcs = { _USBDI_NFUNCS, on_insertion, on_removal, NULL };
    int64_t left = deadline - now_ns();
    /* connect_wait is in seconds (USBD_CONNECT_WAIT is 60): the time left, rounded up, at least 1 */
    int64_t seconds = left <= 0 ? 1 : (left + 999999999) / 1000000000;
    uint16_t wait = (uint16_t)(seconds > 65535 ? 65535 : seconds);
    usbd_connect_parm_t parm = { .vusb = USB_VERSION, .vusbd = USBD_VERSION, .ident = &id, .funcs = &funcs,
                                 .connect_wait = wait, .evtprio = (uint8_t)evtprio };
    struct usbd_connection *conn = NULL;
    int r = usbd_connect(&parm, &conn);

    pthread_mutex_lock(&openMtx);
    if (r == EOK) {
        d->conn = conn;
        struct timespec ts;
        to_timespec(deadline, &ts);
        while (seenCount <= index && pthread_cond_timedwait(&openCv, &openMtx, &ts) != ETIMEDOUT) {}
        if (seenCount > index) d->inst = seen[index];
    }
    int found = r == EOK && seenCount > index;
    opening = NULL;
    pthread_mutex_unlock(&openMtx);

    if (!found) { device_release(d); return QCLR_USB_NO_DEVICE; }
    r = usbd_attach(d->conn, &d->inst, 0, &d->dev);
    if (r != EOK) { d->dev = NULL; device_release(d); return r; }

    d->speed = usbd_get_speed(d->dev);
    d->controlDma = usbd_alloc(CONTROL_MAX);
    d->configDma = usbd_alloc(CONFIG_MAX);
    d->controlUrb = usbd_alloc_urb(NULL);
    if (!d->controlDma || !d->configDma || !d->controlUrb) { device_release(d); return ENOMEM; }
    memset(d->configDma, 0, CONFIG_MAX);
    r = usbd_descriptor(d->dev, USBD_DESC_GET, USB_DESC_CONFIGURATION, USB_RECIPIENT_DEVICE, 0, 0, d->configDma, 9);
    uint32_t total = (uint32_t)(d->configDma[2] | d->configDma[3] << 8);
    if (r == EOK && (total < 9 || total > CONFIG_MAX)) r = E2BIG;
    if (r == EOK)
        r = usbd_descriptor(d->dev, USBD_DESC_GET, USB_DESC_CONFIGURATION, USB_RECIPIENT_DEVICE, 0, 0, d->configDma, total);
    if (r != EOK) { device_release(d); return r; }
    memcpy(d->config, d->configDma, total);
    d->configLen = total;

    struct usbd_desc_node *node;
    r = usbd_open_pipe(d->dev, (usbd_descriptors_t *)usbd_device_descriptor(d->dev, &node), &d->control);
    if (r != EOK) { d->control = NULL; device_release(d); return r; }
    *handle = handle_of(slot, d->gen);
    return EOK;
}

/* The insertion's identity: vendor and product ids, the interface, the configuration, and the bus speed
   (0 full, 1 low, 2 high, 3 super). */
int qclr_usb_info(int handle, uint32_t *vid, uint32_t *pid, uint32_t *iface, uint32_t *config, uint32_t *speed)
{
    device_t *d = device_of(handle);
    if (!d) return EBADF;
    *vid = d->inst.ident.vendor; *pid = d->inst.ident.device; *iface = d->inst.iface; *config = d->inst.config;
    *speed = d->speed;
    return EOK;
}

/* The raw configuration descriptor, read once at open; valid until the device is closed. */
int qclr_usb_config_descriptor(int handle, const uint8_t **data, uint32_t *length)
{
    device_t *d = device_of(handle);
    if (!d) return EBADF;
    *data = d->config;
    *length = d->configLen;
    return EOK;
}

/* An interface-recipient class request on the control pipe; in: device to host. len ≤ 256. */
int qclr_usb_class_request(int handle, int in, int request, int value, int index, uint8_t *buf, uint32_t len,
                           int timeoutMs)
{
    device_t *d = device_of(handle);
    if (!d) return EBADF;
    if (len > CONTROL_MAX || (len && !buf) || timeoutMs <= 0) return EINVAL;
    struct usbd_urb *u = d->controlUrb; /* allocated at open: a control request allocates nothing */
    if (in) memset(d->controlDma, 0, len); else memcpy(d->controlDma, buf, len);
    int r = usbd_setup_vendor(u, in ? URB_DIR_IN : URB_DIR_OUT, (uint16_t)request,
                              (in ? USB_DIRECTION_HOST : USB_DIRECTION_DEVICE) | USB_TYPE_CLASS | USB_RECIPIENT_INTERFACE,
                              (uint16_t)value, (uint16_t)index, d->controlDma, len);
    if (r == EOK) r = usbd_io(u, d->control, NULL, NULL, (uint32_t)timeoutMs);
    /* the URB is reused: make sure the controller is done with it before the next request */
    if (r == ETIMEDOUT) usbd_abort_pipe(d->control);
    uint32_t st = 0, n = 0;
    usbd_urb_status(u, &st, &n);
    if (r == EOK && (st & USBD_URB_STATUS_MASK) != USBD_STATUS_CMP) r = EIO;
    if (r == EOK && in) memcpy(buf, d->controlDma, len);
    return r;
}

int qclr_usb_select(int handle, int iface, int alt)
{
    device_t *d = device_of(handle);
    if (!d) return EBADF;
    if (d->stream >= 0) return EBUSY;
    return usbd_select_interface(d->dev, (uint8_t)iface, (uint8_t)alt);
}

/* The device's stream reservation, once, at start-up: a DMA pool of poolBytes (≤ 16 MiB) that every stream's transfer
   buffers are carved from, buffers (4-64) URBs with packet lists of maxPackets (≤ 1024) entries, and the doorbell
   channel. Freed by close. EBUSY if already reserved; ENOMEM, with nothing kept, if any allocation fails. */
int qclr_usb_reserve(int handle, uint32_t poolBytes, int buffers, uint32_t maxPackets)
{
    device_t *d = device_of(handle);
    if (!d) return EBADF;
    if (d->reserved) return EBUSY;
    if (poolBytes == 0 || poolBytes > MAX_POOL || buffers < MIN_BUFFERS || buffers > MAX_BUFFERS || maxPackets == 0 ||
        maxPackets > MAX_PACKETS_PER_URB)
        return EINVAL;
    int r = EOK;
    d->chid = ChannelCreate(_NTO_CHF_FIXED_PRIORITY);
    if (d->chid == -1) r = errno;
    if (r == EOK) {
        d->coid = ConnectAttach(0, 0, d->chid, _NTO_SIDE_CHANNEL, 0);
        if (d->coid == -1) r = errno;
    }
    if (r == EOK && (d->pool = usbd_alloc(poolBytes)) == NULL) r = ENOMEM;
    for (int i = 0; r == EOK && i < buffers; i++) {
        d->nurb = i + 1;
        d->urbs[i] = usbd_alloc_urb(NULL);
        if (!d->urbs[i] || usbd_alloc_isochronous_frame_list((int)maxPackets, &d->lists[i]) != EOK) {
            d->lists[i] = NULL;
            r = ENOMEM;
        }
    }
    if (r != EOK) {
        /* give it all back, keeping the device open */
        for (int i = 0; i < d->nurb; i++) {
            if (d->urbs[i]) usbd_free_urb(d->urbs[i]);
            if (d->lists[i]) usbd_free_isochronous_frame_list(d->lists[i]);
            d->urbs[i] = NULL; d->lists[i] = NULL;
        }
        if (d->pool) usbd_free(d->pool);
        if (d->coid >= 0) ConnectDetach(d->coid);
        if (d->chid >= 0) ChannelDestroy(d->chid);
        d->pool = NULL; d->nurb = 0; d->chid = d->coid = -1;
        return r;
    }
    d->poolBytes = poolBytes;
    d->maxPackets = maxPackets;
    d->reserved = 1;
    return EOK;
}

/* ---- streams ---- */

static void mark_lost(stream_t *s, uint64_t seq) { s->lost[seq % LOST_RING] = seq + 1; }

static void ring(stream_t *s, int force)
{
    if (s->doorbell && !force) return;
    s->doorbell = 1;
    MsgSendPulse(s->coid, -1, DOORBELL_CODE, 0);
}

static void on_complete(struct usbd_urb *urb, struct usbd_pipe *pipe, void *h);

static int submit(stream_t *s, buffer_t *b)
{
    for (uint32_t i = 0; i < s->packetsPerUrb; i++) { b->frames[i].frame_len = s->packetSize; b->frames[i].frame_status = 0; }
    int r = usbd_setup_isochronous_stream(b->urb, URB_DIR_IN | URB_ISOCH_ASAP, 0, b->data, s->packetsPerUrb * s->packetSize,
                                          b->frames, (int)s->packetsPerUrb);
    /* the timeout doesn't matter for iso streams, but USBD_TIME_INFINITY fails them at once */
    return r == EOK ? usbd_io(b->urb, s->pipe, on_complete, b, 1000) : r;
}

/* libusbdi's event thread. One way out: inflight drops once, under the mutex, unless a resubmit succeeded. */
static void on_complete(struct usbd_urb *urb, struct usbd_pipe *pipe, void *h)
{
    (void)pipe;
    buffer_t *b = h;
    stream_t *s = b->stream;
    uint32_t st = 0, len = 0;
    usbd_urb_status(urb, &st, &len);
    int64_t now = now_ns();
    uint32_t errored = 0;
    int urbFailed = (st & USBD_URB_STATUS_MASK) != USBD_STATUS_CMP;
    for (uint32_t i = 0; i < s->packetsPerUrb; i++) {
        if (urbFailed && !b->frames[i].frame_status) b->frames[i].frame_status = 0xFFFFFFFFu; /* C# sees it errored */
        if (b->frames[i].frame_status) errored++;
    }
    int bad = urbFailed || errored == s->packetsPerUrb || len == 0;

    pthread_mutex_lock(&s->mtx);
    if (++s->depth > (int)s->stats.maxDepth) s->stats.maxDepth = (uint32_t)s->depth;
    s->stats.urbs++;
    s->stats.packets += s->packetsPerUrb;
    s->stats.erroredPackets += errored;
    s->badRun = bad ? s->badRun + 1 : 0;
    /* the completion STORM_BURST back: with this one, STORM_BURST + 1 completions within a quarter URB is a storm */
    int64_t oldest = s->recent[s->recentAt % STORM_BURST];
    s->recent[s->recentAt++ % STORM_BURST] = now;
    int burst = s->stats.urbs > STORM_BURST && now - oldest < s->urbNs / 4;
    if (!s->stopping && !s->failed && (s->badRun >= STORM_BAD_RUN || burst)) { s->failed = 1; s->stats.stormStops++; }
    int gap = s->lastCompletion != 0 && now - s->lastCompletion > 2 * s->urbNs;
    if (gap && !s->stopping) s->stats.busLosses++;
    s->lastCompletion = now;

    buffer_t *next = NULL;
    int discard = 0;
    if (!s->stopping && !s->failed) {
        for (int i = 0; i < s->nbuf && !next; i++)
            if (s->buf[i].state == B_FREE) next = &s->buf[i];
        if (!next) {
            /* reclaim the oldest ready buffer C# hasn't taken: its data is lost */
            for (int i = 0; i < s->nbuf; i++)
                if (s->buf[i].state == B_READY && (!next || s->buf[i].seq < next->seq)) next = &s->buf[i];
            if (next) { mark_lost(s, next->seq); s->stats.overruns++; }
        }
        if (!next) {
            /* nothing free or ready: resubmit on this buffer and drop its data, so two URBs stay in flight */
            next = b; discard = 1;
            mark_lost(s, b->seq);
            s->stats.overruns++;
        }
        next->seq = s->nextSeq++;
        next->afterGap = gap;
        next->state = B_INFLIGHT;
    }
    pthread_mutex_unlock(&s->mtx);

    int resubmitted = next && submit(s, next) == EOK;

    pthread_mutex_lock(&s->mtx);
    if (next && !resubmitted) {
        mark_lost(s, next->seq);
        s->stats.submitErrors++;
        if (next != b) next->state = B_FREE;
    }
    if (!discard) {
        b->state = B_READY;
        b->completedNs = now;
        if (!s->stopping) ring(s, 0);
    } else if (!resubmitted) {
        b->state = B_FREE;
    }
    if (!resubmitted) {
        s->inflight--;
        if (s->inflight == 0 && !s->stopping) { s->failed = 1; ring(s, 1); }
        pthread_cond_broadcast(&s->cv);
    }
    s->depth--;
    pthread_mutex_unlock(&s->mtx);
}

/* Ends a stream whose URBs have all completed: its buffers go back to the device's reservation, nothing is freed. */
static void stream_free(stream_t *s, device_t *d)
{
    for (int i = 0; i < s->nbuf; i++) {
        buffer_t *b = &s->buf[i];
        b->urb = NULL; b->frames = NULL; b->data = NULL;
    }
    if (s->pipe) usbd_close_pipe(s->pipe);
    s->pipe = NULL;
    if (d && d->dev) usbd_select_interface(d->dev, s->iface, 0);
    s->coid = s->chid = -1;
    s->used = 0;
    if (s->gen >= GEN_MAX) s->retired = 1;
    if (d) d->stream = -1;
}

/* The stop protocol: stopping, abort, wait for every URB, then free; on a timeout leak everything (zombie). */
static int stream_stop(stream_t *s)
{
    device_t *d = &devices[s->device];
    pthread_mutex_lock(&s->mtx);
    s->stopping = 1;
    pthread_mutex_unlock(&s->mtx);
    usbd_abort_pipe(s->pipe);
    int64_t start = now_ns();
    int reAborted = 0;
    pthread_mutex_lock(&s->mtx);
    while (s->inflight > 0) {
        int64_t at = now_ns();
        if (at - start > 2000000000LL) break;
        if (!reAborted && at - start > s->urbNs) {
            reAborted = 1;
            pthread_mutex_unlock(&s->mtx);
            usbd_abort_pipe(s->pipe);
            pthread_mutex_lock(&s->mtx);
            continue;
        }
        struct timespec ts;
        to_timespec(reAborted ? start + 2000000000LL : start + s->urbNs, &ts);
        pthread_cond_timedwait(&s->cv, &s->mtx, &ts);
    }
    int left = s->inflight;
    pthread_mutex_unlock(&s->mtx);
    if (left > 0) {
        s->zombie = 1;
        d->zombie = 1;
        return ETIMEDOUT;
    }
    stream_free(s, d);
    return EOK;
}

/* Starts an isochronous IN stream on iface/alt, endpoint ep, from the device's reservation: buffers (4 up to the URBs
   reserved) transfer buffers of packetsPerUrb (up to the reserved list length) packets of packetSize bytes, carved from
   the pool, two in flight; urbNs is one URB's duration. Allocates nothing; ENOSPC if the buffers don't fit the
   reservation (or there is none). Returns the stream handle and the doorbell channel. */
int qclr_usb_stream_start(int handle, int iface, int alt, int ep, uint32_t packetSize, uint32_t packetsPerUrb,
                          int buffers, int64_t urbNs, int *stream, int *chid)
{
    device_t *d = device_of(handle);
    if (!d) return EBADF;
    if (d->stream >= 0) return EBUSY;
    if (packetSize == 0 || packetSize > MAX_PACKET_SIZE || packetsPerUrb == 0 || packetsPerUrb > MAX_PACKETS_PER_URB ||
        buffers < MIN_BUFFERS || buffers > MAX_BUFFERS || urbNs <= 0 || urbNs > MAX_URB_NS || iface < 0 || iface > 255 ||
        alt < 1 || alt > 255 || !stream || !chid)
        return EINVAL;
    uint64_t bytes = (uint64_t)buffers * packetsPerUrb * packetSize;
    if (!d->reserved || buffers > d->nurb || packetsPerUrb > d->maxPackets || bytes > d->poolBytes) return ENOSPC;
    stream_t *s = NULL;
    int slot = -1;
    for (int i = 0; i < MAX_STREAMS && !s; i++)
        if (!streams[i].used && !streams[i].zombie && !streams[i].retired) { s = &streams[i]; slot = i; }
    if (!s) return EMFILE;

    pthread_mutex_lock(&s->mtx);
    s->used = 1; s->gen++; s->device = (int)(d - devices);
    s->iface = (uint8_t)iface; s->packetSize = packetSize; s->packetsPerUrb = packetsPerUrb; s->nbuf = buffers;
    s->urbNs = urbNs;
    s->stopping = s->failed = s->inflight = s->doorbell = s->depth = s->badRun = s->recentAt = 0;
    s->nextSeq = s->nextExpected = 0; s->lastCompletion = 0;
    memset(s->lost, 0, sizeof s->lost);
    memset(s->recent, 0, sizeof s->recent);
    memset(&s->stats, 0, sizeof s->stats);
    memset(s->state, 0, sizeof s->state);
    memset(s->buf, 0, sizeof s->buf);
    s->pipe = NULL; s->chid = s->coid = -1;
    pthread_mutex_unlock(&s->mtx);
    d->stream = slot;

    /* the device's doorbell; a pulse a stopped stream left queued only makes the next Next take once more */
    s->chid = d->chid;
    s->coid = d->coid;
    size_t stride = (size_t)packetsPerUrb * packetSize;
    for (int i = 0; i < buffers; i++) {
        buffer_t *b = &s->buf[i];
        b->stream = s;
        b->urb = d->urbs[i];
        b->frames = d->lists[i];
        b->data = d->pool + (size_t)i * stride;
    }

    int r = usbd_select_interface(d->dev, (uint8_t)iface, (uint8_t)alt);
    if (r != EOK) goto fail;
    struct usbd_desc_node *ifn = NULL, *en = NULL;
    usbd_interface_descriptor_t *ifd = usbd_interface_descriptor(d->dev, (uint8_t)d->inst.config, (uint8_t)iface,
                                                                 (uint8_t)alt, &ifn);
    usbd_descriptors_t *ed = NULL;
    for (int k = 0; ifd && (ed = usbd_parse_descriptors(d->dev, ifn, USB_DESC_ENDPOINT, k, &en)) != NULL; k++)
        if (ed->endpoint.bEndpointAddress == (uint8_t)ep) break;
    if (!ed) { r = ENOENT; goto fail; }
    r = usbd_open_pipe(d->dev, ed, &s->pipe);
    if (r != EOK) { s->pipe = NULL; goto fail; }

    pthread_mutex_lock(&s->mtx);
    for (int i = 0; i < 2; i++) { s->buf[i].state = B_INFLIGHT; s->buf[i].seq = s->nextSeq++; }
    s->inflight = 2;
    pthread_mutex_unlock(&s->mtx);
    for (int i = 0; i < 2; i++) {
        int e = submit(s, &s->buf[i]);
        if (e != EOK) {
            pthread_mutex_lock(&s->mtx);
            mark_lost(s, s->buf[i].seq);
            s->buf[i].state = B_FREE;
            s->inflight--;
            s->stats.submitErrors++;
            pthread_mutex_unlock(&s->mtx);
            if (r == EOK) r = e;
        }
    }
    if (r != EOK) {
        int e = stream_stop(s);
        return e == EOK ? r : e;
    }
    *stream = handle_of(slot, s->gen);
    *chid = s->chid;
    return EOK;

fail:
    stream_free(s, d);
    return r;
}

/* Never blocks. The next buffer in sequence order: EOK, with afterGap set when lost numbers or a bus loss precede it;
   EAGAIN when none is ready in order (retryNs: when a buffer waiting on an unknown predecessor may be taken, else 0);
   QCLR_USB_STREAM_FAILED once the stream failed and nothing is left. */
int qclr_usb_stream_take(int handle, int *index, uint64_t *seq, int64_t *completedNs, int *afterGap, int64_t *retryNs)
{
    stream_t *s = stream_of(handle);
    if (!s) return EBADF;
    pthread_mutex_lock(&s->mtx);
    *retryNs = 0;
    buffer_t *head = NULL;
    for (int i = 0; i < s->nbuf; i++) {
        buffer_t *b = &s->buf[i];
        if (b->state != B_READY) continue;
        if (b->seq < s->nextExpected) { b->state = B_FREE; continue; } /* already declared lost */
        if (!head || b->seq < head->seq) head = b;
    }
    if (!head) {
        int r = s->failed ? QCLR_USB_STREAM_FAILED : EAGAIN;
        s->doorbell = 0;
        pthread_mutex_unlock(&s->mtx);
        return r;
    }
    int gap = 0;
    while (s->nextExpected < head->seq && s->lost[s->nextExpected % LOST_RING] == s->nextExpected + 1) {
        s->lost[s->nextExpected % LOST_RING] = 0;
        s->nextExpected++;
        gap = 1;
    }
    if (s->nextExpected != head->seq) {
        if (now_ns() < head->completedNs + s->urbNs) {
            *retryNs = head->completedNs + s->urbNs;
            s->doorbell = 0;
            pthread_mutex_unlock(&s->mtx);
            return EAGAIN;
        }
        s->stats.reorderLosses++;
        s->nextExpected = head->seq;
        gap = 1;
    }
    s->nextExpected++;
    head->state = B_TAKEN;
    *index = (int)(head - s->buf);
    *seq = head->seq;
    *completedNs = head->completedNs;
    *afterGap = gap || head->afterGap;
    pthread_mutex_unlock(&s->mtx);
    return EOK;
}

/* A taken buffer's data (length bytes) and its {frame_len, frame_status} list (packets entries); EINVAL for a buffer
   that isn't taken. */
int qclr_usb_stream_buffer(int handle, int index, uint8_t **data, uint32_t *length, usbd_isoch_frame_request_t **frames,
                           uint32_t *packets)
{
    stream_t *s = stream_of(handle);
    if (!s) return EBADF;
    pthread_mutex_lock(&s->mtx);
    int ok = index >= 0 && index < s->nbuf && s->buf[index].state == B_TAKEN;
    if (ok) {
        *data = s->buf[index].data;
        *length = s->packetsPerUrb * s->packetSize;
        *frames = s->buf[index].frames;
        *packets = s->packetsPerUrb;
    }
    pthread_mutex_unlock(&s->mtx);
    return ok ? EOK : EINVAL;
}

int qclr_usb_stream_release(int handle, int index)
{
    stream_t *s = stream_of(handle);
    if (!s) return EBADF;
    pthread_mutex_lock(&s->mtx);
    int ok = index >= 0 && index < s->nbuf && s->buf[index].state == B_TAKEN;
    if (ok) s->buf[index].state = B_FREE;
    pthread_mutex_unlock(&s->mtx);
    return ok ? EOK : EINVAL;
}

int qclr_usb_stream_stats(int handle, qclr_usb_stats_t *stats)
{
    stream_t *s = stream_of(handle);
    if (!s) return EBADF;
    pthread_mutex_lock(&s->mtx);
    *stats = s->stats;
    stats->inflight = (uint32_t)s->inflight;
    pthread_mutex_unlock(&s->mtx);
    return EOK;
}

/* The stream's state block (C#'s reassembly state), 256 bytes owned by the slot. */
int qclr_usb_stream_state(int handle, void **state, int *size)
{
    stream_t *s = stream_of(handle);
    if (!s) return EBADF;
    *state = s->state;
    *size = STATE_SIZE;
    return EOK;
}

int qclr_usb_stream_stop(int handle)
{
    stream_t *s = stream_of(handle);
    return s ? stream_stop(s) : EBADF;
}

/* Stops any stream, then detaches and disconnects. A device whose stream couldn't stop is leaked (ETIMEDOUT). */
int qclr_usb_close(int handle)
{
    device_t *d = device_of(handle);
    if (!d) {
        /* made a zombie by an earlier stream stop that timed out: leaked, never detached */
        device_t *z = handle > 0 && (handle & 0xFF) < MAX_DEVICES ? &devices[handle & 0xFF] : NULL;
        return z && z->used && z->zombie && z->gen == (uint32_t)handle >> 8 ? ETIMEDOUT : EBADF;
    }
    if (d->stream >= 0 && stream_stop(&streams[d->stream]) != EOK) return ETIMEDOUT;
    device_release(d);
    return EOK;
}
