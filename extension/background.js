// İndirici — arka plan (service worker)
// 1) Sekmelerdeki video/ses isteklerini yakalar ve listeler.
// 2) Tarayıcının normal indirmelerini İndirici uygulamasına devreder.
// 3) Sağ tık menüsü: "İndirici ile indir".
// Uygulamayla "Native Messaging" üzerinden konuşur; yalnız bu eklenti erişebilir.

importScripts("sites.js"); // sosyal ağlarda gönderi adresleri

const HOST = "com.indirici.host";
const MAX_PER_TAB = 60;
const MIN_MEDIA_SIZE = 300 * 1024; // daha küçük video/ses yanıtları genelde önizleme ya da parçadır
const DEFAULT_SETTINGS = { intercept: true, minSizeKB: 100, browserOnly: false };

const MEDIA_EXT = /\.(mp4|webm|mkv|mov|m4v|avi|wmv|flv|3gp|mp3|m4a|ogg|oga|opus|wav|flac)(?:$|[?#])/i;
const STREAM_EXT = /\.(m3u8|mpd)(?:$|[?#])/i;
const SEGMENT_EXT = /\.(ts|m4s|m4f|cmfv|cmfa|aac|vtt|key)(?:$|[?#])/i;
const STREAM_TYPES = new Set([
  "application/vnd.apple.mpegurl",
  "application/x-mpegurl",
  "audio/mpegurl",
  "audio/x-mpegurl",
  "application/dash+xml",
]);
const SEGMENT_TYPES = new Set(["video/mp2t", "video/iso.segment", "audio/iso.segment"]);
const GENERIC_TYPES = new Set(["", "application/octet-stream", "binary/octet-stream"]);
// İşlemci dostu olmak için:
//  • İstek başlıkları her istekte okunmaz ("extraHeaders" tarayıcının hızlı yolunu kapatır). Gerekenler
//    (çerez, Referer, tarayıcı kimliği) yalnız indirme anında oluşturulur.
//  • Yalnız video/ses ve XHR/fetch istekleri dinlenir; resim, betik, stil, yazı tipi istekleri
//    (bir sayfadaki isteklerin büyük çoğunluğu) eklentiyi hiç uyandırmaz.
const WATCHED_TYPES = ["media", "xmlhttprequest", "other", "object", "main_frame", "sub_frame"];

// Sayfanın gerçekten yaptığı son istekler: sayfa sahte bir mesajla listeye adres ekleyemesin.
const recentRequests = new Map(); // url -> true (son 300, yalnız bellekte)

function rememberRequest(url) {
  recentRequests.delete(url);
  recentRequests.set(url, true);
  if (recentRequests.size > 300) recentRequests.delete(recentRequests.keys().next().value);
}

// ---------------------------------------------------------------------------
// Video ve ses yakalama

chrome.webRequest.onHeadersReceived.addListener(
  (d) => {
    if (d.tabId < 0 || d.statusCode < 200 || d.statusCode >= 300) return;
    if (d.type === "xmlhttprequest" || d.type === "other") rememberRequest(d.url);
    const h = {};
    for (const { name, value } of d.responseHeaders ?? []) h[name.toLowerCase()] = value ?? "";
    const type = (h["content-type"] || "").split(";")[0].trim().toLowerCase();
    const kind = classify(d.url, type);
    if (!kind) return;
    const size = totalSize(h, d.statusCode);
    if (kind === "file" && size >= 0 && size < MIN_MEDIA_SIZE) return;
    const item = {
      url: d.url,
      kind,
      type: kind === "stream" ? (/mpd|dash/i.test(d.url + type) ? "DASH" : "HLS") : type,
      size,
      fileName: nameFromDisposition(h["content-disposition"]) || nameFromUrl(d.url),
      time: Date.now(),
    };
    // Referer: videonun oynatıldığı çerçevenin adresi (gömülü oynatıcılarda sekme adresinden farklı).
    const frame = chrome.webNavigation.getFrame({ tabId: d.tabId, frameId: d.frameId }).catch(() => null);
    if (kind === "stream") {
      // Akışlara sekme başlığıyla ad ver ("index.m3u8" yerine filmin adı).
      Promise.all([chrome.tabs.get(d.tabId).catch(() => null), frame]).then(([tab, f]) => {
        const title = cleanTitle(tab?.title);
        addMedia(d.tabId, { ...item, referrer: f?.url ?? tab?.url ?? null, title, fileName: title ?? item.fileName });
      });
    } else {
      frame.then((f) => addMedia(d.tabId, { ...item, referrer: f?.url ?? null }));
    }
  },
  { urls: ["http://*/*", "https://*/*"], types: WATCHED_TYPES },
  ["responseHeaders"]
);

function classify(url, type) {
  // YouTube videoları sesi ve görüntüyü ayrı parçalarla oynatır; ayrı bir destek gerekecek (yt-dlp).
  if (/\.googlevideo\.com\/videoplayback/.test(url)) return null;
  // Instagram/Facebook videoları DASH parçaları olarak gelir (görüntü ve ses ayrı, bayt aralıklı):
  // bu parçalar tek başına oynatılamaz. Onların yerine gönderi sayfası yt-dlp'ye verilir.
  if (/[?&](bytestart|byteend)=/.test(url)) return null;
  if (/(cdninstagram\.com|fbcdn\.net)\//.test(url) && /[?&]efg=/.test(url)) return null;
  if (SEGMENT_TYPES.has(type) || SEGMENT_EXT.test(url)) return null;
  if (STREAM_TYPES.has(type) || STREAM_EXT.test(url)) return "stream";
  if (type.startsWith("video/") || type.startsWith("audio/")) return "file";
  if (MEDIA_EXT.test(url) && GENERIC_TYPES.has(type)) return "file";
  return null;
}

function totalSize(h, status) {
  const range = /\/(\d+)\s*$/.exec(h["content-range"] || "");
  if (range) return Number(range[1]);
  if (status === 200 && h["content-length"]) return Number(h["content-length"]);
  return -1;
}

function nameFromDisposition(value) {
  if (!value) return null;
  const star = /filename\*\s*=\s*(?:UTF-8|utf-8)''([^;]+)/.exec(value);
  if (star) {
    try {
      return decodeURIComponent(star[1].trim().replace(/^"|"$/g, ""));
    } catch {}
  }
  const plain = /filename\s*=\s*("?)([^";]+)\1/.exec(value);
  return plain ? plain[2].trim() : null;
}

function nameFromUrl(url) {
  try {
    const last = new URL(url).pathname.split("/").filter(Boolean).pop();
    return last ? decodeURIComponent(last) : null;
  } catch {
    return null;
  }
}

// ---------------------------------------------------------------------------
// Sekme başına liste (storage.session: yalnız bellekte tutulur, diske yazılmaz)

let queue = Promise.resolve();
function serial(fn) {
  const p = queue.then(fn);
  queue = p.catch(() => {});
  return p;
}

const tabKey = (tabId) => `tab:${tabId}`;

async function getMedia(tabId) {
  if (tabId == null || tabId < 0) return [];
  const key = tabKey(tabId);
  return (await chrome.storage.session.get(key))[key] ?? [];
}

function addMedia(tabId, item) {
  return serial(async () => {
    const list = await getMedia(tabId);
    const existing = list.find((m) => m.url === item.url);
    if (existing) {
      // Aynı adres hem ağ isteğinden hem içerik incelemesinden gelebilir: bilgileri birleştir.
      for (const [key, value] of Object.entries(item)) {
        if (value === null || value === undefined) continue;
        if (key === "size") existing.size = Math.max(existing.size ?? -1, value);
        else existing[key] = value;
      }
    } else {
      list.push(item);
      if (list.length > MAX_PER_TAB) list.shift();
    }
    await chrome.storage.session.set({ [tabKey(tabId)]: list });
    updateBadge(tabId, list);
  });
}

function clearMedia(tabId) {
  return serial(async () => {
    await chrome.storage.session.remove(tabKey(tabId));
    updateBadge(tabId, []);
  });
}

function updateBadge(tabId, list) {
  const count = list.length;
  chrome.action.setBadgeText({ tabId, text: count ? String(count) : "" }).catch(() => {});
}

/**
 * İçerik betiğine ve açılır pencereye gönderilen liste: çerezler dışarı çıkmaz.
 * Ana HLS listesinin alt listeleri (kalite seçenekleri) ayrıca gösterilmez; ana liste en iyi kaliteyi indirir.
 */
function publicList(list) {
  const children = new Set(list.filter((m) => m.master).flatMap((m) => m.children ?? []));
  return list
    .filter((m) => !children.has(m.url))
    .map((m) => {
      const { headers, children: kids, ...rest } = m;
      if (m.master && kids?.length) {
        const subs = list.filter((c) => kids.includes(c.url));
        if (subs.some((c) => c.drm)) rest.drm = true;
        if (!rest.duration) rest.duration = Math.max(0, ...subs.map((c) => c.duration ?? 0));
      }
      return rest;
    })
    .sort((a, b) => rank(b) - rank(a));
}

function rank(m) {
  if (m.drm) return -1;
  if (m.kind === "stream") return 1e15 + (m.height ?? 0) * 1e6 + (m.duration ?? 0);
  return Math.max(m.size ?? 0, 0);
}

// Liste yalnız gerçekten yeni bir sayfa açılınca temizlenir. Film siteleri video başlayınca adres
// çubuğunu değiştirir (#play, ?bolum=2…); bu, bulunan akışları silmemeli.
chrome.webNavigation.onCommitted.addListener((d) => {
  if (d.frameId === 0) clearMedia(d.tabId);
});
chrome.tabs.onRemoved.addListener((tabId) => clearMedia(tabId));

// ---------------------------------------------------------------------------
// Oynatma listesi incelemesi (sniffer.js içerikten yakalar, burada çözümlenir)

function analyzePlaylist(url, text) {
  const t = text.trimStart();
  if (t.startsWith("#EXTM3U")) {
    const master = t.includes("#EXT-X-STREAM-INF");
    // AES-128 normal HLS şifrelemesidir (anahtar oynatıcıya açıkça verilir). SAMPLE-AES ve
    // Widevine/FairPlay/PlayReady anahtar biçimleri DRM'dir: indirilmez.
    const drm = /#EXT-X-(?:SESSION-)?KEY:[^\n]*(?:METHOD=SAMPLE-AES|KEYFORMAT="(?!identity")[^"]*")/i.test(t);
    let height = 0;
    for (const m of t.matchAll(/RESOLUTION=\d+x(\d+)/g)) height = Math.max(height, Number(m[1]));
    let duration = 0;
    for (const m of t.matchAll(/#EXTINF:\s*([\d.]+)/g)) duration += parseFloat(m[1]);
    const children = [];
    if (master) {
      for (const line of t.split(/\r?\n/)) {
        const l = line.trim();
        const uri = l.startsWith("#EXT-X-MEDIA") ? /URI="([^"]+)"/.exec(l)?.[1] : !l || l.startsWith("#") ? null : l;
        if (uri) {
          try {
            children.push(new URL(uri, url).href);
          } catch {}
        }
      }
    }
    const live = !master && !t.includes("#EXT-X-ENDLIST");
    return { format: "HLS", master, drm, height, duration: Math.round(duration), children, live };
  }
  if (/<MPD[\s>]/.test(t)) {
    const drm = /<ContentProtection/i.test(t);
    let height = 0;
    for (const m of t.matchAll(/\sheight="(\d+)"/g)) height = Math.max(height, Number(m[1]));
    const d = /mediaPresentationDuration="PT(?:([\d.]+)H)?(?:([\d.]+)M)?(?:([\d.]+)S)?"/.exec(t);
    const duration = d ? Math.round((+d[1] || 0) * 3600 + (+d[2] || 0) * 60 + (+d[3] || 0)) : 0;
    return { format: "DASH", master: true, drm, height, duration, children: [], live: /type="dynamic"/.test(t) };
  }
  return null;
}

async function onPlaylistFound(tabId, tab, url, text, frameUrl) {
  // Yalnız bu tarayıcının gerçekten yaptığı bir isteğe ait listeler kabul edilir
  // (sayfa sahte bir mesajla listeye adres ekleyemesin).
  if (!recentRequests.has(url)) return;
  const info = analyzePlaylist(url, text);
  if (!info) return;
  await addMedia(tabId, {
    url,
    kind: "stream",
    ...info,
    type: info.format,
    size: -1,
    title: cleanTitle(tab?.title),
    fileName: cleanTitle(tab?.title) ?? nameFromUrl(url),
    referrer: frameUrl ?? tab?.url ?? null,
    time: Date.now(),
  });
}

function cleanTitle(title) {
  if (!title) return null;
  const t = title.replace(/^\(\d+\)\s*/, "").replace(/\s+-\s+YouTube$/, "").trim();
  return t || null;
}

// ---------------------------------------------------------------------------
// Uygulamayla iletişim

async function callApp(message) {
  try {
    const reply = await chrome.runtime.sendNativeMessage(HOST, message);
    return reply ?? { ok: false, error: "Uygulamadan yanıt gelmedi." };
  } catch (e) {
    const text = String(e?.message ?? e);
    if (/not found|forbidden|bulunamad/i.test(text)) {
      return {
        ok: false,
        notInstalled: true,
        error: "İndirici masaüstü uygulaması bulunamadı. Uygulamayı bir kez açın, sonra tekrar deneyin.",
      };
    }
    return { ok: false, error: text };
  }
}

/** İndirme anında, tarayıcının o adrese göndereceği başlıkların eşdeğeri. */
async function buildHeaders(url, referrer, kind) {
  const headers = { "User-Agent": navigator.userAgent };
  try {
    const cookies = await chrome.cookies.getAll({ url });
    if (cookies.length) headers.Cookie = cookies.map((c) => `${c.name}=${c.value}`).join("; ");
  } catch {}
  if (referrer && /^https?:/i.test(referrer)) {
    headers.Referer = referrer;
    // Akış oynatıcıları parçaları fetch/XHR ile ister; tarayıcı bunlara Origin ekler.
    if (kind === "stream") {
      try {
        const origin = new URL(referrer).origin;
        if (origin !== new URL(url).origin) headers.Origin = origin;
      } catch {}
    }
  }
  return headers;
}

/**
 * kind: "file" (doğrudan dosya), "stream" (HLS/DASH), "page" (sayfayı yt-dlp çözsün).
 * YouTube adresleri uygulama tarafında her zaman yt-dlp'ye gider.
 */
async function sendDownload({ url, referrer, fileName, headers, kind = "file", format }) {
  headers = headers ?? (await buildHeaders(url, referrer, kind));
  if (kind === "stream" && !format && /\.m3u8(\?|#|$)/i.test(url)) format = "HLS";
  const message = { type: "download", kind, url, fileName: fileName || null, headers };
  if (format) message.format = format;
  // yt-dlp'ye giden işlerde oturum çerezleri alan adı bilgisiyle gönderilir: Instagram gibi siteler
  // videoyu başka alt alan adlarından (i.instagram.com …) verir ve düz Cookie başlığı oralara gitmez.
  if (kind === "page" || (kind === "stream" && format !== "HLS")) {
    const cookies = await cookiesFor(url, referrer);
    if (cookies.length) message.cookies = cookies;
  }
  return callApp(message);
}

async function cookiesFor(...urls) {
  const seen = new Map();
  for (const u of urls) {
    if (!u || !/^https?:/i.test(u)) continue;
    let domain;
    try {
      // Sitenin tüm alt alan adlarının çerezleri (örn. instagram.com → www., i. …).
      domain = new URL(u).hostname.split(".").slice(-2).join(".");
    } catch {
      continue;
    }
    try {
      for (const c of await chrome.cookies.getAll({ domain })) {
        seen.set(`${c.domain}|${c.path}|${c.name}`, {
          domain: c.domain,
          hostOnly: c.hostOnly,
          path: c.path,
          secure: c.secure,
          httpOnly: c.httpOnly,
          expirationDate: c.expirationDate ?? 0,
          name: c.name,
          value: c.value,
        });
      }
    } catch {}
  }
  return [...seen.values()];
}

// ---------------------------------------------------------------------------
// Tarayıcı indirmelerini devralma

async function getSettings() {
  return { ...DEFAULT_SETTINGS, ...(await chrome.storage.local.get(DEFAULT_SETTINGS)) };
}

chrome.downloads.onCreated.addListener(async (item) => {
  const settings = await getSettings();
  // "Yalnız tarayıcı" modunda indirmeler tarayıcıda kalır.
  if (!settings.intercept || settings.browserOnly || item.state !== "in_progress") return;
  const url = item.finalUrl || item.url;
  if (!/^https?:/i.test(url)) return; // blob:, data: gibi adresler tarayıcıda kalır
  if (item.totalBytes > 0 && item.totalBytes < settings.minSizeKB * 1024) return;
  if (/^(text\/html|text\/xml|application\/json|application\/xml)/i.test(item.mime || "")) return;

  const result = await sendDownload({
    url,
    referrer: item.referrer,
    fileName: item.filename ? item.filename.split(/[\\/]/).pop() : null,
  });
  // Yalnız uygulama kabul ettiyse tarayıcınınkini iptal et; yoksa tarayıcı indirmeye devam eder.
  if (result.ok) {
    try {
      await chrome.downloads.cancel(item.id);
    } catch {}
    try {
      await chrome.downloads.erase({ id: item.id });
    } catch {}
  }
});

// ---------------------------------------------------------------------------
// Sağ tık menüsü

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.create({
    id: "indirici",
    title: "İndirici ile indir",
    contexts: ["link", "video", "audio", "image"],
  });
});

chrome.contextMenus.onClicked.addListener(async (info) => {
  // Sosyal ağ gönderisine giden bağlantı düz dosya değildir; sayfayı program çözer.
  const site = info.linkUrl ? indiriciSites.fromAddress(info.linkUrl) : null;
  const url = site ? site.url : info.mediaType && info.srcUrl ? info.srcUrl : info.linkUrl || info.srcUrl;
  if (!url || !/^https?:/i.test(url)) {
    notify(
      "Bu öğe doğrudan indirilemiyor",
      "Video bir akış olarak oynatılıyor. Araç çubuğundaki İndirici simgesine tıklayıp yakalanan dosyalara bakın."
    );
    return;
  }
  const kind = site ? "page" : STREAM_EXT.test(url) ? "stream" : "file";
  const result = await sendDownload({ url, kind, referrer: info.frameUrl || info.pageUrl });
  if (!result.ok) notify("İndirici", result.error);
});

function notify(title, message) {
  chrome.notifications.create({
    type: "basic",
    iconUrl: "icons/icon128.png",
    title,
    message: String(message ?? ""),
  });
}

// ---------------------------------------------------------------------------
// Tarayıcı modu: program olmadan indirme
//  • HLS akışları görünmeyen bir eklenti sayfasında (lite.js) indirilir.
//  • Doğrudan dosyalar tarayıcının kendi indiricisine bırakılır.
//  • YouTube, Instagram ve DASH için program gerekir (yt-dlp ve ffmpeg tarayıcıda çalışmaz).

const LITE_PAGE = "lite.html";
let liteDocPromise = null;

async function ensureLiteDoc() {
  const contexts = await chrome.runtime.getContexts({ contextTypes: ["OFFSCREEN_DOCUMENT"] });
  if (contexts.length) return;
  liteDocPromise ??= chrome.offscreen
    .createDocument({
      url: LITE_PAGE,
      reasons: ["BLOBS"],
      justification: "Akış parçalarını indirip tek dosyada birleştirmek için",
    })
    .finally(() => (liteDocPromise = null));
  await liteDocPromise;
}

async function liteJobs() {
  return (await chrome.storage.session.get({ liteJobs: {} })).liteJobs;
}

// İş kaydını değiştiren her şey bu sıradan geçer: aynı anda gelen ilerleme ve "bitti" mesajları
// birbirinin yazdığını ezmesin.
let liteQueue = Promise.resolve();

function mutateLiteJobs(fn) {
  const run = liteQueue.then(async () => {
    const jobs = await liteJobs();
    const result = await fn(jobs);
    await chrome.storage.session.set({ liteJobs: jobs });
    return result;
  });
  liteQueue = run.catch(() => {});
  return run;
}

function updateLiteJob(id, patch) {
  return mutateLiteJobs((jobs) => {
    if (!jobs[id] && !patch.create) return null;
    const { create, ...rest } = patch;
    jobs[id] = { ...(jobs[id] ?? {}), ...rest };
    return jobs[id];
  });
}

function safeFileName(name) {
  const clean = String(name ?? "")
    .replace(/[\\/:*?"<>|~\u0000-\u001f]/g, " ")
    .replace(/\s+/g, " ")
    .trim()
    .replace(/[. ]+$/, "")
    .slice(0, 150);
  return clean || "video";
}

async function startLite({ url, referrer, fileName }) {
  const id = crypto.randomUUID();
  const { liteRuleSeq = 0 } = await chrome.storage.session.get("liteRuleSeq");
  const ruleId = 1000 + ((liteRuleSeq + 1) % 100000);
  await chrome.storage.session.set({ liteRuleSeq: liteRuleSeq + 1 });
  const name = safeFileName((fileName || nameFromUrl(url) || "video").replace(/\.(m3u8|mp4|ts)$/i, ""));
  await updateLiteJob(id, {
    create: true,
    id,
    name,
    referrer: referrer ?? null,
    ruleId,
    status: "running",
    done: 0,
    count: 0,
    bytes: 0,
    total: -1,
    speed: 0,
    started: Date.now(),
  });
  await ensureLiteDoc();
  // Sayfa yeni açıldıysa dinleyicisi hazır olana dek birkaç kez denenir.
  for (let i = 0; i < 20; i++) {
    try {
      await chrome.runtime.sendMessage({ target: "lite", cmd: "start", job: { id, url, name, maxHeight: 1080 } });
      return { ok: true, lite: true, id };
    } catch {
      await new Promise((r) => setTimeout(r, 100));
    }
  }
  await updateLiteJob(id, { status: "failed", error: "Tarayıcı modu başlatılamadı." });
  return { ok: false, error: "Tarayıcı modu başlatılamadı." };
}

/** Sitenin istediği Referer/Origin, yalnız bu işin parça sunucularına ve yalnız bu eklentinin isteklerine eklenir. */
async function setLiteRule(id, hosts) {
  const job = (await liteJobs())[id];
  if (!job?.referrer || !hosts?.length) return;
  let origin;
  try {
    origin = new URL(job.referrer).origin;
  } catch {
    return;
  }
  await chrome.declarativeNetRequest.updateSessionRules({
    removeRuleIds: [job.ruleId],
    addRules: [
      {
        id: job.ruleId,
        priority: 1,
        action: {
          type: "modifyHeaders",
          requestHeaders: [
            { header: "referer", operation: "set", value: job.referrer },
            { header: "origin", operation: "set", value: origin },
          ],
        },
        condition: {
          initiatorDomains: [chrome.runtime.id],
          requestDomains: hosts.slice(0, 50),
          resourceTypes: ["xmlhttprequest", "other"],
        },
      },
    ],
  });
}

async function removeLiteRule(id) {
  const job = (await liteJobs())[id];
  if (job?.ruleId) await chrome.declarativeNetRequest.updateSessionRules({ removeRuleIds: [job.ruleId] }).catch(() => {});
}

async function onLiteDone(msg) {
  await removeLiteRule(msg.id);
  const downloadIds = [];
  for (const f of msg.files) {
    const downloadId = await chrome.downloads.download({
      url: f.url,
      filename: safeFileName(f.name.replace(/\.[^.]+$/, "")) + (/\.[^.]+$/.exec(f.name)?.[0] ?? ".ts"),
      conflictAction: "uniquify",
    });
    downloadIds.push(downloadId);
  }
  // Kayıt bitince geçici dosyalar silinir (bkz. downloads.onChanged).
  await updateLiteJob(msg.id, { status: "saving", downloadIds, pending: downloadIds.length, separateAudio: !!msg.separateAudio });
}

async function onLiteError(msg) {
  await removeLiteRule(msg.id);
  await updateLiteJob(msg.id, { status: msg.cancelled ? "cancelled" : "failed", error: msg.error, speed: 0 });
  if (!msg.cancelled) notify("İndirilemedi", msg.error);
  await closeLiteDocIfIdle();
}

chrome.downloads.onChanged.addListener(async (delta) => {
  const state = delta.state?.current;
  if (state !== "complete" && state !== "interrupted") return;
  const failed = state === "interrupted";
  const job = await mutateLiteJobs((jobs) => {
    const j = Object.values(jobs).find((x) => x.downloadIds?.includes(delta.id));
    if (!j) return null;
    j.pending = Math.max(0, (j.pending ?? 1) - 1);
    if (failed) {
      j.status = "failed";
      j.error = "Dosya kaydedilemedi.";
    } else if (j.pending === 0 && j.status !== "failed") {
      j.status = "done";
      j.speed = 0;
    }
    return { ...j };
  });
  if (!job) return;
  if (job.pending === 0 || failed) {
    try {
      await chrome.runtime.sendMessage({ target: "lite", cmd: "cleanup", id: job.id });
    } catch {}
    if (!failed) {
      notify(
        "İndirme tamamlandı",
        job.separateAudio
          ? `${job.name}: görüntü ve ses ayrı dosyalar olarak kaydedildi. Tek dosya için İndirici programını kullanın.`
          : job.name
      );
    }
    await closeLiteDocIfIdle();
  }
});

async function closeLiteDocIfIdle() {
  const jobs = Object.values(await liteJobs());
  if (jobs.some((j) => j.status === "running" || j.status === "saving")) return;
  try {
    await chrome.offscreen.closeDocument();
  } catch {}
}

/** Program kapalıyken/yokken ya da "yalnız tarayıcı" seçiliyken. */
async function downloadInBrowser({ url, kind, format, referrer, fileName }) {
  const isHls = kind === "stream" && (format === "HLS" || (!format && /\.m3u8(\?|#|$)/i.test(url)));
  if (isHls) return startLite({ url, referrer, fileName });
  if (kind === "file") {
    try {
      await chrome.downloads.download({ url, ...(fileName ? { filename: safeFileName(fileName) } : {}) });
      return { ok: true, lite: true };
    } catch (e) {
      return { ok: false, error: String(e?.message ?? e) };
    }
  }
  if (kind === "stream") return { ok: false, error: "DASH akışları için İndirici programı gerekiyor." };
  return { ok: false, error: "YouTube, sosyal ağ ve sayfa indirmeleri için İndirici programı gerekiyor." };
}

// ---------------------------------------------------------------------------
// İçerik betiği ve açılır pencere mesajları

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (msg?.target === "lite") return; // görünmeyen indirme sayfasına giden mesaj
  (async () => {
    const tabId = msg.tabId ?? sender.tab?.id;
    switch (msg.cmd) {
      case "getMedia":
        return publicList(await getMedia(tabId));
      case "download": {
        const known = (await getMedia(tabId)).find((m) => m.url === msg.url);
        if (known?.drm) return { ok: false, error: "Bu video DRM ile korunuyor; indirilemez." };
        const kind = msg.kind ?? known?.kind ?? "file";
        const request = {
          url: msg.url,
          kind: kind === "youtube" ? "page" : kind,
          // Videonun oynatıldığı çerçeve (gömülü oynatıcı) sayfanın kendisinden daha doğru bir Referer'dır.
          referrer: known?.referrer ?? msg.referrer ?? sender.url ?? sender.tab?.url,
          fileName: msg.fileName ?? known?.fileName,
          format: known?.format,
        };
        if ((await getSettings()).browserOnly) return downloadInBrowser(request);
        const result = await sendDownload(request);
        // Program kurulu değilse: yapılabiliyorsa tarayıcıda indir.
        if (!result.ok && result.notInstalled) {
          const lite = await downloadInBrowser(request);
          if (lite.ok) return lite;
        }
        return result;
      }
      case "liteRule":
        await setLiteRule(msg.id, msg.hosts);
        return { ok: true };
      case "liteProgress": {
        const { cmd, ...data } = msg;
        await updateLiteJob(msg.id, data);
        return { ok: true };
      }
      case "liteDone":
        await onLiteDone(msg);
        return { ok: true };
      case "liteError":
        await onLiteError(msg);
        return { ok: true };
      case "liteCancel":
        try {
          await chrome.runtime.sendMessage({ target: "lite", cmd: "cancel", id: msg.id });
        } catch {
          await updateLiteJob(msg.id, { status: "cancelled", error: "İptal edildi." });
        }
        return { ok: true };
      case "liteClear":
        await mutateLiteJobs((jobs) => {
          for (const [id, j] of Object.entries(jobs)) if (j.status !== "running" && j.status !== "saving") delete jobs[id];
        });
        return { ok: true };
      case "liteList": {
        // Görünmeyen sayfa bir şekilde kapandıysa yarım işler "yarıda kaldı" olarak gösterilir.
        const alive = (await chrome.runtime.getContexts({ contextTypes: ["OFFSCREEN_DOCUMENT"] })).length > 0;
        return mutateLiteJobs((jobs) => {
          for (const j of Object.values(jobs)) {
            if (j.status === "running" && !alive && Date.now() - j.started > 5000) {
              j.status = "failed";
              j.error = "İndirme yarıda kaldı.";
            }
          }
          return { ...jobs };
        });
      }
      case "playlist":
        if (typeof msg.url === "string" && typeof msg.text === "string" && sender.tab) {
          await onPlaylistFound(sender.tab.id, sender.tab, msg.url, msg.text, sender.url);
        }
        return { ok: true };
      case "status":
        return callApp({ type: "ping" });
      case "getSettings":
        return getSettings();
      case "setSettings":
        await chrome.storage.local.set(msg.settings);
        return getSettings();
      default:
        return { ok: false, error: "Bilinmeyen komut" };
    }
  })().then(sendResponse, (e) => sendResponse({ ok: false, error: String(e) }));
  return true; // yanıt eşzamansız
});

chrome.action.setBadgeBackgroundColor({ color: "#2563eb" });
