#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <objbase.h>
#include <roapi.h>
#include <winstring.h>
#include <wrl.h>
#include <wrl/event.h>
#include <windows.data.xml.dom.h>
#include <windows.ui.notifications.h>

#include <cstdint>
#include <deque>
#include <mutex>
#include <string>

using Microsoft::WRL::Callback;
using Microsoft::WRL::ClassicCom;
using Microsoft::WRL::ComPtr;
using Microsoft::WRL::FtmBase;
using Microsoft::WRL::Implements;
using Microsoft::WRL::RuntimeClassFlags;

using ABI::Windows::Data::Xml::Dom::IXmlDocument;
using ABI::Windows::Data::Xml::Dom::IXmlDocumentIO;
using ABI::Windows::Foundation::ITypedEventHandler;
using ABI::Windows::UI::Notifications::IToastActivatedEventArgs;
using ABI::Windows::UI::Notifications::IToastDismissedEventArgs;
using ABI::Windows::UI::Notifications::IToastFailedEventArgs;
using ABI::Windows::UI::Notifications::IToastNotification;
using ABI::Windows::UI::Notifications::IToastNotification2;
using ABI::Windows::UI::Notifications::IToastNotificationFactory;
using ABI::Windows::UI::Notifications::IToastNotificationManagerStatics;
using ABI::Windows::UI::Notifications::IToastNotifier;
using ABI::Windows::UI::Notifications::ToastDismissalReason;
using ABI::Windows::UI::Notifications::ToastDismissalReason_ApplicationHidden;
using ABI::Windows::UI::Notifications::ToastDismissalReason_UserCanceled;
using ABI::Windows::UI::Notifications::ToastDismissedEventArgs;
using ABI::Windows::UI::Notifications::ToastFailedEventArgs;
using ABI::Windows::UI::Notifications::ToastNotification;

namespace {

typedef void(__cdecl* ToastActivatedCallback)(const wchar_t* payload);

struct ActiveToast {
  uint64_t seq = 0;
  ComPtr<IToastNotification> toast;
  EventRegistrationToken activatedToken{};
  EventRegistrationToken dismissedToken{};
  EventRegistrationToken failedToken{};
};

std::mutex g_toastMutex;
ToastActivatedCallback g_callback = nullptr;
std::deque<ActiveToast> g_activeToasts;
uint64_t g_nextSeq = 1;
CO_MTA_USAGE_COOKIE g_mtaCookie = nullptr;
constexpr size_t kMaxActiveToasts = 40;

void EnsureMtaAliveLocked() {
  if (!g_mtaCookie) {
    CoIncrementMTAUsage(&g_mtaCookie);
  }
}

class HStringGuard {
 public:
  explicit HStringGuard(const wchar_t* text) {
    if (text) {
      WindowsCreateString(text, static_cast<UINT32>(wcslen(text)), &hs_);
    }
  }
  explicit HStringGuard(const std::wstring& text) {
    WindowsCreateString(text.c_str(), static_cast<UINT32>(text.size()), &hs_);
  }
  ~HStringGuard() {
    if (hs_) WindowsDeleteString(hs_);
  }
  HSTRING get() const { return hs_; }

 private:
  HSTRING hs_ = nullptr;
};

std::wstring EscapeXml(const wchar_t* input) {
  if (!input) return L"";
  std::wstring out;
  for (const wchar_t* p = input; *p; ++p) {
    switch (*p) {
      case L'&': out += L"&amp;"; break;
      case L'<': out += L"&lt;"; break;
      case L'>': out += L"&gt;"; break;
      case L'"': out += L"&quot;"; break;
      case L'\'': out += L"&apos;"; break;
      default: out.push_back(*p); break;
    }
  }
  return out;
}

void DetachToastEntry(ActiveToast& entry) {
  if (!entry.toast) return;
  if (entry.activatedToken.value != 0) {
    entry.toast->remove_Activated(entry.activatedToken);
    entry.activatedToken.value = 0;
  }
  if (entry.dismissedToken.value != 0) {
    entry.toast->remove_Dismissed(entry.dismissedToken);
    entry.dismissedToken.value = 0;
  }
  if (entry.failedToken.value != 0) {
    entry.toast->remove_Failed(entry.failedToken);
    entry.failedToken.value = 0;
  }
  entry.toast.Reset();
}

void RemoveActiveToastBySeq(uint64_t seq) {
  ActiveToast removed;
  {
    std::lock_guard<std::mutex> lock(g_toastMutex);
    for (auto it = g_activeToasts.begin(); it != g_activeToasts.end(); ++it) {
      if (it->seq == seq) {
        removed = std::move(*it);
        g_activeToasts.erase(it);
        break;
      }
    }
  }
  DetachToastEntry(removed);
}

void DispatchActivated(const std::wstring& payload) {
  ToastActivatedCallback cb = nullptr;
  {
    std::lock_guard<std::mutex> lock(g_toastMutex);
    cb = g_callback;
  }
  if (cb) {
    cb(payload.c_str());
  }
}

struct RoInitScope {
  bool shouldUninit = false;
  RoInitScope() {
    HRESULT hr = RoInitialize(RO_INIT_MULTITHREADED);
    if (hr == S_OK || hr == S_FALSE) {
      shouldUninit = true;
    } else if (hr == RPC_E_CHANGED_MODE) {
      // Thread is already STA (e.g. UI thread); WinRT APIs work fine in STA too.
      shouldUninit = false;
    }
  }
  ~RoInitScope() {
    if (shouldUninit) RoUninitialize();
  }
};

}  // namespace

extern "C" __declspec(dllexport) void DesktopToastSetCallback(ToastActivatedCallback callback) {
  std::lock_guard<std::mutex> lock(g_toastMutex);
  if (callback) {
    EnsureMtaAliveLocked();
  }
  g_callback = callback;
}

extern "C" __declspec(dllexport) void DesktopToastShutdown() {
  std::deque<ActiveToast> toRelease;
  CO_MTA_USAGE_COOKIE cookie = nullptr;
  {
    std::lock_guard<std::mutex> lock(g_toastMutex);
    g_callback = nullptr;
    toRelease.swap(g_activeToasts);
    cookie = g_mtaCookie;
    g_mtaCookie = nullptr;
  }
  for (auto& entry : toRelease) {
    DetachToastEntry(entry);
  }
  if (cookie) {
    CoDecrementMTAUsage(cookie);
  }
}

extern "C" __declspec(dllexport) int32_t DesktopToastShow(
    const wchar_t* aumid,
    const wchar_t* tag,
    const wchar_t* group,
    const wchar_t* title,
    const wchar_t* body,
    const wchar_t* payload,
    int32_t silent) {
  if (!aumid || !*aumid) return -1;

  RoInitScope ro;

  std::wstring payloadStr = payload ? payload : L"";
  std::wstring xml = L"<toast launch=\"" + EscapeXml(payloadStr.c_str()) +
                     L"\" activationType=\"foreground\"><visual><binding template=\"ToastGeneric\">";
  if (title && *title) {
    xml += L"<text>" + EscapeXml(title) + L"</text>";
  }
  if (body && *body) {
    xml += L"<text>" + EscapeXml(body) + L"</text>";
  }
  xml += L"</binding></visual>";
  if (silent != 0) {
    xml += L"<audio silent=\"true\"/>";
  }
  xml += L"</toast>";

  // Create Windows.Data.Xml.Dom.XmlDocument and load toast XML
  HStringGuard xmlDocClass(RuntimeClass_Windows_Data_Xml_Dom_XmlDocument);
  ComPtr<IInspectable> xmlInspectable;
  HRESULT hr = RoActivateInstance(xmlDocClass.get(), &xmlInspectable);
  if (FAILED(hr) || !xmlInspectable) return -2;

  ComPtr<IXmlDocument> xmlDoc;
  hr = xmlInspectable.As(&xmlDoc);
  if (FAILED(hr) || !xmlDoc) return -3;

  ComPtr<IXmlDocumentIO> xmlIo;
  hr = xmlDoc.As(&xmlIo);
  if (FAILED(hr) || !xmlIo) return -4;

  HStringGuard xmlHstr(xml);
  hr = xmlIo->LoadXml(xmlHstr.get());
  if (FAILED(hr)) return -5;

  // Create ToastNotification via IToastNotificationFactory
  HStringGuard toastClass(RuntimeClass_Windows_UI_Notifications_ToastNotification);
  ComPtr<IToastNotificationFactory> factory;
  hr = RoGetActivationFactory(toastClass.get(), IID_PPV_ARGS(&factory));
  if (FAILED(hr) || !factory) return -6;

  ComPtr<IToastNotification> toast;
  hr = factory->CreateToastNotification(xmlDoc.Get(), &toast);
  if (FAILED(hr) || !toast) return -7;

  // Set optional tag & group so repeated alerts cleanly replace prior ones
  ComPtr<IToastNotification2> toast2;
  if (SUCCEEDED(toast.As(&toast2)) && toast2) {
    if (tag && *tag) {
      std::wstring t(tag);
      if (t.size() > 60) t.resize(60);
      HStringGuard tagH(t);
      toast2->put_Tag(tagH.get());
    }
    if (group && *group) {
      std::wstring g(group);
      if (g.size() > 60) g.resize(60);
      HStringGuard grpH(g);
      toast2->put_Group(grpH.get());
    }
  }

  uint64_t seq = 0;
  {
    std::lock_guard<std::mutex> lock(g_toastMutex);
    seq = g_nextSeq++;
  }

  ActiveToast entry;
  entry.seq = seq;
  entry.toast = toast;

  // Attach agile Activated handler (works for both live banner AND Action Center clicks!)
  std::wstring fallbackPayload = payloadStr;
  auto activatedHandler = Callback<Implements<RuntimeClassFlags<ClassicCom>,
      ITypedEventHandler<ToastNotification*, IInspectable*>, FtmBase>>(
      [seq, fallbackPayload](IToastNotification*, IInspectable* args) -> HRESULT {
        std::wstring launchArgs = fallbackPayload;
        if (args) {
          ComPtr<IToastActivatedEventArgs> toastArgs;
          if (SUCCEEDED(args->QueryInterface(IID_PPV_ARGS(&toastArgs))) && toastArgs) {
            HSTRING hArgs = nullptr;
            if (SUCCEEDED(toastArgs->get_Arguments(&hArgs)) && hArgs) {
              UINT32 len = 0;
              const wchar_t* raw = WindowsGetStringRawBuffer(hArgs, &len);
              if (raw && len > 0) {
                launchArgs.assign(raw, len);
              }
              WindowsDeleteString(hArgs);
            }
          }
        }
        DispatchActivated(launchArgs);
        RemoveActiveToastBySeq(seq);
        return S_OK;
      });
  toast->add_Activated(activatedHandler.Get(), &entry.activatedToken);

  // Release only on explicit user dismissal or hide (KEEP alive on TimedOut so Action Center click still works!)
  auto dismissedHandler = Callback<Implements<RuntimeClassFlags<ClassicCom>,
      ITypedEventHandler<ToastNotification*, ToastDismissedEventArgs*>, FtmBase>>(
      [seq](IToastNotification*, IToastDismissedEventArgs* args) -> HRESULT {
        ToastDismissalReason reason = ToastDismissalReason_UserCanceled;
        if (args) args->get_Reason(&reason);
        if (reason == ToastDismissalReason_UserCanceled || reason == ToastDismissalReason_ApplicationHidden) {
          RemoveActiveToastBySeq(seq);
        }
        return S_OK;
      });
  toast->add_Dismissed(dismissedHandler.Get(), &entry.dismissedToken);

  auto failedHandler = Callback<Implements<RuntimeClassFlags<ClassicCom>,
      ITypedEventHandler<ToastNotification*, ToastFailedEventArgs*>, FtmBase>>(
      [seq](IToastNotification*, IToastFailedEventArgs*) -> HRESULT {
        RemoveActiveToastBySeq(seq);
        return S_OK;
      });
  toast->add_Failed(failedHandler.Get(), &entry.failedToken);

  // Create ToastNotifier for AppUserModelId and display
  HStringGuard mgrClass(RuntimeClass_Windows_UI_Notifications_ToastNotificationManager);
  ComPtr<IToastNotificationManagerStatics> mgr;
  hr = RoGetActivationFactory(mgrClass.get(), IID_PPV_ARGS(&mgr));
  if (FAILED(hr) || !mgr) {
    DetachToastEntry(entry);
    return -8;
  }

  HStringGuard aumidH(aumid);
  ComPtr<IToastNotifier> notifier;
  hr = mgr->CreateToastNotifierWithId(aumidH.get(), &notifier);
  if (FAILED(hr) || !notifier) {
    DetachToastEntry(entry);
    return -9;
  }

  ActiveToast evicted;
  {
    std::lock_guard<std::mutex> lock(g_toastMutex);
    EnsureMtaAliveLocked();
    g_activeToasts.push_back(std::move(entry));
    if (g_activeToasts.size() > kMaxActiveToasts) {
      evicted = std::move(g_activeToasts.front());
      g_activeToasts.pop_front();
    }
  }
  DetachToastEntry(evicted);

  hr = notifier->Show(toast.Get());
  if (FAILED(hr)) {
    RemoveActiveToastBySeq(seq);
    return -10;
  }

  return 0;
}
