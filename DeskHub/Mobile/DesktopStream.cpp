#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <timeapi.h>
#include <d3d11.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <dxgicommon.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <codecapi.h>
#include <strmif.h>
#include <wincodec.h>
#include <wrl/client.h>

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <new>
#include <string>
#include <vector>

#ifndef PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION
#define PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION 0x4
#endif

using Microsoft::WRL::ComPtr;

namespace {

// TailRemote-inspired Win11 timer resolution guard: ensures background/tray DeskHub
// keeps true 1ms timer granularity during active streaming instead of falling back to 15.6ms.
static void AllowHighTimerResolution() noexcept {
  PROCESS_POWER_THROTTLING_STATE state{};
  state.Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION;
  state.ControlMask = PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;
  state.StateMask = 0;
  SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, &state, sizeof(state));
}

static int64_t QueryQpc100ns() noexcept {
  static const int64_t freq = [] {
    LARGE_INTEGER f{};
    QueryPerformanceFrequency(&f);
    return f.QuadPart > 0 ? f.QuadPart : 10'000'000LL;
  }();
  LARGE_INTEGER now{};
  QueryPerformanceCounter(&now);
  return (now.QuadPart / freq) * 10'000'000LL +
         ((now.QuadPart % freq) * 10'000'000LL) / freq;
}

static std::wstring GetDesktopObjectName(HDESK desk) {
  if (!desk) return {};
  DWORD needed = 0;
  if (!GetUserObjectInformationW(desk, UOI_NAME, nullptr, 0, &needed)) {
    if (GetLastError() != ERROR_INSUFFICIENT_BUFFER || needed == 0) return {};
  }
  if (needed == 0) return {};
  std::wstring name(needed / sizeof(wchar_t), L'\0');
  if (!GetUserObjectInformationW(desk, UOI_NAME, name.data(), needed, &needed)) return {};
  while (!name.empty() && name.back() == L'\0') name.pop_back();
  return name;
}

// Switches the calling thread to the currently active Windows input desktop
// (WinSta0\Default or WinSta0\Winlogon for UAC / Lock Screen when running as SYSTEM).
// Returns: 1 = switched, 0 = already attached, -1 = failed (e.g. secure desktop without privilege).
static int32_t SyncThreadInputDesktopInternal(HDESK* ownedOut, bool* outIsSecure) {
  if (outIsSecure) *outIsSecure = false;
  HDESK input = OpenInputDesktop(0, FALSE, GENERIC_ALL);
  if (!input) {
    input = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS | DESKTOP_SWITCHDESKTOP);
  }
  if (!input) {
    if (outIsSecure) *outIsSecure = true;
    return -1;
  }

  std::wstring inputName = GetDesktopObjectName(input);
  bool isSecure = !inputName.empty() && (_wcsicmp(inputName.c_str(), L"Default") != 0);
  if (outIsSecure) *outIsSecure = isSecure;

  HDESK current = GetThreadDesktop(GetCurrentThreadId());
  std::wstring currentName = GetDesktopObjectName(current);
  if (!inputName.empty() && !currentName.empty() && _wcsicmp(inputName.c_str(), currentName.c_str()) == 0) {
    CloseDesktop(input);
    return 0;
  }

  if (!SetThreadDesktop(input)) {
    CloseDesktop(input);
    return -1;
  }

  if (ownedOut) {
    if (*ownedOut && *ownedOut != input) {
      CloseDesktop(*ownedOut);
    }
    *ownedOut = input;
  } else {
    // Keep handle alive in thread-local storage for stateless callers (e.g. input thread).
    struct ThreadDeskHolder {
      HDESK h = nullptr;
      ~ThreadDeskHolder() {
        if (h) CloseDesktop(h);
      }
    };
    thread_local ThreadDeskHolder tlsDesk;
    if (tlsDesk.h && tlsDesk.h != input) {
      CloseDesktop(tlsDesk.h);
    }
    tlsDesk.h = input;
  }
  return 1;
}

static bool IsThreadInputDesktopMismatched(bool* outIsSecure) {
  if (outIsSecure) *outIsSecure = false;
  HDESK input = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
  if (!input) {
    if (outIsSecure) *outIsSecure = true;
    return true;
  }
  std::wstring inputName = GetDesktopObjectName(input);
  CloseDesktop(input);
  bool isSecure = !inputName.empty() && (_wcsicmp(inputName.c_str(), L"Default") != 0);
  if (outIsSecure) *outIsSecure = isSecure;

  HDESK current = GetThreadDesktop(GetCurrentThreadId());
  std::wstring currentName = GetDesktopObjectName(current);
  if (inputName.empty() || currentName.empty()) return false;
  return _wcsicmp(inputName.c_str(), currentName.c_str()) != 0;
}

constexpr int32_t kCodecH264 = 1;
constexpr int32_t kCodecJpeg = 2;
constexpr int32_t kCodecHevc = 5;

constexpr int32_t kCodecPrefJpeg = 0;
constexpr int32_t kCodecPrefH264 = 1;
constexpr int32_t kCodecPrefHevc = 2;

constexpr uint32_t kFlagKeyFrame = 1u << 0;
constexpr uint32_t kFlagConfig = 1u << 1;

struct DesktopMonitorNative {
  int32_t index;
  int32_t left;
  int32_t top;
  int32_t width;
  int32_t height;
  int32_t refreshHz;
  int32_t isPrimary;
  wchar_t deviceName[32];
  wchar_t friendlyName[64];
};

struct DesktopStreamInfo {
  int32_t codec;          // 1=H264, 2=JPEG
  int32_t monitorIndex;
  int32_t monitorLeft;
  int32_t monitorTop;
  int32_t monitorWidth;
  int32_t monitorHeight;
  int32_t outWidth;
  int32_t outHeight;
  int32_t fps;
  int32_t bitrateKbps;
  wchar_t encoderName[64];
};

struct DesktopFrameMeta {
  int32_t codec;      // 1=H264, 2=JPEG
  uint32_t flags;     // bit0=keyframe, bit1=config(sps/pps)
  int32_t width;
  int32_t height;
  int32_t size;
  int32_t changed;
};

struct MonitorEnumCtx {
  std::vector<DesktopMonitorNative> list;
};

static BOOL CALLBACK MonitorEnumProc(HMONITOR hMon, HDC, LPRECT, LPARAM lParam) {
  auto* ctx = reinterpret_cast<MonitorEnumCtx*>(lParam);
  MONITORINFOEXW mi{};
  mi.cbSize = sizeof(mi);
  if (!GetMonitorInfoW(hMon, &mi)) return TRUE;

  DesktopMonitorNative m{};
  m.left = mi.rcMonitor.left;
  m.top = mi.rcMonitor.top;
  m.width = mi.rcMonitor.right - mi.rcMonitor.left;
  m.height = mi.rcMonitor.bottom - mi.rcMonitor.top;
  m.refreshHz = 60;
  m.isPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) ? 1 : 0;
  wcsncpy_s(m.deviceName, mi.szDevice, _TRUNCATE);

  DEVMODEW dm{};
  dm.dmSize = sizeof(dm);
  if (EnumDisplaySettingsW(mi.szDevice, ENUM_CURRENT_SETTINGS, &dm)) {
    if (dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0) {
      m.width = static_cast<int32_t>(dm.dmPelsWidth);
      m.height = static_cast<int32_t>(dm.dmPelsHeight);
    }
    if (dm.dmDisplayFrequency >= 24 && dm.dmDisplayFrequency <= 500) {
      m.refreshHz = static_cast<int32_t>(dm.dmDisplayFrequency);
    }
  }

  DISPLAY_DEVICEW dd{};
  dd.cb = sizeof(dd);
  if (EnumDisplayDevicesW(mi.szDevice, 0, &dd, 0) && dd.DeviceString[0] != L'\0') {
    wcsncpy_s(m.friendlyName, dd.DeviceString, _TRUNCATE);
  } else {
    wcsncpy_s(m.friendlyName, mi.szDevice, _TRUNCATE);
  }

  ctx->list.push_back(m);
  return TRUE;
}

static std::vector<DesktopMonitorNative> EnumMonitorsInternal() {
  MonitorEnumCtx ctx;
  EnumDisplayMonitors(nullptr, nullptr, MonitorEnumProc, reinterpret_cast<LPARAM>(&ctx));
  std::sort(ctx.list.begin(), ctx.list.end(), [](const DesktopMonitorNative& a, const DesktopMonitorNative& b) {
    if (a.isPrimary != b.isPrimary) return a.isPrimary > b.isPrimary;
    if (a.left != b.left) return a.left < b.left;
    return a.top < b.top;
  });
  for (size_t i = 0; i < ctx.list.size(); ++i) {
    ctx.list[i].index = static_cast<int32_t>(i);
  }
  return ctx.list;
}

static void ComputeOutputSize(int32_t srcW, int32_t srcH, int32_t maxW, int32_t maxH, int32_t& outW, int32_t& outH) {
  if (srcW <= 0 || srcH <= 0) {
    outW = 1280;
    outH = 720;
    return;
  }
  double scale = 1.0;
  if (maxW > 0 && srcW > maxW) scale = std::min(scale, static_cast<double>(maxW) / srcW);
  if (maxH > 0 && srcH > maxH) scale = std::min(scale, static_cast<double>(maxH) / srcH);
  outW = std::max<int32_t>(160, static_cast<int32_t>(srcW * scale) & ~1);
  outH = std::max<int32_t>(90, static_cast<int32_t>(srcH * scale) & ~1);
}

static void SetCodecApiBool(ICodecAPI* api, const GUID& key, bool val) {
  if (!api) return;
  VARIANT v{};
  v.vt = VT_BOOL;
  v.boolVal = val ? VARIANT_TRUE : VARIANT_FALSE;
  api->SetValue(&key, &v);
}

static void SetCodecApiUint32(ICodecAPI* api, const GUID& key, uint32_t val) {
  if (!api) return;
  VARIANT v{};
  v.vt = VT_UI4;
  v.ulVal = val;
  api->SetValue(&key, &v);
}

static bool FindStartCode(const uint8_t* data, size_t len, size_t from, size_t& scPos, size_t& scLen) {
  for (size_t i = from; i + 3 < len; ++i) {
    if (data[i] == 0 && data[i + 1] == 0) {
      if (data[i + 2] == 1) {
        scPos = i;
        scLen = 3;
        return true;
      }
      if (i + 3 < len && data[i + 2] == 0 && data[i + 3] == 1) {
        scPos = i;
        scLen = 4;
        return true;
      }
    }
  }
  return false;
}

static void InspectAnnexB(const uint8_t* data, size_t len, std::vector<uint8_t>& cachedSps, std::vector<uint8_t>& cachedPps,
                          bool& hasSps, bool& hasPps, bool& hasIdr) {
  hasSps = false;
  hasPps = false;
  hasIdr = false;
  size_t pos = 0, scLen = 0;
  if (!FindStartCode(data, len, 0, pos, scLen)) return;
  while (pos < len) {
    size_t nalStart = pos + scLen;
    if (nalStart >= len) break;
    size_t nextPos = len, nextScLen = 0;
    if (!FindStartCode(data, len, nalStart, nextPos, nextScLen)) {
      nextPos = len;
    }
    uint8_t nalType = data[nalStart] & 0x1F;
    if (nalType == 7) {
      hasSps = true;
      cachedSps.assign(data + nalStart, data + nextPos);
    } else if (nalType == 8) {
      hasPps = true;
      cachedPps.assign(data + nalStart, data + nextPos);
    } else if (nalType == 5) {
      hasIdr = true;
      break; // VCL IDR slice reached; no need to scan hundreds of KB of slice bytes
    } else if (nalType >= 1 && nalType <= 4) {
      break; // Non-IDR VCL slice reached
    }
    if (nextPos >= len) break;
    pos = nextPos;
    scLen = nextScLen;
  }
}

static void InspectAnnexBHevc(const uint8_t* data, size_t len, std::vector<uint8_t>& cachedVps,
                              std::vector<uint8_t>& cachedSps, std::vector<uint8_t>& cachedPps,
                              bool& hasVps, bool& hasSps, bool& hasPps, bool& hasIdr) {
  hasVps = false;
  hasSps = false;
  hasPps = false;
  hasIdr = false;
  size_t pos = 0, scLen = 0;
  if (!FindStartCode(data, len, 0, pos, scLen)) return;
  while (pos < len) {
    size_t nalStart = pos + scLen;
    if (nalStart + 1 >= len) break;
    size_t nextPos = len, nextScLen = 0;
    if (!FindStartCode(data, len, nalStart, nextPos, nextScLen)) {
      nextPos = len;
    }
    uint8_t nalType = (data[nalStart] >> 1) & 0x3F;
    if (nalType == 32) {
      hasVps = true;
      cachedVps.assign(data + nalStart, data + nextPos);
    } else if (nalType == 33) {
      hasSps = true;
      cachedSps.assign(data + nalStart, data + nextPos);
    } else if (nalType == 34) {
      hasPps = true;
      cachedPps.assign(data + nalStart, data + nextPos);
    } else if (nalType == 19 || nalType == 20 || nalType == 21) {
      hasIdr = true;
      break; // VCL IRAP slice reached
    } else if (nalType <= 18) {
      break; // Non-IDR VCL slice reached
    }
    if (nextPos >= len) break;
    pos = nextPos;
    scLen = nextScLen;
  }
}

static bool HasHardwareHevcEncoder() {
  HRESULT hrCom = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
  bool uninitCom = SUCCEEDED(hrCom);
  bool mfOk = SUCCEEDED(MFStartup(MF_VERSION));
  bool found = false;
  if (mfOk) {
    MFT_REGISTER_TYPE_INFO outInfo{MFMediaType_Video, MFVideoFormat_HEVC};
    IMFActivate** activates = nullptr;
    UINT32 count = 0;
    if (SUCCEEDED(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
                            nullptr, &outInfo, &activates, &count))) {
      found = count > 0;
      for (UINT32 i = 0; i < count; ++i) activates[i]->Release();
      CoTaskMemFree(activates);
    }
    MFShutdown();
  }
  if (uninitCom) CoUninitialize();
  return found;
}

struct DesktopSession {
  static constexpr int kNv12RingSize = 4;

  bool comInitialized = false;
  bool mfInitialized = false;
  bool timerPeriodActive = false;

  // Target monitor & stream config
  DesktopMonitorNative monitor{};
  int32_t outWidth = 1280;
  int32_t outHeight = 720;
  int32_t fps = 60;
  int32_t bitrateKbps = 5000;
  int32_t codecPref = kCodecPrefH264;
  bool showCursor = true;
  bool useDxgi = false;
  int32_t activeCodec = kCodecJpeg;
  std::wstring encoderName = L"GDI JPEG";

  // D3D11 + DXGI duplication
  ComPtr<ID3D11Device> d3dDevice;
  ComPtr<ID3D11DeviceContext> d3dCtx;
  LUID adapterLuid{};
  UINT adapterVendorId = 0;
  bool hasAdapterLuid = false;
  ComPtr<IDXGIOutputDuplication> dupl;
  ComPtr<ID3D11Texture2D> desktopOnlyTex;
  ComPtr<ID3D11Texture2D> compositeTex;
  ComPtr<ID3D11Texture2D> cursorPatchStaging;
  int32_t cursorPatchCapW = 0;
  int32_t cursorPatchCapH = 0;
  bool hasDesktopFrame = false;

  // DXGI pointer state + GDI cursor fallback state
  std::vector<uint8_t> pointerShape;
  DXGI_OUTDUPL_POINTER_SHAPE_INFO pointerInfo{};
  POINT pointerPos{};
  bool pointerVisible = false;
  POINT lastGdiCursorPos{-100000, -100000};
  HCURSOR lastGdiCursorHandle = nullptr;
  bool lastGdiCursorVisible = false;

  // VideoProcessor BGRA -> NV12 (4-surface ring buffer prevents async MFT surface hazards)
  ComPtr<ID3D11VideoDevice> videoDevice;
  ComPtr<ID3D11VideoContext> videoCtx;
  ComPtr<ID3D11VideoProcessorEnumerator> vpEnum;
  ComPtr<ID3D11VideoProcessor> videoProc;
  ComPtr<ID3D11VideoProcessorInputView> vpInputView;
  ComPtr<ID3D11VideoProcessorInputView> vpDesktopInputView;
  ComPtr<ID3D11Texture2D> nv12Pool[kNv12RingSize];
  ComPtr<ID3D11VideoProcessorOutputView> vpNv12Views[kNv12RingSize];
  int32_t nv12RingIdx = 0;
  int32_t nv12Count = 0;
  ComPtr<ID3D11Texture2D> nv12Staging;
  ComPtr<ID3D11Texture2D> scaledBgraTex;
  ComPtr<ID3D11VideoProcessorOutputView> vpBgraView;
  ComPtr<ID3D11Texture2D> scaledBgraStaging;

  // Media Foundation H.264 / HEVC encoder
  ComPtr<IMFDXGIDeviceManager> dxgiMgr;
  UINT dxgiResetToken = 0;
  ComPtr<IMFTransform> encoder;
  ComPtr<IMFMediaEventGenerator> eventGen;
  ComPtr<ICodecAPI> codecApi;
  bool encoderAsync = false;
  bool encoderUsesD3D = false;
  int32_t pendingNeedInput = 0;
  int32_t consecutiveEncodeErrors = 0;
  int64_t lastSampleQpc100ns = 0;
  int64_t lastMfTime100ns = 0;
  bool hasLastSampleTime = false;
  bool forceKeyFrame = true;
  std::vector<uint8_t> cachedVps;
  std::vector<uint8_t> cachedSps;
  std::vector<uint8_t> cachedPps;

  // WIC JPEG fallback
  ComPtr<IWICImagingFactory> wicFactory;
  std::vector<uint8_t> gdiBgra;
  std::vector<uint8_t> gdiScaledBgra;

  // Dynamic input-desktop tracking (WinSta0\Default <-> WinSta0\Winlogon for UAC & Lock Screen)
  HDESK ownedDesktop = nullptr;
  bool onSecureDesktop = false;
  uint64_t lastDesktopCheckMs = 0;

  DesktopSession() {
    AllowHighTimerResolution();
    if (timeBeginPeriod(1) == TIMERR_NOERROR) {
      timerPeriodActive = true;
    }
    HRESULT hrCom = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    comInitialized = SUCCEEDED(hrCom);
    if (SUCCEEDED(MFStartup(MF_VERSION))) {
      mfInitialized = true;
    }
    CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wicFactory));
  }

  ~DesktopSession() {
    ResetPipeline();
    wicFactory.Reset();
    if (mfInitialized) MFShutdown();
    if (comInitialized) CoUninitialize();
    if (ownedDesktop) {
      CloseDesktop(ownedDesktop);
      ownedDesktop = nullptr;
    }
    if (timerPeriodActive) {
      timeEndPeriod(1);
      timerPeriodActive = false;
    }
  }

  void ResetPipeline() {
    if (encoder) {
      encoder->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
      encoder->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
    }
    codecApi.Reset();
    eventGen.Reset();
    encoder.Reset();
    dxgiMgr.Reset();
    vpBgraView.Reset();
    scaledBgraStaging.Reset();
    scaledBgraTex.Reset();
    nv12Staging.Reset();
    for (int i = 0; i < kNv12RingSize; ++i) {
      vpNv12Views[i].Reset();
      nv12Pool[i].Reset();
    }
    nv12RingIdx = 0;
    nv12Count = 0;
    vpDesktopInputView.Reset();
    vpInputView.Reset();
    videoProc.Reset();
    vpEnum.Reset();
    videoCtx.Reset();
    videoDevice.Reset();
    cursorPatchStaging.Reset();
    compositeTex.Reset();
    desktopOnlyTex.Reset();
    dupl.Reset();
    d3dCtx.Reset();
    d3dDevice.Reset();
    adapterLuid = {};
    adapterVendorId = 0;
    hasAdapterLuid = false;
    cursorPatchCapW = 0;
    cursorPatchCapH = 0;
    hasDesktopFrame = false;
    pointerShape.clear();
    pointerVisible = false;
    encoderAsync = false;
    encoderUsesD3D = false;
    pendingNeedInput = 0;
    useDxgi = false;
    lastSampleQpc100ns = 0;
    lastMfTime100ns = 0;
    hasLastSampleTime = false;
    forceKeyFrame = true;
    cachedVps.clear();
    cachedSps.clear();
    cachedPps.clear();
  }

  void QueryDeviceAdapterInfo() {
    hasAdapterLuid = false;
    adapterVendorId = 0;
    adapterLuid = {};
    if (!d3dDevice) return;
    ComPtr<IDXGIDevice> dxgiDev;
    ComPtr<IDXGIAdapter> adapter;
    if (SUCCEEDED(d3dDevice.As(&dxgiDev)) && dxgiDev &&
        SUCCEEDED(dxgiDev->GetAdapter(&adapter)) && adapter) {
      DXGI_ADAPTER_DESC desc{};
      if (SUCCEEDED(adapter->GetDesc(&desc))) {
        adapterLuid = desc.AdapterLuid;
        adapterVendorId = desc.VendorId;
        hasAdapterLuid = true;
      }
    }
  }

  bool InitDxgiForMonitor(const DesktopMonitorNative& target) {
    ComPtr<IDXGIFactory1> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) return false;

    ComPtr<IDXGIAdapter1> chosenAdapter;
    ComPtr<IDXGIOutput> chosenOutput;
    for (UINT ai = 0;; ++ai) {
      ComPtr<IDXGIAdapter1> adapter;
      if (factory->EnumAdapters1(ai, &adapter) == DXGI_ERROR_NOT_FOUND) break;
      for (UINT oi = 0;; ++oi) {
        ComPtr<IDXGIOutput> output;
        if (adapter->EnumOutputs(oi, &output) == DXGI_ERROR_NOT_FOUND) break;
        DXGI_OUTPUT_DESC od{};
        if (SUCCEEDED(output->GetDesc(&od)) && _wcsicmp(od.DeviceName, target.deviceName) == 0) {
          chosenAdapter = adapter;
          chosenOutput = output;
          break;
        }
      }
      if (chosenOutput) break;
    }
    if (!chosenAdapter || !chosenOutput) return false;

    D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
    D3D_FEATURE_LEVEL gotLevel = D3D_FEATURE_LEVEL_11_0;
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
    HRESULT hr = D3D11CreateDevice(chosenAdapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, flags, levels, 2,
                                   D3D11_SDK_VERSION, &d3dDevice, &gotLevel, &d3dCtx);
    if (FAILED(hr)) {
      flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
      hr = D3D11CreateDevice(chosenAdapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, flags, levels, 2,
                             D3D11_SDK_VERSION, &d3dDevice, &gotLevel, &d3dCtx);
      if (FAILED(hr)) return false;
    }

    ComPtr<ID3D10Multithread> mt;
    if (SUCCEEDED(d3dDevice.As(&mt)) && mt) {
      mt->SetMultithreadProtected(TRUE);
    }
    QueryDeviceAdapterInfo();

    ComPtr<IDXGIOutput1> output1;
    if (FAILED(chosenOutput.As(&output1)) || !output1) return false;
    if (FAILED(output1->DuplicateOutput(d3dDevice.Get(), &dupl)) || !dupl) return false;

    DXGI_OUTDUPL_DESC dd{};
    dupl->GetDesc(&dd);
    int32_t texW = dd.ModeDesc.Width > 0 ? static_cast<int32_t>(dd.ModeDesc.Width) : target.width;
    int32_t texH = dd.ModeDesc.Height > 0 ? static_cast<int32_t>(dd.ModeDesc.Height) : target.height;
    monitor.width = texW;
    monitor.height = texH;

    D3D11_TEXTURE2D_DESC td{};
    td.Width = static_cast<UINT>(texW);
    td.Height = static_cast<UINT>(texH);
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    if (FAILED(d3dDevice->CreateTexture2D(&td, nullptr, &desktopOnlyTex))) return false;
    if (FAILED(d3dDevice->CreateTexture2D(&td, nullptr, &compositeTex))) return false;

    useDxgi = true;
    return true;
  }

  bool InitD3DOnlyForGdi() {
    D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
    D3D_FEATURE_LEVEL gotLevel = D3D_FEATURE_LEVEL_11_0;
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, levels, 2,
                                   D3D11_SDK_VERSION, &d3dDevice, &gotLevel, &d3dCtx);
    if (FAILED(hr)) return false;
    ComPtr<ID3D10Multithread> mt;
    if (SUCCEEDED(d3dDevice.As(&mt)) && mt) mt->SetMultithreadProtected(TRUE);
    QueryDeviceAdapterInfo();

    D3D11_TEXTURE2D_DESC td{};
    td.Width = static_cast<UINT>(monitor.width);
    td.Height = static_cast<UINT>(monitor.height);
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    return SUCCEEDED(d3dDevice->CreateTexture2D(&td, nullptr, &compositeTex));
  }

  bool InitVideoProcessor() {
    if (!d3dDevice || !d3dCtx || !compositeTex) return false;
    if (FAILED(d3dDevice.As(&videoDevice)) || FAILED(d3dCtx.As(&videoCtx))) return false;

    D3D11_VIDEO_PROCESSOR_CONTENT_DESC content{};
    content.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    content.InputWidth = static_cast<UINT>(monitor.width);
    content.InputHeight = static_cast<UINT>(monitor.height);
    content.OutputWidth = static_cast<UINT>(outWidth);
    content.OutputHeight = static_cast<UINT>(outHeight);
    content.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
    if (FAILED(videoDevice->CreateVideoProcessorEnumerator(&content, &vpEnum))) return false;
    if (FAILED(videoDevice->CreateVideoProcessor(vpEnum.Get(), 0, &videoProc))) return false;

    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
    ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
    if (FAILED(videoDevice->CreateVideoProcessorInputView(compositeTex.Get(), vpEnum.Get(), &ivd, &vpInputView)))
      return false;
    if (desktopOnlyTex) {
      videoDevice->CreateVideoProcessorInputView(desktopOnlyTex.Get(), vpEnum.Get(), &ivd, &vpDesktopInputView);
    }

    // 4-surface NV12 ring buffer for zero-hazard async D3D11 hardware encoding
    D3D11_TEXTURE2D_DESC nv{};
    nv.Width = static_cast<UINT>(outWidth);
    nv.Height = static_cast<UINT>(outHeight);
    nv.MipLevels = 1;
    nv.ArraySize = 1;
    nv.Format = DXGI_FORMAT_NV12;
    nv.SampleDesc.Count = 1;
    nv.Usage = D3D11_USAGE_DEFAULT;
    nv.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    nv12Count = 0;
    nv12RingIdx = 0;
    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
    ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    for (int i = 0; i < kNv12RingSize; ++i) {
      if (SUCCEEDED(d3dDevice->CreateTexture2D(&nv, nullptr, &nv12Pool[i])) &&
          SUCCEEDED(videoDevice->CreateVideoProcessorOutputView(nv12Pool[i].Get(), vpEnum.Get(), &ovd, &vpNv12Views[i]))) {
        nv12Count++;
      } else {
        nv12Pool[i].Reset();
        vpNv12Views[i].Reset();
        break;
      }
    }
    if (nv12Count > 0) {
      nv.Usage = D3D11_USAGE_STAGING;
      nv.BindFlags = 0;
      nv.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
      d3dDevice->CreateTexture2D(&nv, nullptr, &nv12Staging);
    }

    // Scaled BGRA output texture for JPEG fallback
    D3D11_TEXTURE2D_DESC bg{};
    bg.Width = static_cast<UINT>(outWidth);
    bg.Height = static_cast<UINT>(outHeight);
    bg.MipLevels = 1;
    bg.ArraySize = 1;
    bg.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    bg.SampleDesc.Count = 1;
    bg.Usage = D3D11_USAGE_DEFAULT;
    bg.BindFlags = D3D11_BIND_RENDER_TARGET;
    if (SUCCEEDED(d3dDevice->CreateTexture2D(&bg, nullptr, &scaledBgraTex))) {
      D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
      ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
      videoDevice->CreateVideoProcessorOutputView(scaledBgraTex.Get(), vpEnum.Get(), &ovd, &vpBgraView);

      bg.Usage = D3D11_USAGE_STAGING;
      bg.BindFlags = 0;
      bg.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
      d3dDevice->CreateTexture2D(&bg, nullptr, &scaledBgraStaging);
    }

    RECT srcRect{0, 0, monitor.width, monitor.height};
    RECT dstRect{0, 0, outWidth, outHeight};
    videoCtx->VideoProcessorSetStreamSourceRect(videoProc.Get(), 0, TRUE, &srcRect);
    videoCtx->VideoProcessorSetStreamDestRect(videoProc.Get(), 0, TRUE, &dstRect);
    videoCtx->VideoProcessorSetOutputTargetRect(videoProc.Get(), TRUE, &dstRect);
    videoCtx->VideoProcessorSetStreamAutoProcessingMode(videoProc.Get(), 0, FALSE);

    // Explicit BT.709 color space for crisp desktop text and accurate sRGB contrast.
    ComPtr<ID3D11VideoContext1> videoCtx1;
    if (SUCCEEDED(videoCtx.As(&videoCtx1)) && videoCtx1) {
      videoCtx1->VideoProcessorSetStreamColorSpace1(videoProc.Get(), 0, DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
      videoCtx1->VideoProcessorSetOutputColorSpace1(videoProc.Get(), DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709);
    } else {
      D3D11_VIDEO_PROCESSOR_COLOR_SPACE inCs{};
      inCs.Usage = 0;
      inCs.RGB_Range = 0; // full RGB 0-255
      inCs.YCbCr_Matrix = 1; // BT.709
      videoCtx->VideoProcessorSetStreamColorSpace(videoProc.Get(), 0, &inCs);

      D3D11_VIDEO_PROCESSOR_COLOR_SPACE outCs{};
      outCs.Usage = 0;
      outCs.RGB_Range = 0;
      outCs.YCbCr_Matrix = 1; // BT.709
      outCs.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
      videoCtx->VideoProcessorSetOutputColorSpace(videoProc.Get(), &outCs);
    }
    return nv12Count > 0 || vpBgraView != nullptr;
  }

  void ApplyLiveBitrateToCodecApi(ICodecAPI* api, int32_t kbps) const {
    if (!api) return;
    uint32_t clampedKbps = static_cast<uint32_t>(std::clamp(kbps, 500, 45000));
    uint32_t meanBps = clampedKbps * 1000u;
    bool constrained = clampedKbps <= 8000u;
    uint32_t maxBps = static_cast<uint32_t>(std::min<int64_t>(
        45000000LL,
        static_cast<int64_t>(clampedKbps) * (constrained ? 1250LL : 1400LL)));
    // True VBV buffer size in BYTES (~250ms of mean bitrate) so scrolling/IDR never overflows links.
    uint32_t vbvBytes = std::clamp<uint32_t>(meanBps / 8u / 4u, 64u * 1024u, 512u * 1024u);
    SetCodecApiUint32(api, CODECAPI_AVEncCommonMeanBitRate, meanBps);
    SetCodecApiUint32(api, CODECAPI_AVEncCommonMaxBitRate, maxBps);
    SetCodecApiUint32(api, CODECAPI_AVEncCommonBufferSize, vbvBytes);
  }

  void SetBitrateLive(int32_t newKbps) {
    int32_t clamped = std::clamp(newKbps, 500, 45000);
    if (clamped == bitrateKbps) return;
    bitrateKbps = clamped;
    if (codecApi) {
      ApplyLiveBitrateToCodecApi(codecApi.Get(), bitrateKbps);
    }
  }

  bool TryActivateVideoEncoder(IMFActivate* act, bool hardware, bool isHevc) {
    ComPtr<IMFTransform> mft;
    if (FAILED(act->ActivateObject(IID_PPV_ARGS(&mft))) || !mft) return false;

    std::wstring name = isHevc
        ? (hardware ? L"HW H.265" : L"SW H.265")
        : (hardware ? L"HW H.264" : L"SW H.264");
    wchar_t* friendly = nullptr;
    UINT32 friendlyLen = 0;
    if (SUCCEEDED(act->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &friendly, &friendlyLen)) && friendly) {
      name = friendly;
      CoTaskMemFree(friendly);
    }

    ComPtr<IMFAttributes> attrs;
    bool isAsync = false;
    bool d3dAware = false;
    if (SUCCEEDED(mft->GetAttributes(&attrs)) && attrs) {
      UINT32 asyncVal = 0;
      if (SUCCEEDED(attrs->GetUINT32(MF_TRANSFORM_ASYNC, &asyncVal)) && asyncVal != 0) {
        isAsync = true;
        attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, 1);
      }
      UINT32 d3dVal = 0;
      if (SUCCEEDED(attrs->GetUINT32(MF_SA_D3D11_AWARE, &d3dVal)) && d3dVal != 0) {
        d3dAware = true;
      }
    }

    ComPtr<IMFMediaEventGenerator> gen;
    if (isAsync) {
      if (FAILED(mft.As(&gen)) || !gen) {
        act->ShutdownObject();
        return false;
      }
    }

    ComPtr<IMFDXGIDeviceManager> mgr;
    UINT resetTok = 0;
    bool usingD3D = false;
    if (hardware && d3dAware && d3dDevice) {
      if (SUCCEEDED(MFCreateDXGIDeviceManager(&resetTok, &mgr)) && mgr &&
          SUCCEEDED(mgr->ResetDevice(d3dDevice.Get(), resetTok)) &&
          SUCCEEDED(mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(mgr.Get())))) {
        usingD3D = true;
      }
    }

    // Vendor-aware rate control (TailRemote pattern): PeakConstrainedVBR on NVIDIA/Intel,
    // CBR on constrained AMD/other links — avoids unconstrained 40-100Mbps CQP spikes.
    bool constrained = bitrateKbps <= 8000;
    bool useVbr = (adapterVendorId == 0x10DE || adapterVendorId == 0x8086 || !constrained);
    uint32_t rateControlMode = useVbr
        ? eAVEncCommonRateControlMode_PeakConstrainedVBR
        : eAVEncCommonRateControlMode_CBR;
    uint32_t minQp = (adapterVendorId == 0x10DE) ? 18u : 12u;
    uint32_t maxQp = bitrateKbps >= 16000 ? 24u
        : bitrateKbps >= 9000 ? 28u
        : bitrateKbps >= 5000 ? 34u
        : 40u;
    // Long GOP eliminates rhythmic every-2-second IDR stutter; packet loss triggers instant on-demand IDR.
    uint32_t gopSize = isHevc
        ? static_cast<uint32_t>(std::min(7200, std::max(60, fps * 120)))
        : static_cast<uint32_t>(std::min(3600, std::max(60, fps * 15)));

    ComPtr<ICodecAPI> api;
    mft.As(&api);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncCommonRateControlMode, rateControlMode);
    ApplyLiveBitrateToCodecApi(api.Get(), bitrateKbps);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncCommonQualityVsSpeed, 45);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncVideoMinQP, minQp);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncVideoMaxQP, maxQp);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncMPVDefaultBPictureCount, 0);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncVideoMaxNumRefFrame, 1);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncMPVGOPSize, gopSize);
    SetCodecApiBool(api.Get(), CODECAPI_AVLowLatencyMode, true);

    ComPtr<IMFMediaType> outType;
    if (FAILED(MFCreateMediaType(&outType))) {
      act->ShutdownObject();
      return false;
    }
    outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    outType->SetGUID(MF_MT_SUBTYPE, isHevc ? MFVideoFormat_HEVC : MFVideoFormat_H264);
    outType->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(bitrateKbps) * 1000u);
    outType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    outType->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
    outType->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
    outType->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
    outType->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
    MFSetAttributeSize(outType.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(outWidth), static_cast<UINT32>(outHeight));
    MFSetAttributeRatio(outType.Get(), MF_MT_FRAME_RATE, static_cast<UINT32>(fps), 1);
    MFSetAttributeRatio(outType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);

    HRESULT hrOut = E_FAIL;
    if (isHevc) {
      outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH265VProfile_Main_420_8);
      hrOut = mft->SetOutputType(0, outType.Get(), 0);
      if (FAILED(hrOut)) {
        outType->DeleteItem(MF_MT_MPEG2_PROFILE);
        hrOut = mft->SetOutputType(0, outType.Get(), 0);
      }
    } else {
      outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High);
      hrOut = mft->SetOutputType(0, outType.Get(), 0);
      if (FAILED(hrOut)) {
        outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main);
        hrOut = mft->SetOutputType(0, outType.Get(), 0);
        if (FAILED(hrOut)) {
          outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base);
          hrOut = mft->SetOutputType(0, outType.Get(), 0);
        }
      }
    }
    if (FAILED(hrOut)) {
      act->ShutdownObject();
      return false;
    }

    ComPtr<IMFMediaType> inType;
    if (FAILED(MFCreateMediaType(&inType))) {
      act->ShutdownObject();
      return false;
    }
    inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    inType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    inType->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
    inType->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
    inType->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
    inType->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
    MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(outWidth), static_cast<UINT32>(outHeight));
    MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, static_cast<UINT32>(fps), 1);
    MFSetAttributeRatio(inType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);

    if (FAILED(mft->SetInputType(0, inType.Get(), 0))) {
      act->ShutdownObject();
      return false;
    }

    // Re-apply quality & buffer settings after types are negotiated.
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncCommonRateControlMode, rateControlMode);
    ApplyLiveBitrateToCodecApi(api.Get(), bitrateKbps);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncCommonQualityVsSpeed, 45);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncVideoMinQP, minQp);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncVideoMaxQP, maxQp);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncMPVDefaultBPictureCount, 0);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncVideoMaxNumRefFrame, 1);
    SetCodecApiUint32(api.Get(), CODECAPI_AVEncMPVGOPSize, gopSize);
    SetCodecApiBool(api.Get(), CODECAPI_AVLowLatencyMode, true);

    if (FAILED(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0)) ||
        FAILED(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0))) {
      act->ShutdownObject();
      return false;
    }

    encoder = mft;
    eventGen = gen;
    codecApi = api;
    dxgiMgr = mgr;
    dxgiResetToken = resetTok;
    encoderAsync = isAsync;
    encoderUsesD3D = usingD3D;
    pendingNeedInput = 0;
    consecutiveEncodeErrors = 0;
    encoderName = name;
    activeCodec = isHevc ? kCodecHevc : kCodecH264;
    return true;
  }

  bool TryEnumAndActivateEncoder(const GUID& subtype, UINT32 enumFlags, bool hardware, bool isHevc) {
    MFT_REGISTER_TYPE_INFO inInfo{MFMediaType_Video, MFVideoFormat_NV12};
    MFT_REGISTER_TYPE_INFO outInfo{MFMediaType_Video, subtype};
    IMFActivate** activates = nullptr;
    UINT32 count = 0;

    // Prefer MFTEnum2 scoped to the capture GPU's AdapterLuid (prevents cross-GPU CPU readback on hybrid laptops).
    if (hardware && hasAdapterLuid) {
      ComPtr<IMFAttributes> enumAttrs;
      if (SUCCEEDED(MFCreateAttributes(&enumAttrs, 1)) && enumAttrs &&
          SUCCEEDED(enumAttrs->SetBlob(MFT_ENUM_ADAPTER_LUID, reinterpret_cast<const UINT8*>(&adapterLuid), sizeof(adapterLuid)))) {
        if (SUCCEEDED(MFTEnum2(MFT_CATEGORY_VIDEO_ENCODER, enumFlags | MFT_ENUM_FLAG_SORTANDFILTER,
                               &inInfo, &outInfo, enumAttrs.Get(), &activates, &count))) {
          for (UINT32 i = 0; i < count; ++i) {
            if (TryActivateVideoEncoder(activates[i], hardware, isHevc)) {
              for (UINT32 j = 0; j < count; ++j) activates[j]->Release();
              CoTaskMemFree(activates);
              return true;
            }
          }
          for (UINT32 j = 0; j < count; ++j) activates[j]->Release();
          CoTaskMemFree(activates);
          activates = nullptr;
          count = 0;
        }
      }
    }

    if (SUCCEEDED(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, enumFlags | MFT_ENUM_FLAG_SORTANDFILTER,
                            nullptr, &outInfo, &activates, &count))) {
      for (UINT32 i = 0; i < count; ++i) {
        if (TryActivateVideoEncoder(activates[i], hardware, isHevc)) {
          for (UINT32 j = 0; j < count; ++j) activates[j]->Release();
          CoTaskMemFree(activates);
          return true;
        }
      }
      for (UINT32 j = 0; j < count; ++j) activates[j]->Release();
      CoTaskMemFree(activates);
    }
    return false;
  }

  bool InitVideoEncoder(bool preferHevc) {
    if (!mfInitialized || nv12Count <= 0) return false;

    // 1. Optional H.265/HEVC hardware encoder when explicitly requested
    if (preferHevc && TryEnumAndActivateEncoder(MFVideoFormat_HEVC, MFT_ENUM_FLAG_HARDWARE, true, true)) {
      return true;
    }

    // 2. H.264 hardware encoder (NVENC / QSV / AMF)
    if (TryEnumAndActivateEncoder(MFVideoFormat_H264, MFT_ENUM_FLAG_HARDWARE, true, false)) {
      return true;
    }

    // 3. Fallback to built-in synchronous software H.264 MFT
    if (nv12Staging && TryEnumAndActivateEncoder(MFVideoFormat_H264, MFT_ENUM_FLAG_SYNCMFT, false, false)) {
      return true;
    }
    return false;
  }

  int32_t Configure(int32_t monIdx, int32_t maxW, int32_t maxH, int32_t targetFps, int32_t kbps,
                    int32_t codecPrefVal, bool cursor, DesktopStreamInfo* outInfo) {
    ResetPipeline();
    // Attach capture thread to the currently active Windows input desktop (Default or Winlogon)
    // AFTER releasing all previous desktop-bound DXGI/D3D resources.
    SyncThreadInputDesktopInternal(&ownedDesktop, &onSecureDesktop);
    lastDesktopCheckMs = GetTickCount64();

    auto monitors = EnumMonitorsInternal();
    if (monitors.empty()) return -1;
    if (monIdx < 0 || monIdx >= static_cast<int32_t>(monitors.size())) monIdx = 0;

    monitor = monitors[monIdx];
    fps = std::clamp(targetFps, 10, 60);
    bitrateKbps = std::clamp(kbps, 500, 30000);
    codecPref = codecPrefVal;
    showCursor = cursor;

    if (!InitDxgiForMonitor(monitor)) {
      useDxgi = false;
      InitD3DOnlyForGdi();
    }

    ComputeOutputSize(monitor.width, monitor.height, maxW, maxH, outWidth, outHeight);
    bool vpOk = InitVideoProcessor();
    if (codecPref != kCodecPrefJpeg && vpOk && InitVideoEncoder(codecPref == kCodecPrefHevc)) {
      // activeCodec already set to kCodecHevc or kCodecH264
    } else {
      activeCodec = kCodecJpeg;
      encoderName = useDxgi ? L"DXGI JPEG" : L"GDI JPEG";
    }

    if (outInfo) {
      memset(outInfo, 0, sizeof(*outInfo));
      outInfo->codec = activeCodec;
      outInfo->monitorIndex = monitor.index;
      outInfo->monitorLeft = monitor.left;
      outInfo->monitorTop = monitor.top;
      outInfo->monitorWidth = monitor.width;
      outInfo->monitorHeight = monitor.height;
      outInfo->outWidth = outWidth;
      outInfo->outHeight = outHeight;
      outInfo->fps = fps;
      outInfo->bitrateKbps = bitrateKbps;
      wcsncpy_s(outInfo->encoderName, encoderName.c_str(), _TRUNCATE);
    }
    return 1;
  }

  void BlendDxgiCursorOntoComposite() {
    if (!showCursor || !pointerVisible || pointerShape.empty() || !desktopOnlyTex || !compositeTex) return;

    int32_t cw = static_cast<int32_t>(pointerInfo.Width);
    int32_t ch = static_cast<int32_t>(pointerInfo.Height);
    if (pointerInfo.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME) ch /= 2;
    if (cw <= 0 || ch <= 0 || cw > 256 || ch > 256) return;

    int32_t px = pointerPos.x;
    int32_t py = pointerPos.y;
    int32_t x0 = std::max<int32_t>(0, px);
    int32_t y0 = std::max<int32_t>(0, py);
    int32_t x1 = std::min<int32_t>(monitor.width, px + cw);
    int32_t y1 = std::min<int32_t>(monitor.height, py + ch);
    int32_t rw = x1 - x0;
    int32_t rh = y1 - y0;
    if (rw <= 0 || rh <= 0) return;

    if (!cursorPatchStaging || cursorPatchCapW < rw || cursorPatchCapH < rh) {
      cursorPatchStaging.Reset();
      cursorPatchCapW = std::max(rw, 128);
      cursorPatchCapH = std::max(rh, 128);
      D3D11_TEXTURE2D_DESC sd{};
      sd.Width = static_cast<UINT>(cursorPatchCapW);
      sd.Height = static_cast<UINT>(cursorPatchCapH);
      sd.MipLevels = 1;
      sd.ArraySize = 1;
      sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
      sd.SampleDesc.Count = 1;
      sd.Usage = D3D11_USAGE_STAGING;
      sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
      if (FAILED(d3dDevice->CreateTexture2D(&sd, nullptr, &cursorPatchStaging))) return;
    }

    D3D11_BOX srcBox{static_cast<UINT>(x0), static_cast<UINT>(y0), 0, static_cast<UINT>(x1), static_cast<UINT>(y1), 1};
    d3dCtx->CopySubresourceRegion(cursorPatchStaging.Get(), 0, 0, 0, 0, desktopOnlyTex.Get(), 0, &srcBox);

    D3D11_MAPPED_SUBRESOURCE map{};
    if (FAILED(d3dCtx->Map(cursorPatchStaging.Get(), 0, D3D11_MAP_READ, 0, &map))) return;

    std::vector<uint8_t> patch(static_cast<size_t>(rw) * rh * 4);
    for (int32_t row = 0; row < rh; ++row) {
      memcpy(patch.data() + static_cast<size_t>(row) * rw * 4,
             static_cast<const uint8_t*>(map.pData) + static_cast<size_t>(row) * map.RowPitch,
             static_cast<size_t>(rw) * 4);
    }
    d3dCtx->Unmap(cursorPatchStaging.Get(), 0);

    int32_t offX = x0 - px;
    int32_t offY = y0 - py;
    UINT pitch = pointerInfo.Pitch;

    if (pointerInfo.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR) {
      for (int32_t y = 0; y < rh; ++y) {
        size_t sRow = static_cast<size_t>(y + offY) * pitch;
        uint8_t* dst = patch.data() + static_cast<size_t>(y) * rw * 4;
        for (int32_t x = 0; x < rw; ++x) {
          size_t sIdx = sRow + static_cast<size_t>(x + offX) * 4;
          if (sIdx + 3 >= pointerShape.size()) continue;
          uint8_t sb = pointerShape[sIdx + 0];
          uint8_t sg = pointerShape[sIdx + 1];
          uint8_t sr = pointerShape[sIdx + 2];
          uint8_t sa = pointerShape[sIdx + 3];
          if (sa == 0) continue;
          uint8_t* d = dst + static_cast<size_t>(x) * 4;
          if (sa == 255) {
            d[0] = sb; d[1] = sg; d[2] = sr; d[3] = 255;
          } else {
            uint32_t inv = 255u - sa;
            d[0] = static_cast<uint8_t>((sb * sa + d[0] * inv) / 255u);
            d[1] = static_cast<uint8_t>((sg * sa + d[1] * inv) / 255u);
            d[2] = static_cast<uint8_t>((sr * sa + d[2] * inv) / 255u);
            d[3] = 255;
          }
        }
      }
    } else if (pointerInfo.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR) {
      for (int32_t y = 0; y < rh; ++y) {
        size_t sRow = static_cast<size_t>(y + offY) * pitch;
        uint8_t* dst = patch.data() + static_cast<size_t>(y) * rw * 4;
        for (int32_t x = 0; x < rw; ++x) {
          size_t sIdx = sRow + static_cast<size_t>(x + offX) * 4;
          if (sIdx + 3 >= pointerShape.size()) continue;
          uint8_t sb = pointerShape[sIdx + 0];
          uint8_t sg = pointerShape[sIdx + 1];
          uint8_t sr = pointerShape[sIdx + 2];
          uint8_t mask = pointerShape[sIdx + 3];
          uint8_t* d = dst + static_cast<size_t>(x) * 4;
          if (mask != 0) {
            d[0] ^= sb; d[1] ^= sg; d[2] ^= sr; d[3] = 255;
          } else {
            d[0] = sb; d[1] = sg; d[2] = sr; d[3] = 255;
          }
        }
      }
    } else if (pointerInfo.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME) {
      for (int32_t y = 0; y < rh; ++y) {
        int32_t sy = y + offY;
        uint8_t* dst = patch.data() + static_cast<size_t>(y) * rw * 4;
        for (int32_t x = 0; x < rw; ++x) {
          int32_t sx = x + offX;
          size_t andIdx = static_cast<size_t>(sy) * pitch + static_cast<size_t>(sx >> 3);
          size_t xorIdx = static_cast<size_t>(sy + ch) * pitch + static_cast<size_t>(sx >> 3);
          if (xorIdx >= pointerShape.size()) continue;
          uint8_t bit = static_cast<uint8_t>(0x80u >> (sx & 7));
          bool andBit = (pointerShape[andIdx] & bit) != 0;
          bool xorBit = (pointerShape[xorIdx] & bit) != 0;
          uint8_t* d = dst + static_cast<size_t>(x) * 4;
          if (!andBit) {
            uint8_t v = xorBit ? 255 : 0;
            d[0] = v; d[1] = v; d[2] = v; d[3] = 255;
          } else if (xorBit) {
            d[0] ^= 255; d[1] ^= 255; d[2] ^= 255; d[3] = 255;
          }
        }
      }
    }

    d3dCtx->UpdateSubresource(compositeTex.Get(), 0, &srcBox, patch.data(), static_cast<UINT>(rw * 4), 0);
  }

  bool BlendWin32CursorOntoComposite() {
    if (!showCursor || !desktopOnlyTex || !compositeTex) return false;
    CURSORINFO ci{};
    ci.cbSize = sizeof(ci);
    if (!GetCursorInfo(&ci) || !(ci.flags & CURSOR_SHOWING) || !ci.hCursor) return false;

    ICONINFO ii{};
    int32_t hx = 0, hy = 0;
    if (GetIconInfo(ci.hCursor, &ii)) {
      hx = static_cast<int32_t>(ii.xHotspot);
      hy = static_cast<int32_t>(ii.yHotspot);
      if (ii.hbmMask) DeleteObject(ii.hbmMask);
      if (ii.hbmColor) DeleteObject(ii.hbmColor);
    }

    int32_t cw = std::clamp<int32_t>(GetSystemMetrics(SM_CXCURSOR), 32, 96);
    int32_t ch = std::clamp<int32_t>(GetSystemMetrics(SM_CYCURSOR), 32, 96);
    int32_t px = ci.ptScreenPos.x - monitor.left - hx;
    int32_t py = ci.ptScreenPos.y - monitor.top - hy;
    int32_t x0 = std::max<int32_t>(0, px);
    int32_t y0 = std::max<int32_t>(0, py);
    int32_t x1 = std::min<int32_t>(monitor.width, px + cw);
    int32_t y1 = std::min<int32_t>(monitor.height, py + ch);
    int32_t rw = x1 - x0;
    int32_t rh = y1 - y0;
    if (rw <= 0 || rh <= 0) return false;

    if (!cursorPatchStaging || cursorPatchCapW < rw || cursorPatchCapH < rh) {
      cursorPatchStaging.Reset();
      cursorPatchCapW = std::max(rw, 128);
      cursorPatchCapH = std::max(rh, 128);
      D3D11_TEXTURE2D_DESC sd{};
      sd.Width = static_cast<UINT>(cursorPatchCapW);
      sd.Height = static_cast<UINT>(cursorPatchCapH);
      sd.MipLevels = 1;
      sd.ArraySize = 1;
      sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
      sd.SampleDesc.Count = 1;
      sd.Usage = D3D11_USAGE_STAGING;
      sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
      if (FAILED(d3dDevice->CreateTexture2D(&sd, nullptr, &cursorPatchStaging))) return false;
    }

    D3D11_BOX srcBox{static_cast<UINT>(x0), static_cast<UINT>(y0), 0, static_cast<UINT>(x1), static_cast<UINT>(y1), 1};
    d3dCtx->CopySubresourceRegion(cursorPatchStaging.Get(), 0, 0, 0, 0, desktopOnlyTex.Get(), 0, &srcBox);

    D3D11_MAPPED_SUBRESOURCE map{};
    if (FAILED(d3dCtx->Map(cursorPatchStaging.Get(), 0, D3D11_MAP_READ, 0, &map))) return false;

    BITMAPINFO bi{};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = rw;
    bi.bmiHeader.biHeight = -rh;
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;
    void* dibBits = nullptr;
    HDC memDc = CreateCompatibleDC(nullptr);
    HBITMAP dib = CreateDIBSection(memDc, &bi, DIB_RGB_COLORS, &dibBits, nullptr, 0);
    if (!memDc || !dib || !dibBits) {
      d3dCtx->Unmap(cursorPatchStaging.Get(), 0);
      if (dib) DeleteObject(dib);
      if (memDc) DeleteDC(memDc);
      return false;
    }
    for (int32_t row = 0; row < rh; ++row) {
      memcpy(static_cast<uint8_t*>(dibBits) + static_cast<size_t>(row) * rw * 4,
             static_cast<const uint8_t*>(map.pData) + static_cast<size_t>(row) * map.RowPitch,
             static_cast<size_t>(rw) * 4);
    }
    d3dCtx->Unmap(cursorPatchStaging.Get(), 0);

    HGDIOBJ old = SelectObject(memDc, dib);
    DrawIconEx(memDc, px - x0, py - y0, ci.hCursor, cw, ch, 0, nullptr, DI_NORMAL);
    GdiFlush();
    d3dCtx->UpdateSubresource(compositeTex.Get(), 0, &srcBox, dibBits, static_cast<UINT>(rw * 4), 0);
    SelectObject(memDc, old);
    DeleteObject(dib);
    DeleteDC(memDc);
    return true;
  }

  void BlendAnyCursorOntoComposite() {
    if (!showCursor || !desktopOnlyTex || !compositeTex) return;
    if (pointerVisible && !pointerShape.empty()) {
      BlendDxgiCursorOntoComposite();
      return;
    }
    BlendWin32CursorOntoComposite();
  }

  bool PollWin32CursorChanged() {
    if (!showCursor) return false;
    CURSORINFO ci{};
    ci.cbSize = sizeof(ci);
    bool vis = GetCursorInfo(&ci) && (ci.flags & CURSOR_SHOWING) != 0;
    POINT pt = vis ? ci.ptScreenPos : POINT{-100000, -100000};
    HCURSOR hc = vis ? ci.hCursor : nullptr;
    bool insideNow = vis && pt.x >= monitor.left - 64 && pt.x <= monitor.left + monitor.width + 64 &&
                     pt.y >= monitor.top - 64 && pt.y <= monitor.top + monitor.height + 64;
    bool insidePrev = lastGdiCursorVisible &&
                      lastGdiCursorPos.x >= monitor.left - 64 && lastGdiCursorPos.x <= monitor.left + monitor.width + 64 &&
                      lastGdiCursorPos.y >= monitor.top - 64 && lastGdiCursorPos.y <= monitor.top + monitor.height + 64;
    bool changed = (vis != lastGdiCursorVisible) || (pt.x != lastGdiCursorPos.x) ||
                   (pt.y != lastGdiCursorPos.y) || (hc != lastGdiCursorHandle);
    lastGdiCursorVisible = vis;
    lastGdiCursorPos = pt;
    lastGdiCursorHandle = hc;
    return changed && (insideNow || insidePrev);
  }

  bool SeedDesktopFromGdi() {
    if (!CaptureGdiFrame(false)) return false;
    if (desktopOnlyTex && compositeTex && d3dCtx) {
      d3dCtx->CopyResource(desktopOnlyTex.Get(), compositeTex.Get());
      hasDesktopFrame = true;
      return true;
    }
    return false;
  }

  // Returns: 1 = updated frame ready, 0 = timeout/no change, -1 = lost/reinit needed
  int32_t AcquireDxgiFrame(int32_t timeoutMs) {
    if (!dupl) return -1;
    // When a keyframe is requested on a static desktop, use 0ms timeout to emit recovery IDR immediately.
    UINT effectiveTimeout = forceKeyFrame && hasDesktopFrame ? 0u : static_cast<UINT>(std::max(0, timeoutMs));
    DXGI_OUTDUPL_FRAME_INFO info{};
    ComPtr<IDXGIResource> res;
    HRESULT hr = dupl->AcquireNextFrame(effectiveTimeout, &info, &res);
    if (hr == DXGI_ERROR_WAIT_TIMEOUT) {
      if (!hasDesktopFrame) {
        // Static monitor: seed real desktop pixels immediately via cursor-free GDI BitBlt
        if (SeedDesktopFromGdi()) {
          if (showCursor) {
            d3dCtx->CopyResource(compositeTex.Get(), desktopOnlyTex.Get());
            BlendAnyCursorOntoComposite();
          }
          return 1;
        }
        return 0;
      }
      bool cursorMoved = PollWin32CursorChanged();
      if ((forceKeyFrame || cursorMoved) && hasDesktopFrame) {
        if (showCursor) {
          d3dCtx->CopyResource(compositeTex.Get(), desktopOnlyTex.Get());
          BlendAnyCursorOntoComposite();
        }
        return 1;
      }
      return 0;
    }
    if (FAILED(hr)) return -1;

    bool changed = false;
    // CRITICAL (DXGI Desktop Duplication spec):
    // On the initial AcquireNextFrame call, DWM frequently returns S_OK with LastPresentTime == 0
    // (pointer/metadata update only) while srcTex is an UNINITIALIZED ALL-BLACK texture!
    // Never copy srcTex unless LastPresentTime != 0.
    if (info.LastPresentTime.QuadPart != 0) {
      ComPtr<ID3D11Texture2D> srcTex;
      if (res && SUCCEEDED(res.As(&srcTex)) && srcTex) {
        d3dCtx->CopyResource(desktopOnlyTex.Get(), srcTex.Get());
        hasDesktopFrame = true;
        changed = true;
      }
    }

    if (info.LastMouseUpdateTime.QuadPart != 0) {
      pointerPos = info.PointerPosition.Position;
      pointerVisible = info.PointerPosition.Visible != FALSE;
      if (info.PointerShapeBufferSize > 0) {
        pointerShape.resize(info.PointerShapeBufferSize);
        UINT required = 0;
        if (FAILED(dupl->GetFramePointerShape(info.PointerShapeBufferSize, pointerShape.data(), &required, &pointerInfo))) {
          pointerShape.clear();
        }
      }
      if (showCursor) changed = true;
    }

    dupl->ReleaseFrame();
    if (!hasDesktopFrame) {
      if (SeedDesktopFromGdi()) {
        changed = true;
      }
    }
    if (PollWin32CursorChanged()) changed = true;
    if (!hasDesktopFrame) return 0;
    if (!changed && !forceKeyFrame) return 0;

    if (showCursor) {
      d3dCtx->CopyResource(compositeTex.Get(), desktopOnlyTex.Get());
      BlendAnyCursorOntoComposite();
    }
    return 1;
  }

  bool CaptureGdiFrame(bool includeCursor = true) {
    int32_t w = monitor.width;
    int32_t h = monitor.height;
    if (w <= 0 || h <= 0) return false;
    HDC screenDc = GetDC(nullptr);
    if (!screenDc) return false;
    HDC memDc = CreateCompatibleDC(screenDc);
    HBITMAP bmp = CreateCompatibleBitmap(screenDc, w, h);
    HGDIOBJ old = SelectObject(memDc, bmp);
    bool ok = BitBlt(memDc, 0, 0, w, h, screenDc, monitor.left, monitor.top, SRCCOPY) != FALSE;
    if (ok && includeCursor && showCursor) {
      CURSORINFO ci{};
      ci.cbSize = sizeof(ci);
      if (GetCursorInfo(&ci) && (ci.flags & CURSOR_SHOWING)) {
        ICONINFO ii{};
        int hx = 0, hy = 0;
        if (GetIconInfo(ci.hCursor, &ii)) {
          hx = static_cast<int>(ii.xHotspot);
          hy = static_cast<int>(ii.yHotspot);
          if (ii.hbmMask) DeleteObject(ii.hbmMask);
          if (ii.hbmColor) DeleteObject(ii.hbmColor);
        }
        DrawIconEx(memDc, ci.ptScreenPos.x - monitor.left - hx, ci.ptScreenPos.y - monitor.top - hy,
                   ci.hCursor, 0, 0, 0, nullptr, DI_NORMAL);
      }
    }
    if (ok) {
      BITMAPINFO bi{};
      bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
      bi.bmiHeader.biWidth = w;
      bi.bmiHeader.biHeight = -h;
      bi.bmiHeader.biPlanes = 1;
      bi.bmiHeader.biBitCount = 32;
      bi.bmiHeader.biCompression = BI_RGB;
      gdiBgra.resize(static_cast<size_t>(w) * h * 4);
      ok = GetDIBits(memDc, bmp, 0, static_cast<UINT>(h), gdiBgra.data(), &bi, DIB_RGB_COLORS) != 0;
    }
    SelectObject(memDc, old);
    DeleteObject(bmp);
    DeleteDC(memDc);
    ReleaseDC(nullptr, screenDc);

    if (ok && compositeTex && d3dCtx) {
      d3dCtx->UpdateSubresource(compositeTex.Get(), 0, nullptr, gdiBgra.data(), static_cast<UINT>(w * 4), 0);
    }
    return ok;
  }

  ID3D11VideoProcessorInputView* CurrentVpInputView() const {
    if (useDxgi && !showCursor && vpDesktopInputView) return vpDesktopInputView.Get();
    return vpInputView.Get();
  }

  bool ConvertCompositeToNv12(int32_t slotIdx) {
    auto* inView = CurrentVpInputView();
    if (!videoCtx || !videoProc || !inView || slotIdx < 0 || slotIdx >= nv12Count || !vpNv12Views[slotIdx]) return false;
    D3D11_VIDEO_PROCESSOR_STREAM stream{};
    stream.Enable = TRUE;
    stream.pInputSurface = inView;
    return SUCCEEDED(videoCtx->VideoProcessorBlt(videoProc.Get(), vpNv12Views[slotIdx].Get(), 0, 1, &stream));
  }

  bool ConvertCompositeToScaledBgra() {
    auto* inView = CurrentVpInputView();
    if (!videoCtx || !videoProc || !inView || !vpBgraView) return false;
    D3D11_VIDEO_PROCESSOR_STREAM stream{};
    stream.Enable = TRUE;
    stream.pInputSurface = inView;
    return SUCCEEDED(videoCtx->VideoProcessorBlt(videoProc.Get(), vpBgraView.Get(), 0, 1, &stream));
  }

  bool BuildInputSample(int32_t slotIdx, ComPtr<IMFSample>& sample) {
    if (slotIdx < 0 || slotIdx >= nv12Count || !nv12Pool[slotIdx]) return false;
    if (FAILED(MFCreateSample(&sample)) || !sample) return false;

    // Monotonic QPC sample timestamps keep MFT VBR rate control calibrated across variable-FPS desktop pauses.
    const int64_t frameDur = 10'000'000LL / std::max(1, fps);
    const int64_t now100ns = QueryQpc100ns();
    int64_t sampleDur = frameDur;
    int64_t mfTime = 0;
    if (hasLastSampleTime) {
      int64_t delta = now100ns - lastSampleQpc100ns;
      sampleDur = std::clamp<int64_t>(delta, frameDur, std::max<int64_t>(frameDur * 2, 2'500'000LL));
      mfTime = lastMfTime100ns + sampleDur;
    }
    lastSampleQpc100ns = now100ns;
    lastMfTime100ns = mfTime;
    hasLastSampleTime = true;
    sample->SetSampleTime(mfTime);
    sample->SetSampleDuration(sampleDur);

    ID3D11Texture2D* targetNv12 = nv12Pool[slotIdx].Get();
    if (encoderUsesD3D) {
      d3dCtx->Flush();
      ComPtr<IMFMediaBuffer> buf;
      if (FAILED(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), targetNv12, 0, FALSE, &buf))) return false;
      ComPtr<IMF2DBuffer> buf2d;
      if (SUCCEEDED(buf.As(&buf2d)) && buf2d) {
        DWORD len = 0;
        if (SUCCEEDED(buf2d->GetContiguousLength(&len))) buf->SetCurrentLength(len);
      }
      sample->AddBuffer(buf.Get());
      return true;
    }

    if (!nv12Staging) return false;
    d3dCtx->CopyResource(nv12Staging.Get(), targetNv12);
    D3D11_MAPPED_SUBRESOURCE map{};
    if (FAILED(d3dCtx->Map(nv12Staging.Get(), 0, D3D11_MAP_READ, 0, &map))) return false;

    DWORD totalBytes = static_cast<DWORD>(outWidth * outHeight * 3 / 2);
    ComPtr<IMFMediaBuffer> buf;
    HRESULT hr = MFCreateMemoryBuffer(totalBytes, &buf);
    if (SUCCEEDED(hr) && buf) {
      BYTE* dst = nullptr;
      if (SUCCEEDED(buf->Lock(&dst, nullptr, nullptr)) && dst) {
        const uint8_t* srcY = static_cast<const uint8_t*>(map.pData);
        for (int32_t y = 0; y < outHeight; ++y) {
          memcpy(dst + static_cast<size_t>(y) * outWidth, srcY + static_cast<size_t>(y) * map.RowPitch,
                 static_cast<size_t>(outWidth));
        }
        const uint8_t* srcUV = srcY + static_cast<size_t>(outHeight) * map.RowPitch;
        uint8_t* dstUV = dst + static_cast<size_t>(outWidth) * outHeight;
        for (int32_t y = 0; y < outHeight / 2; ++y) {
          memcpy(dstUV + static_cast<size_t>(y) * outWidth, srcUV + static_cast<size_t>(y) * map.RowPitch,
                 static_cast<size_t>(outWidth));
        }
        buf->Unlock();
        buf->SetCurrentLength(totalBytes);
        sample->AddBuffer(buf.Get());
      } else {
        hr = E_FAIL;
      }
    }
    d3dCtx->Unmap(nv12Staging.Get(), 0);
    return SUCCEEDED(hr);
  }

  bool DrainSingleMftOutput(std::vector<uint8_t>& outBytes, bool& gotSample) {
    gotSample = false;
    for (int attempt = 0; attempt < 2; ++attempt) {
      MFT_OUTPUT_STREAM_INFO osi{};
      if (FAILED(encoder->GetOutputStreamInfo(0, &osi))) return false;

      MFT_OUTPUT_DATA_BUFFER odb{};
      odb.dwStreamID = 0;
      ComPtr<IMFSample> allocSample;
      if ((osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) == 0) {
        if (FAILED(MFCreateSample(&allocSample))) return false;
        ComPtr<IMFMediaBuffer> mb;
        DWORD sz = std::max<DWORD>(osi.cbSize, static_cast<DWORD>(outWidth * outHeight));
        if (FAILED(MFCreateMemoryBuffer(sz, &mb))) return false;
        allocSample->AddBuffer(mb.Get());
        odb.pSample = allocSample.Get();
      }

      DWORD status = 0;
      HRESULT hr = encoder->ProcessOutput(0, 1, &odb, &status);
      if (odb.pEvents) odb.pEvents->Release();

      if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) {
        return true;
      }
      if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
        ComPtr<IMFMediaType> avail;
        if (SUCCEEDED(encoder->GetOutputAvailableType(0, 0, &avail)) && avail) {
          encoder->SetOutputType(0, avail.Get(), 0);
          continue; // Immediately retry ProcessOutput after negotiating stream change
        }
        return true;
      }
      if (FAILED(hr)) {
        if (odb.pSample && odb.pSample != allocSample.Get()) odb.pSample->Release();
        return false;
      }

      if (odb.pSample) {
        ComPtr<IMFMediaBuffer> cont;
        if (SUCCEEDED(odb.pSample->ConvertToContiguousBuffer(&cont)) && cont) {
          BYTE* ptr = nullptr;
          DWORD curLen = 0;
          if (SUCCEEDED(cont->Lock(&ptr, nullptr, &curLen)) && ptr && curLen > 0) {
            outBytes.insert(outBytes.end(), ptr, ptr + curLen);
            gotSample = true;
            cont->Unlock();
          }
        }
        if (odb.pSample != allocSample.Get()) odb.pSample->Release();
      }
      return true;
    }
    return true;
  }

  int32_t EncodeH264Frame(uint8_t* outBuf, int32_t outCap, DesktopFrameMeta* meta) {
    int32_t slotIdx = nv12RingIdx;
    nv12RingIdx = (nv12RingIdx + 1) % std::max(1, nv12Count);
    if (!ConvertCompositeToNv12(slotIdx)) return -1;
    ComPtr<IMFSample> sample;
    if (!BuildInputSample(slotIdx, sample)) return -1;

    if (forceKeyFrame && codecApi) {
      SetCodecApiUint32(codecApi.Get(), CODECAPI_AVEncVideoForceKeyFrame, 1);
    }

    std::vector<uint8_t> encoded;
    if (encoderAsync && eventGen) {
      bool inputSubmitted = false;
      bool gotOutput = false;
      if (pendingNeedInput > 0) {
        if (FAILED(encoder->ProcessInput(0, sample.Get(), 0))) return -1;
        --pendingNeedInput;
        inputSubmitted = true;
      }
      for (int spin = 0; spin < 24 && (!inputSubmitted || !gotOutput); ++spin) {
        ComPtr<IMFMediaEvent> ev;
        if (FAILED(eventGen->GetEvent(0, &ev)) || !ev) return -1;
        MediaEventType met = MEUnknown;
        ev->GetType(&met);
        if (met == METransformNeedInput) {
          if (!inputSubmitted) {
            if (FAILED(encoder->ProcessInput(0, sample.Get(), 0))) return -1;
            inputSubmitted = true;
          } else {
            // Preserve extra input credits issued by async HW MFTs (NVENC / QSV / AMF)
            ++pendingNeedInput;
          }
        } else if (met == METransformHaveOutput) {
          bool got = false;
          if (!DrainSingleMftOutput(encoded, got)) return -1;
          if (got && inputSubmitted) gotOutput = true;
        } else if (met == MEError) {
          return -1;
        }
      }
      if (encoded.empty()) return 0;
    } else {
      if (FAILED(encoder->ProcessInput(0, sample.Get(), 0))) return -1;
      for (int i = 0; i < 8; ++i) {
        bool got = false;
        if (!DrainSingleMftOutput(encoded, got)) return -1;
        if (!got) break;
      }
      if (encoded.empty()) return 0;
    }
    consecutiveEncodeErrors = 0;

    bool hasVps = false, hasSps = false, hasPps = false, hasIdr = false;
    bool isHevc = (activeCodec == kCodecHevc);
    if (isHevc) {
      InspectAnnexBHevc(encoded.data(), encoded.size(), cachedVps, cachedSps, cachedPps,
                        hasVps, hasSps, hasPps, hasIdr);
    } else {
      InspectAnnexB(encoded.data(), encoded.size(), cachedSps, cachedPps, hasSps, hasPps, hasIdr);
    }

    std::vector<uint8_t> finalBytes;
    const uint8_t* srcPtr = encoded.data();
    size_t srcLen = encoded.size();
    uint32_t flags = 0;

    if (hasIdr) {
      flags |= kFlagKeyFrame;
      forceKeyFrame = false;
      if (isHevc) {
        if ((!hasVps || !hasSps || !hasPps) && !cachedVps.empty() && !cachedSps.empty() && !cachedPps.empty()) {
          static constexpr uint8_t kStartCode[4] = {0, 0, 0, 1};
          finalBytes.reserve(12 + cachedVps.size() + cachedSps.size() + cachedPps.size() + encoded.size());
          finalBytes.insert(finalBytes.end(), kStartCode, kStartCode + 4);
          finalBytes.insert(finalBytes.end(), cachedVps.begin(), cachedVps.end());
          finalBytes.insert(finalBytes.end(), kStartCode, kStartCode + 4);
          finalBytes.insert(finalBytes.end(), cachedSps.begin(), cachedSps.end());
          finalBytes.insert(finalBytes.end(), kStartCode, kStartCode + 4);
          finalBytes.insert(finalBytes.end(), cachedPps.begin(), cachedPps.end());
          finalBytes.insert(finalBytes.end(), encoded.begin(), encoded.end());
          srcPtr = finalBytes.data();
          srcLen = finalBytes.size();
          hasVps = hasSps = hasPps = true;
        }
      } else if ((!hasSps || !hasPps) && !cachedSps.empty() && !cachedPps.empty()) {
        static constexpr uint8_t kStartCode[4] = {0, 0, 0, 1};
        finalBytes.reserve(8 + cachedSps.size() + cachedPps.size() + encoded.size());
        finalBytes.insert(finalBytes.end(), kStartCode, kStartCode + 4);
        finalBytes.insert(finalBytes.end(), cachedSps.begin(), cachedSps.end());
        finalBytes.insert(finalBytes.end(), kStartCode, kStartCode + 4);
        finalBytes.insert(finalBytes.end(), cachedPps.begin(), cachedPps.end());
        finalBytes.insert(finalBytes.end(), encoded.begin(), encoded.end());
        srcPtr = finalBytes.data();
        srcLen = finalBytes.size();
        hasSps = true;
        hasPps = true;
      }
    }
    if (hasVps || hasSps || hasPps) flags |= kFlagConfig;

    if (static_cast<int32_t>(srcLen) > outCap) return -2;
    memcpy(outBuf, srcPtr, srcLen);
    if (meta) {
      meta->codec = activeCodec;
      meta->flags = flags;
      meta->width = outWidth;
      meta->height = outHeight;
      meta->size = static_cast<int32_t>(srcLen);
      meta->changed = 1;
    }
    return 1;
  }

  int32_t EncodeJpegFromBgra(const uint8_t* bgra, int32_t w, int32_t h, int32_t stride,
                             uint8_t* outBuf, int32_t outCap, DesktopFrameMeta* meta) {
    if (!wicFactory) return -1;
    ComPtr<IStream> memStream;
    if (FAILED(CreateStreamOnHGlobal(nullptr, TRUE, &memStream))) return -1;

    ComPtr<IWICBitmapEncoder> jpegEnc;
    if (FAILED(wicFactory->CreateEncoder(GUID_ContainerFormatJpeg, nullptr, &jpegEnc))) return -1;
    if (FAILED(jpegEnc->Initialize(memStream.Get(), WICBitmapEncoderNoCache))) return -1;

    ComPtr<IWICBitmapFrameEncode> frame;
    ComPtr<IPropertyBag2> props;
    if (FAILED(jpegEnc->CreateNewFrame(&frame, &props))) return -1;
    if (props) {
      PROPBAG2 opt{};
      opt.pstrName = const_cast<LPOLESTR>(L"ImageQuality");
      VARIANT val{};
      val.vt = VT_R4;
      float q = std::clamp(0.55f + (static_cast<float>(bitrateKbps) / 16000.0f) * 0.35f, 0.55f, 0.90f);
      val.fltVal = q;
      props->Write(1, &opt, &val);
    }
    if (FAILED(frame->Initialize(props.Get()))) return -1;
    if (FAILED(frame->SetSize(static_cast<UINT>(w), static_cast<UINT>(h)))) return -1;
    WICPixelFormatGUID pf = GUID_WICPixelFormat32bppBGRA;
    if (FAILED(frame->SetPixelFormat(&pf))) return -1;
    if (FAILED(frame->WritePixels(static_cast<UINT>(h), static_cast<UINT>(stride),
                                  static_cast<UINT>(stride * h), const_cast<BYTE*>(bgra))))
      return -1;
    if (FAILED(frame->Commit())) return -1;
    if (FAILED(jpegEnc->Commit())) return -1;

    HGLOBAL hMem = nullptr;
    if (FAILED(GetHGlobalFromStream(memStream.Get(), &hMem)) || !hMem) return -1;
    SIZE_T sz = GlobalSize(hMem);
    if (sz == 0 || static_cast<int32_t>(sz) > outCap) return -2;
    void* locked = GlobalLock(hMem);
    if (!locked) return -1;
    memcpy(outBuf, locked, sz);
    GlobalUnlock(hMem);

    forceKeyFrame = false;
    if (meta) {
      meta->codec = kCodecJpeg;
      meta->flags = kFlagKeyFrame;
      meta->width = w;
      meta->height = h;
      meta->size = static_cast<int32_t>(sz);
      meta->changed = 1;
    }
    return 1;
  }

  int32_t EncodeJpegFrame(uint8_t* outBuf, int32_t outCap, DesktopFrameMeta* meta) {
    if (scaledBgraStaging && ConvertCompositeToScaledBgra()) {
      d3dCtx->CopyResource(scaledBgraStaging.Get(), scaledBgraTex.Get());
      D3D11_MAPPED_SUBRESOURCE map{};
      if (SUCCEEDED(d3dCtx->Map(scaledBgraStaging.Get(), 0, D3D11_MAP_READ, 0, &map))) {
        int32_t rc = EncodeJpegFromBgra(static_cast<const uint8_t*>(map.pData), outWidth, outHeight,
                                        static_cast<int32_t>(map.RowPitch), outBuf, outCap, meta);
        d3dCtx->Unmap(scaledBgraStaging.Get(), 0);
        return rc;
      }
    }
    if (!gdiBgra.empty()) {
      // Simple nearest downscale if CPU GDI fallback without VideoProcessor
      if (outWidth == monitor.width && outHeight == monitor.height) {
        return EncodeJpegFromBgra(gdiBgra.data(), monitor.width, monitor.height, monitor.width * 4, outBuf, outCap, meta);
      }
      gdiScaledBgra.resize(static_cast<size_t>(outWidth) * outHeight * 4);
      for (int32_t y = 0; y < outHeight; ++y) {
        int32_t sy = static_cast<int32_t>((static_cast<int64_t>(y) * monitor.height) / outHeight);
        const uint8_t* sRow = gdiBgra.data() + static_cast<size_t>(sy) * monitor.width * 4;
        uint8_t* dRow = gdiScaledBgra.data() + static_cast<size_t>(y) * outWidth * 4;
        for (int32_t x = 0; x < outWidth; ++x) {
          int32_t sx = static_cast<int32_t>((static_cast<int64_t>(x) * monitor.width) / outWidth);
          memcpy(dRow + static_cast<size_t>(x) * 4, sRow + static_cast<size_t>(sx) * 4, 4);
        }
      }
      return EncodeJpegFromBgra(gdiScaledBgra.data(), outWidth, outHeight, outWidth * 4, outBuf, outCap, meta);
    }
    return -1;
  }

  void SetShowCursor(bool v) {
    if (showCursor == v) return;
    showCursor = v;
    forceKeyFrame = true;
    if (useDxgi && hasDesktopFrame && desktopOnlyTex && compositeTex && d3dCtx) {
      d3dCtx->CopyResource(compositeTex.Get(), desktopOnlyTex.Get());
      BlendAnyCursorOntoComposite();
    }
  }

  int32_t CaptureAndEncode(int32_t timeoutMs, uint8_t* outBuf, int32_t outCap, DesktopFrameMeta* meta) {
    if (!outBuf || outCap <= 0) return -1;
    uint64_t nowMs = GetTickCount64();
    if (nowMs - lastDesktopCheckMs >= 250) {
      lastDesktopCheckMs = nowMs;
      bool isSec = false;
      if (IsThreadInputDesktopMismatched(&isSec)) {
        return -3; // Input desktop switched (Default <-> Winlogon/UAC): reconfigure on active desktop
      }
      onSecureDesktop = isSec;
    }
    if (useDxgi) {
      int32_t acq = AcquireDxgiFrame(timeoutMs);
      if (acq == 0) return 0;
      if (acq < 0) return -3; // caller should reconfigure
    } else {
      if (!CaptureGdiFrame()) return -3;
    }

    if ((activeCodec == kCodecH264 || activeCodec == kCodecHevc) && encoder) {
      int32_t rc = EncodeH264Frame(outBuf, outCap, meta);
      if (rc >= 0 || rc == -2) return rc;
      // Retry encoder reinitialization up to 3 times on transient GPU/driver errors before falling back to JPEG
      if (++consecutiveEncodeErrors <= 3) {
        return -3;
      }
      activeCodec = kCodecJpeg;
      encoderName = useDxgi ? L"DXGI JPEG" : L"GDI JPEG";
    }
    return EncodeJpegFrame(outBuf, outCap, meta);
  }
};

} // namespace

extern "C" __declspec(dllexport) int32_t DesktopSupportsHevc() {
  return HasHardwareHevcEncoder() ? 1 : 0;
}

extern "C" __declspec(dllexport) int32_t DesktopEnumMonitors(DesktopMonitorNative* outList, int32_t maxCount) {
  auto list = EnumMonitorsInternal();
  if (!outList || maxCount <= 0) return static_cast<int32_t>(list.size());
  int32_t n = std::min<int32_t>(maxCount, static_cast<int32_t>(list.size()));
  for (int32_t i = 0; i < n; ++i) outList[i] = list[i];
  return n;
}

extern "C" __declspec(dllexport) void* DesktopSessionCreate() {
  return new (std::nothrow) DesktopSession();
}

extern "C" __declspec(dllexport) void DesktopSessionDestroy(void* handle) {
  delete static_cast<DesktopSession*>(handle);
}

extern "C" __declspec(dllexport) int32_t DesktopSessionConfigure(
    void* handle, int32_t monitorIndex, int32_t maxWidth, int32_t maxHeight,
    int32_t fps, int32_t bitrateKbps, int32_t codecPref, int32_t showCursor,
    DesktopStreamInfo* outInfo) {
  auto* s = static_cast<DesktopSession*>(handle);
  if (!s) return -1;
  return s->Configure(monitorIndex, maxWidth, maxHeight, fps, bitrateKbps,
                      codecPref, showCursor != 0, outInfo);
}

extern "C" __declspec(dllexport) void DesktopSessionRequestKeyFrame(void* handle) {
  auto* s = static_cast<DesktopSession*>(handle);
  if (s) s->forceKeyFrame = true;
}

extern "C" __declspec(dllexport) void DesktopSessionSetBitrate(void* handle, int32_t bitrateKbps) {
  auto* s = static_cast<DesktopSession*>(handle);
  if (s) s->SetBitrateLive(bitrateKbps);
}

extern "C" __declspec(dllexport) void DesktopSessionSetShowCursor(void* handle, int32_t showCursor) {
  auto* s = static_cast<DesktopSession*>(handle);
  if (s) s->SetShowCursor(showCursor != 0);
}

extern "C" __declspec(dllexport) int32_t DesktopSessionCapture(
    void* handle, int32_t timeoutMs, uint8_t* outBuf, int32_t outCap, DesktopFrameMeta* outMeta) {
  auto* s = static_cast<DesktopSession*>(handle);
  if (!s) return -1;
  return s->CaptureAndEncode(timeoutMs, outBuf, outCap, outMeta);
}

extern "C" __declspec(dllexport) int32_t DesktopSyncInputDesktop(int32_t* outIsSecure) {
  bool isSec = false;
  int32_t rc = SyncThreadInputDesktopInternal(nullptr, &isSec);
  if (outIsSecure) *outIsSecure = isSec ? 1 : 0;
  return rc;
}

extern "C" __declspec(dllexport) int32_t DesktopGetInputDesktopState(int32_t* outIsSecure) {
  if (outIsSecure) *outIsSecure = 0;
  HDESK input = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
  if (!input) {
    if (outIsSecure) *outIsSecure = 1;
    return 0;
  }
  std::wstring name = GetDesktopObjectName(input);
  CloseDesktop(input);
  if (outIsSecure) *outIsSecure = (!name.empty() && _wcsicmp(name.c_str(), L"Default") != 0) ? 1 : 0;
  return 1;
}
