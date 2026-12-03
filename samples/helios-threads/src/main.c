// SPDX-License-Identifier: CC0-1.0
// Helios Threads: the WebAssembly part of the threaded example. The same file is built as wasm64 (Memory64) and as wasm32, both with threads (pthreads),
// so the page can time what extra threads give and whether a big shared memory works. Nothing here touches the network or any browser feature.
//
// The page never waits for a thread (a browser page must not block): start_job() starts threads from a pool that already exists and returns,
// the threads report through atomic counters, and the page polls job_done().
#include <pthread.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <emscripten.h>
#include <emscripten/heap.h>

#define MAX_THREADS 16
#define BLOCK ((size_t)64 << 20)
#define MAX_BLOCKS 256 // per thread: 16 GB

static inline uint8_t pattern(uint64_t o)
{
    uint64_t x = (o + 1) * 0x9E3779B97F4A7C15ull;
    x ^= x >> 29;
    x *= 0xBF58476D1CE4E5B9ull;
    return (uint8_t)(x >> 56);
}

typedef struct { int kind, id, threads; uint32_t n; } Job;

static uint8_t *io;
static size_t io_size;
static Job jobs[MAX_THREADS];
static uint32_t results[MAX_THREADS];
static double got_mb[MAX_THREADS];
static void *held[MAX_THREADS][MAX_BLOCKS];
static int held_count[MAX_THREADS];
static atomic_uint done_count;
static atomic_ullong shared_counter;

static uint32_t compute(uint32_t iterations)
{
    uint64_t a = 1, b = 2;
    for (uint32_t i = 0; i < iterations; i++)
    {
        a = a * 6364136223846793005ull + 1442695040888963407ull;
        b ^= a >> 17;
        b *= 0x9E3779B97F4A7C15ull;
    }
    return (uint32_t)(a ^ b);
}

static void *work(void *arg)
{
    Job *j = (Job *)arg;
    size_t from = io_size / j->threads * j->id, to = j->id == j->threads - 1 ? io_size : io_size / j->threads * (j->id + 1);
    switch (j->kind)
    {
    case 0: // pure integer work, the same amount in every thread
        results[j->id] = compute(j->n);
        break;
    case 1: // count the bytes of this thread's slice of the shared buffer that differ from the pattern
    {
        uint32_t bad = 0;
        for (size_t i = from; i < to; i++) if (io[i] != pattern(i)) bad++;
        results[j->id] = bad;
        break;
    }
    case 2: // every thread adds to one shared counter: nothing may be lost
        for (uint32_t i = 0; i < j->n; i++) atomic_fetch_add_explicit(&shared_counter, 1, memory_order_relaxed);
        break;
    case 3: // every thread asks for n megabytes in 64 MB pieces and writes to one byte per 64 KB, all threads at the same time
    {
        double got = 0;
        while (got < j->n && held_count[j->id] < MAX_BLOCKS)
        {
            uint8_t *p = (uint8_t *)malloc(BLOCK);
            if (!p) break;
            for (size_t i = 0; i < BLOCK; i += 1 << 16) p[i] = (uint8_t)j->id;
            held[j->id][held_count[j->id]++] = p;
            got += 64;
        }
        got_mb[j->id] = got;
        break;
    }
    case 4: // write this thread's slice of the shared buffer; the page (another thread) then checks it
        for (size_t i = from; i < to; i++) io[i] = pattern(i);
        break;
    }
    atomic_fetch_add(&done_count, 1);
    return NULL;
}

// A buffer for kinds 1 and 4. The pointer reaches JavaScript as a BigInt in wasm64; the page converts it.
EMSCRIPTEN_KEEPALIVE uint8_t *io_buffer(uint32_t megabytes)
{
    size_t size = (size_t)megabytes << 20;
    if (size != io_size) { free(io); io = (uint8_t *)malloc(size); io_size = io ? size : 0; }
    return io;
}

// Starts this many threads on a job and returns how many started. They run in the background; poll job_done().
EMSCRIPTEN_KEEPALIVE int start_job(int kind, int threads, uint32_t n)
{
    if (threads < 1) threads = 1;
    if (threads > MAX_THREADS) threads = MAX_THREADS;
    atomic_store(&done_count, 0);
    if (kind == 2) atomic_store(&shared_counter, 0);
    int started = 0;
    pthread_attr_t attr;
    pthread_attr_init(&attr);
    pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
    for (int t = 0; t < threads; t++)
    {
        jobs[t] = (Job){ kind, t, threads, n };
        pthread_t id;
        if (pthread_create(&id, &attr, work, &jobs[t]) == 0) started++;
        else atomic_fetch_add(&done_count, 1); // a thread that could not start counts as finished so the page does not wait for it
    }
    pthread_attr_destroy(&attr);
    return started;
}

EMSCRIPTEN_KEEPALIVE uint32_t job_done(void) { return atomic_load(&done_count); }
EMSCRIPTEN_KEEPALIVE uint32_t job_result(int id) { return results[id]; }
EMSCRIPTEN_KEEPALIVE double job_counter(void) { return (double)atomic_load(&shared_counter); }
EMSCRIPTEN_KEEPALIVE double job_got_mb(int id) { return got_mb[id]; }

// Frees what kind 3 held. Call it with no job running.
EMSCRIPTEN_KEEPALIVE void release_all(void)
{
    for (int t = 0; t < MAX_THREADS; t++) { while (held_count[t] > 0) free(held[t][--held_count[t]]); got_mb[t] = 0; }
}

EMSCRIPTEN_KEEPALIVE double heap_mb(void) { return emscripten_get_heap_size() / 1048576.0; }
EMSCRIPTEN_KEEPALIVE int pointer_bits(void) { return (int)(sizeof(void *) * 8); }
