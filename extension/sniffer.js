// İndirici — oynatma listesi algılayıcı (sayfanın kendi ortamında, "MAIN world" çalışır).
// Film siteleri akış dosyasını çoğu zaman gizler: adres .m3u8 ile bitmez (hatta .jpg/.png gibi görünür)
// ve içerik türü yanlış bildirilir. Bu yüzden adrese değil İÇERİĞE bakılır:
//   HLS oynatma listesi "#EXTM3U" ile başlar, DASH listesi "<MPD" içerir.
// Yalnız yanıtların ilk baytlarına bakılır; video parçaları okunmaz.
(() => {
  if (window.__indiriciSniffer) return;
  Object.defineProperty(window, "__indiriciSniffer", { value: true });

  const TAG = "indirici-playlist-v1";
  const MAX_TEXT = 512 * 1024;
  const reported = new Set();

  function looksLikePlaylist(head) {
    const t = head.trimStart();
    return t.startsWith("#EXTM3U") || /<MPD[\s>]/.test(t.slice(0, 4096));
  }

  function absolute(url) {
    try {
      return new URL(url, location.href).href;
    } catch {
      return null;
    }
  }

  function report(url, text) {
    url = absolute(url);
    if (!url || !/^https?:/i.test(url) || reported.has(url)) return;
    reported.add(url);
    window.postMessage({ [TAG]: true, url, text: text.slice(0, MAX_TEXT) }, location.origin === "null" ? "*" : location.origin);
  }

  // ---- fetch ----
  const originalFetch = window.fetch;
  if (typeof originalFetch === "function") {
    window.fetch = function (...args) {
      const promise = originalFetch.apply(this, args);
      promise.then((response) => inspectResponse(response).catch(() => {}), () => {});
      return promise;
    };
  }

  // Oynatma listesi olamayacak ve en sık gelen yanıtlar hiç açılmaz (işlemci tasarrufu).
  const SKIP_TYPES = /^(video|audio|font)\/|json|javascript|ecmascript|text\/(html|css|event-stream)|protobuf|grpc|wasm/i;
  const SKIP_URL = /\.(ts|m4s|m4f|aac|js|css|woff2?)(?:$|[?#])/i;

  async function inspectResponse(response) {
    if (!response || !response.ok || !response.body || response.type === "opaque") return;
    const type = response.headers.get("content-type") || "";
    if (SKIP_TYPES.test(type) || SKIP_URL.test(response.url)) return;
    const length = Number(response.headers.get("content-length") || 0);
    if (length > 2 * 1024 * 1024) return; // listeler küçüktür

    const reader = response.clone().body.getReader();
    const decoder = new TextDecoder();
    const first = await reader.read();
    if (first.done) return;
    let text = decoder.decode(first.value, { stream: true });
    if (!looksLikePlaylist(text.slice(0, 4096))) {
      reader.cancel().catch(() => {});
      return;
    }
    while (text.length < MAX_TEXT) {
      const { done, value } = await reader.read();
      if (done) break;
      text += decoder.decode(value, { stream: true });
    }
    reader.cancel().catch(() => {});
    report(response.url, text);
  }

  // ---- XMLHttpRequest (hls.js, video.js gibi oynatıcılar) ----
  const proto = XMLHttpRequest.prototype;
  const originalOpen = proto.open;
  const originalSend = proto.send;

  proto.open = function (method, url, ...rest) {
    this.__indiriciUrl = url;
    return originalOpen.call(this, method, url, ...rest);
  };

  proto.send = function (...args) {
    this.addEventListener("load", function () {
      try {
        if (this.status < 200 || this.status >= 300) return;
        const url = this.responseURL || this.__indiriciUrl;
        if (SKIP_URL.test(url) || SKIP_TYPES.test(this.getResponseHeader("content-type") || "")) return;
        const rt = this.responseType;
        if (rt === "" || rt === "text") {
          const text = this.responseText;
          if (looksLikePlaylist(text.slice(0, 4096))) report(url, text);
        } else if (rt === "arraybuffer" && this.response) {
          const buffer = this.response;
          const head = new TextDecoder().decode(new Uint8Array(buffer, 0, Math.min(buffer.byteLength, 4096)));
          if (looksLikePlaylist(head)) {
            report(url, new TextDecoder().decode(new Uint8Array(buffer, 0, Math.min(buffer.byteLength, MAX_TEXT))));
          }
        }
      } catch {
        // Sayfanın isteğini asla bozma.
      }
    });
    return originalSend.apply(this, args);
  };
})();
