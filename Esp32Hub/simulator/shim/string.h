#pragma once
#include <stddef.h>
inline size_t strlen(const char* s) {
  size_t n = 0;
  while (s[n]) ++n;
  return n;
}
inline void* memcpy(void* dst, const void* src, size_t count) {
  return __builtin_memcpy(dst,src,count);
}
inline void* memset(void* dst, int value, size_t count) {
  return __builtin_memset(dst,value,count);
}
