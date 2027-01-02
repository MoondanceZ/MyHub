#define NOMINMAX
#include <windows.h>
#include <mmdeviceapi.h>
#include <audiopolicy.h>
#include <functiondiscoverykeys_devpkey.h>
#include <wrl/client.h>
#include <atomic>
#include <mutex>
#include <new>
#include <vector>
using Microsoft::WRL::ComPtr;

// Called on one background thread. No IAudioClient is opened here: observing
// the recording endpoint must never create a recording session of our own.
struct CaptureSessions {
  struct SessionEvents final : IAudioSessionEvents {
    std::atomic<ULONG> refs{1};
    HANDLE wake;
    explicit SessionEvents(HANDLE ev) : wake(ev) {}
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override {
      ULONG n = --refs;
      if (n == 0) delete this;
      return n;
    }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
      if (!ppv) return E_POINTER;
      if (riid == __uuidof(IUnknown) || riid == __uuidof(IAudioSessionEvents)) {
        *ppv = static_cast<IAudioSessionEvents*>(this);
        AddRef();
        return S_OK;
      }
      *ppv = nullptr;
      return E_NOINTERFACE;
    }
    HRESULT STDMETHODCALLTYPE OnDisplayNameChanged(LPCWSTR, LPCGUID) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnIconPathChanged(LPCWSTR, LPCGUID) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnSimpleVolumeChanged(float, BOOL, LPCGUID) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnChannelVolumeChanged(DWORD, float[], DWORD, LPCGUID) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnGroupingParamChanged(LPCGUID, LPCGUID) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnStateChanged(AudioSessionState) override {
      if (wake) SetEvent(wake);
      return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnSessionDisconnected(AudioSessionDisconnectReason) override {
      if (wake) SetEvent(wake);
      return S_OK;
    }
  };

  struct SessionNotif final : IAudioSessionNotification {
    std::atomic<ULONG> refs{1};
    CaptureSessions* owner;
    explicit SessionNotif(CaptureSessions* o) : owner(o) {}
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override {
      ULONG n = --refs;
      if (n == 0) delete this;
      return n;
    }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
      if (!ppv) return E_POINTER;
      if (riid == __uuidof(IUnknown) || riid == __uuidof(IAudioSessionNotification)) {
        *ppv = static_cast<IAudioSessionNotification*>(this);
        AddRef();
        return S_OK;
      }
      *ppv = nullptr;
      return E_NOINTERFACE;
    }
    HRESULT STDMETHODCALLTYPE OnSessionCreated(IAudioSessionControl* session) override {
      if (owner && session) owner->watchSession(session);
      if (owner && owner->wakeEvent) SetEvent(owner->wakeEvent);
      return S_OK;
    }
  };

  struct DeviceNotif final : IMMNotificationClient {
    std::atomic<ULONG> refs{1};
    HANDLE wake;
    explicit DeviceNotif(HANDLE ev) : wake(ev) {}
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override {
      ULONG n = --refs;
      if (n == 0) delete this;
      return n;
    }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
      if (!ppv) return E_POINTER;
      if (riid == __uuidof(IUnknown) || riid == __uuidof(IMMNotificationClient)) {
        *ppv = static_cast<IMMNotificationClient*>(this);
        AddRef();
        return S_OK;
      }
      *ppv = nullptr;
      return E_NOINTERFACE;
    }
    HRESULT STDMETHODCALLTYPE OnDeviceStateChanged(LPCWSTR, DWORD) override {
      if (wake) SetEvent(wake);
      return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnDeviceAdded(LPCWSTR) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnDeviceRemoved(LPCWSTR) override {
      if (wake) SetEvent(wake);
      return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnDefaultDeviceChanged(EDataFlow, ERole, LPCWSTR) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnPropertyValueChanged(LPCWSTR, const PROPERTYKEY) override { return S_OK; }
  };

  struct Watched {
    ComPtr<IAudioSessionControl> session;
    ComPtr<SessionEvents> sink;
  };

  ComPtr<IMMDeviceEnumerator> enumerator;
  ComPtr<IMMDevice> device;
  ComPtr<IAudioSessionManager2> manager;
  ComPtr<SessionNotif> sessionNotif;
  ComPtr<DeviceNotif> deviceNotif;
  HANDLE wakeEvent = nullptr;
  std::mutex watchMutex;
  std::vector<Watched> watched;
  bool closing = false;

  ~CaptureSessions() {
    {
      std::lock_guard<std::mutex> lock(watchMutex);
      closing = true;
    }
    if (manager && sessionNotif) manager->UnregisterSessionNotification(sessionNotif.Get());
    if (enumerator && deviceNotif) enumerator->UnregisterEndpointNotificationCallback(deviceNotif.Get());
    {
      std::lock_guard<std::mutex> lock(watchMutex);
      for (auto& w : watched) {
        if (w.session && w.sink) w.session->UnregisterAudioSessionNotification(w.sink.Get());
      }
      watched.clear();
    }
    sessionNotif.Reset();
    deviceNotif.Reset();
    manager.Reset();
    device.Reset();
    enumerator.Reset();
    if (wakeEvent) {
      CloseHandle(wakeEvent);
      wakeEvent = nullptr;
    }
  }

  void watchSession(IAudioSessionControl* session) {
    if (!session || !wakeEvent) return;
    std::lock_guard<std::mutex> lock(watchMutex);
    if (closing) return;
    // Prune expired sessions so long-lived runs keep a tiny list.
    for (auto it = watched.begin(); it != watched.end(); ) {
      AudioSessionState st = AudioSessionStateInactive;
      if (!it->session || FAILED(it->session->GetState(&st)) || st == AudioSessionStateExpired) {
        if (it->session && it->sink) it->session->UnregisterAudioSessionNotification(it->sink.Get());
        it = watched.erase(it);
      } else {
        ++it;
      }
    }
    for (const auto& w : watched) {
      if (w.session.Get() == session) return;
    }
    ComPtr<SessionEvents> sink;
    sink.Attach(new (std::nothrow) SessionEvents(wakeEvent));
    if (!sink) return;
    if (SUCCEEDED(session->RegisterAudioSessionNotification(sink.Get()))) {
      Watched entry;
      entry.session = session;
      entry.sink = sink;
      watched.push_back(std::move(entry));
    }
  }

  bool attach() {
    ComPtr<IMMDeviceCollection> list;
    UINT count = 0;
    if (FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator))) ||
        FAILED(enumerator->EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, &list)) ||
        FAILED(list->GetCount(&count))) return false;
    for (UINT i = 0; i < count; ++i) {
      ComPtr<IMMDevice> candidate;
      ComPtr<IPropertyStore> properties;
      PROPVARIANT name{};
      if (FAILED(list->Item(i, &candidate)) || FAILED(candidate->OpenPropertyStore(STGM_READ, &properties)) ||
          FAILED(properties->GetValue(PKEY_Device_FriendlyName, &name))) continue;
      bool match = name.vt == VT_LPWSTR && name.pwszVal &&
        !_wcsicmp(name.pwszVal, L"CABLE Output (VB-Audio Virtual Cable)");
      PropVariantClear(&name);
      if (!match) continue;
      if (device) return false; // ambiguous endpoint
      device = candidate;
    }
    if (!device || FAILED(device->Activate(__uuidof(IAudioSessionManager2), CLSCTX_ALL,
        nullptr, reinterpret_cast<void**>(manager.GetAddressOf())))) return false;

    wakeEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (wakeEvent) {
      sessionNotif.Attach(new (std::nothrow) SessionNotif(this));
      if (sessionNotif && FAILED(manager->RegisterSessionNotification(sessionNotif.Get())))
        sessionNotif.Reset();
      deviceNotif.Attach(new (std::nothrow) DeviceNotif(wakeEvent));
      if (deviceNotif && FAILED(enumerator->RegisterEndpointNotificationCallback(deviceNotif.Get())))
        deviceNotif.Reset();

      ComPtr<IAudioSessionEnumerator> sessions;
      int sc = 0;
      if (SUCCEEDED(manager->GetSessionEnumerator(&sessions)) && SUCCEEDED(sessions->GetCount(&sc))) {
        for (int i = 0; i < sc; ++i) {
          ComPtr<IAudioSessionControl> s;
          if (SUCCEEDED(sessions->GetSession(i, &s)) && s) watchSession(s.Get());
        }
      }
    }
    return true;
  }

  int state() {
    DWORD flags = 0;
    ComPtr<IAudioSessionEnumerator> sessions;
    int count = 0;
    if (FAILED(device->GetState(&flags)) || flags != DEVICE_STATE_ACTIVE ||
        FAILED(manager->GetSessionEnumerator(&sessions)) || FAILED(sessions->GetCount(&count))) return -1;
    for (int i = 0; i < count; ++i) {
      ComPtr<IAudioSessionControl> session;
      AudioSessionState st;
      if (FAILED(sessions->GetSession(i, &session)) || FAILED(session->GetState(&st))) return -1;
      if (st == AudioSessionStateActive) return 1;
    }
    return 0;
  }

  int wait(int timeoutMs) {
    if (!wakeEvent) {
      Sleep(timeoutMs > 0 ? static_cast<DWORD>(timeoutMs) : 30);
      return 0;
    }
    DWORD r = WaitForSingleObject(wakeEvent, timeoutMs > 0 ? static_cast<DWORD>(timeoutMs) : 0);
    return r == WAIT_OBJECT_0 ? 1 : 0;
  }
};

extern "C" __declspec(dllexport) CaptureSessions* OpenCaptureSessions() {
  if (FAILED(CoInitializeEx(nullptr, COINIT_MULTITHREADED))) return nullptr;
  auto* s = new (std::nothrow) CaptureSessions;
  if (s && s->attach()) return s;
  delete s;
  CoUninitialize();
  return nullptr;
}
extern "C" __declspec(dllexport) int CaptureState(CaptureSessions* s) { return s ? s->state() : -1; }
extern "C" __declspec(dllexport) int CaptureWait(CaptureSessions* s, int timeoutMs) { return s ? s->wait(timeoutMs) : -1; }
extern "C" __declspec(dllexport) void CloseCaptureSessions(CaptureSessions* s) {
  if (s) { delete s; CoUninitialize(); }
}
