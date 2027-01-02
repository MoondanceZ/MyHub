#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <mmsystem.h>
#include <mmreg.h>
#include <ksmedia.h>
#include <wrl/client.h>

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <deque>
#include <mutex>
#include <new>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace {

constexpr int32_t kCodecAudioAdpcm = 6;
constexpr int32_t kTargetSampleRate = 48000;
constexpr int32_t kTargetChannels = 2;
constexpr int32_t kFrameSamples = 960; // 20ms @ 48kHz
constexpr int32_t kAdpcmHeaderBytes = 8;
constexpr int32_t kAdpcmBlockBytes = kAdpcmHeaderBytes + (kFrameSamples - 1); // 967 bytes

static constexpr int8_t kImaIndexTable[16] = {
    -1, -1, -1, -1, 2, 4, 6, 8,
    -1, -1, -1, -1, 2, 4, 6, 8
};

static constexpr int16_t kImaStepTable[89] = {
    7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
    19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
    50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
    130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
    337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
    876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
    2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
    5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
    15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
};

static inline int16_t ClampSample(int32_t v) {
  if (v > 32767) return 32767;
  if (v < -32768) return -32768;
  return static_cast<int16_t>(v);
}

static inline int32_t ClampIndex(int32_t idx) {
  if (idx < 0) return 0;
  if (idx > 88) return 88;
  return idx;
}

static inline uint8_t EncodeImaNibble(int16_t sample, int32_t& predictor, int32_t& index) {
  int32_t step = kImaStepTable[index];
  int32_t diff = static_cast<int32_t>(sample) - predictor;
  uint8_t nibble = 0;
  if (diff < 0) {
    nibble = 8;
    diff = -diff;
  }
  int32_t vpdiff = step >> 3;
  if (diff >= step) {
    nibble |= 4;
    diff -= step;
    vpdiff += step;
  }
  step >>= 1;
  if (diff >= step) {
    nibble |= 2;
    diff -= step;
    vpdiff += step;
  }
  step >>= 1;
  if (diff >= step) {
    nibble |= 1;
    vpdiff += step;
  }
  predictor += (nibble & 8) ? -vpdiff : vpdiff;
  predictor = ClampSample(predictor);
  index = ClampIndex(index + kImaIndexTable[nibble]);
  return nibble;
}

static inline int16_t DecodeImaNibble(uint8_t nibble, int32_t& predictor, int32_t& index) {
  int32_t step = kImaStepTable[index];
  int32_t vpdiff = step >> 3;
  if (nibble & 4) vpdiff += step;
  if (nibble & 2) vpdiff += step >> 1;
  if (nibble & 1) vpdiff += step >> 2;
  predictor += (nibble & 8) ? -vpdiff : vpdiff;
  predictor = ClampSample(predictor);
  index = ClampIndex(index + kImaIndexTable[nibble & 0x0F]);
  return static_cast<int16_t>(predictor);
}

static int32_t EncodeStereoAdpcmBlock(
    const int16_t* interleavedStereo,
    int32_t frameSamples,
    int32_t& stepIdxL,
    int32_t& stepIdxR,
    uint8_t* outBuf,
    int32_t outCap) {
  int32_t need = kAdpcmHeaderBytes + (frameSamples - 1);
  if (frameSamples < 1 || !interleavedStereo || !outBuf || outCap < need) return -1;

  int32_t predL = interleavedStereo[0];
  int32_t predR = interleavedStereo[1];
  stepIdxL = ClampIndex(stepIdxL);
  stepIdxR = ClampIndex(stepIdxR);

  outBuf[0] = static_cast<uint8_t>(predL & 0xFF);
  outBuf[1] = static_cast<uint8_t>((predL >> 8) & 0xFF);
  outBuf[2] = static_cast<uint8_t>(stepIdxL);
  outBuf[3] = 0;
  outBuf[4] = static_cast<uint8_t>(predR & 0xFF);
  outBuf[5] = static_cast<uint8_t>((predR >> 8) & 0xFF);
  outBuf[6] = static_cast<uint8_t>(stepIdxR);
  outBuf[7] = 0;

  for (int32_t i = 1; i < frameSamples; ++i) {
    uint8_t nL = EncodeImaNibble(interleavedStereo[i * 2], predL, stepIdxL);
    uint8_t nR = EncodeImaNibble(interleavedStereo[i * 2 + 1], predR, stepIdxR);
    outBuf[kAdpcmHeaderBytes + i - 1] = static_cast<uint8_t>((nL & 0x0F) | ((nR & 0x0F) << 4));
  }
  return need;
}

static int32_t DecodeStereoAdpcmBlock(
    const uint8_t* data,
    int32_t size,
    std::vector<int16_t>& outStereo) {
  if (!data || size < kAdpcmHeaderBytes) return 0;
  int32_t extraPairs = size - kAdpcmHeaderBytes;
  int32_t totalSamples = 1 + extraPairs;
  if (totalSamples > 4096) return 0;

  outStereo.resize(static_cast<size_t>(totalSamples) * 2);
  int32_t predL = static_cast<int16_t>(static_cast<uint16_t>(data[0]) | (static_cast<uint16_t>(data[1]) << 8));
  int32_t idxL = ClampIndex(data[2]);
  int32_t predR = static_cast<int16_t>(static_cast<uint16_t>(data[4]) | (static_cast<uint16_t>(data[5]) << 8));
  int32_t idxR = ClampIndex(data[6]);

  outStereo[0] = static_cast<int16_t>(predL);
  outStereo[1] = static_cast<int16_t>(predR);
  for (int32_t i = 1; i < totalSamples; ++i) {
    uint8_t packed = data[kAdpcmHeaderBytes + i - 1];
    outStereo[i * 2] = DecodeImaNibble(packed & 0x0F, predL, idxL);
    outStereo[i * 2 + 1] = DecodeImaNibble((packed >> 4) & 0x0F, predR, idxR);
  }
  return totalSamples;
}

// ============================================================================
// Host WASAPI Loopback Capture -> 48kHz Stereo IMA-ADPCM
// ============================================================================

class DesktopAudioCapture {
 public:
  DesktopAudioCapture() {
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    comInit_ = SUCCEEDED(hr);
  }

  ~DesktopAudioCapture() {
    ReleaseClient();
    if (comInit_) CoUninitialize();
  }

  int32_t Read(int32_t timeoutMs, uint8_t* outBuf, int32_t outCap, int32_t* outRate, int32_t* outCh) {
    if (!outBuf || outCap < kAdpcmBlockBytes) return -1;
    if (outRate) *outRate = kTargetSampleRate;
    if (outCh) *outCh = kTargetChannels;

    ULONGLONG deadline = GetTickCount64() + static_cast<ULONGLONG>(std::max(1, timeoutMs));
    while (true) {
      if (!client_) {
        if (!OpenDefaultLoopback()) {
          if (GetTickCount64() >= deadline) return 0;
          Sleep(25);
          continue;
        }
      }

      if (DrainPackets() < 0) {
        // Endpoint invalidated (headphone plug/unplug, Bluetooth switch, etc.) -> reopen automatically
        ReleaseClient();
        if (GetTickCount64() >= deadline) return 0;
        Sleep(25);
        continue;
      }

      if (pcmFifo_.size() >= static_cast<size_t>(kFrameSamples) * 2) {
        int16_t frame[kFrameSamples * 2];
        int32_t peak = 0;
        for (int32_t i = 0; i < kFrameSamples * 2; ++i) {
          int16_t s = pcmFifo_.front();
          pcmFifo_.pop_front();
          frame[i] = s;
          int32_t a = s < 0 ? -static_cast<int32_t>(s) : static_cast<int32_t>(s);
          if (a > peak) peak = a;
        }
        if (peak <= 8) {
          if (++silentFrames_ > 15) {
            // Suppress dead silence after 300ms hang time so idle sessions use 0 audio bandwidth.
            if (GetTickCount64() >= deadline) return 0;
            continue;
          }
        } else {
          silentFrames_ = 0;
        }
        return EncodeStereoAdpcmBlock(frame, kFrameSamples, stepIdxL_, stepIdxR_, outBuf, outCap);
      }

      if (GetTickCount64() >= deadline) return 0;
      Sleep(5);
    }
  }

 private:
  void ReleaseClient() {
    if (client_) client_->Stop();
    capture_.Reset();
    client_.Reset();
    device_.Reset();
    srcRate_ = 48000;
    srcChannels_ = 2;
    srcBits_ = 32;
    srcIsFloat_ = true;
    resamplePos_ = 0.0;
    hasPrevSample_ = false;
  }

  bool OpenDefaultLoopback() {
    ReleaseClient();
    ComPtr<IMMDeviceEnumerator> enumerator;
    if (FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator)))) {
      return false;
    }
    if (FAILED(enumerator->GetDefaultAudioEndpoint(eRender, eConsole, &device_)) || !device_) {
      return false;
    }
    if (FAILED(device_->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr,
                                  reinterpret_cast<void**>(client_.GetAddressOf()))) || !client_) {
      ReleaseClient();
      return false;
    }

    WAVEFORMATEX* mix = nullptr;
    if (FAILED(client_->GetMixFormat(&mix)) || !mix) {
      ReleaseClient();
      return false;
    }

    srcRate_ = static_cast<int32_t>(mix->nSamplesPerSec);
    srcChannels_ = static_cast<int32_t>(mix->nChannels);
    srcBits_ = static_cast<int32_t>(mix->wBitsPerSample);
    srcIsFloat_ = false;
    if (mix->wFormatTag == WAVE_FORMAT_IEEE_FLOAT) {
      srcIsFloat_ = true;
    } else if (mix->wFormatTag == WAVE_FORMAT_EXTENSIBLE && mix->cbSize >= 22) {
      const auto* ext = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(mix);
      if (IsEqualGUID(ext->SubFormat, KSDATAFORMAT_SUBTYPE_IEEE_FLOAT)) {
        srcIsFloat_ = true;
      }
    }

    if (srcRate_ <= 0 || srcChannels_ <= 0 || (!srcIsFloat_ && srcBits_ != 16 && srcBits_ != 32)) {
      CoTaskMemFree(mix);
      ReleaseClient();
      return false;
    }

    constexpr REFERENCE_TIME kBufferDuration = 500000; // 50ms
    HRESULT hr = client_->Initialize(
        AUDCLNT_SHAREMODE_SHARED,
        AUDCLNT_STREAMFLAGS_LOOPBACK,
        kBufferDuration,
        0,
        mix,
        nullptr);
    CoTaskMemFree(mix);
    if (FAILED(hr)) {
      ReleaseClient();
      return false;
    }

    if (FAILED(client_->GetService(IID_PPV_ARGS(&capture_))) || !capture_) {
      ReleaseClient();
      return false;
    }
    if (FAILED(client_->Start())) {
      ReleaseClient();
      return false;
    }
    return true;
  }

  static inline float ClampFloat(float v) {
    if (v > 1.0f) return 1.0f;
    if (v < -1.0f) return -1.0f;
    return v;
  }

  void ReadStereoFloatSample(const uint8_t* ptr, float& outL, float& outR) const {
    auto readCh = [&](int32_t ch) -> float {
      if (ch >= srcChannels_) return 0.0f;
      if (srcIsFloat_ && srcBits_ == 32) {
        float v = 0.0f;
        std::memcpy(&v, ptr + ch * 4, 4);
        return v;
      }
      if (!srcIsFloat_ && srcBits_ == 16) {
        int16_t v = 0;
        std::memcpy(&v, ptr + ch * 2, 2);
        return static_cast<float>(v) / 32768.0f;
      }
      if (!srcIsFloat_ && srcBits_ == 32) {
        int32_t v = 0;
        std::memcpy(&v, ptr + ch * 4, 4);
        return static_cast<float>(v) / 2147483648.0f;
      }
      return 0.0f;
    };

    if (srcChannels_ == 1) {
      float m = readCh(0);
      outL = m;
      outR = m;
    } else if (srcChannels_ == 2) {
      outL = readCh(0);
      outR = readCh(1);
    } else if (srcChannels_ >= 6) {
      // Standard 5.1 / 7.1 layout: FL, FR, FC, LFE, BL, BR
      float c = readCh(2) * 0.707f;
      float sl = readCh(4) * 0.5f;
      float sr = readCh(5) * 0.5f;
      outL = readCh(0) + c + sl;
      outR = readCh(1) + c + sr;
    } else {
      outL = readCh(0);
      outR = readCh(1);
    }
    outL = ClampFloat(outL);
    outR = ClampFloat(outR);
  }

  void PushStereoFloat(float l, float r) {
    // Cap FIFO at ~120ms to avoid unbounded latency if consumer stalls
    constexpr size_t kMaxFifoSamples = static_cast<size_t>(kFrameSamples) * 2 * 6;
    if (pcmFifo_.size() >= kMaxFifoSamples) {
      pcmFifo_.erase(pcmFifo_.begin(), pcmFifo_.begin() + kFrameSamples * 2);
    }
    pcmFifo_.push_back(ClampSample(static_cast<int32_t>(std::lround(l * 32767.0f))));
    pcmFifo_.push_back(ClampSample(static_cast<int32_t>(std::lround(r * 32767.0f))));
  }

  int32_t DrainPackets() {
    if (!capture_) return -1;
    UINT32 packetFrames = 0;
    HRESULT hr = capture_->GetNextPacketSize(&packetFrames);
    if (hr == AUDCLNT_E_DEVICE_INVALIDATED || hr == AUDCLNT_E_SERVICE_NOT_RUNNING) return -1;
    if (FAILED(hr)) return -1;

    const int32_t bytesPerFrame = srcChannels_ * (srcBits_ / 8);
    const double step = static_cast<double>(srcRate_) / static_cast<double>(kTargetSampleRate);

    while (packetFrames > 0) {
      BYTE* data = nullptr;
      UINT32 numFrames = 0;
      DWORD flags = 0;
      hr = capture_->GetBuffer(&data, &numFrames, &flags, nullptr, nullptr);
      if (hr == AUDCLNT_E_DEVICE_INVALIDATED || hr == AUDCLNT_E_SERVICE_NOT_RUNNING) return -1;
      if (FAILED(hr)) return -1;

      bool silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || !data;
      if (silent && silentFrames_ > 15 && pcmFifo_.empty()) {
        // Fast path: endpoint is already completely silent and we have no tail to flush
        capture_->ReleaseBuffer(numFrames);
      } else {
        if (srcRate_ == kTargetSampleRate) {
          for (UINT32 i = 0; i < numFrames; ++i) {
            float l = 0.0f, r = 0.0f;
            if (!silent) ReadStereoFloatSample(data + static_cast<size_t>(i) * bytesPerFrame, l, r);
            PushStereoFloat(l, r);
          }
        } else {
          // Linear resampling to 48kHz stereo
          for (UINT32 i = 0; i < numFrames; ++i) {
            float curL = 0.0f, curR = 0.0f;
            if (!silent) ReadStereoFloatSample(data + static_cast<size_t>(i) * bytesPerFrame, curL, curR);
            if (!hasPrevSample_) {
              prevL_ = curL;
              prevR_ = curR;
              hasPrevSample_ = true;
              resamplePos_ = 0.0;
            }
            while (resamplePos_ < 1.0) {
              float t = static_cast<float>(resamplePos_);
              PushStereoFloat(prevL_ + (curL - prevL_) * t, prevR_ + (curR - prevR_) * t);
              resamplePos_ += step;
            }
            resamplePos_ -= 1.0;
            prevL_ = curL;
            prevR_ = curR;
          }
        }
        capture_->ReleaseBuffer(numFrames);
      }

      packetFrames = 0;
      hr = capture_->GetNextPacketSize(&packetFrames);
      if (FAILED(hr)) return -1;
    }
    return 0;
  }

  bool comInit_ = false;
  ComPtr<IMMDevice> device_;
  ComPtr<IAudioClient> client_;
  ComPtr<IAudioCaptureClient> capture_;
  int32_t srcRate_ = 48000;
  int32_t srcChannels_ = 2;
  int32_t srcBits_ = 32;
  bool srcIsFloat_ = true;
  double resamplePos_ = 0.0;
  float prevL_ = 0.0f;
  float prevR_ = 0.0f;
  bool hasPrevSample_ = false;
  std::deque<int16_t> pcmFifo_;
  int32_t stepIdxL_ = 0;
  int32_t stepIdxR_ = 0;
  int32_t silentFrames_ = 100;
};

// ============================================================================
// PC Viewer Audio Player (WinMM waveOut, 48kHz 16-bit Stereo, bounded low-latency ring)
// ============================================================================

class DesktopAudioPlayer {
 public:
  DesktopAudioPlayer() = default;
  ~DesktopAudioPlayer() { Close(); }

  void Push(int32_t codec, int32_t sampleRate, int32_t channels, const uint8_t* data, int32_t size) {
    if (codec != kCodecAudioAdpcm || !data || size < kAdpcmHeaderBytes) return;
    if (sampleRate <= 0) sampleRate = kTargetSampleRate;
    if (channels != 2) return;

    std::vector<int16_t> decoded;
    int32_t samples = DecodeStereoAdpcmBlock(data, size, decoded);
    if (samples <= 0) return;

    std::lock_guard<std::mutex> lk(mu_);
    if (!EnsureOpenLocked(sampleRate, channels)) return;
    ReapDoneLocked();

    // Keep latency tight (~40..160ms): if network burst queues >8 buffers, drop excess cleanly.
    if (inFlight_ >= kMaxInFlight) return;

    Slot* freeSlot = nullptr;
    for (auto& s : slots_) {
      if (!s.inUse) {
        freeSlot = &s;
        break;
      }
    }
    if (!freeSlot) return;

    size_t byteLen = decoded.size() * sizeof(int16_t);
    freeSlot->pcm.resize(byteLen);
    std::memcpy(freeSlot->pcm.data(), decoded.data(), byteLen);
    std::memset(&freeSlot->hdr, 0, sizeof(WAVEHDR));
    freeSlot->hdr.lpData = reinterpret_cast<LPSTR>(freeSlot->pcm.data());
    freeSlot->hdr.dwBufferLength = static_cast<DWORD>(byteLen);

    if (waveOutPrepareHeader(waveOut_, &freeSlot->hdr, sizeof(WAVEHDR)) != MMSYSERR_NOERROR) {
      return;
    }
    MMRESULT wr = waveOutWrite(waveOut_, &freeSlot->hdr, sizeof(WAVEHDR));
    if (wr != MMSYSERR_NOERROR) {
      waveOutUnprepareHeader(waveOut_, &freeSlot->hdr, sizeof(WAVEHDR));
      // Output device may have changed/disconnected -> close so next packet reopens cleanly.
      CloseLocked();
      return;
    }
    freeSlot->inUse = true;
    inFlight_++;
  }

  void Clear() {
    std::lock_guard<std::mutex> lk(mu_);
    if (!waveOut_) return;
    waveOutReset(waveOut_);
    ReapDoneLocked();
  }

  void Close() {
    std::lock_guard<std::mutex> lk(mu_);
    CloseLocked();
  }

 private:
  struct Slot {
    WAVEHDR hdr{};
    std::vector<uint8_t> pcm;
    bool inUse = false;
  };

  static constexpr int kSlotCount = 12;
  static constexpr int kMaxInFlight = 8; // <= 160ms max buffered playback

  bool EnsureOpenLocked(int32_t sampleRate, int32_t channels) {
    if (waveOut_ && openRate_ == sampleRate && openChannels_ == channels) return true;
    CloseLocked();

    WAVEFORMATEX wfx{};
    wfx.wFormatTag = WAVE_FORMAT_PCM;
    wfx.nChannels = static_cast<WORD>(channels);
    wfx.nSamplesPerSec = static_cast<DWORD>(sampleRate);
    wfx.wBitsPerSample = 16;
    wfx.nBlockAlign = static_cast<WORD>(channels * 2);
    wfx.nAvgBytesPerSec = wfx.nSamplesPerSec * wfx.nBlockAlign;

    if (waveOutOpen(&waveOut_, WAVE_MAPPER, &wfx, 0, 0, CALLBACK_NULL) != MMSYSERR_NOERROR) {
      waveOut_ = nullptr;
      return false;
    }
    openRate_ = sampleRate;
    openChannels_ = channels;
    return true;
  }

  void ReapDoneLocked() {
    if (!waveOut_) return;
    for (auto& s : slots_) {
      if (!s.inUse) continue;
      if ((s.hdr.dwFlags & WHDR_DONE) != 0) {
        waveOutUnprepareHeader(waveOut_, &s.hdr, sizeof(WAVEHDR));
        s.inUse = false;
        if (inFlight_ > 0) inFlight_--;
      }
    }
  }

  void CloseLocked() {
    if (!waveOut_) return;
    waveOutReset(waveOut_);
    for (auto& s : slots_) {
      if (s.inUse) {
        waveOutUnprepareHeader(waveOut_, &s.hdr, sizeof(WAVEHDR));
        s.inUse = false;
      }
    }
    inFlight_ = 0;
    waveOutClose(waveOut_);
    waveOut_ = nullptr;
    openRate_ = 0;
    openChannels_ = 0;
  }

  std::mutex mu_;
  HWAVEOUT waveOut_ = nullptr;
  int32_t openRate_ = 0;
  int32_t openChannels_ = 0;
  int inFlight_ = 0;
  Slot slots_[kSlotCount];
};

} // namespace

extern "C" {

__declspec(dllexport) void* __cdecl DesktopAudioCaptureCreate() {
  return new (std::nothrow) DesktopAudioCapture();
}

__declspec(dllexport) int32_t __cdecl DesktopAudioCaptureRead(
    void* handle,
    int32_t timeoutMs,
    uint8_t* outBuf,
    int32_t outCap,
    int32_t* outRate,
    int32_t* outChannels) {
  if (!handle) return -1;
  return static_cast<DesktopAudioCapture*>(handle)->Read(timeoutMs, outBuf, outCap, outRate, outChannels);
}

__declspec(dllexport) void __cdecl DesktopAudioCaptureDestroy(void* handle) {
  if (!handle) return;
  delete static_cast<DesktopAudioCapture*>(handle);
}

__declspec(dllexport) void* __cdecl DesktopAudioPlayerCreate() {
  return new (std::nothrow) DesktopAudioPlayer();
}

__declspec(dllexport) void __cdecl DesktopAudioPlayerPush(
    void* handle,
    int32_t codec,
    int32_t sampleRate,
    int32_t channels,
    const uint8_t* data,
    int32_t size) {
  if (!handle) return;
  static_cast<DesktopAudioPlayer*>(handle)->Push(codec, sampleRate, channels, data, size);
}

__declspec(dllexport) void __cdecl DesktopAudioPlayerClear(void* handle) {
  if (!handle) return;
  static_cast<DesktopAudioPlayer*>(handle)->Clear();
}

__declspec(dllexport) void __cdecl DesktopAudioPlayerDestroy(void* handle) {
  if (!handle) return;
  delete static_cast<DesktopAudioPlayer*>(handle);
}

} // extern "C"
