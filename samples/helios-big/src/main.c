// SPDX-License-Identifier: CC0-1.0
// Helios Big: the part of the big-game example that runs as WebAssembly. The same file is built twice, as wasm32 and as wasm64 (Memory64), so the page can time both.
// Nothing here uses the network or any browser feature beyond plain WebAssembly; the page does the reading and the timing.
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <emscripten.h>
#include <emscripten/heap.h>

// The data file is not random: the byte at absolute offset o is pattern(o), so anything the page reads from it can be checked, wherever it came from.
static inline uint8_t pattern(uint64_t o)
{
    uint64_t x = (o + 1) * 0x9E3779B97F4A7C15ull;
    x ^= x >> 29;
    x *= 0xBF58476D1CE4E5B9ull;
    return (uint8_t)(x >> 56);
}

static uint8_t *io;
static uint32_t io_size;
static void *blocks[1024]; // 64 MB each, so up to 64 GB
static int block_count;

// A buffer inside the module's memory for the page to copy file bytes into. (In wasm64 the pointer reaches JavaScript as a BigInt; the page converts it.)
EMSCRIPTEN_KEEPALIVE uint8_t *io_buffer(uint32_t size)
{
    if (size != io_size)
    {
        free(io);
        io = (uint8_t *)malloc(size);
        io_size = io ? size : 0;
    }
    return io;
}

// How many of the first len bytes of the buffer differ from what the file should hold at this offset. (The offset is a double so the page needs no BigInt: exact to 2^53.)
EMSCRIPTEN_KEEPALIVE uint32_t verify_io(double offset, uint32_t len)
{
    uint64_t base = (uint64_t)offset;
    uint32_t bad = 0;
    if (len > io_size) len = io_size;
    for (uint32_t i = 0; i < len; i++)
        if (io[i] != pattern(base + i)) bad++;
    return bad;
}

// Pure integer work, the same in both builds, so the page can time how much faster or slower 64-bit addressing makes ordinary code.
EMSCRIPTEN_KEEPALIVE uint32_t bench_compute(uint32_t iterations)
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

// Memory-bound work: walks a buffer in a scattered order, so it spends its time on loads and stores through pointers, which is where wasm64 differs most.
EMSCRIPTEN_KEEPALIVE uint32_t bench_memory(uint32_t megabytes, uint32_t passes)
{
    size_t n = (size_t)megabytes << 20;
    uint32_t *p = (uint32_t *)malloc(n);
    if (!p) return 0;
    size_t words = n / 4;
    for (size_t i = 0; i < words; i++) p[i] = (uint32_t)i;
    uint32_t sum = 0;
    size_t at = 0;
    for (uint32_t pass = 0; pass < passes; pass++)
        for (size_t i = 0; i < words; i++)
        {
            at = (at + 40503u + p[at] % 977u) % words;
            sum += p[at];
            p[at] = sum;
        }
    free(p);
    return sum;
}

EMSCRIPTEN_KEEPALIVE void release_all(void)
{
    while (block_count > 0) free(blocks[--block_count]);
}

// Asks for this many megabytes in 64 MB pieces and says how many it got. touch = 1 writes every page; touch = 0 writes one byte per 64 KB.
EMSCRIPTEN_KEEPALIVE double reserve_mb(double mb, int touch)
{
    release_all();
    double got = 0;
    const size_t block = (size_t)64 << 20;
    while (got < mb && block_count < 1024)
    {
        void *p = malloc(block);
        if (!p) break;
        if (touch) memset(p, 0xA5, block);
        else for (size_t i = 0; i < block; i += 1 << 16) ((volatile uint8_t *)p)[i] = 1;
        blocks[block_count++] = p;
        got += 64;
    }
    return got;
}

EMSCRIPTEN_KEEPALIVE double heap_mb(void) { return emscripten_get_heap_size() / 1048576.0; }
EMSCRIPTEN_KEEPALIVE int pointer_bits(void) { return (int)(sizeof(void *) * 8); }
