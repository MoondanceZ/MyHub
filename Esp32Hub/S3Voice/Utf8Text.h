#pragma once
#include <stdint.h>
#include <stddef.h>
#include <math.h>
#include <algorithm>
#include "SettingsArt.h"
#include "WavePanel.h"

namespace deviceui {

// Reusable anti-aliased UTF-8 text renderer backed by SettingsArt.h's built-in
// ASCII + full CJK Hanzi glyph atlas. Zero dynamic allocation, supports exact
// fractional downscaling (e.g. 3/4 = 18px, 5/6 = 20px, 2/3 = 16px) for crisp
// city names, weather warnings, hourly cards, and settings controls on 480x480.
namespace utf8 {

template<size_t N>
inline int findKey(const uint16_t (&keys)[N], unsigned c) {
  int lo = 0, hi = int(N);
  while (lo < hi) {
    int mid = (lo + hi) / 2;
    if (keys[mid] < c) lo = mid + 1;
    else hi = mid;
  }
  return lo < int(N) && keys[lo] == c ? lo : -1;
}

inline unsigned nextCodepoint(const char*& t) {
  unsigned c = uint8_t(*t++);
  if (c == '\n' || c == '\r' || c == '\t') return ' ';
  if (c < 128) return c >= 32 ? c : '?';
  int count = c >= 240 ? 3 : c >= 224 ? 2 : c >= 192 ? 1 : 0;
  if (!count) return '?';
  c &= 0x7f >> (count + 1);
  while (count--) {
    if ((uint8_t(*t) & 0xc0) != 0x80) return '?';
    c = c * 64 + (uint8_t(*t++) & 63);
  }
  if (c == 0x3000) return ' ';
  if (c >= 0xff01 && c <= 0xff5e && findKey(letters, c) < 0) return c - 0xfee0;
  return c < 128 || c > 65535 ? '?' : c;
}

constexpr int kDegreeGlyph = -1000000;

inline int lookupGlyph(unsigned c) {
  if (c == 0x00B0) return kDegreeGlyph;
  int id = findKey(letters, c);
  if (id >= 0) return id;
  int i = findKey(han, c);
  return i < 0 ? findKey(letters, '?') : -1 - i;
}

inline int rawAdvance(int id) {
  if (id == kDegreeGlyph) return 10;
  return id < 0 ? 23 : int(boxes[id][1]) - 1;
}

inline int scaledAdvance(int id, int num, int den) {
  int a = (rawAdvance(id) * num + den / 2) / den;
  return a < 1 ? 1 : a;
}

inline int measure(const char* s, int num = 1, int den = 1, int maxChars = 48) {
  if (!s) return 0;
  int w = 0, n = 0;
  while (*s && n < maxChars) {
    w += scaledAdvance(lookupGlyph(nextCodepoint(s)), num, den);
    ++n;
  }
  return w;
}

inline void blitScaledGlyph(uint16_t* pixels, int id, int left, int cy, uint16_t color, int num, int den) {
  if (id == kDegreeGlyph) {
    const float sc = float(num) / float(den);
    const float outerR = (std::max)(2.4f, 3.6f * sc);
    const float innerR = (std::max)(1.0f, outerR - (std::max)(1.15f, 1.5f * sc));
    const float cx = float(left) + outerR + 0.6f;
    const float rcy = float(cy) - 5.8f * sc;
    int x0 = int(cx - outerR - 1.5f), x1 = int(cx + outerR + 1.5f);
    int y0 = int(rcy - outerR - 1.5f), y1 = int(rcy + outerR + 1.5f);
    for (int py = y0; py <= y1; ++py) {
      if (py < 0 || py >= 480) continue;
      float dy = (py + 0.5f) - rcy;
      uint16_t* row = pixels + py * 480;
      for (int px = x0; px <= x1; ++px) {
        if (px < 0 || px >= 480) continue;
        float dx = (px + 0.5f) - cx;
        float d = sqrtf(dx * dx + dy * dy);
        float aOut = (std::min)(1.f, outerR + 0.5f - d);
        float aIn = (std::min)(1.f, d - (innerR - 0.5f));
        float a = (std::min)(aOut, aIn);
        if (a > 0.04f) row[px] = waves::mix(row[px], color, int(a * 255.f) + 1);
      }
    }
    return;
  }
  const bool isAscii = id >= 0;
  const int srcW = isAscii ? int(boxes[id][1]) : 24;
  const int srcH = isAscii ? 30 : 24;
  const uint8_t* src = isAscii ? (ink + boxes[id][0]) : (ssidInk + (-1 - id) * 144);

  auto sampleAlpha = [&](int sx, int sy) -> int {
    if (sx < 0 || sx >= srcW || sy < 0 || sy >= srcH) return 0;
    int k = sy * srcW + sx;
    if (isAscii) {
      int a4 = (k & 1) ? (src[k >> 1] & 15) : (src[k >> 1] >> 4);
      return a4 * 17; // 0..255
    }
    int a2 = (src[k >> 2] >> (6 - 2 * (k & 3))) & 3;
    return a2 * 85; // 0..255
  };

  const int dstW = (srcW * num + den - 1) / den;
  const int dstH = (srcH * num + den - 1) / den;
  // Keep ASCII (30px, center=15) and Hanzi (24px, center=13) on identical visual baseline
  const int topOffset = isAscii ? ((15 * num + den / 2) / den) : ((13 * num + den / 2) / den);
  const int top = cy - topOffset;

  if (num == den) {
    for (int j = 0; j < srcH; ++j) {
      int py = top + j;
      if (py < 0 || py >= 480) continue;
      uint16_t* row = pixels + py * 480;
      for (int i = 0; i < srcW; ++i) {
        int px = left + i;
        if (px < 0 || px >= 480) continue;
        int a = sampleAlpha(i, j);
        if (a) row[px] = waves::mix(row[px], color, a + 1);
      }
    }
    return;
  }

  for (int j = 0; j < dstH; ++j) {
    int py = top + j;
    if (py < 0 || py >= 480) continue;
    // Map destination pixel center to source pixel coordinate (fixed point * 256)
    int syFp = ((j * 2 + 1) * den * 128) / num - 128;
    if (syFp < 0) syFp = 0;
    int sy0 = syFp >> 8, fy = syFp & 255;
    int sy1 = sy0 + 1 < srcH ? sy0 + 1 : srcH - 1;
    uint16_t* row = pixels + py * 480;
    for (int i = 0; i < dstW; ++i) {
      int px = left + i;
      if (px < 0 || px >= 480) continue;
      int sxFp = ((i * 2 + 1) * den * 128) / num - 128;
      if (sxFp < 0) sxFp = 0;
      int sx0 = sxFp >> 8, fx = sxFp & 255;
      int sx1 = sx0 + 1 < srcW ? sx0 + 1 : srcW - 1;
      int a00 = sampleAlpha(sx0, sy0), a10 = sampleAlpha(sx1, sy0);
      int a01 = sampleAlpha(sx0, sy1), a11 = sampleAlpha(sx1, sy1);
      int topA = a00 * (256 - fx) + a10 * fx;
      int botA = a01 * (256 - fx) + a11 * fx;
      int a = (topA * (256 - fy) + botA * fy) >> 16;
      if (a > 6) row[px] = waves::mix(row[px], color, a + 1);
    }
  }
}

// Draws UTF-8 text and returns the left x coordinate of the rendered span.
// align: -1=left, 0=center, +1=right.
inline int draw(uint16_t* pixels, const char* s, int anchorX, int cy, uint16_t color,
                int limit = 400, int num = 1, int den = 1, int align = 0) {
  if (!pixels || !s || !*s) return anchorX;
  int ids[48], steps[48], n = 0, width = 0;
  while (*s && n < 48) {
    int id = lookupGlyph(nextCodepoint(s));
    int adv = scaledAdvance(id, num, den);
    if (width + adv > limit) break;
    ids[n] = id;
    steps[n++] = adv;
    width += adv;
  }
  int startX = align < 0 ? anchorX : align > 0 ? anchorX - width : anchorX - width / 2;
  int x = startX;
  for (int j = 0; j < n; ++j) {
    blitScaledGlyph(pixels, ids[j], x, cy, color, num, den);
    x += steps[j];
  }
  return startX;
}

} // namespace utf8
} // namespace deviceui
