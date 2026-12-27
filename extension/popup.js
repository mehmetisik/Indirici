const $ = (id) => document.getElementById(id);

function formatSize(bytes) {
  if (!(bytes > 0)) return "";
  const units = ["B", "KB", "MB", "GB"];
  let v = bytes;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  return `${v.toFixed(i === 0 ? 0 : 1)} ${units[i]}`;
}

function formatDuration(seconds) {
  if (!(seconds > 0)) return "";
  const h = Math.floor(seconds / 3600);
  const m = Math.floor((seconds % 3600) / 60);
  return h ? `${h} sa ${m} dk` : `${m} dk`;
}

function describe(m) {
  if (m.drm) return "DRM korumalı — indirilemez";
  if (m.kind === "youtube") return "En yüksek kalite, MP4";
  if (m.page) return "Görüntü + ses, MP4";
  if (m.kind === "stream") {
    return [m.height ? `${m.height}p` : "", formatDuration(m.duration), m.live ? "canlı yayın" : ""]
      .filter(Boolean)
      .join(" · ") || "Akış";
  }
  return [formatSize(m.size), m.type].filter(Boolean).join(" · ");
}

function badgeText(m) {
  if (m.kind === "youtube") return "YouTube";
  if (m.page) return m.type;
  if (m.kind === "stream") return m.type || "Akış";
  return null;
}

/** YouTube izleme ya da Shorts sayfasıysa videonun kalıcı adresi. */
function youTubeItem(tab) {
  try {
    const u = new URL(tab.url);
    if (!/(^|\.)youtube\.com$/.test(u.hostname)) return null;
    let url = null;
    if (u.pathname === "/watch" && u.searchParams.get("v")) url = `https://www.youtube.com/watch?v=${u.searchParams.get("v")}`;
    const m = /^\/shorts\/([\w-]{6,})/.exec(u.pathname);
    if (m) url = `https://www.youtube.com/shorts/${m[1]}`;
    if (!url) return null;
    const title = (tab.title || "").replace(/^\(\d+\)\s*/, "").replace(/\s+-\s+YouTube$/, "").trim();
    return { url, kind: "youtube", fileName: title || null };
  } catch {
    return null;
  }
}

/** Tanınan bir sitenin (Instagram, Facebook, X, TikTok, Reddit…) video sayfasıysa: video sayfanın kendisinden (yt-dlp) indirilir. Bkz. sites.js. */
function siteItem(tab) {
  const site = indiriciSites.fromAddress(tab.url);
  return site && { ...site, kind: "page", fileName: null, page: true };
}

async function activeTab() {
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  return tab;
}

function showError(text) {
  $("notice").textContent = text ?? "Gönderilemedi.";
  $("notice").hidden = false;
}

async function send(tab, m, btn) {
  btn.disabled = true;
  const label = btn.textContent;
  btn.textContent = "…";
  const r = await chrome.runtime.sendMessage({
    cmd: "download",
    tabId: tab.id,
    url: m.url,
    kind: m.kind,
    fileName: m.fileName,
    referrer: tab.url,
  });
  btn.disabled = false;
  btn.classList.add(r?.ok ? "ok" : "err");
  btn.textContent = r?.ok ? (r.lite ? "Başladı" : "Eklendi") : "Hata";
  btn.title = r?.ok ? "" : r?.error ?? "";
  if (!r?.ok) showError(r?.error);
  setTimeout(() => {
    btn.classList.remove("ok", "err");
    btn.textContent = label;
  }, 2500);
}

async function showStatus(settings) {
  const el = $("status");
  if (settings?.browserOnly) {
    el.className = "status on";
    $("statusText").textContent = "Programsız mod";
    return;
  }
  const r = await chrome.runtime.sendMessage({ cmd: "status" });
  if (r?.notInstalled) {
    el.className = "status idle";
    $("statusText").textContent = "Program yok";
    el.title = "Film sitesi akışları tarayıcıda indirilir. YouTube ve sosyal ağlar için İndirici programı gerekir.";
    return;
  }
  if (r?.ok && r.app) {
    el.className = "status on";
    $("statusText").textContent = "Uygulama açık";
  } else if (r?.ok) {
    el.className = "status idle";
    $("statusText").textContent = "Uygulama kapalı";
    el.title = "İndirme gönderildiğinde otomatik açılır.";
  } else {
    el.className = "status off";
    $("statusText").textContent = "Bağlantı yok";
    showError(r?.error ?? "İndirici uygulamasına ulaşılamadı.");
  }
}

async function showList(tab) {
  let list = (await chrome.runtime.sendMessage({ cmd: "getMedia", tabId: tab.id })) ?? [];
  // YouTube'da ve sosyal ağlarda doğru kaynak sayfanın kendisi (görüntü ve ses ayrı parçalar halinde gelir).
  const yt = youTubeItem(tab) ?? siteItem(tab);
  if (yt) list = [yt];

  const ul = $("list");
  ul.replaceChildren();
  $("empty").hidden = list.length > 0;

  for (const m of list) {
    const li = document.createElement("li");
    if (m.drm) li.className = "drm";
    const info = document.createElement("div");
    info.className = "info";
    const name = document.createElement("div");
    name.className = "name";
    const badge = badgeText(m);
    if (badge) {
      const b = document.createElement("span");
      b.className = m.kind === "youtube" ? "badge yt" : "badge";
      b.textContent = badge;
      name.append(b);
    }
    name.append(m.fileName || m.title || m.url);
    name.title = m.url;
    const meta = document.createElement("div");
    meta.className = "meta";
    meta.textContent = describe(m);

    const btn = document.createElement("button");
    btn.type = "button";
    btn.textContent = "İndir";
    if (m.drm) btn.disabled = true;
    else btn.addEventListener("click", () => send(tab, m, btn));

    info.append(name, meta);
    li.append(info, btn);
    ul.append(li);
  }

  const tryBtn = $("tryPage");
  if (!/^https?:/i.test(tab.url ?? "") || yt) {
    tryBtn.parentElement.hidden = true;
  } else {
    tryBtn.addEventListener("click", () =>
      send(tab, { url: tab.url, kind: "page", fileName: tab.title || null }, tryBtn)
    );
  }
}

// ---- Tarayıcıda (programsız) süren indirmeler ----

const LITE_STATUS = {
  running: "İndiriliyor",
  saving: "Kaydediliyor…",
  done: "Tamamlandı",
  failed: "Hata",
  cancelled: "İptal edildi",
};

function renderLite(jobs) {
  const list = Object.values(jobs ?? {}).sort((a, b) => b.started - a.started);
  $("liteSection").hidden = list.length === 0;
  const ul = $("liteList");
  ul.className = "lite";
  ul.replaceChildren();
  for (const j of list) {
    const li = document.createElement("li");
    li.className = j.status;
    const info = document.createElement("div");
    info.className = "info";
    const name = document.createElement("div");
    name.className = "name";
    name.textContent = j.name;
    const meta = document.createElement("div");
    meta.className = "meta";
    const parts = [LITE_STATUS[j.status] ?? j.status];
    if (j.status === "running") {
      if (j.count) parts.push(`${j.done}/${j.count} parça`);
      if (j.bytes) parts.push(formatSize(j.bytes) + (j.total > 0 ? ` / ~${formatSize(j.total)}` : ""));
      if (j.speed) parts.push(formatSize(j.speed) + "/s");
    } else if (j.status === "done" && j.bytes) {
      parts.push(formatSize(j.bytes));
      if (j.separateAudio) parts.push("görüntü ve ses ayrı");
    } else if (j.error && j.status === "failed") {
      parts.push(j.error);
    }
    meta.textContent = parts.join(" · ");
    meta.title = j.error ?? "";
    info.append(name, meta);
    li.append(info);

    if (j.status === "running") {
      const cancel = document.createElement("button");
      cancel.type = "button";
      cancel.className = "secondary small";
      cancel.textContent = "İptal";
      cancel.addEventListener("click", () => {
        cancel.disabled = true;
        chrome.runtime.sendMessage({ cmd: "liteCancel", id: j.id });
      });
      li.append(cancel);
    }

    const bar = document.createElement("div");
    bar.className = "bar";
    const fill = document.createElement("span");
    const pct = j.status === "done" || j.status === "saving" ? 100 : j.count ? (j.done / j.count) * 100 : 0;
    fill.style.width = `${Math.min(100, pct).toFixed(1)}%`;
    bar.append(fill);
    li.append(bar);
    ul.append(li);
  }
}

async function showLite() {
  renderLite(await chrome.runtime.sendMessage({ cmd: "liteList" }));
  chrome.storage.session.onChanged.addListener((changes) => {
    if (changes.liteJobs) renderLite(changes.liteJobs.newValue);
  });
  $("liteClear").addEventListener("click", () => chrome.runtime.sendMessage({ cmd: "liteClear" }));
}

async function init() {
  const tab = await activeTab();
  const settings = await chrome.runtime.sendMessage({ cmd: "getSettings" });
  $("intercept").checked = !!settings?.intercept;
  $("intercept").addEventListener("change", (e) =>
    chrome.runtime.sendMessage({ cmd: "setSettings", settings: { intercept: e.target.checked } })
  );
  $("browserOnly").checked = !!settings?.browserOnly;
  $("browserOnly").addEventListener("change", async (e) => {
    const s = await chrome.runtime.sendMessage({ cmd: "setSettings", settings: { browserOnly: e.target.checked } });
    showStatus(s);
  });
  await Promise.all([showStatus(settings), tab ? showList(tab) : null, showLite()]);
}

init();
