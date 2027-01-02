const $ = (id) => document.getElementById(id);

let authInitialized = false;
let ws = null;
let audioCtx = null;
let nextPlayTime = 0;
let activeSources = [];
let mediaStream = null;
let micProcessor = null;
let micSource = null;
let isRecording = false;
let currentAssistantBubble = null;
let cachedRoles = [];
let cachedMaxHistory = 10;
let currentSessionId = "";
let availableMimoVoices = [];
let availableOpenAiVoices = [];
let lastIssuedToken = "";
let currentWsEndpoint = "";
let currentBaseEndpoint = "";
let overviewTimer = null;

// --- Theme Management (Light Cloud Blue default, matching DeskHub & MobileHub) ---
function applyTheme(theme) {
  const mode = theme === "dark" ? "dark" : "light";
  document.documentElement.dataset.theme = mode;
  localStorage.setItem("cloudhub_theme", mode);
  document.querySelectorAll(".theme-btn").forEach((b) => {
    b.classList.toggle("active", b.dataset.theme === mode);
  });
}
applyTheme(localStorage.getItem("cloudhub_theme") || "light");
document.querySelectorAll(".theme-btn").forEach((btn) => {
  btn.addEventListener("click", () => applyTheme(btn.dataset.theme));
});

async function api(url, opts = {}) {
  const res = await fetch(url, {
    headers: { "content-type": "application/json", ...(opts.headers || {}) },
    ...opts,
  });
  if (res.status === 401) {
    showAuth();
    throw new Error("未登录或会话已过期");
  }
  const text = await res.text();
  const data = text ? JSON.parse(text) : {};
  if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
  return data;
}

function showAuth() {
  if (overviewTimer) { clearInterval(overviewTimer); overviewTimer = null; }
  resetModels();
  $("appView").classList.add("hidden");
  $("authView").classList.remove("hidden");
  $("authTitle").textContent = authInitialized ? "登录 CloudHub" : "初始化管理员密码";
  $("authSub").textContent = authInitialized
    ? "请输入管理员密码以管理公网远程主机、AI 语音模型与设备 Token。"
    : "首次启动请设置管理员密码（至少 6 位），后续用于保护模型密钥、在线主机与设备 Token。";
  $("authBtn").textContent = authInitialized ? "登录" : "完成初始化";
}

function showApp() {
  $("authView").classList.add("hidden");
  $("appView").classList.remove("hidden");
}

async function boot() {
  const status = await fetch("/api/auth/status").then((r) => r.json());
  authInitialized = status.initialized;
  if (!status.authenticated) {
    showAuth();
    return;
  }
  showApp();
  await loadAll();
  connectWs();
  startOverviewPolling();
}

function startOverviewPolling() {
  if (overviewTimer) clearInterval(overviewTimer);
  overviewTimer = setInterval(() => {
    if ($("appView").classList.contains("hidden")) return;
    const activeTab = document.querySelector(".nav-item.active")?.dataset.tab;
    if (activeTab === "overview" || activeTab === "remote") {
      loadOverviewAndRemote().catch(() => {});
    }
  }, 8000);
}

$("authForm").addEventListener("submit", async (e) => {
  e.preventDefault();
  $("authErr").textContent = "";
  const password = $("authPass").value;
  try {
    const route = authInitialized ? "/api/auth/login" : "/api/auth/setup";
    const res = await fetch(route, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ password }),
    });
    if (!res.ok) {
      const err = await res.json().catch(() => ({}));
      throw new Error(err.error || "密码不正确");
    }
    authInitialized = true;
    $("authPass").value = "";
    showApp();
    await loadAll();
    connectWs();
    startOverviewPolling();
  } catch (err) {
    $("authErr").textContent = err.message;
  }
});

$("logoutBtn").addEventListener("click", async () => {
  await fetch("/api/auth/logout", { method: "POST" });
  if (ws) ws.close();
  showAuth();
});

// --- Tabs & quick jumps ---
function switchTab(tabId) {
  document.querySelectorAll(".nav-item").forEach((b) => b.classList.toggle("active", b.dataset.tab === tabId));
  document.querySelectorAll(".tab-panel").forEach((p) => p.classList.toggle("active", p.id === `tab-${tabId}`));
  if (tabId === "logs") loadLogs();
  if (tabId === "overview" || tabId === "remote") loadOverviewAndRemote();
}

document.querySelectorAll(".nav-item").forEach((btn) => {
  btn.addEventListener("click", () => switchTab(btn.dataset.tab));
});
document.querySelectorAll("[data-jump]").forEach((btn) => {
  btn.addEventListener("click", () => switchTab(btn.dataset.jump));
});

async function loadAll() {
  currentBaseEndpoint = location.origin;
  const wsProto = location.protocol === "https:" ? "wss:" : "ws:";
  currentWsEndpoint = `${wsProto}//${location.host}/ws/voice`;
  $("baseEndpointBox").textContent = currentBaseEndpoint;
  $("wsEndpointBox").textContent = `${currentWsEndpoint}   (Header: Authorization: Bearer <Token>)`;
  $("remoteBaseUrlCode").textContent = currentBaseEndpoint;
  $("overviewNodeTag").textContent = `● ${location.host} 运行中`;

  await Promise.all([
    loadRoles(),
    loadSettings(),
    loadDevices(),
    loadLogs(),
    loadSessions(),
    loadOverviewAndRemote(),
  ]);
}

function pad2(n) {
  return String(n).padStart(2, "0");
}

function formatSessionTime(iso) {
  if (!iso) return "—";
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return "—";
  return `${pad2(d.getMonth() + 1)}-${pad2(d.getDate())} ${pad2(d.getHours())}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())}`;
}

function formatDuration(startedAt, endedAt) {
  if (!startedAt || !endedAt) return "";
  const ms = new Date(endedAt).getTime() - new Date(startedAt).getTime();
  if (!Number.isFinite(ms) || ms < 0) return "";
  const sec = Math.round(ms / 1000);
  if (sec < 60) return `${sec}秒`;
  const min = Math.floor(sec / 60);
  const remSec = sec % 60;
  if (min < 60) return remSec ? `${min}分${remSec}秒` : `${min}分`;
  const hr = Math.floor(min / 60);
  const remMin = min % 60;
  return remMin ? `${hr}小时${remMin}分` : `${hr}小时`;
}

function formatSessionTimeTitle(s) {
  const start = s.startedAt ? new Date(s.startedAt) : null;
  if (!start || Number.isNaN(start.getTime())) return "";
  const startFull = start.toLocaleString();
  if (s.active || !s.endedAt) return `开始：${startFull}（进行中）`;
  const end = new Date(s.endedAt);
  const endFull = Number.isNaN(end.getTime()) ? "" : end.toLocaleString();
  const dur = formatDuration(s.startedAt, s.endedAt);
  return `开始：${startFull}${endFull ? `\n结束：${endFull}` : ""}${dur ? `\n时长：${dur}` : ""}`;
}

function formatBytes(bytes) {
  const b = Number(bytes || 0);
  if (b <= 0) return "0 B";
  if (b < 1024) return `${b} B`;
  if (b < 1024 * 1024) return `${(b / 1024).toFixed(1)} KB`;
  if (b < 1024 * 1024 * 1024) return `${(b / (1024 * 1024)).toFixed(1)} MB`;
  return `${(b / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

function formatModeBadge(s) {
  if (s.kind === "control" || s.mode === "control") {
    return `<span class="tag-pill ok">云端控制隧道</span>`;
  }
  if (s.mode === "p2p") {
    return `<span class="tag-pill ok">UDP P2P 直连</span>`;
  }
  if (s.mode === "relay") {
    return `<span class="tag-pill warn">桌面中继兜底</span>`;
  }
  return `<span class="tag-pill">正在握手</span>`;
}

function renderHostCard(h) {
  const mons = Array.isArray(h.monitors) ? h.monitors : [];
  const monSummary = mons.length
    ? mons.map((m, i) => `屏${i + 1} ${m.width}×${m.height}${m.isPrimary ? "（主）" : ""}`).join(" · ")
    : "显示器就绪";
  const lanIp = Array.isArray(h.lanIps) && h.lanIps.length ? h.lanIps[h.lanIps.length - 1] : "";
  return `
    <div class="host-row">
      <div class="host-icon">PC</div>
      <div class="host-meta">
        <div class="host-name">
          <span>${esc(h.name)}</span>
          <code class="code-inline">${esc(h.hostId)}</code>
          <span class="tag-pill ok">云端在线</span>
          ${h.allowRemoteControl ? `<span class="tag-pill">允许远控</span>` : `<span class="tag-pill warn">仅观看</span>`}
        </div>
        <div class="host-sub">${esc(monSummary)}${lanIp ? ` ｜ LAN: ${esc(lanIp)}` : ""}</div>
      </div>
      <div class="entity-actions">
        ${h.activeControlSessions > 0 ? `<span class="tag-pill ok">控制隧道 ${h.activeControlSessions}</span>` : ""}
        ${h.activeDesktopSessions > 0 ? `<span class="tag-pill purple">远程桌面 ${h.activeDesktopSessions}</span>` : ""}
        ${h.activeSessions === 0 ? `<span class="tag-pill">待命</span>` : ""}
      </div>
    </div>`;
}

async function loadOverviewAndRemote() {
  const ov = await api("/api/admin/overview");
  const r = ov.remote || {};
  const v = ov.voice || {};
  const d = ov.devices || {};
  const hosts = Array.isArray(r.hosts) ? r.hosts : [];
  const recent = Array.isArray(r.recentSessions) ? r.recentSessions : [];

  // Sidebar badges
  $("navOnlineBadge").textContent = `${hosts.length}在线`;
  const stunDot = $("stunStatusPill").querySelector(".status-dot");
  if (r.stunListening) {
    stunDot.classList.remove("warn");
    $("stunStatusText").textContent = `STUN ${r.stunPort}/UDP 正常`;
  } else {
    stunDot.classList.add("warn");
    $("stunStatusText").textContent = `STUN ${r.stunPort}/UDP 备用模式`;
  }

  // Overview KPIs
  $("kpiHosts").textContent = `${hosts.length} 台`;
  $("kpiHostsSub").textContent = hosts.length
    ? `${hosts[0].name} · 控制隧道 ${r.activeControlSessions || 0} / 桌面 ${r.activeDesktopSessions || 0}`
    : "等待 DeskHub 连入云端…";

  $("kpiStun").textContent = `${r.stunPort || 8096}/udp`;
  $("kpiStunSub").textContent = r.stunListening ? "RFC 5389 直通响应正常" : "客户端使用公共 STUN 备用";

  const liveKbps = Number(r.liveRelayKbps || 0);
  $("kpiRelay").textContent = liveKbps >= 1000 ? `${(liveKbps / 1000).toFixed(2)} Mbps` : `${liveKbps.toFixed(1)} kbps`;
  $("kpiRelaySub").textContent = `限速上限 ${r.maxRelayKbps || 4500} kbps`;

  $("kpiVoice").textContent = v.chatModel || "未配置";
  $("kpiVoiceSub").textContent = `ASR: ${v.asrProvider || "-"} · TTS: ${v.ttsVoice || "-"}`;

  // Overview Remote box
  $("overviewHostsBox").innerHTML = hosts.length
    ? hosts.map(renderHostCard).join("")
    : `<div class="muted">暂无在线电脑主机。请在 DeskHub「设置 → 公网远程中继」填入 CloudHub 地址与设备 Token。</div>`;

  if (recent.length > 0) {
    const latest = recent[0];
    const modeLabel = latest.kind === "control" ? "云端控制隧道" : latest.mode === "p2p" ? "UDP P2P 直连" : "云端中继";
    const timeLabel = formatSessionTime(latest.startedAt);
    $("overviewSessionHint").textContent = `最近会话：${timeLabel !== "—" ? `${timeLabel} · ` : ""}${latest.deviceName} → ${latest.hostName}（${modeLabel} · ${formatBytes(latest.relayBytes)}）`;
  } else {
    $("overviewSessionHint").textContent = "端到端加密（X25519 + ChaCha20-Poly1305）：云端仅做握手与密文透传。";
  }

  // Overview Voice box
  $("overviewVoiceBox").innerHTML = `
    <div class="host-icon">AI</div>
    <div class="host-meta">
      <div class="host-name">
        <span>默认角色：${esc(v.activeRoleName || "默认桌面助手")}</span>
        <span class="tag-pill purple">音色：${esc(v.ttsVoice || "默认")}</span>
      </div>
      <div class="host-sub">对话模型：${esc(v.chatModel || "-")} · 服务对象：ESP32 桌面屏 · DeskHub · MobileHub</div>
    </div>`;
  $("overviewDevicesHint").textContent = `已签发 ${d.total || 0} 个设备 Token（可用 ${d.active || 0} / 已吊销 ${d.revoked || 0}）· 最近记录 ${v.recentTurnsCount || 0} 轮对话`;

  // Remote Tab details
  $("remoteHostsTitle").textContent = `在线 DeskHub 主机（${hosts.length}）`;
  $("remoteHostsList").innerHTML = hosts.length
    ? hosts.map(renderHostCard).join("")
    : `<div class="muted">当前没有在线的 DeskHub 主机。</div>`;

  $("remoteStunPortCode").textContent = `${r.stunPort || 8096}/udp`;
  $("remoteStunTag").textContent = r.stunListening ? "已监听" : "未绑定";
  $("remoteStunTag").className = `tag-pill ${r.stunListening ? "ok" : "warn"}`;
  $("remoteExtraStunCell").innerHTML = (r.stunServers || [])
    .map((s) => `<code class="code-inline">${esc(s)}</code>`)
    .join(" ") || "—";
  $("remoteMaxKbpsCode").textContent = `${r.maxRelayKbps || 4500} kbps`;

  const tbody = $("remoteSessionsBody");
  if (!recent.length) {
    tbody.innerHTML = `<tr><td colspan="5" class="muted">暂无公网连接记录</td></tr>`;
  } else {
    tbody.innerHTML = recent.map((s) => `
      <tr>
        <td class="session-time" title="${esc(formatSessionTimeTitle(s))}">${esc(formatSessionTime(s.startedAt))}</td>
        <td><strong>${esc(s.deviceName)}</strong> → ${esc(s.hostName)}</td>
        <td>${formatModeBadge(s)}</td>
        <td class="session-bytes">${s.mode === "p2p" ? "0 B（仅握手）" : formatBytes(s.relayBytes)}</td>
        <td class="session-status">${s.active ? `<span class="tag-pill ok">活跃中</span>` : `<span class="muted">已结束</span>`}</td>
      </tr>`).join("");
  }
}

$("refreshOverviewBtn").addEventListener("click", () => loadOverviewAndRemote());
$("refreshRemoteBtn").addEventListener("click", () => loadOverviewAndRemote());

// --- Settings / Models / Probes ---
function populateVoiceDatalist(provider) {
  const list = $("ttsVoiceList");
  list.innerHTML = "";
  const voices = provider === "openai_speech"
    ? [...availableOpenAiVoices, ...availableMimoVoices]
    : [...availableMimoVoices, ...availableOpenAiVoices];
  for (const v of voices) {
    const opt = document.createElement("option");
    opt.value = v;
    list.appendChild(opt);
  }
}

async function loadSettings() {
  const s = await api("/api/admin/settings");
  cachedMaxHistory = s.maxHistoryTurns;
  availableMimoVoices = s.mimoVoices || [];
  availableOpenAiVoices = s.openAiVoices || [];

  resetModels();
  $("sChatEndpoint").value = s.chatEndpoint;
  $("sChatApiMode").value = s.chatApiMode || "chat_completions";
  $("sChatModel").value = s.chatModel;
  $("sChatKey").value = "";
  $("sChatKeyHint").textContent = s.hasChatApiKey ? `已保存：${s.chatApiKeyMasked}` : "尚未配置";

  $("sAsrProvider").value = s.asrProvider || "mimo";
  $("sAsrEndpoint").value = s.asrEndpoint;
  $("sAsrModel").value = s.asrModel;
  $("sAsrKey").value = "";
  $("sAsrKeyHint").textContent = s.hasAsrApiKey ? `已保存：${s.asrApiKeyMasked}` : "当前复用对话 Key";

  $("sTtsProvider").value = s.ttsProvider || "mimo";
  $("sTtsEndpoint").value = s.ttsEndpoint;
  $("sTtsModel").value = s.ttsModel;
  $("sTtsVoice").value = s.ttsVoice;
  $("sTtsKey").value = "";
  $("sTtsKeyHint").textContent = s.hasTtsApiKey ? `已保存：${s.ttsApiKeyMasked}` : "当前复用 ASR/对话 Key";

  $("sMaxHistory").value = s.maxHistoryTurns;
  $("sCity").value = s.defaultCity;
  $("sLat").value = s.defaultLat;
  $("sLon").value = s.defaultLon;
  $("sEnableTools").checked = s.enableTools;

  populateVoiceDatalist(s.ttsProvider);
  fillSelect($("sActiveRole"), cachedRoles.map((r) => ({ value: r.id, label: r.name })), s.activeRoleId);
  fillSelect($("trialRoleSelect"), cachedRoles.map((r) => ({ value: r.id, label: r.voice ? `${r.name} (${r.voice})` : r.name })), s.activeRoleId);
}

document.querySelectorAll("[data-chat-preset]").forEach((btn) => {
  btn.addEventListener("click", () => {
    resetModels();
    $("settingsMsg").textContent = "";
    const p = btn.dataset.chatPreset;
    if (p === "mimo") {
      $("sChatEndpoint").value = "https://api.xiaomimimo.com/v1";
      $("sChatApiMode").value = "chat_completions";
      $("sChatModel").value = "mimo-v2.6-flash";
    } else if (p === "cliproxy") {
      $("sChatEndpoint").value = "http://127.0.0.1:8317/v1";
      $("sChatApiMode").value = "chat_completions";
      $("sChatModel").value = "";
    } else if (p === "openai") {
      $("sChatEndpoint").value = "https://api.openai.com/v1";
      $("sChatApiMode").value = "chat_completions";
      $("sChatModel").value = "gpt-4o-mini";
    }
  });
});

document.querySelectorAll("[data-asr-preset]").forEach((btn) => {
  btn.addEventListener("click", () => {
    const p = btn.dataset.asrPreset;
    if (p === "mimo") {
      $("sAsrProvider").value = "mimo";
      $("sAsrEndpoint").value = "https://api.xiaomimimo.com/v1";
      $("sAsrModel").value = "mimo-v2.5-asr";
    } else if (p === "openai") {
      $("sAsrProvider").value = "openai_whisper";
      $("sAsrEndpoint").value = "https://api.openai.com/v1";
      $("sAsrModel").value = "whisper-1";
    }
  });
});

document.querySelectorAll("[data-tts-preset]").forEach((btn) => {
  btn.addEventListener("click", () => {
    const p = btn.dataset.ttsPreset;
    if (p === "mimo") {
      $("sTtsProvider").value = "mimo";
      $("sTtsEndpoint").value = "https://api.xiaomimimo.com/v1";
      $("sTtsModel").value = "mimo-v2.5-tts";
      $("sTtsVoice").value = "冰糖";
      populateVoiceDatalist("mimo");
    } else if (p === "openai") {
      $("sTtsProvider").value = "openai_speech";
      $("sTtsEndpoint").value = "https://api.openai.com/v1";
      $("sTtsModel").value = "tts-1";
      $("sTtsVoice").value = "coral";
      populateVoiceDatalist("openai_speech");
    }
  });
});

$("sTtsProvider").addEventListener("change", () => populateVoiceDatalist($("sTtsProvider").value));

const modelInput = $("sChatModel");
const modelList = $("chatModelList");
const modelToggle = $("modelToggle");
const modelFetch = $("fetchModelsBtn");
const modelHint = $("modelHint");
const initialModelHint = modelHint.textContent;
let models = [];
let modelRequest = null;
let activeOption = -1;

function closeModels() {
  modelList.hidden = true;
  modelInput.setAttribute("aria-expanded", "false");
  modelToggle.setAttribute("aria-expanded", "false");
  modelToggle.setAttribute("aria-label", "展开模型列表");
  modelInput.removeAttribute("aria-activedescendant");
  activeOption = -1;
}

function resetModels() {
  modelRequest?.abort();
  modelRequest = null;
  models = [];
  closeModels();
  modelList.replaceChildren();
  modelHint.textContent = initialModelHint;
  modelHint.className = "muted";
  modelFetch.disabled = false;
  modelFetch.textContent = "拉取模型";
}

function highlightModel(index, scroll = true) {
  const options = modelList.children;
  options[activeOption]?.classList.remove("highlight");
  activeOption = index;
  const item = options[index];
  if (!item) return;
  item.classList.add("highlight");
  modelInput.setAttribute("aria-activedescendant", item.id);
  if (scroll) item.scrollIntoView({ block: "nearest" });
}

function openModels(query = "") {
  closeModels();
  const keyword = query.trim().toLowerCase();
  const filtered = models.filter((name) => name.toLowerCase().includes(keyword));
  modelList.replaceChildren();
  for (const [index, name] of filtered.entries()) {
    const item = document.createElement("div");
    item.id = "model-option-" + index;
    item.setAttribute("role", "option");
    item.setAttribute("aria-selected", String(name === modelInput.value));
    item.textContent = name;
    item.addEventListener("pointermove", () => highlightModel(index, false));
    item.addEventListener("click", () => chooseModel(name));
    modelList.appendChild(item);
  }
  if (!filtered.length) {
    const empty = document.createElement("div");
    empty.className = "muted";
    empty.textContent = "无匹配模型，可直接使用输入的名称";
    modelList.appendChild(empty);
  }
  const rect = modelInput.getBoundingClientRect();
  const below = window.innerHeight - rect.bottom;
  modelList.classList.toggle("above", below < 260 && rect.top > below);
  modelList.hidden = false;
  modelInput.setAttribute("aria-expanded", "true");
  modelToggle.setAttribute("aria-expanded", "true");
  modelToggle.setAttribute("aria-label", "收起模型列表");
  modelList.scrollTop = 0;
  const current = filtered.indexOf(modelInput.value);
  if (current >= 0) highlightModel(current);
}

function chooseModel(name) {
  modelInput.value = name;
  closeModels();
  modelInput.focus();
  $("settingsMsg").textContent = "";
}

async function fetchModels() {
  if (modelRequest) return;
  closeModels();
  const request = new AbortController();
  modelRequest = request;
  models = [];
  modelFetch.disabled = true;
  modelFetch.textContent = "拉取中…";
  modelHint.className = "muted";
  modelHint.textContent = "正在获取可用模型…";
  try {
    const r = await api("/api/admin/models", {
      method: "POST",
      signal: request.signal,
      body: JSON.stringify({
        chatEndpoint: $("sChatEndpoint").value || null,
        chatApiKey: $("sChatKey").value || null,
      }),
    });
    if (request.signal.aborted) return;
    if (!r.ok || !Array.isArray(r.models)) throw new Error(r.message || "拉取模型失败");
    models = [...new Set(r.models.filter((name) => typeof name === "string" && name.trim()))];
    if (!models.length) throw new Error("接口未返回可用模型，可手动输入");
    modelHint.textContent = "共 " + models.length + " 个模型，可输入关键词筛选";
    if (modelFetch.closest(".tab-panel").classList.contains("active") &&
        (document.activeElement === document.body || $("modelPicker").contains(document.activeElement) ||
          document.activeElement === modelFetch)) {
      modelInput.focus();
      openModels();
    }
  } catch (err) {
    if (request.signal.aborted) return;
    modelHint.className = "error-text";
    modelHint.textContent = err.message;
  } finally {
    if (modelRequest === request) {
      modelRequest = null;
      modelFetch.disabled = false;
      modelFetch.textContent = "拉取模型";
    }
  }
}

modelFetch.addEventListener("click", fetchModels);
modelToggle.addEventListener("click", () => {
  modelInput.focus();
  if (!modelList.hidden) closeModels();
  else if (models.length) openModels();
  else fetchModels();
});
modelInput.addEventListener("click", () => { if (models.length) openModels(); });
modelInput.addEventListener("input", () => { if (models.length) openModels(modelInput.value); });
modelInput.addEventListener("keydown", (e) => {
  if (e.isComposing) return;
  if (e.key === "ArrowDown" || e.key === "ArrowUp") {
    e.preventDefault();
    if (modelList.hidden) return models.length ? openModels() : fetchModels();
    const count = modelList.querySelectorAll("[role=option]").length;
    if (count) highlightModel(e.key === "ArrowDown" ? (activeOption + 1) % count :
      activeOption <= 0 ? count - 1 : activeOption - 1);
  } else if (e.key === "Enter" && !modelList.hidden) {
    e.preventDefault();
    if (activeOption >= 0) chooseModel(modelList.children[activeOption].textContent);
    else closeModels();
  } else if (e.key === "Escape" || e.key === "Tab") closeModels();
});
modelList.addEventListener("mousedown", (e) => e.preventDefault());
for (const event of ["pointerdown", "focusin"]) {
  document.addEventListener(event, (e) => {
    if (!$("modelPicker").contains(e.target)) closeModels();
  });
}
for (const id of ["sChatEndpoint", "sChatKey", "sChatApiMode"]) {
  $(id).addEventListener("input", resetModels);
}

function fillSelect(el, items, selected) {
  el.innerHTML = "";
  for (const it of items) {
    const opt = document.createElement("option");
    opt.value = it.value;
    opt.textContent = it.label;
    if (it.value === selected) opt.selected = true;
    el.appendChild(opt);
  }
}

$("settingsForm").addEventListener("input", () => { $("settingsMsg").textContent = ""; });
$("settingsForm").addEventListener("submit", async (e) => {
  e.preventDefault();
  $("settingsMsg").textContent = "保存中...";
  try {
    await api("/api/admin/settings", {
      method: "PUT",
      body: JSON.stringify({
        chatEndpoint: $("sChatEndpoint").value,
        chatApiKey: $("sChatKey").value || null,
        chatModel: $("sChatModel").value,
        chatApiMode: $("sChatApiMode").value,
        asrProvider: $("sAsrProvider").value,
        asrEndpoint: $("sAsrEndpoint").value,
        asrApiKey: $("sAsrKey").value || null,
        asrModel: $("sAsrModel").value,
        ttsProvider: $("sTtsProvider").value,
        ttsEndpoint: $("sTtsEndpoint").value,
        ttsApiKey: $("sTtsKey").value || null,
        ttsModel: $("sTtsModel").value,
        ttsVoice: $("sTtsVoice").value,
        enableTools: $("sEnableTools").checked,
        maxHistoryTurns: Number($("sMaxHistory").value || 10),
        defaultCity: $("sCity").value,
        defaultLat: Number($("sLat").value || 39.9042),
        defaultLon: Number($("sLon").value || 116.4074),
        activeRoleId: $("sActiveRole").value,
      }),
    });
    await loadSettings();
    await loadOverviewAndRemote();
    $("settingsMsg").textContent = "已保存";
  } catch (err) {
    $("settingsMsg").textContent = `保存失败：${err.message}`;
  }
});

async function runProbe(kind) {
  const box = $("probeResult");
  box.className = "notice";
  box.textContent = kind === "chat" ? "正在测试对话连通性..." : kind === "asr" ? "正在测试 ASR 连通性..." : "正在测试 TTS 语音合成...";
  try {
    const r = await api(`/api/admin/probe/${kind}`, { method: "POST" });
    box.className = `notice ${r.ok ? "success" : "error"}`;
    box.textContent = `${r.ok ? "✓" : "✗"} ${r.message} (${r.elapsedMs} ms)`;
  } catch (err) {
    box.className = "notice error";
    box.textContent = `✗ ${err.message}`;
  }
}
$("probeChatBtn").addEventListener("click", () => runProbe("chat"));
$("probeAsrBtn").addEventListener("click", () => runProbe("asr"));
$("probeTtsBtn").addEventListener("click", () => runProbe("tts"));

// --- Roles ---
function resetRoleForm() {
  $("rId").value = "";
  $("rName").value = "";
  $("rVoice").value = "";
  $("rPrompt").value = "";
  $("roleFormTitle").textContent = "新建角色";
  $("rResetBtn").classList.add("hidden");
}

async function loadRoles() {
  cachedRoles = await api("/api/admin/roles");
  const wrap = $("rolesList");
  wrap.innerHTML = "";
  for (const r of cachedRoles) {
    const row = document.createElement("div");
    row.className = "entity-item";
    row.innerHTML = `
      <div class="entity-main">
        <div class="entity-title-row">
          <h4>${esc(r.name)}</h4>
          <span class="tag-pill purple">${esc(r.voice || "默认音色")}</span>
          ${r.id === "default" ? `<span class="tag-pill ok">系统默认</span>` : ""}
        </div>
        <div class="entity-desc">${esc(r.systemPrompt)}</div>
      </div>
      <div class="entity-actions">
        <button type="button" class="btn small edit-role">编辑</button>
        ${r.id !== "default" ? `<button type="button" class="btn danger small del-role">删除</button>` : ""}
      </div>`;
    row.querySelector(".edit-role").addEventListener("click", () => {
      $("rId").value = r.id;
      $("rName").value = r.name;
      $("rVoice").value = r.voice;
      $("rPrompt").value = r.systemPrompt;
      $("roleFormTitle").textContent = `正在编辑：${r.name}`;
      $("rResetBtn").classList.remove("hidden");
      $("roleForm").scrollIntoView({ behavior: "smooth", block: "nearest" });
    });
    row.querySelector(".del-role")?.addEventListener("click", async () => {
      if (!confirm(`确认删除角色「${r.name}」吗？`)) return;
      await api(`/api/admin/roles/${encodeURIComponent(r.id)}`, { method: "DELETE" });
      if ($("rId").value === r.id) resetRoleForm();
      await loadRoles();
      await loadSettings();
    });
    wrap.appendChild(row);
  }
  fillSelect($("dRole"), cachedRoles.map((r) => ({ value: r.id, label: r.name })), "default");
}

$("roleForm").addEventListener("submit", async (e) => {
  e.preventDefault();
  await api("/api/admin/roles", {
    method: "POST",
    body: JSON.stringify({
      id: $("rId").value || null,
      name: $("rName").value,
      voice: $("rVoice").value,
      systemPrompt: $("rPrompt").value,
    }),
  });
  resetRoleForm();
  await loadRoles();
  await loadSettings();
});
$("rResetBtn").addEventListener("click", resetRoleForm);

// --- Clipboard helpers ---
async function copyText(text) {
  if (!text) return false;
  if (navigator.clipboard?.writeText && window.isSecureContext) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch {}
  }
  const ta = document.createElement("textarea");
  ta.value = text;
  ta.setAttribute("readonly", "");
  ta.style.position = "fixed";
  ta.style.top = "-9999px";
  ta.style.left = "-9999px";
  document.body.appendChild(ta);
  ta.focus();
  ta.select();
  let ok = false;
  try { ok = document.execCommand("copy"); } catch {}
  document.body.removeChild(ta);
  return ok;
}

function bindCopyBtn(btnId, getVal, defaultLabel) {
  const btn = $(btnId);
  if (!btn) return;
  btn.addEventListener("click", async () => {
    const val = getVal();
    if (!val) return;
    const ok = await copyText(val);
    btn.textContent = ok ? "已复制" : "请手动复制";
    setTimeout(() => { btn.textContent = defaultLabel; }, 1800);
  });
}
bindCopyBtn("copyWsUrlBtn", () => currentWsEndpoint, "复制语音 WS 地址");
bindCopyBtn("copyBaseUrlBtn", () => currentBaseEndpoint, "复制 CloudHub 地址");
bindCopyBtn("copyCloudBaseBtn", () => currentBaseEndpoint, "复制 CloudHub 地址");
bindCopyBtn("copyNewTokenBtn", () => lastIssuedToken, "复制 Token");

// --- Devices & Tokens ---
async function loadDevices() {
  const list = await api("/api/admin/devices");
  const roleMap = Object.fromEntries(cachedRoles.map((r) => [r.id, r.name]));
  $("devicesCountTag").textContent = `${list.length} 台`;
  const wrap = $("devicesList");
  wrap.innerHTML = list.length ? "" : `<div class="muted">尚未发放设备 Token，填写下方表单即可生成。</div>`;
  for (const d of list) {
    const isLegacy = String(d.tokenPrefix || "").startsWith("vh_");
    const row = document.createElement("div");
    row.className = "entity-item";
    row.innerHTML = `
      <div class="entity-main">
        <div class="entity-title-row">
          <h4>${esc(d.name)}</h4>
          <span class="tag-pill ${d.revoked ? "revoked" : "ok"}">${d.revoked ? "已吊销" : "可用"}</span>
          <span class="tag-pill ok">远程中继</span>
          <span class="tag-pill purple">AI 语音 · ${esc(roleMap[d.roleId] || d.roleId)}</span>
          ${isLegacy ? `<span class="tag-pill">兼容旧 vh_</span>` : ""}
        </div>
        <div class="entity-meta">
          <span>设备 ID：<code class="code-inline">${esc(d.deviceId)}</code></span>
          <span>Token：<code class="code-inline">${esc(d.tokenPrefix)}</code></span>
          <span>最近在线：${d.lastSeenAt ? new Date(d.lastSeenAt).toLocaleString() : "从未"}</span>
        </div>
      </div>
      <div class="entity-actions">
        ${!d.revoked ? `<button type="button" class="btn small revoke-dev">吊销</button>` : ""}
        <button type="button" class="btn danger small del-dev">删除</button>
      </div>`;
    row.querySelector(".revoke-dev")?.addEventListener("click", async () => {
      if (!confirm(`确认吊销设备「${d.name}」的 Token 吗？吊销后设备将无法继续连接。`)) return;
      await api(`/api/admin/devices/${encodeURIComponent(d.id)}/revoke`, { method: "POST" });
      await loadDevices();
      await loadOverviewAndRemote();
    });
    row.querySelector(".del-dev").addEventListener("click", async () => {
      if (!confirm(`确认删除设备「${d.name}」吗？`)) return;
      await api(`/api/admin/devices/${encodeURIComponent(d.id)}`, { method: "DELETE" });
      await loadDevices();
      await loadOverviewAndRemote();
    });
    wrap.appendChild(row);
  }
}

$("deviceForm").addEventListener("submit", async (e) => {
  e.preventDefault();
  const res = await api("/api/admin/devices", {
    method: "POST",
    body: JSON.stringify({
      name: $("dName").value,
      deviceId: $("dDeviceId").value,
      roleId: $("dRole").value,
    }),
  });
  $("dName").value = "";
  $("dDeviceId").value = "";
  lastIssuedToken = res.plaintextToken;
  $("newTokenText").textContent = `已生成 Token（仅显示一次）：${res.plaintextToken}`;
  $("newTokenBanner").classList.remove("hidden");
  await loadDevices();
  await loadOverviewAndRemote();
});

// --- Sessions & Logs ---
async function loadSessions(selectSid = null) {
  const sessions = await api("/api/admin/sessions?limit=40");
  const target = selectSid || currentSessionId;
  const items = [];
  if (target && !sessions.some((s) => s.sessionId === target)) {
    items.push({ value: target, label: `当前新会话 (${target.slice(-4)})` });
  }
  for (const s of sessions) {
    items.push({ value: s.sessionId, label: `${s.title} (${s.turnCount}轮)` });
  }
  if (items.length === 0) items.push({ value: "", label: "当前新会话" });
  fillSelect($("trialSessionSelect"), items, target || items[0].value);
}

async function renderSessionHistory(sessionId) {
  if (!sessionId) return;
  const turns = await api(`/api/admin/sessions/${encodeURIComponent(sessionId)}/turns`);
  const stream = $("chatStream");
  stream.innerHTML = "";
  if (turns.length === 0) {
    stream.innerHTML = `<div class="empty-hint">按住下方「按住说话」或输入文字即可开始测试。</div>`;
  } else {
    for (const t of turns) {
      appendMsg("user", t.userText);
      appendMsg("assistant", t.assistantText);
    }
  }
  $("trialContextBadge").textContent = `上下文 ${Math.min(turns.length, cachedMaxHistory)}/${cachedMaxHistory} 轮`;
}

$("trialSessionSelect").addEventListener("change", async () => {
  const sid = $("trialSessionSelect").value;
  if (!sid) return;
  currentSessionId = sid;
  if (ws && ws.readyState === WebSocket.OPEN) {
    ws.send(JSON.stringify({ type: "hello", codec: "pcm16", sampleRate: 16000, roleId: $("trialRoleSelect").value, sessionId: sid }));
  }
  await renderSessionHistory(sid);
});

$("newSessionBtn").addEventListener("click", () => {
  stopLocalAudio();
  if (ws && ws.readyState === WebSocket.OPEN) {
    ws.send(JSON.stringify({ type: "new_session" }));
  }
});

async function loadLogs() {
  const turns = await api("/api/admin/turns?limit=50");
  const wrap = $("logsList");
  wrap.innerHTML = turns.length ? "" : `<div class="muted">暂无对话记录。</div>`;
  for (const t of turns) {
    const card = document.createElement("div");
    card.className = "log-card";
    card.innerHTML = `
      <div class="log-head">
        <span>${esc(t.deviceId)} · ${esc(t.roleName)}${t.toolsUsed ? ` · 工具: ${esc(t.toolsUsed)}` : ""}</span>
        <span>ASR ${t.asrMs}ms / 首字 ${t.firstTokenMs}ms / 首声 ${t.firstAudioMs}ms / 总 ${t.totalMs}ms · ${new Date(t.createdAt).toLocaleString()}</span>
      </div>
      <div class="log-q">问：${esc(t.userText)}</div>
      <div class="log-a">答：${esc(t.assistantText)}</div>`;
    wrap.appendChild(card);
  }
}
$("refreshLogsBtn").addEventListener("click", loadLogs);
$("clearLogsBtn").addEventListener("click", async () => {
  await api("/api/admin/turns", { method: "DELETE" });
  await loadLogs();
  await loadSessions();
});

// --- WebSocket voice trial ---
function connectWs() {
  if (ws && ws.readyState === WebSocket.OPEN) return;
  const proto = location.protocol === "https:" ? "wss:" : "ws:";
  ws = new WebSocket(`${proto}//${location.host}/ws/voice`);
  ws.binaryType = "arraybuffer";

  ws.onopen = () => {
    $("wsBadge").textContent = "语音 WS 已连接";
    $("wsBadge").className = "status-pill online";
    ws.send(JSON.stringify({ type: "hello", codec: "pcm16", sampleRate: 16000, roleId: $("trialRoleSelect").value }));
  };
  ws.onclose = () => {
    $("wsBadge").textContent = "语音 WS 未连接";
    $("wsBadge").className = "status-pill offline";
    setTimeout(() => { if (!$("appView").classList.contains("hidden")) connectWs(); }, 2500);
  };
  ws.onmessage = async (ev) => {
    if (typeof ev.data !== "string") {
      playPcm16k(ev.data);
      return;
    }
    const msg = JSON.parse(ev.data);
    switch (msg.type) {
      case "ready": {
        const changed = currentSessionId !== msg.sessionId;
        currentSessionId = msg.sessionId;
        if (typeof msg.turnCount === "number") {
          $("trialContextBadge").textContent = `上下文 ${Math.min(msg.turnCount, cachedMaxHistory)}/${cachedMaxHistory} 轮`;
        }
        if (changed) {
          await loadSessions(currentSessionId);
          await renderSessionHistory(currentSessionId);
        }
        break;
      }
      case "status":
        $("trialState").textContent = `状态：${stateLabel(msg.state)}`;
        $("abortBtn").classList.toggle("hidden", msg.state !== "thinking" && msg.state !== "speaking");
        break;
      case "asr":
        appendMsg("user", msg.text);
        currentAssistantBubble = null;
        break;
      case "text":
        if (!currentAssistantBubble) currentAssistantBubble = appendMsg("assistant", msg.text);
        else currentAssistantBubble.textContent = msg.text;
        $("chatStream").scrollTop = $("chatStream").scrollHeight;
        break;
      case "control":
        $("controlBanner").classList.remove("hidden");
        $("controlBanner").textContent = `设备控制指令已下发：${msg.action} = ${msg.value}${msg.label ? ` (${msg.label})` : ""}`;
        break;
      case "metrics":
        $("trialMetrics").textContent = `ASR ${msg.asrMs}ms · 首字 ${msg.firstTokenMs}ms · 首声 ${msg.firstAudioMs}ms · 总 ${msg.totalMs}ms`;
        await loadSessions(currentSessionId);
        break;
      case "done": {
        const turns = await api(`/api/admin/sessions/${encodeURIComponent(currentSessionId)}/turns`).catch(() => []);
        $("trialContextBadge").textContent = `上下文 ${Math.min(turns.length, cachedMaxHistory)}/${cachedMaxHistory} 轮`;
        break;
      }
      case "aborted":
        stopLocalAudio();
        appendMsg("system", "已打断当前播报");
        break;
      case "error":
        appendMsg("system", `错误：${msg.message}`);
        break;
    }
  };
}

function stateLabel(s) {
  return ({ listening: "正在收听...", recognizing: "语音识别中...", thinking: "思考中...", speaking: "正在播报...", idle: "就绪" })[s] || s;
}

function appendMsg(role, text) {
  const stream = $("chatStream");
  stream.querySelector(".empty-hint")?.remove();
  const el = document.createElement("div");
  el.className = `msg ${role}`;
  el.textContent = text;
  stream.appendChild(el);
  stream.scrollTop = stream.scrollHeight;
  return el;
}

function ensureAudioCtx() {
  if (!audioCtx) audioCtx = new (window.AudioContext || window.webkitAudioContext)();
  if (audioCtx.state === "suspended") audioCtx.resume();
  return audioCtx;
}

function stopLocalAudio() {
  for (const src of activeSources) {
    try { src.stop(); } catch {}
  }
  activeSources = [];
  if (audioCtx) nextPlayTime = audioCtx.currentTime;
}

function playPcm16k(arrayBuf) {
  const ctx = ensureAudioCtx();
  const int16 = new Int16Array(arrayBuf);
  if (int16.length === 0) return;
  const float32 = new Float32Array(int16.length);
  for (let i = 0; i < int16.length; i++) float32[i] = int16[i] / 32768;
  const buffer = ctx.createBuffer(1, float32.length, 16000);
  buffer.getChannelData(0).set(float32);
  const src = ctx.createBufferSource();
  src.buffer = buffer;
  src.connect(ctx.destination);
  const startAt = Math.max(ctx.currentTime + 0.02, nextPlayTime);
  src.start(startAt);
  nextPlayTime = startAt + buffer.duration;
  activeSources.push(src);
  src.onended = () => { activeSources = activeSources.filter((s) => s !== src); };
}

function downsampleTo16k(float32, inRate) {
  if (inRate === 16000) return floatToPcm16(float32);
  const ratio = inRate / 16000;
  const outLen = Math.floor(float32.length / ratio);
  const out = new Int16Array(outLen);
  for (let i = 0; i < outLen; i++) {
    const idx = i * ratio;
    const i0 = Math.floor(idx);
    const i1 = Math.min(i0 + 1, float32.length - 1);
    const frac = idx - i0;
    const sample = float32[i0] + (float32[i1] - float32[i0]) * frac;
    out[i] = Math.max(-32768, Math.min(32767, Math.round(sample * 32767)));
  }
  return out.buffer;
}

function floatToPcm16(float32) {
  const out = new Int16Array(float32.length);
  for (let i = 0; i < float32.length; i++)
    out[i] = Math.max(-32768, Math.min(32767, Math.round(float32[i] * 32767)));
  return out.buffer;
}

async function startMic() {
  if (isRecording || !ws || ws.readyState !== WebSocket.OPEN) return;
  if (!navigator.mediaDevices?.getUserMedia) {
    appendMsg("system", "当前浏览器上下文不支持麦克风（HTTP 公网 IP 需 HTTPS 或 localhost），可直接使用右侧文字框测试语音回复。");
    return;
  }
  stopLocalAudio();
  const ctx = ensureAudioCtx();
  mediaStream = await navigator.mediaDevices.getUserMedia({ audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true } });
  micSource = ctx.createMediaStreamSource(mediaStream);
  micProcessor = ctx.createScriptProcessor(4096, 1, 1);
  ws.send(JSON.stringify({ type: "start", tts: $("trialTtsToggle").checked, roleId: $("trialRoleSelect").value }));
  isRecording = true;
  $("micBtn").classList.add("recording");
  $("micBtn").textContent = "松开发送";

  micProcessor.onaudioprocess = (ev) => {
    if (!isRecording || !ws || ws.readyState !== WebSocket.OPEN) return;
    const input = ev.inputBuffer.getChannelData(0);
    ws.send(downsampleTo16k(input, ctx.sampleRate));
  };
  micSource.connect(micProcessor);
  micProcessor.connect(ctx.destination);
}

function stopMic() {
  if (!isRecording) return;
  isRecording = false;
  $("micBtn").classList.remove("recording");
  $("micBtn").textContent = "按住说话";
  if (micProcessor) { micProcessor.disconnect(); micProcessor = null; }
  if (micSource) { micSource.disconnect(); micSource = null; }
  if (mediaStream) { mediaStream.getTracks().forEach((t) => t.stop()); mediaStream = null; }
  if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ type: "stop" }));
}

$("micBtn").addEventListener("pointerdown", () => startMic().catch((e) => appendMsg("system", `麦克风启动失败：${e.message}`)));
window.addEventListener("pointerup", () => stopMic());

$("abortBtn").addEventListener("click", () => {
  stopLocalAudio();
  if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ type: "abort" }));
});

function sendTextTurn() {
  const text = $("textInput").value.trim();
  if (!text || !ws || ws.readyState !== WebSocket.OPEN) return;
  stopLocalAudio();
  ensureAudioCtx();
  $("textInput").value = "";
  ws.send(JSON.stringify({ type: "text_turn", text, tts: $("trialTtsToggle").checked, roleId: $("trialRoleSelect").value }));
}
$("sendTextBtn").addEventListener("click", sendTextTurn);
$("textInput").addEventListener("keydown", (e) => { if (e.key === "Enter") sendTextTurn(); });

function esc(s) {
  return String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
}

boot();
