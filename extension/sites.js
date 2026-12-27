// İndirici — videosu sayfa adresinden (yt-dlp ile) indirilen siteler.
// Bu sitelerde görüntü ve ses çoğu zaman ayrı parçalar halinde gelir; yakalanan parçalar tek başına işe yaramaz.
// Onun yerine videonun ait olduğu gönderinin kalıcı adresi programa verilir.
// content.js, popup.js ve background.js aynı kuralları buradan kullanır. Yeni site eklemek için önce buraya bakın
// (elle eklenen bağlantılar için de src\Indirici.Core\StreamDownloadTask.cs → UrlHelper).
globalThis.indiriciSites = (() => {
  const onHost = (host, ...domains) => domains.some((d) => host === d || host.endsWith("." + d));

  // Adresten tanınan siteler: match(u) kalıcı adresi ya da null döndürür.
  // own(video) varsa videonun gönderisini sayfadaki işaretlerden bulur (akışta adres çubuğu işe yaramaz).
  const SITES = [
    {
      type: "Instagram",
      hosts: ["instagram.com"],
      match(u) {
        const m = /^\/(?:[\w.]+\/)?(p|reel|reels|tv)\/([\w-]+)/.exec(u.pathname);
        // /reels/audio/… bir ses sayfasıdır, video değil.
        if (m && m[2] !== "audio") return `https://www.instagram.com/${m[1] === "reels" ? "reel" : m[1]}/${m[2]}/`;
        // Hikâye: numara şart, yoksa hangisinin istendiği bilinemez. Öne çıkanlar (highlights) tek video değildir.
        const s = /^\/stories\/([\w.]+)\/(\d+)/.exec(u.pathname);
        return s && s[1] !== "highlights" ? `https://www.instagram.com/stories/${s[1]}/${s[2]}/` : null;
      },
      post: "article, [role='dialog']",
    },
    {
      type: "Facebook",
      hosts: ["facebook.com", "fb.watch"],
      match(u) {
        const path = u.pathname;
        if (u.hostname === "fb.watch") return path.length > 1 ? `https://fb.watch${path}` : null;
        const v = u.searchParams.get("v");
        if (/^\/(watch\/?|watch\/live\/?|video\.php|video\/video\.php)$/.test(path) && /^\d+$/.test(v ?? "")) return fbVideo(v);
        let m = /^\/reel\/(\d+)/.exec(path);
        if (m) return `https://www.facebook.com/reel/${m[1]}`;
        m = /^\/[^/]+\/videos\/(?:[^/]+\/)*(\d+)\/?$/.exec(path);
        if (m) return fbVideo(m[1]);
        m = /^\/share\/(v|r)\/([\w-]+)/.exec(path);
        if (m) return `https://www.facebook.com/share/${m[1]}/${m[2]}/`;
        return /^\/(groups\/[^/]+\/(posts|permalink)|[^/]+\/posts)\/[^/]+/.test(path) ? `https://www.facebook.com${path}` : null;
      },
      // Facebook oynatıcısı video numarasını çevresindeki kutuya yazar.
      own: (video) => {
        const id = attr(video, "data-video-id");
        return /^\d+$/.test(id ?? "") ? fbVideo(id) : null;
      },
      post: "[role='article'], [aria-posinset], [role='dialog']",
      nearFirst: true,
    },
    {
      type: "X",
      hosts: ["x.com", "twitter.com"],
      match(u) {
        const m = /^\/(\w+)\/status(?:es)?\/(\d+)/.exec(u.pathname) ?? /^\/(i)\/(?:web\/)?status\/(\d+)/.exec(u.pathname);
        return m ? `https://x.com/${m[1]}/status/${m[2]}` : null;
      },
      post: "article",
      nearFirst: true, // gönderi sayfasında yanıtların da videosu olabilir
    },
    {
      type: "TikTok",
      hosts: ["tiktok.com"],
      match(u) {
        const m = /^\/@([\w.-]*)\/video\/(\d+)/.exec(u.pathname);
        if (m) return tikTok(m[1], m[2]);
        if (/^v[mt]\./.test(u.hostname) && u.pathname.length > 1) return `https://${u.hostname}${u.pathname}`;
        return /^\/t\/\w+/.test(u.pathname) ? `https://www.tiktok.com${u.pathname}` : null;
      },
      // Akıştaki oynatıcı kutusunun adı video numarasıyla biter: xgwrapper-0-7234567890123456789
      own: (video) => {
        const m = /-(\d{15,})$/.exec(video.closest("[id^='xgwrapper-']")?.id ?? "");
        return m ? tikTok("", m[1]) : null;
      },
      post: "article, [data-e2e='recommend-list-item-container']",
    },
    {
      type: "Reddit",
      hosts: ["reddit.com", "v.redd.it"],
      match(u) {
        if (u.hostname === "v.redd.it") return /^\/\w+/.test(u.pathname) ? `https://v.redd.it/${u.pathname.split("/")[1]}` : null;
        let m = /^\/(r|user)\/([\w-]+)\/comments\/(\w+)/.exec(u.pathname);
        if (m) return `https://www.reddit.com/${m[1]}/${m[2]}/comments/${m[3]}/`;
        m = /^\/(r|user)\/([\w-]+)\/s\/(\w+)/.exec(u.pathname);
        return m ? `https://www.reddit.com/${m[1]}/${m[2]}/s/${m[3]}` : null;
      },
      own: (video) => near(video.closest("shreddit-post")?.getAttribute("permalink"), "https://www.reddit.com/"),
      post: "shreddit-post, article",
    },
    {
      type: "Pinterest",
      hosts: ["pinterest.com", "pinterest.co.uk", "pinterest.de", "pinterest.fr", "pinterest.es", "pinterest.it", "pin.it"],
      match(u) {
        if (u.hostname === "pin.it") return u.pathname.length > 1 ? `https://pin.it${u.pathname}` : null;
        const m = /^\/pin\/(?:[\w-]+--)?(\d+)/.exec(u.pathname);
        return m ? `https://www.pinterest.com/pin/${m[1]}/` : null;
      },
      own: (video) => {
        const id = attr(video, "data-test-pin-id");
        return /^\d+$/.test(id ?? "") ? `https://www.pinterest.com/pin/${id}/` : null;
      },
      post: "[data-test-id='pin']",
    },
    {
      type: "LinkedIn",
      hosts: ["linkedin.com"],
      match(u) {
        const m = /^\/posts\/[^/]+-\d+-\w{4}/.exec(u.pathname) ?? /^\/feed\/update\/urn:li:(?:activity|ugcPost):\d+/.exec(decode(u.pathname));
        return m ? `https://www.linkedin.com${m[0]}${m[0].startsWith("/feed") ? "/" : ""}` : null;
      },
      own: (video) => {
        const m = /^urn:li:activity:\d+$/.exec(attr(video, "data-urn") ?? attr(video, "data-id") ?? "");
        return m ? `https://www.linkedin.com/feed/update/${m[0]}/` : null;
      },
      post: "article, [data-urn]",
    },
    {
      type: "Twitch",
      hosts: ["twitch.tv"],
      match(u) {
        if (u.hostname === "clips.twitch.tv") return /^\/[\w-]+$/.test(u.pathname) && u.pathname !== "/embed" ? `https://clips.twitch.tv${u.pathname}` : null;
        const m = /^\/(\w+\/clip\/[\w-]+|videos\/\d+)/.exec(u.pathname);
        return m ? `https://www.twitch.tv/${m[1]}` : null;
      },
    },
    {
      type: "Tumblr",
      hosts: ["tumblr.com"],
      match(u) {
        const m = /^(www\.)?tumblr\.com$/.test(u.hostname) ? /^\/[\w-]+\/\d{8,}/.exec(u.pathname) : /^\/post\/\d+/.exec(u.pathname);
        return m ? `https://${u.hostname}${m[0]}` : null;
      },
      post: "article",
      nearFirst: true,
    },
    simple("Dailymotion", ["dailymotion.com", "dai.ly"], /^\/(?:video\/)?x\w{4,}$/),
    simple("VK", ["vk.com", "vkvideo.ru"], /^\/(?:video|clip)-?\d+_\d+/),
    simple("Streamable", ["streamable.com"], /^\/(?=\w*\d)\w{4,8}$/),
    simple("Rumble", ["rumble.com"], /^\/v\w+-[^/]+\.html$/),
    simple("9GAG", ["9gag.com"], /^\/gag\/\w+/, "article"),
    simple("TED", ["ted.com"], /^\/talks\/\w+/),
    simple("Bilibili", ["bilibili.com"], /^\/video\/(?:BV|av)\w+/i),
  ];

  function simple(type, hosts, path, post) {
    return { type, hosts, post, match: (u) => (path.exec(u.pathname) ? `https://${u.hostname}${path.exec(u.pathname)[0]}` : null) };
  }

  const fbVideo = (id) => `https://www.facebook.com/watch/?v=${id}`;
  const tikTok = (user, id) => `https://www.tiktok.com/@${user || "_"}/video/${id}`; // kullanıcı adı bilinmese de numara yeter
  const attr = (el, name) => el.closest(`[${name}]`)?.getAttribute(name) ?? null;

  function decode(text) {
    try {
      return decodeURIComponent(text);
    } catch {
      return text;
    }
  }

  function parse(href) {
    try {
      const u = new URL(href);
      const site = /^https?:$/.test(u.protocol) ? SITES.find((s) => onHost(u.hostname, ...s.hosts)) : null;
      return site ? { u, site } : null;
    } catch {
      return null;
    }
  }

  /** Bağlantı (göreli olabilir) bir video gönderisine gidiyorsa kalıcı adresi. */
  function near(link, base) {
    if (!link) return null;
    try {
      return fromAddress(new URL(link, base).href)?.url ?? null;
    } catch {
      return null;
    }
  }

  /** Adres tek bir videonun sayfasıysa { url, type }, değilse null. */
  function fromAddress(href) {
    const p = parse(href);
    const url = p?.site.match(p.u);
    return url ? { url, type: p.site.type } : null;
  }

  /** Sayfadaki bir videonun ait olduğu gönderi. */
  function fromVideo(video, href) {
    const p = parse(href);
    if (!p) return null;
    const { site, u } = p;
    const url =
      site.own?.(video) ??
      (site.nearFirst ? around(video, href, site) ?? site.match(u) : site.match(u) ?? around(video, href, site));
    return url ? { url, type: site.type } : null;
  }

  /**
   * Yakından uzağa doğru kutulara bakılır; gönderinin sınırında durulur ki komşu gönderinin adresi alınmasın. Sınırı bilinmeyen sitede hiç aranmaz.
   */
  function around(video, href, site) {
    if (!site.post || !video.closest(site.post)) return null;
    for (let box = video.parentElement; box; box = box.parentElement) {
      for (const a of box.querySelectorAll("a[href]")) {
        const found = near(a.getAttribute("href"), href);
        if (found) return found;
      }
      if (box.matches(site.post)) break;
    }
    return null;
  }

  return { fromAddress, fromVideo };
})();
