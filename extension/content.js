// İndirici — sayfa içi "İndir" butonu.
// Fare bir videonun üzerine gelince sağ üst köşesinde buton gösterir.
// Arayüz kapalı Shadow DOM içinde: sitenin stilleri butonu bozamaz, site de butona erişemez.
(() => {
  if (window.__indiriciLoaded) return;
  window.__indiriciLoaded = true;

  const MIN_WIDTH = 200;
  const MIN_HEIGHT = 120;
  const HIDE_DELAY = 1200;

  let host = null;
  let ui = null;
  let currentVideo = null;
  let hideTimer = null;
  let pointer = { x: -1, y: -1 };
  let frameRequested = false;
  let mediaCache = { time: 0, list: [] };

  // ---- Arka planla konuşma ----

  async function ask(message) {
    try {
      return await chrome.runtime.sendMessage(message);
    } catch {
      // Eklenti yeniden yüklendiyse bu sayfadaki betik kopuk kalır.
      return null;
    }
  }

  async function tabMedia(force = false) {
    if (!force && Date.now() - mediaCache.time < 1500) return mediaCache.list;
    const list = (await ask({ cmd: "getMedia" })) ?? [];
    mediaCache = { time: Date.now(), list };
    return list;
  }

  // sniffer.js (sayfa ortamı) bulduğu oynatma listelerini buraya iletir; biz de arka plana.
  window.addEventListener("message", (e) => {
    if (e.source !== window || !e.data || e.data["indirici-playlist-v1"] !== true) return;
    const { url, text } = e.data;
    if (typeof url === "string" && typeof text === "string") ask({ cmd: "playlist", url, text });
  });

  /** YouTube izleme, Shorts ya da gömülü (embed) sayfasıysa videonun kalıcı adresi. */
  function youTubeUrl() {
    if (!/(^|\.)youtube(-nocookie)?\.com$/.test(location.hostname)) return null;
    const p = location.pathname;
    const v = new URLSearchParams(location.search).get("v");
    if (p === "/watch" && v) return `https://www.youtube.com/watch?v=${v}`;
    let m = /^\/shorts\/([\w-]{6,})/.exec(p);
    if (m) return `https://www.youtube.com/shorts/${m[1]}`;
    m = /^\/embed\/([\w-]{6,})/.exec(p);
    if (m) return `https://www.youtube.com/watch?v=${m[1]}`;
    return null;
  }

  function youTubeTitle() {
    const t = document.title.replace(/^\(\d+\)\s*/, "").replace(/\s+-\s+YouTube$/, "").trim();
    return t && t !== "YouTube" ? t : null;
  }

  /** Sosyal ağlar: videonun ait olduğu gönderi (bkz. sites.js). */
  const siteVideo = (video) => indiriciSites.fromVideo(video, location.href);

  async function candidates(video) {
    const yt = youTubeUrl();
    if (yt) return [{ url: yt, kind: "youtube", fileName: youTubeTitle(), type: "YouTube" }];
    const site = siteVideo(video);
    if (site) return [{ ...site, kind: "page", fileName: null, page: true }];

    const list = [];
    const src = video.currentSrc || video.src;
    if (/^https?:/i.test(src)) {
      list.push({ url: src, kind: "file", size: -1, fileName: nameFromUrl(src) ?? "Bu video" });
    }
    for (const m of await tabMedia(true)) {
      if (!list.some((x) => x.url === m.url)) list.push(m);
    }
    return list;
  }

  // ---- Arayüz ----

  function buildUi() {
    host = document.createElement("indirici-ui");
    host.style.cssText = "all: initial; position: fixed; top: 0; left: 0; z-index: 2147483647;";
    const root = host.attachShadow({ mode: "closed" });
    root.innerHTML = `
      <style>
        :host { all: initial; }
        .wrap { position: fixed; display: none; font: 13px/1.3 "Segoe UI", system-ui, sans-serif; }
        .wrap.visible { display: block; }
        .btn {
          display: flex; align-items: center; gap: 6px; cursor: pointer;
          padding: 7px 12px; border: 0; border-radius: 8px;
          background: rgba(37, 99, 235, 0.95); color: #fff; font: inherit; font-weight: 600;
          box-shadow: 0 4px 14px rgba(0, 0, 0, 0.35);
        }
        .btn:hover { background: rgb(29, 78, 216); }
        .btn.ok { background: rgb(22, 163, 74); }
        .btn.err { background: rgb(220, 38, 38); }
        .btn svg { width: 16px; height: 16px; }
        .menu {
          position: absolute; right: 0; top: calc(100% + 6px); min-width: 280px; max-width: 420px;
          max-height: 320px; overflow: auto; padding: 6px; border-radius: 10px;
          background: #1f2937; color: #f9fafb; box-shadow: 0 10px 30px rgba(0, 0, 0, 0.45);
        }
        .menu[hidden] { display: none; }
        .item {
          display: flex; flex-direction: column; gap: 2px; width: 100%; text-align: left;
          padding: 8px 10px; border: 0; border-radius: 6px; background: transparent; color: inherit;
          font: inherit; cursor: pointer;
        }
        .item:hover:not(:disabled) { background: #374151; }
        .item:disabled { opacity: 0.55; cursor: default; }
        .name { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
        .meta { font-size: 12px; opacity: 0.75; }
        .empty { padding: 10px; opacity: 0.8; }
      </style>
      <div class="wrap">
        <button class="btn" type="button">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round">
            <path d="M12 4v11"/><path d="m7 10 5 5 5-5"/><path d="M5 20h14"/>
          </svg>
          <span class="label">İndir</span>
        </button>
        <div class="menu" hidden></div>
      </div>`;
    ui = {
      wrap: root.querySelector(".wrap"),
      btn: root.querySelector(".btn"),
      label: root.querySelector(".label"),
      menu: root.querySelector(".menu"),
    };
    ui.btn.addEventListener("click", onButtonClick);
    host.addEventListener("mouseenter", () => clearTimeout(hideTimer));
    host.addEventListener("mouseleave", scheduleHide);
    document.documentElement.appendChild(host);
  }

  function place(video) {
    const r = video.getBoundingClientRect();
    const width = ui.wrap.offsetWidth || 90;
    ui.wrap.style.left = `${Math.max(4, r.right - width - 10)}px`;
    ui.wrap.style.top = `${Math.max(4, r.top + 10)}px`;
  }

  async function show(video) {
    clearTimeout(hideTimer);
    if (currentVideo === video && ui?.wrap.classList.contains("visible")) {
      place(video);
      return;
    }
    // Yalnız indirilebilecek bir şey varsa göster.
    const src = video.currentSrc || video.src;
    if (!youTubeUrl() && !siteVideo(video) && !/^https?:/i.test(src) && (await tabMedia()).length === 0) return;
    if (!host) buildUi();
    if (!host.isConnected) document.documentElement.appendChild(host);
    currentVideo = video;
    resetButton();
    ui.menu.hidden = true;
    ui.wrap.classList.add("visible");
    place(video);
  }

  function scheduleHide() {
    clearTimeout(hideTimer);
    hideTimer = setTimeout(() => {
      if (!ui) return;
      ui.wrap.classList.remove("visible");
      ui.menu.hidden = true;
      currentVideo = null;
    }, HIDE_DELAY);
  }

  function resetButton() {
    ui.btn.classList.remove("ok", "err");
    ui.btn.title = "";
    ui.label.textContent = "İndir";
  }

  function flash(ok, message) {
    ui.btn.classList.toggle("ok", ok);
    ui.btn.classList.toggle("err", !ok);
    ui.label.textContent = ok ? "Gönderildi" : "Hata";
    ui.btn.title = message ?? "";
    setTimeout(() => ui && resetButton(), ok ? 2000 : 4000);
  }

  async function onButtonClick(e) {
    e.preventDefault();
    e.stopPropagation();
    if (!ui.menu.hidden) {
      ui.menu.hidden = true;
      return;
    }
    if (!currentVideo) return;
    const list = await candidates(currentVideo);
    const usable = list.filter((m) => !m.drm);
    if (usable.length === 1 && list.length === 1) {
      await download(usable[0]);
      return;
    }
    renderMenu(list);
  }

  function renderMenu(list) {
    ui.menu.replaceChildren();
    if (list.length === 0) {
      const empty = document.createElement("div");
      empty.className = "empty";
      empty.textContent = "Bu videoda indirilebilir bir dosya bulunamadı.";
      ui.menu.append(empty);
    }
    for (const m of list) {
      const item = document.createElement("button");
      item.className = "item";
      item.type = "button";
      const name = document.createElement("span");
      name.className = "name";
      name.textContent = m.fileName || m.url;
      const meta = document.createElement("span");
      meta.className = "meta";
      meta.textContent = describe(m);
      if (m.drm) item.disabled = true;
      else item.addEventListener("click", () => download(m));
      item.title = m.url;
      item.append(name, meta);
      ui.menu.append(item);
    }
    ui.menu.hidden = false;
  }

  async function download(m) {
    ui.menu.hidden = true;
    ui.label.textContent = "Gönderiliyor…";
    const result = await ask({ cmd: "download", url: m.url, kind: m.kind, fileName: m.fileName, referrer: location.href });
    if (!result) flash(false, "Eklenti yeniden yüklendi; sayfayı yenileyin.");
    else flash(result.ok, result.ok ? `İndirici'ye eklendi: ${result.fileName ?? ""}` : result.error);
  }

  // ---- Fareyi izleme ----

  // Canlı liste: sayfadaki videolar değiştikçe kendiliğinden güncellenir, her seferinde aranmaz.
  const videos = document.getElementsByTagName("video");
  // Reddit'in oynatıcısı <video>'yu gölge DOM'da saklar; onun yerine oynatıcının kutusuna bakılır.
  const players = /(^|\.)reddit\.com$/.test(location.hostname)
    ? [document.getElementsByTagName("shreddit-player"), document.getElementsByTagName("shreddit-player-2")]
    : [];
  const hasVideo = () => videos.length > 0 || players.some((p) => p.length > 0);
  const CHECK_INTERVAL = 200; // ms: konum ölçümü en fazla saniyede 5 kez

  function videoUnderPointer() {
    for (const video of [...videos, ...players.flatMap((p) => [...p])]) {
      const r = video.getBoundingClientRect();
      if (r.width < MIN_WIDTH || r.height < MIN_HEIGHT) continue;
      if (pointer.x >= r.left && pointer.x <= r.right && pointer.y >= r.top && pointer.y <= r.bottom) return video;
    }
    return null;
  }

  function onCheck() {
    frameRequested = false;
    const video = videoUnderPointer();
    if (video) show(video);
    else if (currentVideo) scheduleHide();
  }

  document.addEventListener(
    "mousemove",
    (e) => {
      // Videosuz sayfalarda (çoğu sayfa) hiçbir şey yapılmaz: işlemciye yük yok.
      if (!currentVideo && !hasVideo()) return;
      pointer = { x: e.clientX, y: e.clientY };
      if (frameRequested) return;
      if (host && e.composedPath().includes(host)) return; // fare butonun üzerinde
      frameRequested = true;
      setTimeout(onCheck, CHECK_INTERVAL);
    },
    { passive: true, capture: true }
  );

  let scrollQueued = false;
  window.addEventListener(
    "scroll",
    () => {
      if (!currentVideo || scrollQueued || !ui?.wrap.classList.contains("visible")) return;
      scrollQueued = true;
      requestAnimationFrame(() => {
        scrollQueued = false;
        if (currentVideo) place(currentVideo);
      });
    },
    { passive: true, capture: true }
  );

  document.addEventListener(
    "click",
    (e) => {
      if (ui && !ui.menu.hidden && !e.composedPath().includes(host)) ui.menu.hidden = true;
    },
    true
  );

  // ---- Yardımcılar ----

  function describe(m) {
    if (m.drm) return "DRM korumalı — indirilemez";
    if (m.kind === "youtube") return "YouTube · en yüksek kalite, MP4";
    if (m.page) return `${m.type} · görüntü + ses, MP4`;
    if (m.kind === "stream") {
      return [m.type || "Akış", m.height ? `${m.height}p` : "", formatDuration(m.duration), m.live ? "canlı yayın" : ""]
        .filter(Boolean)
        .join(" · ");
    }
    return [formatSize(m.size), m.type].filter(Boolean).join(" · ") || "Video";
  }

  function formatDuration(seconds) {
    if (!(seconds > 0)) return "";
    const h = Math.floor(seconds / 3600);
    const m = Math.floor((seconds % 3600) / 60);
    return h ? `${h} sa ${m} dk` : `${m} dk`;
  }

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

  function nameFromUrl(url) {
    try {
      const last = new URL(url).pathname.split("/").filter(Boolean).pop();
      return last ? decodeURIComponent(last) : null;
    } catch {
      return null;
    }
  }
})();
