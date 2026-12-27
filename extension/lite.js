// İndirici — tarayıcı modu (programsız HLS indirme).
// Eklentinin görünmeyen "offscreen" sayfasında çalışır:
//  • .m3u8 listesini okur (adı/türü ne olursa olsun içeriğe bakar), en yüksek kaliteyi seçer.
//  • Parçaları paralel indirir, AES-128 şifresini tarayıcının kendi şifre çözücüsüyle (WebCrypto) çözer.
//  • Sırayla tarayıcının özel disk alanına (OPFS) yazar: büyük filmler belleği doldurmaz.
//  • Bitince dosyayı arka plana verir; arka plan tarayıcının indirme sistemiyle İndirilenler'e kaydeder.
// DRM korumalı akışlar (SAMPLE-AES, Widevine, FairPlay, PlayReady) indirilmez.

const PARALLEL = 6;
const MAX_RETRIES = 6;

// ---------------------------------------------------------------------------
// Oynatma listesi okuyucu

function hlsAttributes(text) {
  const result = {};
  const re = /([A-Z0-9-]+)=("[^"]*"|[^,]*)/g;
  let m;
  while ((m = re.exec(text))) result[m[1]] = m[2].replace(/^"|"$/g, "");
  return result;
}

function hlsLines(text) {
  return text.split("\n").map((l) => l.trim()).filter(Boolean);
}

function isPlaylist(text) {
  return /^﻿?\s*#EXTM3U/.test(text);
}

function isMaster(text) {
  return text.includes("#EXT-X-STREAM-INF");
}

function parseMaster(text, base) {
  const variants = [];
  const renditions = [];
  let pending = null;
  for (const line of hlsLines(text)) {
    if (line.startsWith("#EXT-X-STREAM-INF:")) {
      pending = hlsAttributes(line.slice(18));
    } else if (line.startsWith("#EXT-X-MEDIA:")) {
      const a = hlsAttributes(line.slice(13));
      renditions.push({
        type: a.TYPE ?? "",
        group: a["GROUP-ID"] ?? "",
        uri: a.URI ? new URL(a.URI, base).href : null,
        isDefault: a.DEFAULT === "YES",
      });
    } else if (!line.startsWith("#") && pending) {
      const height = Number(/x(\d+)/.exec(pending.RESOLUTION ?? "")?.[1] ?? 0);
      variants.push({
        uri: new URL(line, base).href,
        bandwidth: Number(pending.BANDWIDTH ?? 0),
        height,
        audio: pending.AUDIO ?? null,
      });
      pending = null;
    }
  }
  return { variants, renditions };
}

function parseIv(value) {
  const hex = value.replace(/^0x/i, "").padStart(32, "0");
  if (!/^[0-9a-f]{32}$/i.test(hex)) return null;
  return Uint8Array.from(hex.match(/../g), (b) => parseInt(b, 16));
}

function parseRange(value) {
  const [len, off] = value.replace(/"/g, "").split("@");
  return { len: Number(len), off: off === undefined ? null : Number(off) };
}

function parseMedia(text, base) {
  const playlist = { segments: [], maps: [], drm: false, ended: false };
  let sequence = 0;
  let key = null;
  let mapIndex = -1;
  let range = null;
  const lastEnd = new Map();
  for (const line of hlsLines(text)) {
    if (line.startsWith("#EXT-X-MEDIA-SEQUENCE:")) {
      sequence = Number(line.slice(22)) || 0;
    } else if (line.startsWith("#EXT-X-KEY:") || line.startsWith("#EXT-X-SESSION-KEY:")) {
      const a = hlsAttributes(line.slice(line.indexOf(":") + 1));
      const method = a.METHOD ?? "NONE";
      const format = a.KEYFORMAT ?? "identity";
      if (method === "NONE") key = null;
      else if (method === "AES-128" && format === "identity" && a.URI)
        key = { uri: new URL(a.URI, base).href, iv: a.IV ? parseIv(a.IV) : null };
      else playlist.drm = true;
    } else if (line.startsWith("#EXT-X-MAP:")) {
      const a = hlsAttributes(line.slice(11));
      if (a.URI) {
        const r = a.BYTERANGE ? parseRange(a.BYTERANGE) : null;
        playlist.maps.push({ uri: new URL(a.URI, base).href, start: r ? r.off ?? 0 : null, len: r ? r.len : null });
        mapIndex = playlist.maps.length - 1;
      }
    } else if (line.startsWith("#EXT-X-BYTERANGE:")) {
      range = parseRange(line.slice(17));
    } else if (line.startsWith("#EXT-X-ENDLIST")) {
      playlist.ended = true;
    } else if (!line.startsWith("#")) {
      const uri = new URL(line, base).href;
      let start = null;
      let len = null;
      if (range) {
        len = range.len;
        start = range.off ?? lastEnd.get(uri) ?? 0;
        lastEnd.set(uri, start + len);
      }
      playlist.segments.push({ uri, start, len, key, sequence, map: mapIndex });
      sequence++;
      range = null;
    }
  }
  return playlist;
}

/** En yüksek kalite; maxHeight verilirse onu aşmayan en iyisi (hiçbiri sığmazsa en küçüğü). */
function bestVariant(variants, maxHeight = 0) {
  let list = [...variants];
  if (maxHeight > 0) {
    const fitting = list.filter((v) => !v.height || v.height <= maxHeight);
    if (!fitting.length) return list.sort((a, b) => a.height - b.height || b.bandwidth - a.bandwidth)[0];
    list = fitting;
  }
  return list.sort((a, b) => b.height - a.height || b.bandwidth - a.bandwidth)[0];
}

/** Sıra numarasından IV (HLS standardı: 16 baytlık büyük-sonlu sayı). */
function sequenceIv(sequence) {
  const iv = new Uint8Array(16);
  let n = BigInt(sequence);
  for (let i = 15; i >= 8 && n > 0n; i--, n >>= 8n) iv[i] = Number(n & 0xffn);
  return iv;
}

/** Parçanın başına eklenmiş sahte resim başlığını atar (MPEG-TS paketleri 0x47 ile başlar, 188 bayt). */
function stripFakeHeader(data) {
  if (data.length < 188 * 3 || (data[0] === 0x47 && data[188] === 0x47)) return data;
  const limit = Math.min(data.length - 188 * 2, 64 * 1024);
  for (let i = 1; i < limit; i++) {
    if (data[i] === 0x47 && data[i + 188] === 0x47 && data[i + 376] === 0x47) return data.subarray(i);
  }
  return data;
}

// ---------------------------------------------------------------------------
// İndirme

const sleep = (ms, signal) =>
  new Promise((resolve, reject) => {
    const t = setTimeout(resolve, ms);
    signal?.addEventListener("abort", () => {
      clearTimeout(t);
      reject(signal.reason);
    }, { once: true });
  });

class HttpError extends Error {
  constructor(status) {
    super(`HTTP ${status}`);
    this.status = status;
  }
}

async function fetchBytes(url, start, len, signal) {
  for (let attempt = 1; ; attempt++) {
    try {
      const headers = {};
      if (start != null && len != null) headers.Range = `bytes=${start}-${start + len - 1}`;
      const r = await fetch(url, { headers, credentials: "include", cache: "no-store", signal });
      if (!r.ok) throw new HttpError(r.status);
      return new Uint8Array(await r.arrayBuffer());
    } catch (e) {
      if (signal?.aborted) throw e;
      const transient = !(e instanceof HttpError) || e.status === 408 || e.status === 429 || e.status >= 500;
      if (!transient || attempt >= MAX_RETRIES) throw e;
      await sleep(Math.min(20000, 1000 * 2 ** (attempt - 1)), signal);
    }
  }
}

async function fetchText(url, signal) {
  return new TextDecoder().decode(await fetchBytes(url, null, null, signal));
}

const jobs = new Map(); // id -> { abort, urls: [], files: [] }

async function runJob(job) {
  const abort = new AbortController();
  const signal = abort.signal;
  const state = { abort, urls: [], files: [] };
  jobs.set(job.id, state);
  const keys = new Map();
  const progress = { done: 0, count: 0, bytes: 0, received: 0 };
  let lastReceived = 0;
  const timer = setInterval(() => {
    const speed = progress.received - lastReceived;
    lastReceived = progress.received;
    const total = progress.done > 0 ? Math.round((progress.bytes / progress.done) * progress.count) : -1;
    report("liteProgress", { id: job.id, done: progress.done, count: progress.count, bytes: progress.bytes, total, speed });
  }, 1000);

  try {
    // 1) Liste ve kalite
    await setRule(job, [new URL(job.url).hostname]);
    let text = await fetchText(job.url, signal);
    if (!isPlaylist(text)) throw new Error("Bu bağlantı bir HLS oynatma listesi değil.");
    let videoUrl = job.url;
    let audioUrl = null;
    if (isMaster(text)) {
      if (/#EXT-X-SESSION-KEY:[^\n]*(METHOD=SAMPLE-AES|KEYFORMAT="(?!identity")[^"]*")/.test(text)) throw drmError();
      const { variants, renditions } = parseMaster(text, job.url);
      if (!variants.length) throw new Error("Oynatma listesinde video bulunamadı.");
      const best = bestVariant(variants, job.maxHeight ?? 1080);
      videoUrl = best.uri;
      if (best.audio) {
        const audios = renditions.filter((r) => r.type === "AUDIO" && r.group === best.audio && r.uri);
        audioUrl = (audios.find((r) => r.isDefault) ?? audios[0])?.uri ?? null;
      }
      text = await fetchText(videoUrl, signal);
    }
    const tracks = [{ name: "video", playlist: parseMedia(text, videoUrl) }];
    if (audioUrl) {
      const audio = parseMedia(await fetchText(audioUrl, signal), audioUrl);
      if (audio.segments.length) tracks.push({ name: "audio", playlist: audio });
    }
    if (tracks.some((t) => t.playlist.drm)) throw drmError();
    if (!tracks[0].playlist.segments.length) throw new Error("Oynatma listesi boş.");

    // Parçaların bulunduğu tüm sunuculara sayfanın Referer'ı gönderilsin.
    const hosts = new Set([new URL(job.url).hostname]);
    for (const t of tracks) {
      for (const s of t.playlist.segments) {
        hosts.add(new URL(s.uri).hostname);
        if (s.key) hosts.add(new URL(s.key.uri).hostname);
      }
      for (const m of t.playlist.maps) hosts.add(new URL(m.uri).hostname);
    }
    await setRule(job, [...hosts]);
    progress.count = tracks.reduce((n, t) => n + t.playlist.segments.length, 0);

    // 2) Parçalar
    const root = await navigator.storage.getDirectory();
    for (const track of tracks) {
      const ext = track.playlist.maps.length ? "mp4" : "ts";
      const opfsName = `${job.id}-${track.name}.${ext}`;
      const handle = await root.getFileHandle(opfsName, { create: true });
      const writable = await handle.createWritable();
      try {
        await downloadTrack(track.playlist, writable, keys, progress, signal);
        await writable.close();
      } catch (e) {
        try {
          await writable.abort();
        } catch {}
        throw e;
      }
      // Türü belirtilmezse tarayıcı dosyayı metin sanıp ".txt" adı verebilir. (Blob, diskteki dosyayı
      // kopyalamadan sarar; bellek kullanımı artmaz.)
      const file = await handle.getFile();
      const type = ext === "mp4" ? (track.name === "audio" ? "audio/mp4" : "video/mp4") : "video/mp2t";
      const url = URL.createObjectURL(new Blob([file], { type }));
      state.urls.push(url);
      state.files.push(opfsName);
      const suffix = tracks.length > 1 && track.name === "audio" ? " (ses)" : "";
      const name = `${job.name || "video"}${suffix}.${ext === "mp4" && track.name === "audio" ? "m4a" : ext}`;
      track.result = { url, name, size: file.size };
    }

    clearInterval(timer);
    report("liteProgress", { id: job.id, done: progress.done, count: progress.count, bytes: progress.bytes, total: progress.bytes, speed: 0 });
    report("liteDone", { id: job.id, files: tracks.map((t) => t.result), separateAudio: tracks.length > 1 });
  } catch (e) {
    clearInterval(timer);
    const cancelled = !!state.cancelled;
    abort.abort(); // süren parça istekleri de dursun
    await cleanup(job.id);
    report("liteError", { id: job.id, cancelled, error: cancelled ? "İptal edildi." : describe(e) });
  }
}

/** Parçalar paralel indirilir ama dosyaya sırayla yazılır; bekleme penceresi sınırlı (bellek de sınırlı). */
async function downloadTrack(playlist, writable, keys, progress, signal) {
  const segments = playlist.segments;
  const fmp4 = playlist.maps.length > 0;
  const pending = new Map();
  let next = 0;
  let issued = 0;
  let lastMap = -1;
  try {
    while (next < segments.length) {
      while (issued < segments.length && issued < next + PARALLEL) {
        const p = fetchSegment(segments[issued], fmp4, keys, progress, signal);
        p.catch(() => {}); // sırası gelince ele alınır
        pending.set(issued++, p);
      }
      const data = await pending.get(next);
      pending.delete(next);
      const seg = segments[next];
      if (seg.map >= 0 && seg.map !== lastMap) {
        const map = playlist.maps[seg.map];
        await writable.write(await fetchBytes(map.uri, map.start, map.len, signal));
        lastMap = seg.map;
      }
      await writable.write(data);
      progress.bytes += data.length;
      progress.done++;
      next++;
    }
  } finally {
    pending.clear();
  }
}

async function fetchSegment(seg, fmp4, keys, progress, signal) {
  let data = await fetchBytes(seg.uri, seg.start, seg.len, signal);
  progress.received += data.length;
  if (seg.key) data = await decrypt(data, seg, keys, signal);
  if (!fmp4) data = stripFakeHeader(data);
  return data;
}

async function decrypt(data, seg, keys, signal) {
  let key = keys.get(seg.key.uri);
  if (!key) {
    key = fetchBytes(seg.key.uri, null, null, signal).then((bytes) => {
      if (bytes.length !== 16) throw new Error("Şifre anahtarı geçersiz.");
      return crypto.subtle.importKey("raw", bytes, "AES-CBC", false, ["decrypt"]);
    });
    keys.set(seg.key.uri, key);
    key.catch(() => keys.delete(seg.key.uri));
  }
  const iv = seg.key.iv ?? sequenceIv(seg.sequence);
  return new Uint8Array(await crypto.subtle.decrypt({ name: "AES-CBC", iv }, await key, data));
}

function drmError() {
  return new Error("Bu video DRM ile korunuyor; indirilemez.");
}

function describe(e) {
  if (e instanceof HttpError) {
    if (e.status === 403) return "Erişim reddedildi (403). Sayfayı yenileyip videoyu tekrar oynatın, sonra yeniden deneyin.";
    if (e.status === 404) return "Akış bulunamadı (404). Bağlantının süresi dolmuş olabilir.";
    return `Sunucu hatası (${e.status}).`;
  }
  if (e?.name === "AbortError") return "İptal edildi.";
  if (e?.name === "OperationError") return "Parça şifresi çözülemedi.";
  if (e?.name === "QuotaExceededError") return "Diskte yeterli yer yok.";
  if (e instanceof TypeError) return "Bağlantı hatası: " + e.message;
  return String(e?.message ?? e);
}

async function cleanup(id) {
  const state = jobs.get(id);
  jobs.delete(id);
  for (const url of state?.urls ?? []) URL.revokeObjectURL(url);
  const root = await navigator.storage.getDirectory();
  for await (const name of root.keys()) {
    if (name.startsWith(id)) {
      try {
        await root.removeEntry(name);
      } catch {}
    }
  }
}

function report(cmd, data) {
  chrome.runtime.sendMessage({ cmd, ...data }).catch(() => {});
}

function setRule(job, hosts) {
  return chrome.runtime.sendMessage({ cmd: "liteRule", id: job.id, hosts }).catch(() => {});
}

// ---------------------------------------------------------------------------

if (typeof chrome !== "undefined" && chrome.runtime?.onMessage) {
  chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
    if (msg?.target !== "lite") return;
    if (msg.cmd === "start") {
      if (!jobs.has(msg.job.id)) runJob(msg.job);
      sendResponse({ ok: true });
    } else if (msg.cmd === "cancel") {
      const state = jobs.get(msg.id);
      if (state) {
        state.cancelled = true;
        state.abort.abort();
      }
      sendResponse({ ok: true });
    } else if (msg.cmd === "cleanup") {
      cleanup(msg.id).then(() => sendResponse({ ok: true }));
      return true;
    } else if (msg.cmd === "busy") {
      sendResponse({ busy: jobs.size > 0 });
    }
  });
}
