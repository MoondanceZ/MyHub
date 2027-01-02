#pragma once
#include <stdint.h>

namespace waves {
// These values are persisted in NVS and sent to DeskHub.
enum Style : uint8_t { Bars=0, Silk, Dots, Halo, Line, Count };
constexpr Style defaultStyle=Halo;
constexpr Style valid(uint8_t value){ return value<Count ? Style(value) : defaultStyle; }
}
