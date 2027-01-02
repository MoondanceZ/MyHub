#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <windowsx.h>
#include <d3d11.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <codecapi.h>
#include <strmif.h>
#include <wincodec.h>
#include <wrl/client.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <condition_variable>
#include <cstdint>
#include <cstring>
#include <deque>
#include <mutex>
#include <new>
#include <string>
#include <thread>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace {

constexpr int32_t kCodecH264 = 1;
constexpr int32_t kCodecJpeg = 2;
constexpr int32_t kCodecHevc = 5;

constexpr uint32_t kFlagKeyFrame = 1u << 0;
constexpr uint32_t kFlagConfig = 1u << 1;

// Event callback kinds sent to managed C# host
constexpr int32_t kEvtMouseMove = 1;
constexpr int32_t kEvtMouseButton = 2;   // a=btn(0=L,1=R,2=M,3=X1,4=X2), b=down(1/0)
constexpr int32_t kEvtMouseWheel = 3;    // a=dx, b=dy
constexpr int32_t kEvtKey = 4;           // a=vk, b=down(1/0)
constexpr int32_t kEvtClosed = 5;
constexpr int32_t kEvtSelectMonitor = 6; // a=monitorIndex
constexpr int32_t kEvtSetQuality = 7;    // a=presetIndex (0..4)
constexpr int32_t kEvtSetFps = 8;        // a=fps (30/60)
constexpr int32_t kEvtSetCodec = 9;      // a=codecIndex (0=auto,1=hevc,2=h264,3=jpeg)
constexpr int32_t kEvtSetCursor = 10;    // a=show(1/0)
constexpr int32_t kEvtShortcut = 11;     // a=shortcutId
constexpr int32_t kEvtClipboardPush = 12;
constexpr int32_t kEvtClipboardPull = 13;
constexpr int32_t kEvtReconnect = 14;
constexpr int32_t kEvtReleaseKeys = 15;
constexpr int32_t kEvtFocusGained = 16;
constexpr int32_t kEvtSetAudio = 17;     // a=enabled(1/0)

// Shortcut IDs
constexpr int32_t kScWin = 1;
constexpr int32_t kScAltTab = 2;
constexpr int32_t kScWinD = 3;
constexpr int32_t kScTaskMgr = 4;
constexpr int32_t kScLock = 5;
constexpr int32_t kScWinE = 6;
constexpr int32_t kScAltF4 = 7;

// Custom window messages
constexpr UINT WM_APP_NEW_FRAME = WM_APP + 10;
constexpr UINT WM_APP_UPDATE_UI = WM_APP + 11;
constexpr UINT WM_APP_DESTROY = WM_APP + 12;
constexpr UINT WM_APP_BRING_FRONT = WM_APP + 13;

constexpr UINT_PTR kTimerHideBar = 101;
constexpr int kToolbarHeight = 40;

// Menu command IDs
constexpr UINT kCmdMonBase = 2000;
constexpr UINT kCmdQualBase = 2100;
constexpr UINT kCmdFps30 = 2200;
constexpr UINT kCmdFps60 = 2201;
constexpr UINT kCmdCodecBase = 2210;
constexpr UINT kCmdToggleCursor = 2220;
constexpr UINT kCmdScBase = 2300;
constexpr UINT kCmdClipPush = 2400;
constexpr UINT kCmdClipPull = 2401;
constexpr UINT kCmdReconnect = 2402;

using ViewerEventFn = void(__cdecl*)(void* userData, int32_t kind, int32_t a, int32_t b, double fx, double fy);

static std::atomic<int> g_mfRefCount{0};
static void EnsureMfStartup() {
  if (g_mfRefCount.fetch_add(1) == 0) {
    MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET);
  }
}
static void ReleaseMf() {
  if (g_mfRefCount.fetch_sub(1) == 1) {
    MFShutdown();
  }
}

static inline uint8_t ClampByte(int v) {
  return v < 0 ? 0 : (v > 255 ? 255 : static_cast<uint8_t>(v));
}

// Fast BT.709 NV12 -> BGRA32 conversion (used when MFT outputs NV12 CPU buffer)
static void ConvertNv12ToBgra(
    const uint8_t* nv12,
    int stride,
    int width,
    int height,
    int uvOffsetY,
    uint8_t* dstBgra) {
  const uint8_t* yPlane = nv12;
  const uint8_t* uvPlane = nv12 + static_cast<size_t>(stride) * uvOffsetY;
  for (int y = 0; y < height; ++y) {
    const uint8_t* yRow = yPlane + static_cast<size_t>(y) * stride;
    const uint8_t* uvRow = uvPlane + static_cast<size_t>(y >> 1) * stride;
    uint8_t* outRow = dstBgra + static_cast<size_t>(y) * width * 4;
    for (int x = 0; x < width; ++x) {
      int c = static_cast<int>(yRow[x]) - 16;
      if (c < 0) c = 0;
      int uvIdx = (x & ~1);
      int d = static_cast<int>(uvRow[uvIdx]) - 128;
      int e = static_cast<int>(uvRow[uvIdx + 1]) - 128;
      int yScaled = 298 * c;
      int r = (yScaled + 459 * e + 128) >> 8;
      int g = (yScaled - 55 * d - 136 * e + 128) >> 8;
      int b = (yScaled + 541 * d + 128) >> 8;
      outRow[x * 4 + 0] = ClampByte(b);
      outRow[x * 4 + 1] = ClampByte(g);
      outRow[x * 4 + 2] = ClampByte(r);
      outRow[x * 4 + 3] = 255;
    }
  }
}

enum class DecodedKind : int32_t {
  None = 0,
  GpuNv12 = 1,
  CpuNv12 = 2,
  CpuBgra = 3,
};

struct DecodedSurface {
  DecodedKind kind = DecodedKind::None;
  int32_t width = 0;
  int32_t height = 0;
  int32_t stride = 0;
  int32_t uvOffsetY = 0;
  ComPtr<ID3D11Texture2D> gpuTex;
  std::vector<uint8_t> cpuBuf;
};

// Decodes H.264 / HEVC (DXVA D3D11 hardware MFT with SW NV12 fallback) and JPEG (WIC)
class FrameDecoder {
 public:
  FrameDecoder() {
    EnsureMfStartup();
  }
  ~FrameDecoder() {
    ResetMft();
    wic_.Reset();
    dxgiMgr_.Reset();
    d3dCtx_.Reset();
    d3dDev_.Reset();
    ReleaseMf();
  }

  void SetD3DManager(IMFDXGIDeviceManager* mgr, ID3D11Device* dev, ID3D11DeviceContext* ctx) {
    dxgiMgr_ = mgr;
    d3dDev_ = dev;
    d3dCtx_ = ctx;
  }

  void ResetForDeviceLoss() {
    ResetMft();
    for (int i = 0; i < 2; ++i) gpuPool_[i].Reset();
    gpuPoolW_ = gpuPoolH_ = 0;
    dxgiMgr_.Reset();
    d3dCtx_.Reset();
    d3dDev_.Reset();
  }

  bool Decode(
      int32_t codec,
      uint32_t flags,
      int32_t hintW,
      int32_t hintH,
      const uint8_t* data,
      int32_t size,
      DecodedSurface& out) {
    if (!data || size <= 0) return false;
    if (codec == kCodecJpeg) {
      int32_t w = 0, h = 0;
      if (!DecodeJpeg(data, size, out.cpuBuf, w, h)) return false;
      out.kind = DecodedKind::CpuBgra;
      out.width = w;
      out.height = h;
      out.stride = w * 4;
      out.uvOffsetY = 0;
      out.gpuTex.Reset();
      return true;
    }
    if (codec == kCodecH264 || codec == kCodecHevc) {
      return DecodeMfVideo(codec, flags, hintW, hintH, data, size, out);
    }
    return false;
  }

 private:
  void ResetMft() {
    if (mft_) {
      mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
      mft_->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
      if (usingD3D_) {
        mft_->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, 0);
      }
    }
    reusableOutBuf_.Reset();
    reusableOutSample_.Reset();
    reusableOutCap_ = 0;
    mft_.Reset();
    activeCodec_ = 0;
    frameW_ = 0;
    frameH_ = 0;
    visW_ = 0;
    visH_ = 0;
    stride_ = 0;
    outIsRgb32_ = false;
    usingD3D_ = false;
    pendingConfig_.clear();
  }

  bool EnsureGpuPool(int32_t w, int32_t h) {
    if (!d3dDev_ || w <= 0 || h <= 0) return false;
    int32_t alignedW = (w + 1) & ~1;
    int32_t alignedH = (h + 1) & ~1;
    if (gpuPool_[0] && gpuPool_[1] && gpuPoolW_ == alignedW && gpuPoolH_ == alignedH) return true;
    for (int i = 0; i < 2; ++i) gpuPool_[i].Reset();
    D3D11_TEXTURE2D_DESC td{};
    td.Width = static_cast<UINT>(alignedW);
    td.Height = static_cast<UINT>(alignedH);
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_NV12;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    for (int i = 0; i < 2; ++i) {
      if (FAILED(d3dDev_->CreateTexture2D(&td, nullptr, &gpuPool_[i]))) {
        gpuPool_[0].Reset();
        gpuPool_[1].Reset();
        return false;
      }
    }
    gpuPoolW_ = alignedW;
    gpuPoolH_ = alignedH;
    return true;
  }

  bool EnsureWic() {
    if (wic_) return true;
    HRESULT hr = CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wic_));
    return SUCCEEDED(hr) && wic_ != nullptr;
  }

  bool DecodeJpeg(
      const uint8_t* data,
      int32_t size,
      std::vector<uint8_t>& outBgra,
      int32_t& outW,
      int32_t& outH) {
    if (!EnsureWic()) return false;
    ComPtr<IWICStream> stream;
    if (FAILED(wic_->CreateStream(&stream))) return false;
    if (FAILED(stream->InitializeFromMemory(const_cast<BYTE*>(data), static_cast<DWORD>(size)))) return false;

    ComPtr<IWICBitmapDecoder> decoder;
    if (FAILED(wic_->CreateDecoderFromStream(stream.Get(), nullptr, WICDecodeMetadataCacheOnLoad, &decoder))) return false;
    ComPtr<IWICBitmapFrameDecode> frame;
    if (FAILED(decoder->GetFrame(0, &frame))) return false;

    UINT w = 0, h = 0;
    if (FAILED(frame->GetSize(&w, &h)) || w == 0 || h == 0 || w > 8192 || h > 8192) return false;

    ComPtr<IWICFormatConverter> conv;
    if (FAILED(wic_->CreateFormatConverter(&conv))) return false;
    if (FAILED(conv->Initialize(frame.Get(), GUID_WICPixelFormat32bppBGRA, WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom)))
      return false;

    outBgra.resize(static_cast<size_t>(w) * h * 4);
    if (FAILED(conv->CopyPixels(nullptr, w * 4, static_cast<UINT>(outBgra.size()), outBgra.data())))
      return false;
    outW = static_cast<int32_t>(w);
    outH = static_cast<int32_t>(h);
    return true;
  }

  bool ConfigureOutputType() {
    if (!mft_) return false;
    // Prefer NV12: natively supported by D3D11 DXVA hardware decode AND ID3D11VideoProcessor on GPU (0% CPU CSC).
    ComPtr<IMFMediaType> chosen;
    bool chosenRgb = false;
    for (DWORD i = 0;; ++i) {
      ComPtr<IMFMediaType> mt;
      HRESULT hr = mft_->GetOutputAvailableType(0, i, &mt);
      if (hr == MF_E_NO_MORE_TYPES || FAILED(hr)) break;
      GUID sub{};
      if (SUCCEEDED(mt->GetGUID(MF_MT_SUBTYPE, &sub))) {
        if (sub == MFVideoFormat_NV12) {
          chosen = mt;
          chosenRgb = false;
          break;
        }
        if (sub == MFVideoFormat_RGB32 && !chosen) {
          chosen = mt;
          chosenRgb = true;
        }
      }
    }
    if (!chosen) return false;
    if (FAILED(mft_->SetOutputType(0, chosen.Get(), 0))) return false;

    outIsRgb32_ = chosenRgb;
    UINT32 w = 0, h = 0;
    if (SUCCEEDED(MFGetAttributeSize(chosen.Get(), MF_MT_FRAME_SIZE, &w, &h)) && w > 0 && h > 0) {
      frameW_ = static_cast<int32_t>(w);
      frameH_ = static_cast<int32_t>(h);
    }
    UINT32 strideAttr = 0;
    if (SUCCEEDED(chosen->GetUINT32(MF_MT_DEFAULT_STRIDE, &strideAttr)) && strideAttr != 0) {
      int32_t signedStride = static_cast<int32_t>(strideAttr);
      stride_ = signedStride < 0 ? -signedStride : signedStride;
    } else {
      stride_ = outIsRgb32_ ? frameW_ * 4 : frameW_;
    }
    MFVideoArea area{};
    UINT32 blobSize = 0;
    if (SUCCEEDED(chosen->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, reinterpret_cast<UINT8*>(&area), sizeof(area), &blobSize)) &&
        area.Area.cx > 0 && area.Area.cy > 0) {
      visW_ = area.Area.cx;
      visH_ = area.Area.cy;
    } else {
      visW_ = frameW_;
      visH_ = frameH_;
    }
    reusableOutBuf_.Reset();
    reusableOutSample_.Reset();
    reusableOutCap_ = 0;
    return true;
  }

  bool EnsureMft(int32_t codec, int32_t hintW, int32_t hintH) {
    if (mft_ && activeCodec_ == codec) return true;
    ResetMft();

    MFT_REGISTER_TYPE_INFO inInfo{};
    inInfo.guidMajorType = MFMediaType_Video;
    inInfo.guidSubtype = (codec == kCodecHevc) ? MFVideoFormat_HEVC : MFVideoFormat_H264;

    IMFActivate** activates = nullptr;
    UINT32 count = 0;
    HRESULT hr = MFTEnumEx(
        MFT_CATEGORY_VIDEO_DECODER,
        MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER,
        &inInfo,
        nullptr,
        &activates,
        &count);
    if (FAILED(hr) || count == 0) {
      if (activates) CoTaskMemFree(activates);
      return false;
    }

    ComPtr<IMFTransform> mft;
    bool usingD3D = false;
    for (UINT32 i = 0; i < count; ++i) {
      ComPtr<IMFTransform> cand;
      if (FAILED(activates[i]->ActivateObject(IID_PPV_ARGS(&cand))) || !cand) continue;

      // Enable DXVA D3D11 hardware decoding when MFT reports D3D11 awareness
      bool candD3D = false;
      ComPtr<IMFAttributes> attrs;
      if (SUCCEEDED(cand->GetAttributes(&attrs)) && attrs) {
        attrs->SetUINT32(MF_LOW_LATENCY, TRUE);
        UINT32 d3dAware = 0;
        if (dxgiMgr_ && SUCCEEDED(attrs->GetUINT32(MF_SA_D3D11_AWARE, &d3dAware)) && d3dAware != 0) {
          if (SUCCEEDED(cand->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(dxgiMgr_.Get())))) {
            candD3D = true;
          }
        }
      }

      ComPtr<ICodecAPI> codecApi;
      if (SUCCEEDED(cand.As(&codecApi)) && codecApi) {
        VARIANT v{};
        v.vt = VT_BOOL;
        v.boolVal = VARIANT_TRUE;
        codecApi->SetValue(&CODECAPI_AVLowLatencyMode, &v);
      }

      ComPtr<IMFMediaType> inType;
      if (FAILED(MFCreateMediaType(&inType))) continue;
      inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
      inType->SetGUID(MF_MT_SUBTYPE, inInfo.guidSubtype);
      if (hintW > 0 && hintH > 0) {
        MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(hintW), static_cast<UINT32>(hintH));
      }
      MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, 60, 1);
      inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
      if (FAILED(cand->SetInputType(0, inType.Get(), 0))) continue;

      mft = cand;
      usingD3D = candD3D;
      break;
    }
    for (UINT32 i = 0; i < count; ++i) activates[i]->Release();
    CoTaskMemFree(activates);
    if (!mft) return false;

    mft_ = mft;
    usingD3D_ = usingD3D;
    activeCodec_ = codec;
    frameW_ = hintW > 0 ? hintW : 1920;
    frameH_ = hintH > 0 ? hintH : 1080;
    visW_ = frameW_;
    visH_ = frameH_;
    ConfigureOutputType();
    mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    mft_->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    return true;
  }

  bool DecodeMfVideo(
      int32_t codec,
      uint32_t flags,
      int32_t hintW,
      int32_t hintH,
      const uint8_t* data,
      int32_t size,
      DecodedSurface& out) {
    if (!EnsureMft(codec, hintW, hintH)) return false;

    bool isConfigOnly = ((flags & kFlagConfig) != 0) && ((flags & kFlagKeyFrame) == 0);
    if (isConfigOnly) {
      pendingConfig_.assign(data, data + size);
      return false;
    }

    const uint8_t* feedPtr = data;
    size_t feedLen = static_cast<size_t>(size);
    if (!pendingConfig_.empty()) {
      combinedScratch_.clear();
      combinedScratch_.reserve(pendingConfig_.size() + feedLen);
      combinedScratch_.insert(combinedScratch_.end(), pendingConfig_.begin(), pendingConfig_.end());
      combinedScratch_.insert(combinedScratch_.end(), data, data + size);
      feedPtr = combinedScratch_.data();
      feedLen = combinedScratch_.size();
      pendingConfig_.clear();
    }

    ComPtr<IMFMediaBuffer> inBuf;
    if (FAILED(MFCreateMemoryBuffer(static_cast<DWORD>(feedLen), &inBuf))) return false;
    BYTE* ptr = nullptr;
    if (FAILED(inBuf->Lock(&ptr, nullptr, nullptr))) return false;
    std::memcpy(ptr, feedPtr, feedLen);
    inBuf->Unlock();
    inBuf->SetCurrentLength(static_cast<DWORD>(feedLen));

    ComPtr<IMFSample> inSample;
    if (FAILED(MFCreateSample(&inSample))) return false;
    inSample->AddBuffer(inBuf.Get());
    inSample->SetSampleTime(samplePts_);
    inSample->SetSampleDuration(166667);
    samplePts_ += 166667;
    if ((flags & kFlagKeyFrame) != 0) {
      inSample->SetUINT32(MFSampleExtension_CleanPoint, TRUE);
    }

    bool gotEarly = false;
    HRESULT hr = mft_->ProcessInput(0, inSample.Get(), 0);
    if (hr == MF_E_NOTACCEPTING) {
      gotEarly = DrainOutputs(out);
      hr = mft_->ProcessInput(0, inSample.Get(), 0);
    }
    if (FAILED(hr)) {
      ResetMft();
      return gotEarly;
    }

    return DrainOutputs(out) || gotEarly;
  }

  bool ExtractSampleToSurface(IMFSample* outSample, DecodedSurface& out) {
    int w = visW_ > 0 ? visW_ : frameW_;
    int h = visH_ > 0 ? visH_ : frameH_;
    if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return false;

    // 1. Zero-copy DXVA D3D11 GPU surface fast path (0% CPU readback, 0% CPU CSC, 0 VirtualAlloc)
    if (usingD3D_ && d3dDev_ && d3dCtx_) {
      ComPtr<IMFMediaBuffer> rawBuf;
      if (SUCCEEDED(outSample->GetBufferByIndex(0, &rawBuf)) && rawBuf) {
        ComPtr<IMFDXGIBuffer> dxgiBuf;
        if (SUCCEEDED(rawBuf.As(&dxgiBuf)) && dxgiBuf) {
          ComPtr<ID3D11Texture2D> srcTex;
          UINT subIdx = 0;
          if (SUCCEEDED(dxgiBuf->GetResource(IID_PPV_ARGS(&srcTex))) && srcTex &&
              SUCCEEDED(dxgiBuf->GetSubresourceIndex(&subIdx))) {
            D3D11_TEXTURE2D_DESC sd{};
            srcTex->GetDesc(&sd);
            if (sd.Format == DXGI_FORMAT_NV12 && EnsureGpuPool(w, h)) {
              gpuPoolIdx_ = (gpuPoolIdx_ + 1) & 1;
              ID3D11Texture2D* dstTex = gpuPool_[gpuPoolIdx_].Get();
              D3D11_BOX srcBox{0, 0, 0,
                               static_cast<UINT>(std::min<int32_t>(gpuPoolW_, static_cast<int32_t>(sd.Width))),
                               static_cast<UINT>(std::min<int32_t>(gpuPoolH_, static_cast<int32_t>(sd.Height))),
                               1};
              d3dCtx_->CopySubresourceRegion(dstTex, 0, 0, 0, 0, srcTex.Get(), subIdx, &srcBox);
              out.kind = DecodedKind::GpuNv12;
              out.width = w;
              out.height = h;
              out.stride = gpuPoolW_;
              out.uvOffsetY = gpuPoolH_;
              out.gpuTex = dstTex;
              return true;
            }
          }
        }
      }
    }

    // 2. Software / CPU buffer path: keep NV12 directly for GPU VideoProcessor upload (no scalar NV12->BGRA!)
    ComPtr<IMFMediaBuffer> buf;
    if (FAILED(outSample->ConvertToContiguousBuffer(&buf)) || !buf) return false;
    BYTE* raw = nullptr;
    DWORD curLen = 0;
    if (FAILED(buf->Lock(&raw, nullptr, &curLen)) || !raw || curLen == 0) return false;

    bool ok = false;
    if (outIsRgb32_) {
      int srcStride = stride_ > 0 ? stride_ : w * 4;
      if (static_cast<size_t>(srcStride) * h <= curLen) {
        out.cpuBuf.resize(static_cast<size_t>(w) * h * 4);
        for (int y = 0; y < h; ++y) {
          std::memcpy(out.cpuBuf.data() + static_cast<size_t>(y) * w * 4,
                      raw + static_cast<size_t>(y) * srcStride,
                      static_cast<size_t>(w) * 4);
        }
        out.kind = DecodedKind::CpuBgra;
        out.width = w;
        out.height = h;
        out.stride = w * 4;
        out.uvOffsetY = 0;
        out.gpuTex.Reset();
        ok = true;
      }
    } else {
      int srcStride = stride_ > 0 ? stride_ : frameW_;
      int uvOffY = frameH_ > 0 ? frameH_ : h;
      int alignedH = (h + 1) & ~1;
      int alignedW = (w + 1) & ~1;
      size_t needed = static_cast<size_t>(srcStride) * (uvOffY + (alignedH / 2));
      if (needed <= curLen) {
        size_t compactBytes = static_cast<size_t>(alignedW) * alignedH * 3 / 2;
        out.cpuBuf.resize(compactBytes);
        for (int y = 0; y < h; ++y) {
          std::memcpy(out.cpuBuf.data() + static_cast<size_t>(y) * alignedW,
                      raw + static_cast<size_t>(y) * srcStride,
                      static_cast<size_t>(w));
        }
        uint8_t* dstUv = out.cpuBuf.data() + static_cast<size_t>(alignedW) * alignedH;
        const uint8_t* srcUv = raw + static_cast<size_t>(uvOffY) * srcStride;
        for (int y = 0; y < alignedH / 2; ++y) {
          std::memcpy(dstUv + static_cast<size_t>(y) * alignedW,
                      srcUv + static_cast<size_t>(y) * srcStride,
                      static_cast<size_t>(alignedW));
        }
        out.kind = DecodedKind::CpuNv12;
        out.width = w;
        out.height = h;
        out.stride = alignedW;
        out.uvOffsetY = alignedH;
        out.gpuTex.Reset();
        ok = true;
      }
    }
    buf->Unlock();
    return ok;
  }

  bool DrainOutputs(DecodedSurface& out) {
    ComPtr<IMFSample> latestSample;
    for (int iter = 0; iter < 8; ++iter) {
      MFT_OUTPUT_STREAM_INFO info{};
      if (FAILED(mft_->GetOutputStreamInfo(0, &info))) break;
      bool mftProvides = (info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;

      MFT_OUTPUT_DATA_BUFFER outData{};
      if (!mftProvides) {
        DWORD bufSz = info.cbSize > 0 ? info.cbSize : static_cast<DWORD>(std::max(1, frameW_ * frameH_ * 2));
        if (!reusableOutSample_ || !reusableOutBuf_ || reusableOutCap_ < bufSz) {
          reusableOutSample_.Reset();
          reusableOutBuf_.Reset();
          if (FAILED(MFCreateSample(&reusableOutSample_)) ||
              FAILED(MFCreateMemoryBuffer(bufSz, &reusableOutBuf_))) break;
          reusableOutSample_->AddBuffer(reusableOutBuf_.Get());
          reusableOutCap_ = bufSz;
        } else {
          reusableOutBuf_->SetCurrentLength(0);
        }
        outData.pSample = reusableOutSample_.Get();
      }

      DWORD status = 0;
      HRESULT hr = mft_->ProcessOutput(0, 1, &outData, &status);
      if (outData.pEvents) outData.pEvents->Release();

      if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
        if (mftProvides && outData.pSample) outData.pSample->Release();
        if (!ConfigureOutputType()) break;
        continue;
      }
      if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT || FAILED(hr)) {
        if (mftProvides && outData.pSample) outData.pSample->Release();
        break;
      }

      if (outData.pSample) {
        if (mftProvides) {
          latestSample.Attach(outData.pSample);
        } else {
          // Reusable buffer would be overwritten on next loop iteration, so extract immediately
          if (!ExtractSampleToSurface(outData.pSample, out)) return false;
          latestSample.Reset();
          // Keep draining in case newer samples are queued
          continue;
        }
      }
    }

    if (latestSample) {
      return ExtractSampleToSurface(latestSample.Get(), out);
    }
    return out.kind != DecodedKind::None && out.width > 0 && out.height > 0;
  }

  ComPtr<IWICImagingFactory> wic_;
  ComPtr<IMFDXGIDeviceManager> dxgiMgr_;
  ComPtr<ID3D11Device> d3dDev_;
  ComPtr<ID3D11DeviceContext> d3dCtx_;
  ComPtr<IMFTransform> mft_;
  ComPtr<IMFSample> reusableOutSample_;
  ComPtr<IMFMediaBuffer> reusableOutBuf_;
  DWORD reusableOutCap_ = 0;
  ComPtr<ID3D11Texture2D> gpuPool_[2];
  int32_t gpuPoolW_ = 0, gpuPoolH_ = 0;
  int gpuPoolIdx_ = 0;
  int32_t activeCodec_ = 0;
  int32_t frameW_ = 0;
  int32_t frameH_ = 0;
  int32_t visW_ = 0;
  int32_t visH_ = 0;
  int32_t stride_ = 0;
  bool outIsRgb32_ = false;
  bool usingD3D_ = false;
  LONGLONG samplePts_ = 0;
  std::vector<uint8_t> pendingConfig_;
  std::vector<uint8_t> combinedScratch_;
};

struct EncodedFrameJob {
  int32_t codec = 0;
  uint32_t flags = 0;
  int32_t width = 0;
  int32_t height = 0;
  std::vector<uint8_t> data;
};

struct ToolbarButton {
  int id = 0;
  RECT rect{};
  std::wstring label;
  bool active = false;
  bool danger = false;
};

struct MonitorEntry {
  int index = 0;
  std::wstring label;
};

class DesktopViewerWindow;
static std::atomic<DesktopViewerWindow*> g_activeHookViewer{nullptr};
static HHOOK g_kbHook = nullptr;

class DesktopViewerWindow {
 public:
  DesktopViewerWindow(
      std::wstring title,
      int initW,
      int initH,
      ViewerEventFn cb,
      void* userData)
      : title_(std::move(title)),
        initW_(initW),
        initH_(initH),
        cb_(cb),
        userData_(userData),
        statusText_(L"正在建立远程连接…") {}

  bool Start() {
    readyEvt_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!readyEvt_) return false;
    uiThread_ = std::thread([this]() { ThreadMain(); });
    WaitForSingleObject(readyEvt_, 5000);
    CloseHandle(readyEvt_);
    readyEvt_ = nullptr;
    if (mainHwnd_.load() != nullptr) {
      decodeStop_.store(false);
      decodeThread_ = std::thread([this]() { DecodeThreadMain(); });
      return true;
    }
    return false;
  }

  void Destroy() {
    if (destroyed_.exchange(true)) return;
    StopDecodeThread();
    HWND hwnd = mainHwnd_.load();
    if (hwnd) {
      PostMessageW(hwnd, WM_APP_DESTROY, 0, 0);
    }
    if (uiThread_.joinable()) {
      if (std::this_thread::get_id() != uiThread_.get_id()) {
        uiThread_.join();
      } else {
        uiThread_.detach();
      }
    }
  }

  bool IsOpen() const {
    return !closed_.load() && mainHwnd_.load() != nullptr;
  }

  void BringToFront() {
    HWND hwnd = mainHwnd_.load();
    if (hwnd) PostMessageW(hwnd, WM_APP_BRING_FRONT, 0, 0);
  }

  // Non-blocking enqueue onto dedicated decode thread so network receive loops never stall on video decode.
  void PushFrame(int32_t codec, uint32_t flags, int32_t w, int32_t h, const uint8_t* data, int32_t size) {
    if (closed_.load() || !data || size <= 0) return;
    EncodedFrameJob job;
    job.codec = codec;
    job.flags = flags;
    job.width = w;
    job.height = h;
    job.data.assign(data, data + size);
    {
      std::lock_guard<std::mutex> lk(decodeQueueMu_);
      if (decodeStop_.load()) return;
      bool isKey = (flags & kFlagKeyFrame) != 0;
      if (isKey) {
        // Supersede older stale queued frames when a fresh keyframe arrives
        decodeQueue_.clear();
      } else if (decodeQueue_.size() >= 6) {
        // Bound latency under extreme spikes without unbounded memory growth
        decodeQueue_.pop_front();
      }
      decodeQueue_.push_back(std::move(job));
    }
    decodeQueueCv_.notify_one();
  }

  void SetStatus(const wchar_t* statusText, const wchar_t* badgeText, int connected) {
    std::wstring nextStatus = statusText ? statusText : L"";
    std::wstring nextBadge = badgeText ? badgeText : L"";
    bool nextConn = connected != 0;
    bool changed = false;
    {
      std::lock_guard<std::mutex> lk(uiMu_);
      if (statusText_ != nextStatus || badgeText_ != nextBadge || isConnected_ != nextConn) {
        statusText_ = std::move(nextStatus);
        badgeText_ = std::move(nextBadge);
        isConnected_ = nextConn;
        changed = true;
      }
    }
    if (!changed) return;
    HWND hwnd = mainHwnd_.load();
    if (hwnd) PostMessageW(hwnd, WM_APP_UPDATE_UI, 0, 0);
  }

  void SetMonitors(const wchar_t* spec, int activeIdx) {
    std::vector<MonitorEntry> parsed;
    if (spec && spec[0]) {
      std::wstring s(spec);
      size_t start = 0;
      while (start < s.size()) {
        size_t nl = s.find(L'\n', start);
        std::wstring line = (nl == std::wstring::npos) ? s.substr(start) : s.substr(start, nl - start);
        size_t bar = line.find(L'|');
        if (bar != std::wstring::npos) {
          MonitorEntry m;
          m.index = _wtoi(line.substr(0, bar).c_str());
          m.label = line.substr(bar + 1);
          parsed.push_back(std::move(m));
        }
        if (nl == std::wstring::npos) break;
        start = nl + 1;
      }
    }
    {
      std::lock_guard<std::mutex> lk(uiMu_);
      monitors_ = std::move(parsed);
      activeMonitor_ = activeIdx;
    }
    HWND hwnd = mainHwnd_.load();
    if (hwnd) PostMessageW(hwnd, WM_APP_UPDATE_UI, 0, 0);
  }

  void SetConfigState(int qualityIdx, int fps, int codecIdx, int showCursor, int captureHotkeys) {
    {
      std::lock_guard<std::mutex> lk(uiMu_);
      qualityIdx_ = qualityIdx;
      fps_ = fps;
      codecIdx_ = codecIdx;
      showCursor_ = showCursor != 0;
      if (captureHotkeys >= 0) captureHotkeys_ = captureHotkeys != 0;
    }
    HWND hwnd = mainHwnd_.load();
    if (hwnd) PostMessageW(hwnd, WM_APP_UPDATE_UI, 0, 0);
  }

  void SetAudioState(int enabled) {
    {
      std::lock_guard<std::mutex> lk(uiMu_);
      audioEnabled_ = enabled != 0;
    }
    HWND hwnd = mainHwnd_.load();
    if (hwnd) PostMessageW(hwnd, WM_APP_UPDATE_UI, 0, 0);
  }

 private:
  static LRESULT CALLBACK LowLevelKbProc(int code, WPARAM wp, LPARAM lp) {
    if (code == HC_ACTION) {
      DesktopViewerWindow* self = g_activeHookViewer.load();
      if (self && self->ShouldInterceptHotkey()) {
        auto* kb = reinterpret_cast<KBDLLHOOKSTRUCT*>(lp);
        bool isDown = (wp == WM_KEYDOWN || wp == WM_SYSKEYDOWN);
        bool isUp = (wp == WM_KEYUP || wp == WM_SYSKEYUP);
        if (isDown || isUp) {
          DWORD vk = kb->vkCode;
          // Ctrl+Alt+Home releases hotkey passthrough immediately
          if (isDown && vk == VK_HOME && (GetAsyncKeyState(VK_CONTROL) & 0x8000) && (GetAsyncKeyState(VK_MENU) & 0x8000)) {
            self->ToggleHotkeysFromHook();
            return 1;
          }
          bool altHeld = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0 || (kb->flags & LLKHF_ALTDOWN) != 0;
          bool winHeld = ((GetAsyncKeyState(VK_LWIN) & 0x8000) != 0) || ((GetAsyncKeyState(VK_RWIN) & 0x8000) != 0);
          bool intercept = (vk == VK_LWIN || vk == VK_RWIN) ||
                           (altHeld && (vk == VK_TAB || vk == VK_ESCAPE || vk == VK_F4 || vk == VK_SPACE)) ||
                           (winHeld && vk != VK_CONTROL && vk != VK_SHIFT && vk != VK_MENU);
          if (intercept) {
            self->EmitEvent(kEvtKey, static_cast<int32_t>(vk), isDown ? 1 : 0, 0, 0);
            return 1;
          }
        }
      }
    }
    return CallNextHookEx(g_kbHook, code, wp, lp);
  }

  bool ShouldInterceptHotkey() const {
    if (closed_.load() || !captureHotkeysFlag_.load() || menuOpen_.load()) return false;
    HWND fg = GetForegroundWindow();
    HWND mainH = mainHwnd_.load();
    return mainH && (fg == mainH || fg == videoHwnd_ || fg == toolbarHwnd_);
  }

  void ToggleHotkeysFromHook() {
    bool next = !captureHotkeysFlag_.load();
    captureHotkeysFlag_.store(next);
    {
      std::lock_guard<std::mutex> lk(uiMu_);
      captureHotkeys_ = next;
    }
    HWND hwnd = mainHwnd_.load();
    if (hwnd) PostMessageW(hwnd, WM_APP_UPDATE_UI, 0, 0);
  }

  void UpdateKeyboardHook(bool enable) {
    captureHotkeysFlag_.store(enable);
    if (enable) {
      g_activeHookViewer.store(this);
      if (!g_kbHook) {
        g_kbHook = SetWindowsHookExW(WH_KEYBOARD_LL, LowLevelKbProc, GetModuleHandleW(nullptr), 0);
      }
    } else {
      if (g_activeHookViewer.load() == this) {
        g_activeHookViewer.store(nullptr);
        if (g_kbHook) {
          UnhookWindowsHookEx(g_kbHook);
          g_kbHook = nullptr;
        }
      }
    }
  }

  void EmitEvent(int32_t kind, int32_t a, int32_t b, double fx, double fy) {
    if (cb_) cb_(userData_, kind, a, b, fx, fy);
  }

  static void RegisterWindowClasses(HINSTANCE hInst) {
    static std::atomic<bool> reg{false};
    if (reg.exchange(true)) return;

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.style = CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS;
    wc.lpfnWndProc = MainWndProc;
    wc.hInstance = hInst;
    wc.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512));
    wc.hbrBackground = CreateSolidBrush(RGB(11, 18, 32));
    wc.lpszClassName = L"DeskHubRemoteViewerMain";
    RegisterClassExW(&wc);

    WNDCLASSEXW vc{};
    vc.cbSize = sizeof(vc);
    vc.style = CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS;
    vc.lpfnWndProc = VideoWndProc;
    vc.hInstance = hInst;
    vc.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512));
    vc.hbrBackground = nullptr;
    vc.lpszClassName = L"DeskHubRemoteViewerVideo";
    RegisterClassExW(&vc);

    WNDCLASSEXW tc{};
    tc.cbSize = sizeof(tc);
    tc.style = CS_HREDRAW | CS_VREDRAW;
    tc.lpfnWndProc = ToolbarWndProc;
    tc.hInstance = hInst;
    tc.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512));
    tc.hbrBackground = nullptr;
    tc.lpszClassName = L"DeskHubRemoteViewerBar";
    RegisterClassExW(&tc);
  }

  void ThreadMain() {
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    HINSTANCE hInst = GetModuleHandleW(nullptr);
    RegisterWindowClasses(hInst);

    fontUi_ = CreateFontW(-13, 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
                          OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Microsoft YaHei UI");
    fontSmall_ = CreateFontW(-12, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
                             OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Microsoft YaHei UI");
    fontLarge_ = CreateFontW(-17, 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
                             OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Microsoft YaHei UI");

    int scrW = GetSystemMetrics(SM_CXSCREEN);
    int scrH = GetSystemMetrics(SM_CYSCREEN);
    int w = std::clamp(initW_, 800, std::max(800, scrW - 80));
    int h = std::clamp(initH_, 520, std::max(520, scrH - 80));
    int x = (scrW - w) / 2;
    int y = (scrH - h) / 2;

    HWND hwnd = CreateWindowExW(
        WS_EX_APPWINDOW,
        L"DeskHubRemoteViewerMain",
        title_.c_str(),
        WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
        x, y, w, h,
        nullptr, nullptr, hInst, this);

    mainHwnd_.store(hwnd);
    if (hwnd) {
      toolbarHwnd_ = CreateWindowExW(
          0, L"DeskHubRemoteViewerBar", L"",
          WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS,
          0, 0, w, kToolbarHeight,
          hwnd, nullptr, hInst, this);

      videoHwnd_ = CreateWindowExW(
          0, L"DeskHubRemoteViewerVideo", L"",
          WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS,
          0, kToolbarHeight, w, std::max(1, h - kToolbarHeight),
          hwnd, nullptr, hInst, this);

      InitD3D();
      LayoutChildren();
      ShowWindow(hwnd, SW_SHOW);
      SetForegroundWindow(hwnd);
      SetFocus(videoHwnd_);
    }

    if (readyEvt_) SetEvent(readyEvt_);

    MSG msg{};
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
      TranslateMessage(&msg);
      DispatchMessageW(&msg);
    }

    UpdateKeyboardHook(false);
    CleanupD3D();
    if (fontUi_) DeleteObject(fontUi_);
    if (fontSmall_) DeleteObject(fontSmall_);
    if (fontLarge_) DeleteObject(fontLarge_);
    mainHwnd_.store(nullptr);
    closed_.store(true);
    CoUninitialize();
  }

  void StopDecodeThread() {
    {
      std::lock_guard<std::mutex> lk(decodeQueueMu_);
      decodeStop_.store(true);
      decodeQueue_.clear();
    }
    decodeQueueCv_.notify_all();
    if (decodeThread_.joinable()) {
      if (std::this_thread::get_id() != decodeThread_.get_id()) {
        decodeThread_.join();
      } else {
        decodeThread_.detach();
      }
    }
  }

  void DecodeThreadMain() {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    DecodedSurface scratch;
    while (true) {
      EncodedFrameJob job;
      {
        std::unique_lock<std::mutex> lk(decodeQueueMu_);
        decodeQueueCv_.wait(lk, [&]() { return decodeStop_.load() || !decodeQueue_.empty(); });
        if (decodeStop_.load()) break;
        job = std::move(decodeQueue_.front());
        decodeQueue_.pop_front();
      }
      if (closed_.load()) break;

      scratch.kind = DecodedKind::None;
      scratch.gpuTex.Reset();
      bool ok = false;
      {
        std::lock_guard<std::mutex> lk(decodeMu_);
        ok = decoder_.Decode(job.codec, job.flags, job.width, job.height,
                             job.data.data(), static_cast<int32_t>(job.data.size()), scratch);
      }
      if (!ok || scratch.kind == DecodedKind::None) continue;

      {
        std::lock_guard<std::mutex> lk(frameMu_);
        std::swap(latestSurface_, scratch);
        hasFrame_ = true;
      }
      if (!framePending_.exchange(true)) {
        HWND hwnd = mainHwnd_.load();
        if (hwnd) PostMessageW(hwnd, WM_APP_NEW_FRAME, 0, 0);
      }
    }
    CoUninitialize();
  }

  void InitD3D() {
    if (!videoHwnd_) return;
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
    D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_0};
    HRESULT hr = D3D11CreateDevice(
        nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, levels, 3,
        D3D11_SDK_VERSION, &device_, nullptr, &ctx_);
    if (FAILED(hr)) {
      flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
      hr = D3D11CreateDevice(
          nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, levels, 3,
          D3D11_SDK_VERSION, &device_, nullptr, &ctx_);
    }
    if (FAILED(hr)) {
      hr = D3D11CreateDevice(
          nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, 3,
          D3D11_SDK_VERSION, &device_, nullptr, &ctx_);
    }
    if (FAILED(hr) || !device_) return;

    ComPtr<ID3D10Multithread> mt;
    if (SUCCEEDED(device_.As(&mt)) && mt) {
      mt->SetMultithreadProtected(TRUE);
    }

    device_.As(&videoDevice_);
    ctx_.As(&videoCtx_);

    // Share D3D11 device with Media Foundation decoder for zero-copy DXVA hardware decoding
    if (SUCCEEDED(MFCreateDXGIDeviceManager(&dxgiResetToken_, &dxgiMgr_)) && dxgiMgr_ &&
        SUCCEEDED(dxgiMgr_->ResetDevice(device_.Get(), dxgiResetToken_))) {
      std::lock_guard<std::mutex> lk(decodeMu_);
      decoder_.SetD3DManager(dxgiMgr_.Get(), device_.Get(), ctx_.Get());
    }

    ComPtr<IDXGIDevice1> dxgiDev1;
    if (SUCCEEDED(device_.As(&dxgiDev1)) && dxgiDev1) {
      dxgiDev1->SetMaximumFrameLatency(1);
    }

    ComPtr<IDXGIDevice> dxgiDev;
    ComPtr<IDXGIAdapter> adapter;
    ComPtr<IDXGIFactory2> factory;
    if (FAILED(device_.As(&dxgiDev)) || FAILED(dxgiDev->GetAdapter(&adapter)) ||
        FAILED(adapter->GetParent(IID_PPV_ARGS(&factory)))) {
      return;
    }

    RECT rc{};
    GetClientRect(videoHwnd_, &rc);
    UINT sw = static_cast<UINT>(std::max<LONG>(1, rc.right - rc.left));
    UINT sh = static_cast<UINT>(std::max<LONG>(1, rc.bottom - rc.top));

    DXGI_SWAP_CHAIN_DESC1 desc{};
    desc.Width = sw;
    desc.Height = sh;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.SampleDesc.Count = 1;
    desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    desc.BufferCount = 2;
    desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    desc.Scaling = DXGI_SCALING_STRETCH;

    hr = factory->CreateSwapChainForHwnd(device_.Get(), videoHwnd_, &desc, nullptr, nullptr, &swapChain_);
    if (FAILED(hr)) {
      desc.SwapEffect = DXGI_SWAP_EFFECT_DISCARD;
      hr = factory->CreateSwapChainForHwnd(device_.Get(), videoHwnd_, &desc, nullptr, nullptr, &swapChain_);
    }
    if (SUCCEEDED(hr) && swapChain_) {
      swapW_ = static_cast<int>(sw);
      swapH_ = static_cast<int>(sh);
    }
  }

  void CleanupD3D() {
    {
      std::lock_guard<std::mutex> lk(decodeMu_);
      decoder_.ResetForDeviceLoss();
    }
    {
      std::lock_guard<std::mutex> lk(frameMu_);
      latestSurface_.gpuTex.Reset();
      renderSurface_.gpuTex.Reset();
    }
    dxgiMgr_.Reset();
    vpOutView_.Reset();
    vpInView_.Reset();
    vpInTexKey_ = nullptr;
    videoProc_.Reset();
    vpEnum_.Reset();
    srcTex_.Reset();
    swapChain_.Reset();
    videoCtx_.Reset();
    videoDevice_.Reset();
    ctx_.Reset();
    device_.Reset();
    srcTexW_ = srcTexH_ = 0;
    srcTexFmt_ = DXGI_FORMAT_UNKNOWN;
    vpSrcW_ = vpSrcH_ = 0;
    vpDstW_ = vpDstH_ = 0;
    vpIsYuv_ = false;
    swapW_ = swapH_ = 0;
  }

  void EnsureSwapChainSize(int w, int h) {
    if (!swapChain_ || w <= 0 || h <= 0) return;
    if (w == swapW_ && h == swapH_) return;
    vpOutView_.Reset();
    videoProc_.Reset();
    vpEnum_.Reset();
    vpInView_.Reset();
    vpInTexKey_ = nullptr;
    if (SUCCEEDED(swapChain_->ResizeBuffers(0, static_cast<UINT>(w), static_cast<UINT>(h), DXGI_FORMAT_UNKNOWN, 0))) {
      swapW_ = w;
      swapH_ = h;
    }
  }

  RECT ComputeVideoRect(int canvasW, int canvasH, int imgW, int imgH) const {
    if (canvasW <= 0 || canvasH <= 0 || imgW <= 0 || imgH <= 0) {
      return {0, 0, canvasW, canvasH};
    }
    double scale = std::min(static_cast<double>(canvasW) / imgW, static_cast<double>(canvasH) / imgH);
    int dw = std::max(1, static_cast<int>(std::lround(imgW * scale)));
    int dh = std::max(1, static_cast<int>(std::lround(imgH * scale)));
    int dx = (canvasW - dw) / 2;
    int dy = (canvasH - dh) / 2;
    return {dx, dy, dx + dw, dy + dh};
  }

  void RenderVideoFrame() {
    if (!videoHwnd_) return;
    RECT rc{};
    GetClientRect(videoHwnd_, &rc);
    int cw = rc.right - rc.left;
    int ch = rc.bottom - rc.top;
    if (cw <= 0 || ch <= 0) return;

    {
      std::lock_guard<std::mutex> lk(frameMu_);
      if (hasFrame_ && latestSurface_.kind != DecodedKind::None) {
        std::swap(renderSurface_, latestSurface_);
        latestSurface_.kind = DecodedKind::None;
        latestSurface_.gpuTex.Reset();
      }
    }

    if (renderSurface_.kind == DecodedKind::None || renderSurface_.width <= 0 || renderSurface_.height <= 0) {
      InvalidateRect(videoHwnd_, nullptr, FALSE);
      return;
    }

    RECT dstRect = ComputeVideoRect(cw, ch, renderSurface_.width, renderSurface_.height);
    videoRect_ = dstRect;

    // Fast GPU presentation via D3D11 VideoProcessor -> IDXGISwapChain1 (zero-copy for DXVA NV12!)
    if (swapChain_ && device_ && ctx_ && videoDevice_ && videoCtx_) {
      EnsureSwapChainSize(cw, ch);
      HRESULT presentHr = PresentViaD3D(renderSurface_, cw, ch, dstRect);
      if (SUCCEEDED(presentHr)) {
        d3dPresenting_ = true;
        return;
      }
      if (presentHr == DXGI_ERROR_DEVICE_REMOVED || presentHr == DXGI_ERROR_DEVICE_RESET) {
        CleanupD3D();
        InitD3D();
      }
    }
    d3dPresenting_ = false;
    InvalidateRect(videoHwnd_, nullptr, FALSE);
  }

  HRESULT PresentViaD3D(const DecodedSurface& surf, int cw, int ch, const RECT& dstRect) {
    int fw = surf.width;
    int fh = surf.height;
    ID3D11Texture2D* inputTex = nullptr;
    bool inputIsYuv = false;

    if (surf.kind == DecodedKind::GpuNv12 && surf.gpuTex) {
      inputTex = surf.gpuTex.Get();
      inputIsYuv = true;
    } else if (surf.kind == DecodedKind::CpuNv12 && !surf.cpuBuf.empty()) {
      int texW = surf.stride > 0 ? surf.stride : ((fw + 1) & ~1);
      int texH = surf.uvOffsetY > 0 ? surf.uvOffsetY : ((fh + 1) & ~1);
      if (!srcTex_ || srcTexW_ != texW || srcTexH_ != texH || srcTexFmt_ != DXGI_FORMAT_NV12) {
        vpInView_.Reset();
        vpInTexKey_ = nullptr;
        srcTex_.Reset();
        D3D11_TEXTURE2D_DESC td{};
        td.Width = static_cast<UINT>(texW);
        td.Height = static_cast<UINT>(texH);
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_NV12;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_DYNAMIC;
        td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        td.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (FAILED(device_->CreateTexture2D(&td, nullptr, &srcTex_))) return E_FAIL;
        srcTexW_ = texW;
        srcTexH_ = texH;
        srcTexFmt_ = DXGI_FORMAT_NV12;
      }
      D3D11_MAPPED_SUBRESOURCE map{};
      if (FAILED(ctx_->Map(srcTex_.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &map))) return E_FAIL;
      uint8_t* dstY = static_cast<uint8_t*>(map.pData);
      const uint8_t* srcY = surf.cpuBuf.data();
      for (int y = 0; y < texH; ++y) {
        std::memcpy(dstY + static_cast<size_t>(y) * map.RowPitch, srcY + static_cast<size_t>(y) * texW, static_cast<size_t>(texW));
      }
      uint8_t* dstUv = dstY + static_cast<size_t>(texH) * map.RowPitch;
      const uint8_t* srcUv = srcY + static_cast<size_t>(texW) * texH;
      for (int y = 0; y < texH / 2; ++y) {
        std::memcpy(dstUv + static_cast<size_t>(y) * map.RowPitch, srcUv + static_cast<size_t>(y) * texW, static_cast<size_t>(texW));
      }
      ctx_->Unmap(srcTex_.Get(), 0);
      inputTex = srcTex_.Get();
      inputIsYuv = true;
    } else if (surf.kind == DecodedKind::CpuBgra && !surf.cpuBuf.empty()) {
      if (!srcTex_ || srcTexW_ != fw || srcTexH_ != fh || srcTexFmt_ != DXGI_FORMAT_B8G8R8A8_UNORM) {
        vpInView_.Reset();
        vpInTexKey_ = nullptr;
        srcTex_.Reset();
        D3D11_TEXTURE2D_DESC td{};
        td.Width = static_cast<UINT>(fw);
        td.Height = static_cast<UINT>(fh);
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_DEFAULT;
        td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        if (FAILED(device_->CreateTexture2D(&td, nullptr, &srcTex_))) return E_FAIL;
        srcTexW_ = fw;
        srcTexH_ = fh;
        srcTexFmt_ = DXGI_FORMAT_B8G8R8A8_UNORM;
      }
      ctx_->UpdateSubresource(srcTex_.Get(), 0, nullptr, surf.cpuBuf.data(), static_cast<UINT>(fw * 4), 0);
      inputTex = srcTex_.Get();
      inputIsYuv = false;
    } else {
      return E_FAIL;
    }

    if (!vpEnum_ || !videoProc_ || vpSrcW_ != fw || vpSrcH_ != fh || vpDstW_ != cw || vpDstH_ != ch || vpIsYuv_ != inputIsYuv) {
      vpOutView_.Reset();
      vpInView_.Reset();
      vpInTexKey_ = nullptr;
      videoProc_.Reset();
      vpEnum_.Reset();
      D3D11_VIDEO_PROCESSOR_CONTENT_DESC cdesc{};
      cdesc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
      cdesc.InputWidth = static_cast<UINT>(fw);
      cdesc.InputHeight = static_cast<UINT>(fh);
      cdesc.OutputWidth = static_cast<UINT>(cw);
      cdesc.OutputHeight = static_cast<UINT>(ch);
      cdesc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
      if (FAILED(videoDevice_->CreateVideoProcessorEnumerator(&cdesc, &vpEnum_))) return E_FAIL;
      if (FAILED(videoDevice_->CreateVideoProcessor(vpEnum_.Get(), 0, &videoProc_))) return E_FAIL;
      videoCtx_->VideoProcessorSetStreamAutoProcessingMode(videoProc_.Get(), 0, FALSE);

      ComPtr<ID3D11VideoContext1> vctx1;
      if (SUCCEEDED(videoCtx_.As(&vctx1)) && vctx1) {
        vctx1->VideoProcessorSetStreamColorSpace1(
            videoProc_.Get(), 0,
            inputIsYuv ? DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709 : DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
        vctx1->VideoProcessorSetOutputColorSpace1(videoProc_.Get(), DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
      } else if (inputIsYuv) {
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE inCs{};
        inCs.YCbCr_Matrix = 1; // BT.709
        inCs.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        videoCtx_->VideoProcessorSetStreamColorSpace(videoProc_.Get(), 0, &inCs);
      }
      vpSrcW_ = fw;
      vpSrcH_ = fh;
      vpDstW_ = cw;
      vpDstH_ = ch;
      vpIsYuv_ = inputIsYuv;
    }

    if (!vpInView_ || vpInTexKey_ != inputTex) {
      vpInView_.Reset();
      D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
      ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
      if (FAILED(videoDevice_->CreateVideoProcessorInputView(inputTex, vpEnum_.Get(), &ivd, &vpInView_)))
        return E_FAIL;
      vpInTexKey_ = inputTex;
    }

    // Cache ID3D11VideoProcessorOutputView across frames (reset only on swapchain resize / D3D reset)
    if (!vpOutView_) {
      ComPtr<ID3D11Texture2D> backBuf;
      if (FAILED(swapChain_->GetBuffer(0, IID_PPV_ARGS(&backBuf)))) return E_FAIL;
      D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
      ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
      if (FAILED(videoDevice_->CreateVideoProcessorOutputView(backBuf.Get(), vpEnum_.Get(), &ovd, &vpOutView_)))
        return E_FAIL;
    }

    D3D11_VIDEO_COLOR bgColor{};
    bgColor.RGBA = {0.043f, 0.071f, 0.125f, 1.0f}; // #0b1220
    videoCtx_->VideoProcessorSetOutputBackgroundColor(videoProc_.Get(), FALSE, &bgColor);

    RECT srcR{0, 0, fw, fh};
    RECT targetR{0, 0, cw, ch};
    videoCtx_->VideoProcessorSetOutputTargetRect(videoProc_.Get(), TRUE, &targetR);
    videoCtx_->VideoProcessorSetStreamSourceRect(videoProc_.Get(), 0, TRUE, &srcR);
    videoCtx_->VideoProcessorSetStreamDestRect(videoProc_.Get(), 0, TRUE, &dstRect);

    D3D11_VIDEO_PROCESSOR_STREAM stream{};
    stream.Enable = TRUE;
    stream.pInputSurface = vpInView_.Get();
    HRESULT hr = videoCtx_->VideoProcessorBlt(videoProc_.Get(), vpOutView_.Get(), 0, 1, &stream);
    if (FAILED(hr)) return hr;

    return swapChain_->Present(0, 0);
  }

  void LayoutChildren() {
    HWND mainH = mainHwnd_.load();
    if (!mainH || !videoHwnd_ || !toolbarHwnd_) return;
    RECT rc{};
    GetClientRect(mainH, &rc);
    int cw = std::max<int>(1, rc.right - rc.left);
    int ch = std::max<int>(1, rc.bottom - rc.top);

    if (fullscreen_) {
      SetWindowPos(videoHwnd_, HWND_BOTTOM, 0, 0, cw, ch, SWP_NOACTIVATE);
      if (fullscreenBarVisible_) {
        int barW = std::min(cw - 24, 1000);
        int barX = (cw - barW) / 2;
        SetWindowPos(toolbarHwnd_, HWND_TOP, barX, 0, barW, kToolbarHeight, SWP_SHOWWINDOW | SWP_NOACTIVATE);
      } else {
        ShowWindow(toolbarHwnd_, SW_HIDE);
      }
    } else {
      SetWindowPos(toolbarHwnd_, HWND_TOP, 0, 0, cw, kToolbarHeight, SWP_SHOWWINDOW | SWP_NOACTIVATE);
      SetWindowPos(videoHwnd_, HWND_BOTTOM, 0, kToolbarHeight, cw, std::max(1, ch - kToolbarHeight), SWP_NOACTIVATE);
    }
    InvalidateRect(toolbarHwnd_, nullptr, FALSE);
    RenderVideoFrame();
  }

  void ToggleFullscreen() {
    HWND hwnd = mainHwnd_.load();
    if (!hwnd) return;
    fullscreen_ = !fullscreen_;
    if (fullscreen_) {
      savedStyle_ = GetWindowLongW(hwnd, GWL_STYLE);
      savedExStyle_ = GetWindowLongW(hwnd, GWL_EXSTYLE);
      savedPlacement_.length = sizeof(savedPlacement_);
      GetWindowPlacement(hwnd, &savedPlacement_);

      HMONITOR mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
      MONITORINFO mi{sizeof(mi)};
      GetMonitorInfoW(mon, &mi);

      SetWindowLongW(hwnd, GWL_STYLE, (savedStyle_ & ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU)) | WS_POPUP);
      SetWindowPos(hwnd, HWND_TOP,
                   mi.rcMonitor.left, mi.rcMonitor.top,
                   mi.rcMonitor.right - mi.rcMonitor.left,
                   mi.rcMonitor.bottom - mi.rcMonitor.top,
                   SWP_FRAMECHANGED | SWP_SHOWWINDOW);
      fullscreenBarVisible_ = true;
      SetTimer(hwnd, kTimerHideBar, 2200, nullptr);
    } else {
      KillTimer(hwnd, kTimerHideBar);
      fullscreenBarVisible_ = false;
      SetWindowLongW(hwnd, GWL_STYLE, savedStyle_);
      SetWindowLongW(hwnd, GWL_EXSTYLE, savedExStyle_);
      SetWindowPlacement(hwnd, &savedPlacement_);
      SetWindowPos(hwnd, nullptr, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
    }
    LayoutChildren();
  }

  void ShowFullscreenBarTemporarily() {
    if (!fullscreen_) return;
    HWND hwnd = mainHwnd_.load();
    if (!fullscreenBarVisible_) {
      fullscreenBarVisible_ = true;
      LayoutChildren();
    }
    if (hwnd) SetTimer(hwnd, kTimerHideBar, 2400, nullptr);
  }

  void PaintVideoFallback(HDC hdc) {
    RECT rc{};
    GetClientRect(videoHwnd_, &rc);
    int cw = rc.right - rc.left;
    int ch = rc.bottom - rc.top;

    HBRUSH bg = CreateSolidBrush(RGB(11, 18, 32));
    FillRect(hdc, &rc, bg);
    DeleteObject(bg);

    // GDI fallback only used when D3D11 presentation is unavailable
    int fw = renderSurface_.width;
    int fh = renderSurface_.height;
    if (renderSurface_.kind == DecodedKind::CpuNv12 && fw > 0 && fh > 0 && !renderSurface_.cpuBuf.empty()) {
      gdiFallbackBgra_.resize(static_cast<size_t>(fw) * fh * 4);
      ConvertNv12ToBgra(renderSurface_.cpuBuf.data(), renderSurface_.stride, fw, fh, renderSurface_.uvOffsetY, gdiFallbackBgra_.data());
    } else if (renderSurface_.kind == DecodedKind::CpuBgra && fw > 0 && fh > 0 && !renderSurface_.cpuBuf.empty()) {
      gdiFallbackBgra_ = renderSurface_.cpuBuf;
    } else {
      gdiFallbackBgra_.clear();
    }

    if (fw > 0 && fh > 0 && !gdiFallbackBgra_.empty()) {
      RECT dst = ComputeVideoRect(cw, ch, fw, fh);
      videoRect_ = dst;
      BITMAPINFO bmi{};
      bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
      bmi.bmiHeader.biWidth = fw;
      bmi.bmiHeader.biHeight = -fh; // top-down
      bmi.bmiHeader.biPlanes = 1;
      bmi.bmiHeader.biBitCount = 32;
      bmi.bmiHeader.biCompression = BI_RGB;
      SetStretchBltMode(hdc, HALFTONE);
      StretchDIBits(hdc, dst.left, dst.top, dst.right - dst.left, dst.bottom - dst.top,
                    0, 0, fw, fh, gdiFallbackBgra_.data(), &bmi, DIB_RGB_COLORS, SRCCOPY);
      return;
    }

    std::wstring status;
    {
      std::lock_guard<std::mutex> lk(uiMu_);
      status = statusText_;
    }
    SetBkMode(hdc, TRANSPARENT);
    SetTextColor(hdc, RGB(184, 204, 232));
    HGDIOBJ oldFont = SelectObject(hdc, fontLarge_);
    DrawTextW(hdc, status.c_str(), -1, &rc, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
    SelectObject(hdc, oldFont);
  }

  void RebuildToolbarButtons(int barW) {
    bool hotkeysOn = false;
    bool audioOn = true;
    int monCount = 0;
    {
      std::lock_guard<std::mutex> lk(uiMu_);
      hotkeysOn = captureHotkeys_;
      audioOn = audioEnabled_;
      monCount = static_cast<int>(monitors_.size());
    }

    buttons_.clear();
    int right = barW - 10;
    auto pushRight = [&](int id, const wchar_t* text, int width, bool active = false, bool danger = false) {
      ToolbarButton b;
      b.id = id;
      b.label = text;
      b.active = active;
      b.danger = danger;
      b.rect = {right - width, 6, right, kToolbarHeight - 6};
      buttons_.push_back(b);
      right -= (width + 6);
    };

    pushRight(1, L"断开", 52, false, true);
    pushRight(2, fullscreen_ ? L"退出全屏" : L"全屏", fullscreen_ ? 72 : 52, fullscreen_, false);
    pushRight(3, hotkeysOn ? L"热键透传 · 开" : L"热键透传", hotkeysOn ? 92 : 70, hotkeysOn, false);
    pushRight(7, audioOn ? L"声音 · 开" : L"声音 · 关", 72, audioOn, false);
    pushRight(4, L"快捷 ▾", 62);
    pushRight(5, L"画质 ▾", 62);
    if (monCount > 1) {
      pushRight(6, L"显示器 ▾", 72);
    }
    statusMaxRight_ = right - 8;
  }

  void PaintToolbar(HDC screenDc) {
    RECT rc{};
    GetClientRect(toolbarHwnd_, &rc);
    int w = rc.right - rc.left;
    int h = rc.bottom - rc.top;
    if (w <= 0 || h <= 0) return;

    RebuildToolbarButtons(w);

    HDC mem = CreateCompatibleDC(screenDc);
    HBITMAP bmp = CreateCompatibleBitmap(screenDc, w, h);
    HGDIOBJ oldBmp = SelectObject(mem, bmp);

    // Background & bottom border
    HBRUSH bg = CreateSolidBrush(RGB(16, 26, 44));
    FillRect(mem, &rc, bg);
    DeleteObject(bg);
    HPEN borderPen = CreatePen(PS_SOLID, 1, RGB(37, 58, 92));
    HGDIOBJ oldPen = SelectObject(mem, borderPen);
    MoveToEx(mem, 0, h - 1, nullptr);
    LineTo(mem, w, h - 1);
    SelectObject(mem, oldPen);
    DeleteObject(borderPen);

    std::wstring status, badge;
    bool conn = false;
    {
      std::lock_guard<std::mutex> lk(uiMu_);
      status = statusText_;
      badge = badgeText_;
      conn = isConnected_;
    }

    // Status dot
    COLORREF dotColor = conn ? RGB(16, 185, 129) : RGB(245, 158, 11);
    HBRUSH dotBr = CreateSolidBrush(dotColor);
    HPEN dotPen = CreatePen(PS_SOLID, 1, dotColor);
    HGDIOBJ p0 = SelectObject(mem, dotPen);
    HGDIOBJ b0 = SelectObject(mem, dotBr);
    Ellipse(mem, 13, h / 2 - 4, 21, h / 2 + 4);
    SelectObject(mem, p0);
    SelectObject(mem, b0);
    DeleteObject(dotBr);
    DeleteObject(dotPen);

    // Title + live badge
    SetBkMode(mem, TRANSPARENT);
    HGDIOBJ f0 = SelectObject(mem, fontUi_);
    SetTextColor(mem, RGB(236, 244, 255));
    RECT titleR{28, 0, std::max(30, statusMaxRight_), h};
    std::wstring line = title_;
    if (!badge.empty()) {
      line += L"   ·   " + badge;
    } else if (!status.empty()) {
      line += L"   ·   " + status;
    }
    DrawTextW(mem, line.c_str(), -1, &titleR, DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);

    // Buttons
    SelectObject(mem, fontSmall_);
    for (const auto& btn : buttons_) {
      bool hovered = (btn.id == hoveredBtnId_);
      COLORREF fill = RGB(24, 38, 62);
      COLORREF stroke = RGB(45, 69, 108);
      COLORREF txt = RGB(214, 228, 248);
      if (btn.danger) {
        fill = hovered ? RGB(185, 28, 28) : RGB(62, 24, 34);
        stroke = hovered ? RGB(239, 68, 68) : RGB(127, 45, 56);
        txt = hovered ? RGB(255, 255, 255) : RGB(252, 165, 165);
      } else if (btn.active) {
        fill = hovered ? RGB(37, 99, 235) : RGB(29, 78, 216);
        stroke = RGB(96, 165, 250);
        txt = RGB(255, 255, 255);
      } else if (hovered) {
        fill = RGB(33, 53, 87);
        stroke = RGB(79, 142, 255);
        txt = RGB(255, 255, 255);
      }

      HBRUSH br = CreateSolidBrush(fill);
      HPEN pn = CreatePen(PS_SOLID, 1, stroke);
      HGDIOBJ op = SelectObject(mem, pn);
      HGDIOBJ ob = SelectObject(mem, br);
      RoundRect(mem, btn.rect.left, btn.rect.top, btn.rect.right, btn.rect.bottom, 7, 7);
      SelectObject(mem, op);
      SelectObject(mem, ob);
      DeleteObject(br);
      DeleteObject(pn);

      SetTextColor(mem, txt);
      RECT tr = btn.rect;
      DrawTextW(mem, btn.label.c_str(), -1, &tr, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
    }

    SelectObject(mem, f0);
    BitBlt(screenDc, 0, 0, w, h, mem, 0, 0, SRCCOPY);
    SelectObject(mem, oldBmp);
    DeleteObject(bmp);
    DeleteDC(mem);
  }

  void HandleToolbarClick(int btnId, const RECT& btnRect) {
    POINT pt{btnRect.left, btnRect.bottom + 2};
    ClientToScreen(toolbarHwnd_, &pt);

    if (btnId == 1) {
      DestroyWindow(mainHwnd_.load());
      return;
    }
    if (btnId == 2) {
      ToggleFullscreen();
      return;
    }
    if (btnId == 3) {
      bool next = false;
      {
        std::lock_guard<std::mutex> lk(uiMu_);
        captureHotkeys_ = !captureHotkeys_;
        next = captureHotkeys_;
      }
      UpdateKeyboardHook(next);
      InvalidateRect(toolbarHwnd_, nullptr, FALSE);
      return;
    }
    if (btnId == 7) {
      bool next = true;
      {
        std::lock_guard<std::mutex> lk(uiMu_);
        audioEnabled_ = !audioEnabled_;
        next = audioEnabled_;
      }
      InvalidateRect(toolbarHwnd_, nullptr, FALSE);
      EmitEvent(kEvtSetAudio, next ? 1 : 0, 0, 0, 0);
      return;
    }

    HMENU menu = CreatePopupMenu();
    if (!menu) return;

    if (btnId == 6) {
      std::lock_guard<std::mutex> lk(uiMu_);
      for (size_t i = 0; i < monitors_.size(); ++i) {
        UINT fl = MF_STRING | (monitors_[i].index == activeMonitor_ ? MF_CHECKED : 0);
        AppendMenuW(menu, fl, kCmdMonBase + monitors_[i].index, monitors_[i].label.c_str());
      }
    } else if (btnId == 5) {
      int q = 3, f = 60, cd = 0;
      bool cur = true;
      {
        std::lock_guard<std::mutex> lk(uiMu_);
        q = qualityIdx_;
        f = fps_;
        cd = codecIdx_;
        cur = showCursor_;
      }
      const wchar_t* qNames[] = {L"极速流畅 (720p)", L"清晰平衡 (1080p)", L"超清省流 (2K 省流)", L"超清画质 (2K)", L"原画无损 (4K)"};
      for (int i = 0; i < 5; ++i) {
        AppendMenuW(menu, MF_STRING | (q == i ? MF_CHECKED : 0), kCmdQualBase + i, qNames[i]);
      }
      AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
      AppendMenuW(menu, MF_STRING | (f <= 30 ? MF_CHECKED : 0), kCmdFps30, L"帧率 · 30 FPS");
      AppendMenuW(menu, MF_STRING | (f > 30 ? MF_CHECKED : 0), kCmdFps60, L"帧率 · 60 FPS");
      AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
      const wchar_t* cNames[] = {L"编码 · 自动优选", L"编码 · H.265 (HEVC)", L"编码 · H.264", L"编码 · JPEG"};
      for (int i = 0; i < 4; ++i) {
        AppendMenuW(menu, MF_STRING | (cd == i ? MF_CHECKED : 0), kCmdCodecBase + i, cNames[i]);
      }
      AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
      AppendMenuW(menu, MF_STRING | (cur ? MF_CHECKED : 0), kCmdToggleCursor, L"显示远端光标");
    } else if (btnId == 4) {
      AppendMenuW(menu, MF_STRING, kCmdScBase + kScWin, L"发送 Win 键");
      AppendMenuW(menu, MF_STRING, kCmdScBase + kScAltTab, L"切换远端窗口 (Alt+Tab)");
      AppendMenuW(menu, MF_STRING, kCmdScBase + kScWinD, L"显示远端桌面 (Win+D)");
      AppendMenuW(menu, MF_STRING, kCmdScBase + kScWinE, L"打开文件资源管理器 (Win+E)");
      AppendMenuW(menu, MF_STRING, kCmdScBase + kScTaskMgr, L"任务管理器 (Ctrl+Shift+Esc)");
      AppendMenuW(menu, MF_STRING, kCmdScBase + kScAltF4, L"关闭当前窗口 (Alt+F4)");
      AppendMenuW(menu, MF_STRING, kCmdScBase + kScLock, L"锁定远端电脑 (Win+L)");
      AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
      AppendMenuW(menu, MF_STRING, kCmdReconnect, L"重新连接");
    }

    menuOpen_.store(true);
    UINT cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_TOPALIGN | TPM_LEFTALIGN, pt.x, pt.y, toolbarHwnd_, nullptr);
    menuOpen_.store(false);
    DestroyMenu(menu);
    SetFocus(videoHwnd_);

    if (cmd == 0) return;
    if (cmd >= kCmdMonBase && cmd < kCmdQualBase) {
      EmitEvent(kEvtSelectMonitor, static_cast<int32_t>(cmd - kCmdMonBase), 0, 0, 0);
    } else if (cmd >= kCmdQualBase && cmd < kCmdFps30) {
      EmitEvent(kEvtSetQuality, static_cast<int32_t>(cmd - kCmdQualBase), 0, 0, 0);
    } else if (cmd == kCmdFps30) {
      EmitEvent(kEvtSetFps, 30, 0, 0, 0);
    } else if (cmd == kCmdFps60) {
      EmitEvent(kEvtSetFps, 60, 0, 0, 0);
    } else if (cmd >= kCmdCodecBase && cmd < kCmdToggleCursor) {
      EmitEvent(kEvtSetCodec, static_cast<int32_t>(cmd - kCmdCodecBase), 0, 0, 0);
    } else if (cmd == kCmdToggleCursor) {
      bool next = true;
      {
        std::lock_guard<std::mutex> lk(uiMu_);
        next = !showCursor_;
      }
      EmitEvent(kEvtSetCursor, next ? 1 : 0, 0, 0, 0);
    } else if (cmd >= kCmdScBase && cmd < kCmdClipPush) {
      EmitEvent(kEvtShortcut, static_cast<int32_t>(cmd - kCmdScBase), 0, 0, 0);
    } else if (cmd == kCmdClipPush) {
      EmitEvent(kEvtClipboardPush, 0, 0, 0, 0);
    } else if (cmd == kCmdClipPull) {
      EmitEvent(kEvtClipboardPull, 0, 0, 0, 0);
    } else if (cmd == kCmdReconnect) {
      EmitEvent(kEvtReconnect, 0, 0, 0, 0);
    }
  }

  bool MapVideoPoint(int x, int y, double& nx, double& ny) const {
    const RECT& vr = videoRect_;
    int vw = vr.right - vr.left;
    int vh = vr.bottom - vr.top;
    if (vw <= 1 || vh <= 1) return false;
    nx = std::clamp(static_cast<double>(x - vr.left) / vw, 0.0, 1.0);
    ny = std::clamp(static_cast<double>(y - vr.top) / vh, 0.0, 1.0);
    return true;
  }

  static LRESULT CALLBACK MainWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    DesktopViewerWindow* self = nullptr;
    if (msg == WM_NCCREATE) {
      auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
      self = static_cast<DesktopViewerWindow*>(cs->lpCreateParams);
      SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
    } else {
      self = reinterpret_cast<DesktopViewerWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    }
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    switch (msg) {
      case WM_SIZE:
        self->LayoutChildren();
        return 0;
      case WM_GETMINMAXINFO: {
        auto* mmi = reinterpret_cast<MINMAXINFO*>(lp);
        mmi->ptMinTrackSize.x = 640;
        mmi->ptMinTrackSize.y = 400;
        return 0;
      }
      case WM_SETFOCUS:
        if (self->videoHwnd_) SetFocus(self->videoHwnd_);
        return 0;
      case WM_ACTIVATE:
        if (LOWORD(wp) == WA_INACTIVE) {
          self->EmitEvent(kEvtReleaseKeys, 0, 0, 0, 0);
        } else {
          if (self->videoHwnd_) SetFocus(self->videoHwnd_);
          self->EmitEvent(kEvtFocusGained, 0, 0, 0, 0);
        }
        return 0;
      case WM_TIMER:
        if (wp == kTimerHideBar && self->fullscreen_ && !self->menuOpen_.load()) {
          POINT pt{};
          GetCursorPos(&pt);
          ScreenToClient(hwnd, &pt);
          if (pt.y > kToolbarHeight + 12) {
            KillTimer(hwnd, kTimerHideBar);
            self->fullscreenBarVisible_ = false;
            self->LayoutChildren();
          }
        }
        return 0;
      case WM_APP_NEW_FRAME:
        self->framePending_.store(false);
        self->RenderVideoFrame();
        return 0;
      case WM_APP_UPDATE_UI: {
        bool wantHook = false;
        {
          std::lock_guard<std::mutex> lk(self->uiMu_);
          wantHook = self->captureHotkeys_;
        }
        self->UpdateKeyboardHook(wantHook);
        // Only repaint the toolbar; never call LayoutChildren() / RenderVideoFrame() on badge/status updates!
        if (self->toolbarHwnd_) InvalidateRect(self->toolbarHwnd_, nullptr, FALSE);
        if (!self->d3dPresenting_ && self->videoHwnd_) InvalidateRect(self->videoHwnd_, nullptr, FALSE);
        return 0;
      }
      case WM_APP_BRING_FRONT:
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        ShowWindow(hwnd, SW_SHOW);
        SetForegroundWindow(hwnd);
        if (self->videoHwnd_) SetFocus(self->videoHwnd_);
        return 0;
      case WM_APP_DESTROY:
        DestroyWindow(hwnd);
        return 0;
      case WM_CLOSE:
        DestroyWindow(hwnd);
        return 0;
      case WM_DESTROY:
        self->UpdateKeyboardHook(false);
        self->closed_.store(true);
        self->StopDecodeThread();
        self->EmitEvent(kEvtReleaseKeys, 0, 0, 0, 0);
        self->EmitEvent(kEvtClosed, 0, 0, 0, 0);
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
  }

  static LRESULT CALLBACK VideoWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    DesktopViewerWindow* self = nullptr;
    if (msg == WM_NCCREATE) {
      auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
      self = static_cast<DesktopViewerWindow*>(cs->lpCreateParams);
      SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
    } else {
      self = reinterpret_cast<DesktopViewerWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    }
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    switch (msg) {
      case WM_ERASEBKGND:
        return 1;
      case WM_PAINT: {
        PAINTSTRUCT ps{};
        HDC hdc = BeginPaint(hwnd, &ps);
        if (!self->d3dPresenting_) {
          self->PaintVideoFallback(hdc);
        }
        EndPaint(hwnd, &ps);
        if (self->d3dPresenting_) {
          self->RenderVideoFrame();
        }
        return 0;
      }
      case WM_MOUSEMOVE: {
        int x = GET_X_LPARAM(lp);
        int y = GET_Y_LPARAM(lp);
        if (self->fullscreen_ && y <= 6) {
          self->ShowFullscreenBarTemporarily();
        }
        static const int64_t qpcFreq = [] {
          LARGE_INTEGER f{};
          QueryPerformanceFrequency(&f);
          return f.QuadPart > 0 ? f.QuadPart : 10'000'000LL;
        }();
        LARGE_INTEGER nowQpc{};
        QueryPerformanceCounter(&nowQpc);
        if (nowQpc.QuadPart - self->lastMoveQpc_ >= (qpcFreq * 8) / 1000) {
          double nx = 0, ny = 0;
          if (self->MapVideoPoint(x, y, nx, ny)) {
            self->lastMoveQpc_ = nowQpc.QuadPart;
            self->EmitEvent(kEvtMouseMove, 0, 0, nx, ny);
          }
        }
        return 0;
      }
      case WM_LBUTTONDOWN:
      case WM_LBUTTONUP:
      case WM_RBUTTONDOWN:
      case WM_RBUTTONUP:
      case WM_MBUTTONDOWN:
      case WM_MBUTTONUP:
      case WM_XBUTTONDOWN:
      case WM_XBUTTONUP: {
        bool down = (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN || msg == WM_XBUTTONDOWN);
        if (down) {
          SetFocus(hwnd);
          SetCapture(hwnd);
        } else if (GetCapture() == hwnd) {
          ReleaseCapture();
        }
        int btn = 0;
        if (msg == WM_RBUTTONDOWN || msg == WM_RBUTTONUP) btn = 1;
        else if (msg == WM_MBUTTONDOWN || msg == WM_MBUTTONUP) btn = 2;
        else if (msg == WM_XBUTTONDOWN || msg == WM_XBUTTONUP) btn = (HIWORD(wp) == XBUTTON2) ? 4 : 3;
        double nx = 0, ny = 0;
        if (self->MapVideoPoint(GET_X_LPARAM(lp), GET_Y_LPARAM(lp), nx, ny)) {
          self->EmitEvent(kEvtMouseButton, btn, down ? 1 : 0, nx, ny);
        }
        return (msg == WM_XBUTTONDOWN || msg == WM_XBUTTONUP) ? TRUE : 0;
      }
      case WM_MOUSEWHEEL:
      case WM_MOUSEHWHEEL: {
        POINT pt{GET_X_LPARAM(lp), GET_Y_LPARAM(lp)};
        ScreenToClient(hwnd, &pt);
        double nx = 0, ny = 0;
        if (self->MapVideoPoint(pt.x, pt.y, nx, ny)) {
          int delta = GET_WHEEL_DELTA_WPARAM(wp);
          int dx = (msg == WM_MOUSEHWHEEL) ? delta : 0;
          int dy = (msg == WM_MOUSEWHEEL) ? delta : 0;
          self->EmitEvent(kEvtMouseWheel, dx, dy, nx, ny);
        }
        return 0;
      }
      case WM_KEYDOWN:
      case WM_SYSKEYDOWN: {
        UINT vk = static_cast<UINT>(wp);
        if (vk == VK_F11 && !self->captureHotkeysFlag_.load()) {
          self->ToggleFullscreen();
          return 0;
        }
        if (vk == VK_HOME && (GetKeyState(VK_CONTROL) & 0x8000) && (GetKeyState(VK_MENU) & 0x8000)) {
          self->ToggleHotkeysFromHook();
          return 0;
        }
        // Distinguish Left/Right Shift, Ctrl, Alt via scan code + extended bit
        UINT sc = (static_cast<UINT>(lp) >> 16) & 0xFF;
        bool ext = (lp & (1 << 24)) != 0;
        if (vk == VK_SHIFT) vk = MapVirtualKeyW(sc, MAPVK_VSC_TO_VK_EX);
        else if (vk == VK_CONTROL) vk = ext ? VK_RCONTROL : VK_LCONTROL;
        else if (vk == VK_MENU) vk = ext ? VK_RMENU : VK_LMENU;
        self->EmitEvent(kEvtKey, static_cast<int32_t>(vk), 1, 0, 0);
        return 0;
      }
      case WM_KEYUP:
      case WM_SYSKEYUP: {
        UINT vk = static_cast<UINT>(wp);
        if (vk == VK_F11 && !self->captureHotkeysFlag_.load()) return 0;
        UINT sc = (static_cast<UINT>(lp) >> 16) & 0xFF;
        bool ext = (lp & (1 << 24)) != 0;
        if (vk == VK_SHIFT) vk = MapVirtualKeyW(sc, MAPVK_VSC_TO_VK_EX);
        else if (vk == VK_CONTROL) vk = ext ? VK_RCONTROL : VK_LCONTROL;
        else if (vk == VK_MENU) vk = ext ? VK_RMENU : VK_LMENU;
        self->EmitEvent(kEvtKey, static_cast<int32_t>(vk), 0, 0, 0);
        return 0;
      }
      case WM_KILLFOCUS:
        self->EmitEvent(kEvtReleaseKeys, 0, 0, 0, 0);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
  }

  static LRESULT CALLBACK ToolbarWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    DesktopViewerWindow* self = nullptr;
    if (msg == WM_NCCREATE) {
      auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
      self = static_cast<DesktopViewerWindow*>(cs->lpCreateParams);
      SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
    } else {
      self = reinterpret_cast<DesktopViewerWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    }
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    switch (msg) {
      case WM_ERASEBKGND:
        return 1;
      case WM_PAINT: {
        PAINTSTRUCT ps{};
        HDC hdc = BeginPaint(hwnd, &ps);
        self->PaintToolbar(hdc);
        EndPaint(hwnd, &ps);
        return 0;
      }
      case WM_MOUSEMOVE: {
        TRACKMOUSEEVENT tme{sizeof(tme), TME_LEAVE, hwnd, 0};
        TrackMouseEvent(&tme);
        if (self->fullscreen_) self->ShowFullscreenBarTemporarily();
        POINT pt{GET_X_LPARAM(lp), GET_Y_LPARAM(lp)};
        int hit = 0;
        for (const auto& b : self->buttons_) {
          if (PtInRect(&b.rect, pt)) {
            hit = b.id;
            break;
          }
        }
        if (hit != self->hoveredBtnId_) {
          self->hoveredBtnId_ = hit;
          InvalidateRect(hwnd, nullptr, FALSE);
        }
        return 0;
      }
      case WM_MOUSELEAVE:
        if (self->hoveredBtnId_ != 0) {
          self->hoveredBtnId_ = 0;
          InvalidateRect(hwnd, nullptr, FALSE);
        }
        return 0;
      case WM_LBUTTONDOWN: {
        POINT pt{GET_X_LPARAM(lp), GET_Y_LPARAM(lp)};
        for (const auto& b : self->buttons_) {
          if (PtInRect(&b.rect, pt)) {
            self->HandleToolbarClick(b.id, b.rect);
            return 0;
          }
        }
        return 0;
      }
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
  }

  std::wstring title_;
  int initW_ = 1280;
  int initH_ = 780;
  ViewerEventFn cb_ = nullptr;
  void* userData_ = nullptr;

  HANDLE readyEvt_ = nullptr;
  std::thread uiThread_;
  std::atomic<HWND> mainHwnd_{nullptr};
  HWND videoHwnd_ = nullptr;
  HWND toolbarHwnd_ = nullptr;
  std::atomic<bool> closed_{false};
  std::atomic<bool> destroyed_{false};
  std::atomic<bool> framePending_{false};
  std::atomic<bool> captureHotkeysFlag_{false};
  std::atomic<bool> menuOpen_{false};

  HFONT fontUi_ = nullptr;
  HFONT fontSmall_ = nullptr;
  HFONT fontLarge_ = nullptr;

  // D3D11 rendering state (UI thread + DXVA decode thread via SetMultithreadProtected)
  ComPtr<ID3D11Device> device_;
  ComPtr<ID3D11DeviceContext> ctx_;
  ComPtr<ID3D11VideoDevice> videoDevice_;
  ComPtr<ID3D11VideoContext> videoCtx_;
  ComPtr<IMFDXGIDeviceManager> dxgiMgr_;
  UINT dxgiResetToken_ = 0;
  ComPtr<IDXGISwapChain1> swapChain_;
  ComPtr<ID3D11Texture2D> srcTex_;
  ComPtr<ID3D11VideoProcessorEnumerator> vpEnum_;
  ComPtr<ID3D11VideoProcessor> videoProc_;
  ComPtr<ID3D11VideoProcessorInputView> vpInView_;
  ID3D11Texture2D* vpInTexKey_ = nullptr;
  ComPtr<ID3D11VideoProcessorOutputView> vpOutView_;
  int srcTexW_ = 0, srcTexH_ = 0;
  DXGI_FORMAT srcTexFmt_ = DXGI_FORMAT_UNKNOWN;
  int vpSrcW_ = 0, vpSrcH_ = 0;
  int vpDstW_ = 0, vpDstH_ = 0;
  bool vpIsYuv_ = false;
  int swapW_ = 0, swapH_ = 0;
  bool d3dPresenting_ = false;
  RECT videoRect_{};

  // Fullscreen & toolbar state (UI thread)
  bool fullscreen_ = false;
  bool fullscreenBarVisible_ = false;
  LONG savedStyle_ = 0;
  LONG savedExStyle_ = 0;
  WINDOWPLACEMENT savedPlacement_{};
  std::vector<ToolbarButton> buttons_;
  int hoveredBtnId_ = 0;
  int statusMaxRight_ = 300;
  int64_t lastMoveQpc_ = 0;

  // Dedicated video decode thread & double-buffered swap surfaces
  std::thread decodeThread_;
  std::mutex decodeQueueMu_;
  std::condition_variable decodeQueueCv_;
  std::deque<EncodedFrameJob> decodeQueue_;
  std::atomic<bool> decodeStop_{false};
  std::mutex decodeMu_;
  FrameDecoder decoder_;
  std::mutex frameMu_;
  DecodedSurface latestSurface_;
  DecodedSurface renderSurface_;
  std::vector<uint8_t> gdiFallbackBgra_;
  bool hasFrame_ = false;

  std::mutex uiMu_;
  std::wstring statusText_;
  std::wstring badgeText_;
  bool isConnected_ = false;
  std::vector<MonitorEntry> monitors_;
  int activeMonitor_ = 0;
  int qualityIdx_ = 3;
  int fps_ = 60;
  int codecIdx_ = 0;
  bool showCursor_ = true;
  bool captureHotkeys_ = false;
  bool audioEnabled_ = true;
};

} // namespace

extern "C" {

__declspec(dllexport) void* __cdecl DesktopViewerCreate(
    const wchar_t* title,
    int32_t width,
    int32_t height,
    ViewerEventFn callback,
    void* userData) {
  auto* viewer = new (std::nothrow) DesktopViewerWindow(
      title ? std::wstring(title) : std::wstring(L"DeskHub 远程桌面"),
      width, height, callback, userData);
  if (!viewer) return nullptr;
  if (!viewer->Start()) {
    delete viewer;
    return nullptr;
  }
  return viewer;
}

__declspec(dllexport) void __cdecl DesktopViewerDestroy(void* handle) {
  if (!handle) return;
  auto* viewer = static_cast<DesktopViewerWindow*>(handle);
  viewer->Destroy();
  delete viewer;
}

__declspec(dllexport) int32_t __cdecl DesktopViewerIsOpen(void* handle) {
  if (!handle) return 0;
  return static_cast<DesktopViewerWindow*>(handle)->IsOpen() ? 1 : 0;
}

__declspec(dllexport) void __cdecl DesktopViewerBringToFront(void* handle) {
  if (!handle) return;
  static_cast<DesktopViewerWindow*>(handle)->BringToFront();
}

__declspec(dllexport) void __cdecl DesktopViewerPushFrame(
    void* handle,
    int32_t codec,
    uint32_t flags,
    int32_t width,
    int32_t height,
    const uint8_t* data,
    int32_t size) {
  if (!handle) return;
  static_cast<DesktopViewerWindow*>(handle)->PushFrame(codec, flags, width, height, data, size);
}

__declspec(dllexport) void __cdecl DesktopViewerSetStatus(
    void* handle,
    const wchar_t* statusText,
    const wchar_t* badgeText,
    int32_t connected) {
  if (!handle) return;
  static_cast<DesktopViewerWindow*>(handle)->SetStatus(statusText, badgeText, connected);
}

__declspec(dllexport) void __cdecl DesktopViewerSetMonitors(
    void* handle,
    const wchar_t* monitorsSpec,
    int32_t activeIndex) {
  if (!handle) return;
  static_cast<DesktopViewerWindow*>(handle)->SetMonitors(monitorsSpec, activeIndex);
}

__declspec(dllexport) void __cdecl DesktopViewerSetConfigState(
    void* handle,
    int32_t qualityIdx,
    int32_t fps,
    int32_t codecIdx,
    int32_t showCursor,
    int32_t captureHotkeys) {
  if (!handle) return;
  static_cast<DesktopViewerWindow*>(handle)->SetConfigState(qualityIdx, fps, codecIdx, showCursor, captureHotkeys);
}

__declspec(dllexport) void __cdecl DesktopViewerSetAudioState(
    void* handle,
    int32_t enabled) {
  if (!handle) return;
  static_cast<DesktopViewerWindow*>(handle)->SetAudioState(enabled);
}

} // extern "C"
