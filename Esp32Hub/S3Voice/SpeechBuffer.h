#pragma once
#include <stdint.h>
#include <string.h>

namespace speech {
// Absolute byte counters for a single turn. Only unread PCM occupies PSRAM.
// Producer publishes its new end after copying. The player releases bytes
// only after they have been copied to the I2S buffer.
constexpr size_t second=32000, capacity=30*second, credit=5*second;
inline bool append(uint8_t* ring,size_t end,size_t played,const uint8_t* pcm,size_t n){
  if(played>end || end-played>capacity || n>capacity-(end-played)) return false;
  size_t at=end%capacity;
  size_t first=n<capacity-at?n:capacity-at;
  memcpy(ring+at,pcm,first);
  if(n>first) memcpy(ring,pcm+first,n-first);
  return true;
}
inline size_t contiguous(size_t played,size_t end){
  size_t room=capacity-played%capacity;
  return end-played<room?end-played:room;
}
}
