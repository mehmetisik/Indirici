# İndirici

Windows için indirme yöneticisi ve tarayıcı eklentisi. YouTube, Instagram, film siteleri ve doğrudan
dosyaları hızlı ve bilgisayarı yormadan indirir.

## Kullanım

- Programı çalıştırmak: `Program\Indirici.exe`
- Eklenti: Chrome/Edge'de `chrome://extensions` → "Geliştirici modu" → "Paketlenmemiş öğe yükle" →
  `extension` klasörü.

## Kendini güncel tutar

Siteler değiştiğinde videoyu çözen araçlar (yt-dlp, Deno, ffmpeg) kendiliğinden güncellenir. Bir site
çözülemezse program araçları hemen günceller ve indirmeyi bir kez daha dener. Bir şey yapmanız gerekmez.

## Sorun olursa

1. Programda **"Tanı raporu"** düğmesine basın. Not Defteri'nde bir rapor açılır; dosyanın yolu da panoya
   kopyalanır.
2. Bu klasörü (kaynak kodu) ve raporu bir yapay zekaya verin ve şunu yazın:
   > "Önce AGENTS.md dosyasını oku. Ekteki tanı raporunda görülen sorunu bul ve düzelt."
3. Düzeltmeden sonra `DERLE.bat` dosyasına çift tıklayın (program kapalıyken).

Derlemek için bilgisayarda .NET 10 SDK kurulu olmalı: https://dotnet.microsoft.com/download
