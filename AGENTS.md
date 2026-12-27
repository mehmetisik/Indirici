# İndirici — yapay zeka bakım rehberi

Bu dosya, bu projede çalışacak yapay zeka asistanları (ve geliştiriciler) için yazıldı. Koda dokunmadan önce
baştan sona oku. Kullanıcı Türkçe konuşur ve yazılımcı değildir: açıklamaları sade Türkçeyle yap, arayüz
metinleri ve kod yorumları Türkçedir; bu düzeni koru.

## 1. Program ne yapar

IDM benzeri bir Windows indirme yöneticisi:

- **Masaüstü uygulaması** (WPF, .NET 10): çok bağlantılı, kaldığı yerden devam eden indirme motoru.
- **Tarayıcı eklentisi** (Chrome/Edge/Brave, Manifest V3): sayfadaki videoları ve akışları yakalar,
  video üzerinde "İndir" düğmesi gösterir, tarayıcının normal indirmelerini uygulamaya devreder.
- **YouTube, Instagram ve binlerce site**: sayfayı **yt-dlp** çözer, indirmeyi kendi motorumuz yapar,
  **ffmpeg** görüntüyle sesi yeniden kodlamadan (`-c copy`) birleştirir. YouTube'un JavaScript sınamalarını
  **Deno** çözer.
- Program kurulu değilse eklenti HLS akışlarını tek başına da indirebilir ("tarayıcı modu", `lite.js`).

## 2. Dosya haritası

```
Indirici/
├─ AGENTS.md            ← bu dosya
├─ CLAUDE.md            ← Claude Code için: AGENTS.md'yi gösterir
├─ README.md            ← kullanıcı için kısa açıklama
├─ DERLE.bat            ← derler, Program\ klasörüne koyar
├─ Indirici.slnx
├─ Program\             ← DERLENMİŞ uygulama (kullanıcı buradan çalıştırır; eklenti buradaki Host'u çağırır)
├─ extension\           ← tarayıcı eklentisi (derleme gerekmez; "paketlenmemiş" olarak yüklenir)
│  ├─ manifest.json     ← "key" alanı eklenti kimliğini sabitler — DEĞİŞTİRME
│  ├─ background.js     ← ağ isteklerinden video/akış yakalama, indirme devralma, uygulamayla konuşma
│  ├─ sniffer.js        ← sayfanın kendi ortamında fetch/XHR yanıtlarından gizli .m3u8/.mpd listelerini bulur
│  ├─ sites.js          ← sosyal ağlar: videonun ait olduğu gönderinin adresi (üç betik de bunu kullanır)
│  ├─ content.js        ← video üzerindeki "İndir" düğmesi
│  ├─ popup.html/js/css ← araç çubuğu penceresi
│  └─ lite.html/js      ← tarayıcı modu: programsız HLS indirme (offscreen sayfa, OPFS)
└─ src\
   ├─ Indirici.Core\    ← indirme motorları (arayüzden bağımsız)
   │  ├─ DownloadTask.cs        ← ortak durum makinesi: Queued → Probing → Downloading → Completed/Failed/Paused
   │  ├─ DownloadManager.cs     ← liste, sıra, aynı anda çalışan sayısı, downloads.json'a kayıt, kesintide bekleme/sürdürme
   │  ├─ Connection.cs          ← hata bağlantı kesintisi mi? sunucuya ulaşılıyor mu?
   │  ├─ DiskSpace.cs           ← boş yer denetimi (DiskFullException yeniden denenmez)
   │  ├─ HttpDownloadTask.cs    ← doğrudan dosyalar: çok bağlantılı, dinamik bölme, devam ettirme
   │  ├─ HlsDownloadTask.cs     ← .m3u8 akışları: kendi motorumuz, AES-128 çözme
   │  ├─ StreamDownloadTask.cs  ← YouTube/sayfa/DASH: yt-dlp -J ile çöz → kendi motorla indir → ffmpeg
   │  ├─ ToolManager.cs         ← yt-dlp/ffmpeg/Deno kurulum, doğrulama ve KENDİNİ GÜNCELLEME
   │  ├─ FfmpegRunner.cs        ← ffmpeg ile birleştirme (yalnız -c copy)
   │  ├─ CpuLimiter.cs          ← işlemci tavanı (Job Object), verimlilik modu, düşük öncelik
   │  ├─ PacedNetworkStream.cs, HappyEyeballs.cs, HttpProbe.cs ← ağ katmanı
   │  ├─ Ipc.cs                 ← uygulama ↔ köprü iletişimi (adlandırılmış kanal "Indirici-<kullanıcı>")
   │  └─ CookieFile.cs, FileNameHelper.cs, Format.cs, Models.cs
   ├─ Indirici.App\     ← WPF arayüzü
   │  ├─ App.xaml.cs            ← açılış: tek kopya, işlemci tavanı, araç bakımı (6 saatte bir), tarayıcı isteklerini karşılama
   │  ├─ MainWindow.xaml(.cs)   ← IDM benzeri ana pencere: menü, araç çubuğu, liste, durum çubuğu
   │  ├─ BackgroundStatus.cs    ← uykuyu engelleme, görev çubuğu ilerlemesi, bitti/hata bildirimi
   │  ├─ TrayNotification.cs    ← saatin yanındaki simge ve Windows bildirimi (Shell_NotifyIcon; pencere gizliyken sürekli, yoksa 15 sn)
   │  ├─ Tema.xaml              ← renkler, araç çubuğu simgeleri (çizim), liste ve menü stilleri (tema hep koyu)
   │  ├─ SettingsWindow.xaml(.cs) ← "URL Ekle" ve "Seçenekler" (aynı pencere)
   │  ├─ HelpWindow.xaml(.cs)   ← Yardım › Nasıl kullanılır? (kullanıcıya dönük metin; davranış değişince güncelle)
   │  ├─ ExitWindow.xaml(.cs)   ← X'e basınca: saatin yanına küçült / kapat (Görevler › Çıkış ve Windows kapanışı sormaz)
   │  ├─ RemoveWindow.xaml(.cs) ← biten indirme kaldırılırken: yalnız listeden / diskten de sil
   │  ├─ AboutWindow.xaml(.cs)  ← Hakkında; her sürümde "Bu sürümde" bölümünü yenile
   │  ├─ FileIcons.cs, simge.ico ← dosya türü simgeleri, program simgesi
   │  ├─ DiagnosticReport.cs    ← tanı raporu
   │  ├─ CrashLog.cs            ← beklenmeyen hatalar → hata.log
   │  ├─ NativeHostRegistration.cs ← köprüyü tarayıcılara kaydeder (HKCU, her açılışta)
   │  └─ AppSettings.cs, SecretProtector.cs (DPAPI), IpcServer.cs, DownloadItem.cs
   ├─ Indirici.Host\    ← tarayıcı köprüsü (Native Messaging): eklenti her mesajda bunu başlatır
   └─ Indirici.Cli\     ← komut satırından doğrudan dosya indirme (test için)
```

### Bir indirmenin yolu

```
Tarayıcı (eklenti) ──Native Messaging──► Indirici.Host.exe ──adlandırılmış kanal──► Indirici.exe (App.HandleRequestAsync)
                                                                                          │
     kind = "file"  → HttpDownloadTask                                                    │
     kind = "hls"   → HlsDownloadTask (+ ffmpeg remux)                                     ▼
     kind = "page"/"stream" ya da YouTube → StreamDownloadTask: yt-dlp -J → HttpDownloadTask(lar) → ffmpeg
                                           (doğrudan adres yoksa indirmeyi yt-dlp yapar)
```

## 3. Veri ve kayıt dosyaları (sorun ararken önce buraya bak)

Hepsi `%LocalAppData%\Indirici\` altında:

| Dosya | İçerik |
|---|---|
| `tani-raporu.txt` | Kullanıcının "Tanı raporu" düğmesiyle oluşturduğu özet. **Kullanıcı sorun bildirirse önce bunu iste.** |
| `logs\<indirme-id>.log` | Her akış indirmesinin yt-dlp hata/durum satırları |
| `hata.log` | Arayüzde ve arka planda yakalanmamış istisnalar |
| `tools\guncelleme.log` | Araç güncellemelerinin kaydı (ne zaman, hangi sürümden hangisine) |
| `tools\guncelleme.json` | Araçların son denetim zamanları, ffmpeg'in kurulu özet değeri |
| `tools\yt-dlp\`, `tools\ffmpeg\`, `tools\deno.exe` | Dış araçlar |
| `downloads.json` | İndirme listesi (çerezler DPAPI ile şifreli) |
| `settings.json` | Ayarlar |
| `temp\` | Yarım indirmeler (bitince indirme klasörüne tek hamlede taşınır) |

## 4. Kendini güncelleme (sitelerin değişmesine karşı)

Sitelerin değişmesiyle bozulan kısım neredeyse her zaman **yt-dlp**'dir ve çözüm yt-dlp'yi güncellemektir.
Program bunu kendisi yapar (`ToolManager.cs`):

1. **Düzenli bakım** — `UpdateIfDueAsync`: açılıştan 30 sn sonra ve program açık kaldıkça 6 saatte bir.
   yt-dlp günde bir, Deno haftada bir, ffmpeg ayda bir denetlenir.
2. **Acil güncelleme** — `UpdateAfterFailureAsync`: `StreamDownloadTask` bir sayfayı çözemezse
   (`LooksLikeOutdatedTools`), yt-dlp'nin **kararlı ve gece (nightly)** sürümüne bakılır, daha yenisi kurulur,
   Deno da güncellenir ve indirme **bir kez** yeniden denenir. En fazla 15 dakikada bir yapılır.
3. Her araç resmî GitHub sürümünden indirilir, **SHA-256 ile doğrulanır**, yan klasöre açılıp yer değiştirilir
   (yarım kurulum olmaz; araç kullanımdaysa eski sürüm kalır, sonra yeniden denenir).

Uygulamanın kendi kodu siteye özel değildir (yt-dlp'nin JSON çıktısındaki `requested_formats`, `url`,
`http_headers`, `protocol` alanlarını okur); bu yüzden kendi kendini güncellemesi gerekmez.

## 5. Belirtiye göre sorun giderme

| Belirti | Olası neden | Nereye bak / ne yap |
|---|---|---|
| YouTube: "Sign in to confirm you're not a bot", "nsig", "Requested format is not available", 403 | YouTube değişti, yt-dlp eski | Acil güncelleme zaten denenir. `tools\guncelleme.log`'a bak. yt-dlp'nin yeni bir `--extractor-args` ya da Deno sürümü isteyip istemediğini yt-dlp sürüm notlarından kontrol et. |
| YouTube: "geçici olarak engelledi" (günlükte `HTTP Error 429` + "not a bot") | YouTube bu IP adresini hız sınırına aldı; araç güncellemek düzeltmez | Beklenir. Art arda deneme ekleme. Kullanıcı isterse Seçenekler › YouTube oturumu (bölüm 7). |
| Bir site hiç çözülmüyor ("Unsupported URL") | yt-dlp o siteyi tanımıyor | Eklentinin yakaladığı doğrudan dosya/akış seçeneklerini (kind=file/hls) dene. Gerekirse `background.js` → `classify()` ya da `sniffer.js`'e bak. |
| Eklentide "İndir" düğmesi çıkmıyor / akış yakalanmıyor | Site oynatıcısı değişti | `content.js` (video algılama), `sniffer.js` (liste içeriğine bakma), `background.js` (`classify`, `WATCHED_TYPES`). |
| Bir sosyal ağda düğme çıkmıyor ya da yanlış video iniyor | Sitenin sayfa yapısı değişti | `sites.js` → o sitenin `match` (adres biçimi), `own` (sayfadaki işaret: `data-video-id`, `xgwrapper-…`) ve `post` (gönderi kutusu) kuralları. Reddit oynatıcısı gölge DOM'dadır (`content.js` → `players`). |
| Facebook: "No video found" / "Cannot parse data" | Oturumlu sayfa çözülemiyor | Program 2. denemeyi çerezsiz yapar (`_withoutSession`). Yine olmuyorsa yt-dlp sürümüne bak. |
| Eklenti "İndirici masaüstü uygulaması bulunamadı" | Köprü kaydı yok/yanlış yol | Uygulamayı bir kez aç (her açılışta kaydeder). `HKCU\Software\Google\Chrome\NativeMessagingHosts\com.indirici.host` ve `%LocalAppData%\Indirici\native-host.json`. Program klasörü taşındıysa yeniden aç. |
| İndirme yarıda takılıyor | Sunucu bağlantıyı kesiyor | `HttpDownloadTask` (yeniden deneme, `IsServerBusy` ile bağlantı azaltma), `StreamDownloadTask.StallTimeout`. |
| "İnternet bekleniyor"da kalıyor ya da kesintide hemen "Hata" veriyor | Kesinti yanlış sınıflandı | `Connection.IsLost` (yt-dlp'nin İngilizce hata metinleri dahil), `DownloadManager.WaitForConnection` / `ContinueOrGiveUp`. Beklerken Status `Failed`, `WaitingForConnection` true'dur. |
| "Diskte yer yetmiyor" yanlış çıkıyor | Gereken yer hesabı | `DiskSpace`, `HlsDownloadTask.EnsureSpace` (boyut tahmindir), `StreamDownloadTask.EnsureSpace`. |
| "Video birleştirilemedi" | ffmpeg / kodek MP4'e sığmıyor | MKV'ye düşme zaten var (`DownloadNativeAsync`). `logs\<id>.log`. |
| İşlemci yüksek | — | `CpuLimiter` (varsayılan %15 tavan, `settings.json` → `CpuLimitPercent`). Ölçmeden değiştirme: bkz. bölüm 7. |
| Program açılırken çöküyor | — | `hata.log`. .NET 10 Masaüstü Çalışma Ortamı kurulu mu? |

## 6. Derleme ve test

- Gerekli: **.NET 10 SDK**. Derleme: `DERLE.bat` (program açıksa önce kapatılmalı). Çıktı `Program\` klasörüne gider;
  `ReadyToRun` (önceden derleme) açıktır, ayarı `src\Indirici.App\Indirici.App.csproj` içinde.
- Eklenti derlenmez. Değiştirdikten sonra `extension\manifest.json` içindeki `version`'ı artır;
  kullanıcı `chrome://extensions` sayfasında eklentiyi yeniler.
- **Deneme kopyası:** `INDIRICI_VERI` ortam değişkenine bir klasör verip exe'yi başlatırsan program verilerini
  orada tutar, açık olan asıl programla yan yana çalışır ve tarayıcı köprüsüne bağlanmaz. Kullanıcının programını
  kapatmadan denemek için: `dotnet publish ... -o <geçici klasör>` ile derle, oradan başlat.
- Otomatik test projesi yok. Elle doğrulama:
  1. Doğrudan dosya: `dotnet run --project src\Indirici.Cli -- <url> <klasör>`
  2. YouTube: uygulamayı aç, "URL Ekle"ye Big Buck Bunny (`https://www.youtube.com/watch?v=aqz-KE-bpKQ`,
     açık lisanslı) yapıştır; ya da kanala doğrudan JSON gönder:
     `{"type":"download","kind":"page","url":"..."}` → kanal adı `Indirici-<kullanıcı adı>`, bir satır JSON.
  3. Test dosyalarını sil; PowerShell'de köşeli parantezli adlar için `-LiteralPath` kullan.
- Uygulama sürümü: `Indirici.App.csproj` → `<Version>`. Her anlamlı değişiklikte artır.

## 7. Bozulmaması gereken kurallar

- **Güvenlik:** Araçlar yalnız resmî GitHub sürümlerinden ve SHA-256 doğrulamasıyla kurulur. Bunu gevşetme.
- **YouTube'a tarayıcı çerezi varsayılan olarak gönderilmez** (`App.AddDownload`, `StreamDownloadTask.CommonArguments`). Tek istisna,
  kullanıcının riskleri görerek açtığı `YouTubeSession`: önce hep oturumsuz denenir, yalnız "not a bot" engelinde ve yalnız
  youtube.com çerezleriyle bir kez denenir; ayar kapanınca kayıtlı YouTube çerezleri silinir. Varsayılanı açma, uyarıyı kaldırma.
  Diğer sitelerde çerezler diske yalnız DPAPI ile şifreli yazılır, çerez dosyası iş bitince silinir.
- **DRM korumalı içerik indirilmez** (Widevine, PlayReady, FairPlay, SAMPLE-AES). Bunu aşmaya çalışma.
- **İşlemci dostu tasarım bilinçlidir:** çok bağlantılı kendi motor (yt-dlp'nin tek bağlantılı Python
  indirmesi yerine), ffmpeg yalnız `-c copy`, eklentide yalnız gereken istek türleri dinlenir
  (`WATCHED_TYPES`, `extraHeaders` yok), arayüz pencere gizliyken yenilenmez (yalnız
  indirme varken 5 sn'de bir görev çubuğu ilerlemesi; bkz. `BackgroundStatus`). Değişiklikten önce ve sonra
  ölç: indirme sırasında `Indirici`, `yt-dlp`, `deno`, `ffmpeg` süreçlerinin işlemci süresine bak.
  (Ölçüm, Intel N97 / 4 çekirdek, 299 MB YouTube videosu: toplam ~17 işlemci-saniyesi.)
- **Sabitler:** eklenti kimliği (`manifest.json` → `key`, `NativeHostRegistration.ExtensionId`),
  köprü adı `com.indirici.host`, kanal adı ve `Ipc.Version`. Değiştirirsen eklenti ile uygulama birbirini bulamaz.
- **Kullanıcının dosyaları:** hiçbir dosyanın üzerine yazılmaz (`FileNameHelper.MakeUnique` → "(1)").
- **Kendiliğinden sürdürme sınırlıdır:** hiç veri gelmeden en çok 5 deneme; internet varken yanıt vermeyen sunucu 30 dk,
  internet yokken en çok 12 saat beklenir. Denetimde yalnız indirmenin kendi sunucusuna çerezsiz istek gider.
- Video parçalarının (`StreamDownloadTask` alt indirmeleri) yarım dosyası kendi `TempDir`'inde kalmalıdır: alt indirmenin
  Id'si her çalıştırmada değişir, dosya adı Id'ye bağlanırsa "Devam Et" baştan başlar (1.9'da düzeltildi).
- Yarım dosyalar indirme klasöründe değil `temp\` içinde tutulur (Gezgin ve virüs tarayıcı boşuna çalışmasın).

## 8. Değişiklik geçmişi

- **1.11.0 (21.12.2026):** X › küçült artık pencereyi gizler, program saatin yanındaki simgede çalışır (tık: aç, sağ tık: Aç / Çıkış,
  üzerine gelince ilerleme). Pencerenin kendi küçültme düğmesi eskisi gibi görev çubuğuna küçültür.
- **1.10.0 (21.12.2026):** İsteğe bağlı "YouTube oturumu" ayarı (`YouTubeSession`, varsayılan kapalı, açarken risk uyarısı): oturumsuz
  istek "not a bot" ile engellenirse tarayıcı çerezleriyle bir kez daha denenir. Eklenti değişmedi (çerezleri zaten iletiyordu).
- **1.9.2 (21.12.2026):** YouTube 429 / "not a bot" engeli "oturum istiyor" diye yanlış açıklanıyordu; artık geçici engel olduğu yazılır.
- **1.9.1 (21.12.2026):** Biten indirme kaldırılırken soru (`RemoveWindow`): yalnız listeden / diskten de. Silinemeyen dosya bildirilir.
  Hakkında'da emeği geçenlere Sait Toksöz eklendi (yalnız bu programda).
- **1.9.0 (20.12.2026):** İndirirken uyku engeli, bitti/hata bildirimi, görev çubuğunda ilerleme, disk yeri denetimi, internet
  kesilince bekleyip kendiliğinden sürdürme. Düzeltme: durdurulan site videoları (YouTube vb.) baştan başlıyor, eski parça
  `temp\` içinde kalıyordu.
- **1.8.1 (20.12.2026):** Bitmemiş indirmeyi kaldırırken uyarı: hangi indirme, ne kadarı silinecek; varsayılan yanıt "Hayır".
- **1.8.0 (20.12.2026), eklenti 1.6.0:** X, TikTok, Reddit, Pinterest, LinkedIn, Twitch, Tumblr, Dailymotion, VK, Streamable,
  Rumble, 9GAG, TED, Bilibili; URL Ekle'de web sayfası → yt-dlp; kapatırken sorma; devralma alt sınırı 1 MB → 100 KB.
- **1.7.0 (20.12.2026), eklenti 1.5.0:** Instagram hikâyesi ve Facebook için "İndir" düğmesi (`sites.js`), sağ tıkta gönderi
  bağlantıları, elle eklenen Instagram/Facebook bağlantıları, Facebook'ta oturumsuz ikinci deneme, Nasıl kullanılır? sayfası.
- **1.6.0 (20.12.2026):** IDM benzeri koyu görünüm (menü, araç çubuğu, çizgili liste, Açıklama sütunu), "URL Ekle"
  ve "Seçenekler" penceresi, tümünü başlat/durdur, bitenleri kaldır, Hakkında, program simgesi. Düzeltmeler: elle eklenen
  YouTube/.m3u8 bağlantısı düz dosya sayılıyordu; çalışan indirme yokken kapatınca pencere takılı kalıyordu.
- **1.5.0 (18.12.2026):** Kendini güncelleme (yt-dlp günlük, Deno haftalık, ffmpeg aylık; site çözülemezse
  kararlı/nightly'den acil güncelleme ve tek yeniden deneme), 6 saatte bir bakım, `hata.log`, "Tanı raporu"
  düğmesi, ReadyToRun derleme, `DERLE.bat`, bu rehber.
- 1.4.x: tarayıcı modu (programsız HLS), içerikten liste algılama (sniffer), işlemci tavanı ve verimlilik modu.
