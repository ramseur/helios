// SPDX-License-Identifier: CC0-1.0
// Helios Check: a small WebAssembly app that shows whether this browser and this Helios host can run apps well.
// The C side does real work (a drawn animation, a CPU benchmark, memory allocation); web/shell.html shows what the
// browser reports about itself and about the keyboard, mouse and controller. No camera, microphone or network.
#include <emscripten.h>
#include <emscripten/heap.h>
#include <math.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#define WIDTH 320
#define HEIGHT 180
#define MAX_BLOCKS 512

static uint32_t frame[WIDTH * HEIGHT];
static void *blocks[MAX_BLOCKS];
static int block_count = 0;
static int frames = 0;
static int frames_at_last_report = 0;
static double last_report_ms = 0;

// Draws the finished picture on the page's canvas. The pixels live in WebAssembly memory; this copies them out once per frame.
EM_JS(void, js_present, (const uint32_t *pixels, int width, int height), {
  const canvas = document.getElementById('canvas');
  if (!canvas) return;
  if (canvas.width !== width) { canvas.width = width; canvas.height = height; }
  const image = new ImageData(new Uint8ClampedArray(HEAPU8.buffer, pixels, width * height * 4), width, height);
  canvas.getContext('2d').putImageData(image, 0, 0);
});

// Tells the page how it is going; the page shows the numbers.
EM_JS(void, js_stats, (int frame_count, double fps, int heap_mb, int allocated_mb), {
  if (Module.heliosStats) Module.heliosStats(frame_count, fps, heap_mb, allocated_mb);
});

static int allocated_mb(void) { return block_count; } // every block is 1 MB

static void tick(void) {
  const double now = emscripten_get_now();
  const float t = (float)(now / 1000.0);
  for (int y = 0; y < HEIGHT; y++) {
    for (int x = 0; x < WIDTH; x++) {
      const float v = sinf(x * 0.05f + t) + sinf(y * 0.07f - t * 1.3f) + sinf((x + y) * 0.03f + t * 0.7f);
      const uint32_t r = (uint32_t)(128.0f + 127.0f * sinf(v * 3.14159f));
      const uint32_t g = (uint32_t)(128.0f + 127.0f * sinf(v * 3.14159f + 2.1f));
      const uint32_t b = (uint32_t)(128.0f + 127.0f * sinf(v * 3.14159f + 4.2f));
      frame[y * WIDTH + x] = 0xFF000000u | (b << 16) | (g << 8) | r; // the canvas wants bytes in the order R, G, B, A
    }
  }
  js_present(frame, WIDTH, HEIGHT);
  frames++;

  if (now - last_report_ms >= 500.0) {
    const double fps = (frames - frames_at_last_report) * 1000.0 / (now - last_report_ms);
    js_stats(frames, fps, (int)(emscripten_get_heap_size() / (1024 * 1024)), allocated_mb());
    last_report_ms = now;
    frames_at_last_report = frames;
  }
}

// The functions below are called from the page's buttons.

EMSCRIPTEN_KEEPALIVE int helios_add(int a, int b) { return a + b; }

// Takes `mb` more megabytes and touches every page of them so the memory is really used. Returns the total taken, or -1 if it could not.
EMSCRIPTEN_KEEPALIVE int helios_grow(int mb) {
  for (int i = 0; i < mb; i++) {
    if (block_count >= MAX_BLOCKS) return -1;
    void *block = malloc(1024 * 1024);
    if (!block) return -1;
    for (size_t offset = 0; offset < 1024 * 1024; offset += 4096) ((volatile uint8_t *)block)[offset] = 1;
    blocks[block_count++] = block;
  }
  return block_count;
}

EMSCRIPTEN_KEEPALIVE int helios_release(void) {
  while (block_count > 0) free(blocks[--block_count]);
  return 0;
}

// A fixed amount of arithmetic, timed. Returns milliseconds; smaller is faster on the same computer.
EMSCRIPTEN_KEEPALIVE double helios_bench(int millions) {
  const double start = emscripten_get_now();
  double sum = 0.0;
  for (long i = 1; i <= (long)millions * 1000000L; i++) sum += sqrt((double)i) / (double)(i % 7 + 1);
  volatile double keep = sum; // stops the compiler removing the loop
  (void)keep;
  return emscripten_get_now() - start;
}

int main(void) {
  last_report_ms = emscripten_get_now();
  emscripten_set_main_loop(tick, 0, 1); // 0 = once per screen refresh
  return 0;
}
