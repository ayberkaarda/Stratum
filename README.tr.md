<div align="center">

# Stratum

**.NET 11 için gömülü, sıralı bir anahtar-değer depolama motoru: C# ile sıfırdan yazılmış bir log-structured merge ağacı; çökme tutarlılığı sözleşmesi testlerle her depolama sınırında denetlenir. Yanında Native AOT bir komut satırı aracı ve ağacı çalışırken gösteren bir masaüstü stüdyosu gelir.**

[English](README.md) | Türkçe

[![CI](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml/badge.svg)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![Build and test (ubuntu-latest)](https://img.shields.io/github/check-runs/ayberkaarda/Stratum/main?nameFilter=Build%20and%20test%20%28ubuntu-latest%29&label=Build%20and%20test%20%28ubuntu-latest%29)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![Build and test (windows-latest)](https://img.shields.io/github/check-runs/ayberkaarda/Stratum/main?nameFilter=Build%20and%20test%20%28windows-latest%29&label=Build%20and%20test%20%28windows-latest%29)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

<img src="docs/images/studio-lsm-dark.png" alt="Stratum Studio LSM ağacı sayfası, koyu tema; telemetri yükü altında çalışan bir veritabanından alınmış: üstte etkin MemTable, değişmez kuyruk ve yazma duraklatma göstergesi, ortada anahtar aralığı şeritleri olarak L0-L3 seviyeleri, sağda seçili SSTable'ın ayrıntıları, çalışan işler ve motor olay akışı" width="900">

</div>

**Göz atmaya değer:**

- **Her depolama sınırında denetlenen bir çökme sözleşmesi.** Çökme paketi bir WAL iş yükündeki her yazma, flush, oluşturma, kesme (truncate) ve dizin senkronizasyonunu öncesi ve sonrasıyla kaydeder; ardından üç senkronizasyon kipinin her birinde, her sınırda on hasar çeşidiyle çökme tetikler: senkronize edilmemiş verinin kaybı, 1, 6, 19 ve 32.775 baytlık yırtık yazmalar, sıfırla dolu bir alan, iki sabit sayfa geri yazma maskesi ve tohumlu iki geri yazma sıralaması. Her yeniden açılış, commit edilen batch'lerin atomik bir önekini kurtarmak zorundadır ([`WalCrashTests`](tests/Stratum.Engine.IntegrationTests/WalCrashTests.cs)). Aynı sözleşme MemTable döndürme, flush, sıkıştırma, kurtarma ve WAL silme boyunca ([`LsmCrashTests`](tests/Stratum.Engine.IntegrationTests/LsmCrashTests.cs)) ve yırtık manifest kuyruklarında ([`FragmentCrashTests`](tests/Stratum.Engine.IntegrationTests/FragmentCrashTests.cs), [mimari bölüm 9](docs/ARCHITECTURE.md#9-open-recovery-and-crash-contract)) da denetlenir.
- **Son WAL segmentinin belirli bir ana kadar kurtarılması.** En yeni segmentin yeniden oynatımı ilk sağlama toplamı ya da çerçeve hatasında durur ve sonrasındaki her şeyi atar; senkronize edilmemiş yazmalara ait olabilecekleri için eksiksiz kayıtları bile. Kesilen kısım, yeni yazmalar kabul edilmeden önce kırpılır ve diske yazılır; daha eski, zaten senkronize edilmiş bir segmentteki hasar ise bozulma olarak bildirilir ([ADR 0005](docs/adr/0005-log-block-framing.md), [FORMAT 5.4](docs/FORMAT.md#54-recovery-policy-for-damaged-logs)).
- **Kilitsiz, tek yazarlı bir skip list.** Düğümler, bir arena üzerine kurulu yalnızca eklemeli dilimlere işaret eden tamsayı kimlikleridir; bağlantılar `Volatile.Write` ile yayımlanır ve `Volatile.Read` ile okunur, bu yüzden MemTable okuyucuları hiçbir zaman kilit almaz. Bir grup, ancak tüm girdileri bağlandıktan sonra son sıra numarası yayımlandığında görünür olur ([ADR 0002](docs/adr/0002-skip-list-concurrency.md)).
- **Hatada duran grup commit.** Tek bir yazar, sınırlı bir kuyruğu (1.024 istek, 64 MiB) en fazla 1 MiB'lık gruplara boşaltır ve her grubu tek bir WAL kaydı olarak yazar. Karışık bir grup içindeki en güçlü senkronizasyon kipine uyar (`Always` > `Interval` > `None`); gerekli bir senkronizasyon başarısız olursa, yeniden denenip sahte bir başarıya dönüştürülmek yerine yazma yolu kalıcı olarak durur ([ADR 0003](docs/adr/0003-write-queue-group-commit.md)).
- **Altın vektörlü, haftalık fuzz edilen bayt düzeyinde formatlar.** [docs/FORMAT.md](docs/FORMAT.md) diskteki her yerleşimi bayt bayt tanımlar ve baytlarını ve sağlama toplamlarını testlerin yeniden ürettiği çözümlü örneklerle biter ([FORMAT 9](docs/FORMAT.md#9-worked-examples-golden-vectors)). Veri bloklarının, tablo footer ve özelliklerinin, WAL parçalarının ve batch'lerinin ve manifest düzenlemelerinin ayrıştırıcıları her hafta SharpFuzz ve AFL++ ile fuzz edilir; depodaki korpus her CI çalışmasında yeniden oynatılır ([fuzz/README.md](fuzz/README.md)).
- **Motorun bir taklidini değil, kendisini çizen bir stüdyo.** Stratum Studio canlı LSM ağacını, motorun kendi `System.Diagnostics.Metrics` sayacından gelen metrikleri ve genel inceleme API'si üzerinden SSTable ve log dosyalarının bayt düzeyindeki görünümlerini çizer. Grafikleri Avalonia çizim bağlamı üzerinde elle çizilir ([ADR 0013](docs/adr/0013-custom-studio-charts.md)) ve test paketi her sayfayı iki temada arayüzsüz (headless) olarak işler.
- **Motorda üçüncü taraf bağımlılık yok.** Motor, temel sınıf kütüphanesini (BCL) ve Microsoft'un `System.IO.Hashing` paketini kullanır; Zstandard ve Deflate `System.IO.Compression`'dan gelir. BCL'nin sunmadığı dayanıklılık işlemleri, örneğin dizin `fsync`'i, `F_FULLFSYNC` ve Windows'ta POSIX anlamlı yeniden adlandırma, `LibraryImport` birlikte çalışmasıyla çağrılır; iki kütüphane projesi de AOT uyumlu ve kırpılabilir olarak işaretlidir ([ADR 0010](docs/adr/0010-platform-durability.md), [ADR 0012](docs/adr/0012-unsafe-code-policy.md)).

## Özellikler

### Şu an hazır

[docs/MINDMAP.md](docs/MINDMAP.md) kapsam sözleşmesindeki her düğüm uygulanmıştır: motor, komut satırı aracı, stüdyo ve bunların etrafındaki araçlar.

**Motor** (`Stratum.Engine`, `Stratum.Abstractions`)

- **Atomik yazma batch'leri.** `WriteBatch`, tek bir ardışık sıra numarası aralığı altında birlikte commit edilen put ve delete işlemlerini toplar. Tekil put ve delete işlemleri tek işlemli batch'lerdir; boş bir değer, silmeden farklıdır.
- **Bloklara çerçevelenmiş write-ahead log:** 32 KiB'lık bloklar ve `checksum32` (kırpılmış XxHash3, [ADR 0004](docs/adr/0004-checksum32-xxhash3.md)), grup commit ve yazma başına senkronizasyon kipleri: `Always`, `Interval` (varsayılan; 100 ms'de bir senkronize edilir) ve `None`.
- **Skip list MemTable:** tek yazar ve sayısı sınırsız, kilitsiz okuyucular; dolan MemTable mühürlenir, değişmez olarak kuyruğa alınır ve arka planda bir L0 tablosuna flush edilir.
- **SSTable'lar:** yeniden başlama noktalı, önek sıkıştırmalı veri blokları, index ve metaindex blokları, özellikler ve sağlama toplamlı bir footer; blok başına Zstandard (varsayılan, seviye 1), Deflate ya da sıkıştırmasız ([ADR 0007](docs/adr/0007-block-compression-codecs.md)).
- **Bloom filtreleri:** tablo başına tam anahtarlar için ve yapılandırılmış bir `IPrefixExtractor` ile anahtar önekleri için; böylece önek taramaları eşleşemeyecek tabloları atlar ([ADR 0006](docs/adr/0006-bloom-sizing-and-prefix.md)).
- **Seviyeli sıkıştırma (leveled compaction):** L0-L6 üzerinde puana dayalı seçim, seviye başına boyut çarpanı, elle sıkıştırma için `CompactRangeAsync` ve eskimiş dosyaların toplanması ([ADR 0008](docs/adr/0008-leveled-compaction-picker.md)).
- **Yazma duraklatma ve geri basınç.** L0 dosya sayısı ve değişmez kuyruk, flush ve sıkıştırma yetişene kadar yazmaları önce yavaşlatır, sonra durdurur.
- **Önbellekler:** sabitlenmiş bayt muhasebesi olan parçalı bir LRU blok önbelleği ve açık okuyucular için bir tablo önbelleği ([ADR 0009](docs/adr/0009-cache-eviction.md)).
- **Okumalar:** çağıranın sahip olduğu bir arabelleğe nokta sorguları; MemTable'lar ve tüm seviyeler boyunca sınırlı, önek kipli, seek ve `SeekForPrev` destekli, iki yönlü birleştiren iterator'lar ve sıra numarasına dayalı snapshot'lar.
- **Gözlemlenebilirlik:** `IEngineEventListener` üzerinden motor olayları (flush ve sıkıştırma başlangıcı ve bitişi, duraklatma değişimleri, WAL geçişleri, arka plan hataları), `GetStats` ve `DescribeCurrentVersion`, ve verim, gecikme, büyütme (amplification), önbellek, bloom ve baskı ölçümleri sunan `Stratum.Engine` adlı bir `System.Diagnostics.Metrics` sayacı.
- **Doğrulama ve onarım:** `VerifyAsync`, açık ya da kapalı bir veritabanının her canlı tablosunu, log segmentini ve manifestini hiçbir dosyayı değiştirmeden denetler; çevrimdışı `RepairAsync` geçerli blokları ve kayıtları kurtarır, özgün dosyaları korur ve kurtaramadıklarını raporlar.
- **İnceleme API'si:** `OpenSstAsync`, `OpenWalAsync` ve `OpenManifestAsync` tabloları ve log'ları blok blok, kayıt kayıt çözer ve her kusur için bir bulgu üretir. Studio ve CLI bunun üzerine kuruludur; ikisi de motor baytlarını kendisi ayrıştırmaz.
- **Dizin başına tek süreç:** özel bir kilit ve hiç yazmayan bir salt okunur kip.

**Stratum Studio** (Avalonia masaüstü uygulaması, Windows ve Linux)

- **Bağlantı:** her motor seçeneği doğrulanarak veritabanı açma, oluşturma ya da yeniden açma; düzgün kapanış durumunu gösteren son kullanılan veritabanları listesi ve açmadan önce `CURRENT`'ı, manifesti ve yeniden oynatılacak WAL'ı okuyan bir yoklama.
- **Anahtar gezgini ve değer düzenleyici:** canlı bir iterator ya da snapshot üzerinde sayfalamalı aralık, önek ve seek taramaları; UTF-8 ya da hex anahtarlar; hex dökümü, UTF-8 ya da biçimlendirilmiş JSON değerler ve atomik olarak uygulanan, put ve delete'lerden oluşan bekleyen bir batch.
- **Snapshot'lar:** snapshot alma, etiketleme ve bırakma; her birinin sıra numarası çizgisinde nerede durduğu ve kaç sürümü sabitli tuttuğu.
- **LSM ağacı:** anahtar aralığı şeritleri olarak çizilmiş MemTable'lar ve seviyeler, girdileriyle birlikte çalışan flush ve sıkıştırmalar, bir iş zaman çizelgesi, olay akışı ve elle flush ve sıkıştırma.
- **Metrikler:** 5, 15 ya da 60 dakika boyunca verim, gecikme yüzdelikleri, duraklatma bandıyla L0 ve bekleyen sıkıştırma baskısı, yazma, okuma ve alan büyütmesi, önbellek isabet ve bloom yarar oranları.
- **SSTable denetçisi:** dosya yerleşimi, footer, özellikler ve filtreler; sağlama toplamı ve sıkıştırma oranıyla her blok ve herhangi bir bloğun çözülmüş girdileri.
- **WAL denetçisi:** bir segmentin ya da manifestin 32 KiB'lık blok haritası, parçalarıyla kayıtlar, bir batch'in işlemleri ya da bir sürüm düzenlemesinin dosyaları ve yırtık kuyruk bulguları.
- **İş yükü laboratuvarı:** genel API üzerinden doldurma, okuma, üzerine yazma ve karışık iş yükleri; canlı verim ve gecikme, çalıştırma geçmişi, karşılaştırma ve JSON dışa aktarımı.

**Komut satırı aracı** (`stratum`, Native AOT)

- UTF-8, hex ya da base64 anahtar ve değerlerle `get`, `put`, `del` ve `scan`; `stats`, `flush` ve `compact`; `verify` ve `repair`; `dump-sst`, `dump-wal` ve `dump-manifest`; ve tohumlu bir `bench`.
- Varsayılan olarak insan okuyabilir çıktı, `--json` ile tek bir JSON belgesi; çıkış kodları 0 (başarı), 1 (depolama ya da doğrulama hatası), 2 (geçersiz argümanlar), 3 (veritabanı kilitli) ve 130 (iptal).

**Araçlar**

- **Kıyaslamalar:** genel API üzerinde bir BenchmarkDotNet paketi (sıralı ve rastgele doldurma, üzerine yazma, rastgele ve sıralı okuma, rastgele seek) ve CI boyutunda çalıştırmalar için bir duman (smoke) kipi; temel ölçümler ve gerileme kuralı [docs/TUNING.md](docs/TUNING.md) dosyasındadır.
- **Fuzzing:** kalıcı formatlar için depoda korpusu ve regresyon girdileri bulunan altı SharpFuzz hedefi; her CI çalışmasında yeniden oynatılır, ayrıca CI'da haftalık, kapsam güdümlü bir AFL++ kampanyası çalışır ([`fuzz.yml`](.github/workflows/fuzz.yml)).
- **Model, çökme ve stres paketleri:** sıralı bir referans modele karşı rastgele çalıştırmalar; yazmaları yırtan, senkronize edilmemiş veriyi düşüren ve geri yazma sırasını değiştiren bellek içi bir dosya sisteminde çökme enjeksiyonu; yazarlar, okuyucular, iterator'lar, snapshot'lar ve elle sıkıştırmayla tohumlu eşzamanlı stres çalıştırmaları.

Tasarım gereği kapsam dışı: SQL, ağ sunucusu ya da replikasyon, atomik batch'lerin ötesinde çok anahtarlı işlemler (transaction), aralık silme, merge operatörleri, column family'ler, durağan veri şifrelemesi ve çok süreçli erişim.

## Mimari

```mermaid
flowchart LR
    subgraph WritePath["Yazma yolu"]
        direction TB
        W1["PutAsync, DeleteAsync, WriteAsync"] --> W2["Batch'i doğrula ve kopyala"]
        W2 --> W3["Sınırlı kabul kuyruğu<br/>istek sayısı ve bayt bütçesi"]
        W3 --> W4["Grup commit<br/>FIFO gruplar, ardışık sıra numaraları"]
        W4 --> W5["Tek bir WAL kaydı ekle<br/>32 KiB bloklar, checksum32"]
        W5 --> W6["En güçlü kipe göre senkronize et<br/>Always, Interval, None"]
        W6 --> W7["Skip list MemTable'a ekle"]
        W7 --> W8["Görünür sıra numarasını yayımla<br/>sonra çağıranlara onay ver"]
        W8 --> W9["Dolan MemTable'ı mühürle, L0'a<br/>flush et, seviyeli sıkıştırma"]
    end

    subgraph ReadPath["Okuma yolu"]
        direction TB
        R1["TryGet, CreateIterator"] --> R2["Görünür sıra numarasını<br/>ya da snapshot'ı yakala"]
        R2 --> R3["Etkin MemTable<br/>kilitsiz okuma"]
        R3 --> R4["Değişmez MemTable'lar"]
        R4 --> R5["L0 SSTable'ları, en yeni önce"]
        R5 --> R6["L1-L6<br/>bloom filtresi, index, blok önbelleği"]
    end

    WritePath -- "yayımlanan sıra numarası" --> ReadPath
```

1. Bir yazma doğrulanır ve bir `WriteBatch`'e kopyalanır, ardından hem istek sayısını hem de tuttukları baytları sınırlayan bir kuyrukta bekler.
2. Tek bir yazar döngüsü kuyruğu bir gruba boşaltır, her batch'e kendi ardışık sıra numarası aralığını verir ve grubun tamamını tek bir WAL kaydı olarak ekler.
3. WAL, gruptaki en güçlü kip istediğinde senkronize edilir: `Always` için hemen, `Interval` için arka plandaki bir zamanlayıcıyla.
4. Grup skip list MemTable'a bağlanır, son sıra numarası yayımlanır ve çağıranlara ancak bundan sonra onay verilir.
5. Dolan bir MemTable mühürlenir ve arka planda bir L0 tablosuna flush edilir; seviyeli sıkıştırma tabloları seviyeler boyunca aşağı doğru birleştirir ve her sonucu manifest üzerinden kurar. Çok fazla L0 dosyası ya da değişmez MemTable yazmaları önce yavaşlatır, sonra durdurur.
6. Bir okuma yayımlanmış sıra numarasını ya da bir snapshot'ınkini yakalar ve daha yenisini yok sayar; böylece bir grubun yalnızca bir kısmını asla görmez. MemTable araması kilit almaz; bir görünüm ya da snapshot almak ise metadata kilidini kısa süreliğine alır. Önce MemTable'lara, sonra en yeniden başlayarak L0'a, sonra her seviyede tek bir tabloya bakar; bloom filtreleri sayesinde eşleşemeyecek tabloları atlar.

Sahiplik ve kapanış, kurtarma, sürümler ve geri kazanım, genel API ile Studio ve CLI mimarisi dahil tasarımın tamamı [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) dosyasında (İngilizce), arkasındaki kararlar [docs/adr/](docs/adr/README.md) altındaki 13 ADR'dedir.

## Ekran görüntüleri

Aşağıdaki her görüntü gerçek Studio'dan alınmıştır: [`ReadmeScreenshotTests`](tests/Stratum.Studio.Tests/Docs/ReadmeScreenshotTests.cs) onları 1440 x 900 boyutunda arayüzsüz olarak işler. Test, küçük seviye hedefleriyle gerçek bir veritabanı açar ve yaklaşık beş dakika boyunca ona telemetri verisi yazar; böylece ekrandaki flush'lar, sıkıştırmalar, snapshot'lar ve metrik geçmişi motorun gerçekten yaptığı işlerdir. Dizin yolları nötr bir `D:\data` kökü altında gösterilir; ekrandaki `D:\data\telemetry-db` zorunlu bir konum değil, örnek bir konumdur.

### LSM ağacı

Anahtar aralığı şeritleri olarak MemTable'lar ve seviyeler, anahtar aralığı ve sıra numaralarıyla seçili tablo, çalışan işler, iş zaman çizelgesi ve motor olay akışı.

| Açık | Koyu |
|---|---|
| ![LSM ağacı, açık tema](docs/images/studio-lsm-light.png) | ![LSM ağacı, koyu tema](docs/images/studio-lsm-dark.png) |

### Anahtar gezgini ve değer düzenleyici

Sayfalamalı bir aralık taraması, JSON olarak biçimlendirilmiş bir değer ve bir put ile bir delete içeren bekleyen bir batch.

| Açık | Koyu |
|---|---|
| ![Anahtar gezgini ve değer düzenleyici, açık tema](docs/images/studio-key-explorer-light.png) | ![Anahtar gezgini ve değer düzenleyici, koyu tema](docs/images/studio-key-explorer-dark.png) |

### Metrikler

Son beş dakikanın verimi, gecikme yüzdelikleri, L0 ve bekleyen sıkıştırma baskısı, büyütme, önbellek ve bloom verimliliği.

| Açık | Koyu |
|---|---|
| ![Metrikler, açık tema](docs/images/studio-metrics-light.png) | ![Metrikler, koyu tema](docs/images/studio-metrics-dark.png) |

### SSTable denetçisi

Dosya yerleşimi, footer, özellikler ve filtreler, bir tablonun blokları ve bir bloğun çözülmüş girdileri.

| Açık | Koyu |
|---|---|
| ![SSTable denetçisi, açık tema](docs/images/studio-sstable-inspector-light.png) | ![SSTable denetçisi, koyu tema](docs/images/studio-sstable-inspector-dark.png) |

### WAL denetçisi

Etkin segmentin blok haritası, kayıtları ve parçaları ve bir batch'in işlemleri.

| Açık | Koyu |
|---|---|
| ![WAL denetçisi, açık tema](docs/images/studio-wal-inspector-light.png) | ![WAL denetçisi, koyu tema](docs/images/studio-wal-inspector-dark.png) |

### İş yükü laboratuvarı

Açık veritabanına karşı sürmekte olan karışık bir iş yükü, önceki iki çalıştırmanın sonuçları ve karşılaştırmaları.

| Açık | Koyu |
|---|---|
| ![İş yükü laboratuvarı, açık tema](docs/images/studio-workload-lab-light.png) | ![İş yükü laboratuvarı, koyu tema](docs/images/studio-workload-lab-dark.png) |

### Snapshot'lar

Sıra numarası çizgisinde etiketli üç snapshot ve seçili olanın ayrıntıları.

| Açık | Koyu |
|---|---|
| ![Snapshot'lar, açık tema](docs/images/studio-snapshots-light.png) | ![Snapshot'lar, koyu tema](docs/images/studio-snapshots-dark.png) |

### Bağlantı

Son kullanılan veritabanları (testin telemetri çalıştırmasından önce oluşturup doldurduğu ve kapattığı iki küçük veritabanı), seçili dizinin yoklaması ve seçenek düzenleyici.

| Açık | Koyu |
|---|---|
| ![Bağlantı, açık tema](docs/images/studio-connection-light.png) | ![Bağlantı, koyu tema](docs/images/studio-connection-dark.png) |

## Teknoloji yığını

| Bileşen | Yol | Yığın |
|---|---|---|
| engine | [`src/Stratum.Engine`](src/Stratum.Engine) | .NET 11 üzerinde C# 15, `System.IO.Hashing` 11.0.0, `System.IO.Compression`'dan Zstandard ve Deflate, dayanıklılık işlemleri için `LibraryImport` birlikte çalışması, AOT uyumlu ve kırpılabilir |
| abstractions | [`src/Stratum.Abstractions`](src/Stratum.Abstractions) | Genel sözleşmeler (seçenekler, karşılaştırıcılar, önek çıkarıcılar, iterator, snapshot'lar, hatalar, olaylar, istatistikler, inceleme modelleri), yalnızca temel sınıf kütüphanesi |
| CLI | [`src/Stratum.Cli`](src/Stratum.Cli) | System.CommandLine 3.0.0, değişmez kültürle (invariant globalization) Native AOT, `JsonSerializerContext` ile yansımasız JSON |
| studio | [`src/Stratum.Studio`](src/Stratum.Studio) | Fluent tema ve Skia ile Avalonia 12.2.0 ([ADR 0011](docs/adr/0011-avalonia-over-wpf.md)), CommunityToolkit.Mvvm 8.4.2, Microsoft.Extensions.DependencyInjection 11.0.0, elle çizilen grafikler ([ADR 0013](docs/adr/0013-custom-studio-charts.md)), Inter ve JetBrains Mono |
| tests | [`tests`](tests), [`fuzz/Stratum.Fuzz.Tests`](fuzz/Stratum.Fuzz.Tests) | Microsoft.Testing.Platform üzerinde xUnit v3 (`xunit.v3.mtp-v2` 4.0.3), `Microsoft.Testing.Extensions.CodeCoverage` 18.12.0, Skia çizimli Avalonia.Headless 12.2.0 |
| benchmarks | [`bench/Stratum.Benchmarks`](bench/Stratum.Benchmarks) | BenchmarkDotNet 0.15.8 |
| fuzzing | [`fuzz/Stratum.Fuzz`](fuzz/Stratum.Fuzz) | SharpFuzz 2.3.0, haftalık CI kampanyasında AFL++ |
| build | [`global.json`](global.json), [`Directory.Build.props`](Directory.Build.props), [`Directory.Packages.props`](Directory.Packages.props) | .NET SDK 11.0.100 (`latestFeature` ileri sarma), geçişli sabitlemeli merkezi paket yönetimi, uyarılar hata olarak, `latest-recommended` çözümleyiciler, derlemede zorunlu kod stili, deterministik derlemeler |
| CI | [`.github/workflows`](.github/workflows) | GitHub Actions: `CI` (`ubuntu-latest` ve `windows-latest` üzerinde derleme ve test), `Coverage-guided fuzzing` (haftalık ve elle) ve `Release` (etiketle tetiklenen); commit SHA ile sabitlenmiş action'lar |

## Hızlı başlangıç

### İndirme

[Releases](https://github.com/ayberkaarda/Stratum/releases) sayfasında `win-x64` ve `linux-x64` için şunlar bulunur:

- `stratum-studio-v1.0.0-<rid>`: kendi çalışma zamanını içeren (self-contained) Stratum Studio; .NET kurulumu gerekmez. Arşivi açın ve Windows'ta `Stratum.Studio.exe`, Linux'ta `./Stratum.Studio` dosyasını çalıştırın.
- `stratum-cli-v1.0.0-<rid>`: Native AOT yürütülebilir dosyası olarak `stratum` komut satırı aracı.

Sürüme ayrıca `Stratum.Engine` ve `Stratum.Abstractions` NuGet paketleri sembol paketleriyle birlikte (`.nupkg`, `.snupkg`; nuget.org'da yayınlanmaz) ve tüm dosyaları kapsayan bir `SHA256SUMS` dosyası eklenir.

Windows arşivleri `.zip`, Linux arşivleri `.tar.gz` biçimindedir. Sürümdeki değişiklikler [docs/releases/v1.0.0.md](docs/releases/v1.0.0.md) dosyasındadır (İngilizce).

### Komut satırı aracı

```sh
stratum put data/orders order:1001 pending --sync always
stratum get data/orders order:1001
stratum scan data/orders --prefix order: --limit 20
stratum scan data/orders --from order:1000 --to order:2000 --reverse --keys-only
stratum stats data/orders
stratum flush data/orders
stratum compact data/orders --start order:0000 --end order:5000
stratum verify data/orders
stratum dump-sst data/orders/000005.sst --entries --verify
stratum dump-wal data/orders/000004.log --verify
stratum dump-manifest data/orders
stratum bench data/bench --workload fill-random --count 100000
stratum --json get data/orders order:1001
```

`--key-encoding` ya da `--value-encoding` `hex` veya `base64` demedikçe anahtarlar ve değerler UTF-8'dir; `put --value-file` değeri bir dosyadan okur. `repair` kapalı bir veritabanında çevrimdışı çalışır ve raporunu `--report` ile veritabanı dizininin dışına yazabilir. Bir veritabanı adlandıran her komut dizin kilidini alır; bu yüzden Studio'nun açık tuttuğu bir veritabanına karşı çalışamaz.

### Kütüphane

**Gereksinimler:** `global.json` dosyasında sabitlendiği gibi .NET SDK **11.0.100** ya da daha yeni bir özellik bandı. Kurulacak servis ya da yerel bağımlılık yoktur.

```sh
git clone https://github.com/ayberkaarda/Stratum.git
cd Stratum
dotnet build Stratum.slnx
dotnet test --solution Stratum.slnx
```

Paketler NuGet'te yayımlanmaz. Projenizden `src/Stratum.Engine/Stratum.Engine.csproj` dosyasına başvurun (`Stratum.Abstractions` onunla birlikte gelir) ya da iki projeyi `dotnet pack src/Stratum.Abstractions -c Release -o artifacts/packages` ve `src/Stratum.Engine` için aynı komutla yerel bir kaynağa paketleyin.

```csharp
using System.Buffers;
using System.Text;
using Stratum;

var options = new StratumOptions
{
    SyncMode = SyncMode.Interval,         // the default: the WAL is synced every 100 ms
    Compression = BlockCompression.Zstd,  // or Deflate, or None
    BloomBitsPerKey = 10,
};
await using StratumDb db = await StratumDb.OpenAsync("data/orders", options);

// A single put is a one-operation atomic batch.
await db.PutAsync("order:1001"u8.ToArray(), "pending"u8.ToArray());

// A batch commits atomically under one contiguous sequence range.
using (var batch = new WriteBatch())
{
    batch.Put("order:1001"u8, "shipped"u8)
         .Put("order:1002"u8, "pending"u8)
         .Delete("order:0999"u8);

    // Per-write override: sync the WAL before acknowledging.
    await db.WriteAsync(batch, new WriteOptions { SyncMode = SyncMode.Always });
}

// Point lookup into a caller-owned buffer.
var value = new ArrayBufferWriter<byte>();
if (db.TryGet("order:1001"u8, value))
{
    Console.WriteLine(Encoding.UTF8.GetString(value.WrittenSpan)); // shipped
}

// A snapshot keeps reading the sequence it was taken at.
using (Snapshot snapshot = db.AcquireSnapshot())
{
    await db.PutAsync("order:1001"u8.ToArray(), "delivered"u8.ToArray());
    value.Clear();
    db.TryGet("order:1001"u8, value, new ReadOptions { Snapshot = snapshot });
    Console.WriteLine(Encoding.UTF8.GetString(value.WrittenSpan)); // shipped
}

// Ordered range scan over [order:, order;).
using (StratumIterator it = db.CreateIterator(new ReadOptions
{
    LowerBound = "order:"u8.ToArray(),
    UpperBound = "order;"u8.ToArray(),
}))
{
    for (it.SeekToFirst(); it.IsValid; it.Next())
    {
        Console.WriteLine($"{Encoding.UTF8.GetString(it.Key)} = {Encoding.UTF8.GetString(it.Value)}");
    }
}

// Seal the MemTable and flush it to an L0 table, then compact the whole key range.
await db.FlushAsync();
await db.CompactRangeAsync(null, null);

// Check every live table, WAL segment and the manifest.
VerifyReport report = await db.VerifyAsync();
Console.WriteLine($"{report.FilesChecked} files checked, valid: {report.IsValid}");
```

Anahtarlar 1 ile 4.096 bayt, değerler 0 ile 4 MiB arasındadır. Varsayılan karşılaştırıcı işaretsiz baytları sözlük sırasına göre dizer. `StratumDb`'nin tüm üyeleri iş parçacığı açısından güvenlidir; her iterator aynı anda tek bir tüketici tarafından kullanılır. Her seçenek, varsayılanı ve sınırlarıyla birlikte `StratumOptions` üzerinde ve [mimarinin 14. bölümünde](docs/ARCHITECTURE.md#14-final-public-api) belgelenmiştir.

### Kaynaktan Studio

```sh
dotnet run --project src/Stratum.Studio -c Release
```

## Test ve kalite kapıları

| Katman | Komut (depo kökünden) | Notlar |
|---|---|---|
| birim | `dotnet test --project tests/Stratum.Engine.Tests` | Bileşenlere göre aynalanmış: altın vektörlere karşı temel yapılar, WAL, yazma yolu, MemTable, SSTable'lar, önbellekler, sürümler, flush ve sıkıştırma, okumalar, kurtarma, tanılama ve inceleme, dosya sistemleri ve veritabanı yüzü |
| entegrasyon | `dotnet test --project tests/Stratum.Engine.IntegrationTests` | Sıralı bir referans modele karşı `ModelTests` ve `ConcurrentModelTests`, çökme enjeksiyonu için `WalCrashTests`, `LsmCrashTests` ve `FragmentCrashTests`, `RecoveryLifecycleTests` ve stres paketinin altı saniyelik varsayılan çalıştırması |
| stres | `dotnet test --project tests/Stratum.Engine.IntegrationTests --filter-namespace Stratum.Engine.IntegrationTests.Stress` | `STRATUM_STRESS_SECONDS` (1-3600) ve `STRATUM_STRESS_SEED` bir çalıştırmayı uzatır ve yeniden üretir; bkz. [stres README'si](tests/Stratum.Engine.IntegrationTests/Stress/README.md) |
| CLI | `dotnet test --project tests/Stratum.Cli.Tests` | İnsan okuyabilir ve JSON çıktılı komutlar, kodlamalar, çıkış kodları, bakım ve dosya dökümleri |
| Studio arayüzsüz | `dotnet test --project tests/Stratum.Studio.Tests` | Skia çizimli Avalonia.Headless: gerçek veritabanları üzerinde servisler ve view model'ler, bağlama hatası olmadan iki temada işlenen her sayfa, arayüzsüz platform üzerinden sürülen girdi; hiçbir pencere gösterilmez |
| fuzz yeniden oynatma | `dotnet test --project fuzz/Stratum.Fuzz.Tests` | Her hedefin korpusunu ve regresyon girdilerini yeniden oynatır; CI ayrıca harness'ın `replay` komutunu çalıştırır |
| kapsam | `dotnet test --solution Stratum.slnx -c Release --coverage --coverage-output-format cobertura --coverage-settings coverage.settings.xml` | CI'daki test adımı; [`coverage.settings.xml`](coverage.settings.xml) derlenmiş XAML'i ve derleyicinin ürettiği kodu dışarıda bırakır |
| derleme | `dotnet build Stratum.slnx -c Release -warnaserror` | Nullable analizi, `latest-recommended` çözümleyiciler ve kod stili hata sayılır |
| biçim | `dotnet format Stratum.slnx --verify-no-changes` | `.editorconfig`'ten herhangi bir biçim ya da stil sapmasında başarısız olur |
| AOT yayımlama | `dotnet publish src/Stratum.Cli -c Release -r linux-x64 -p:PublishAot=true -warnaserror` | Uyarılar hata sayılarak Native AOT; Windows'ta `win-x64` kullanın |
| paket denetimi | `dotnet pack src/Stratum.Engine -c Release -o artifacts/packages` | NuGet paketini readme'si ve sembolleriyle oluşturur; `src/Stratum.Abstractions` için de aynısı |
| kıyaslamalar | `dotnet run -c Release --project bench/Stratum.Benchmarks -- --smoke` | Her iş yükü süreç içinde, küçük bir veri kümesiyle; `--smoke` olmadan [docs/TUNING.md](docs/TUNING.md) dosyasının arkasındaki tam BenchmarkDotNet çalıştırmasıdır |
| ekran görüntüleri | `STRATUM_CAPTURE_DOCS=1 dotnet test --project tests/Stratum.Studio.Tests --filter-class Stratum.Studio.Tests.Docs.ReadmeScreenshotTests` | `docs/images` altındaki görüntüleri yeniler; değişken tanımlı değilse atlanır |

### CI

Pull request'ler ve `main`'e yapılan push'lar `CI` iş akışını çalıştırır: `ubuntu-latest` ve `windows-latest` üzerinde matris halinde bir `Build and test` işi; böylece hem Unix hem de Windows dayanıklılık yolları çalıştırılmış olur. Her iş paketleri geri yükler, Release kipinde uyarıları hata sayarak derler, tüm testleri kapsamla çalıştırır, biçimi doğrular, fuzz korpusunu ve regresyon girdilerini yeniden oynatır, CLI'ı Native AOT ile yayımlar, kütüphane paketlerini oluşturur ve Cobertura raporlarını yükler. `Coverage-guided fuzzing` iş akışı her pazartesi Ubuntu üzerinde her hedefi AFL++ altında çalıştırır; elle de hedef başına 1-30 dakikalık sürelerle başlatılabilir ve kaydedilen bir çökme ya da takılma işi başarısız kılar. `Release` iş akışı sürüm etiketlerinde çalışır, kapıları yineler ve Studio ile CLI arşivlerini GitHub Release'e ekler. Pull request'ler birleştirilmeden önce CI yeşil olmalıdır.

## Dayanıklılık garantileri

Stratum, diske başarılı bir flush'ı gerçekten uygulayan yerel bir depolama varsayar. Böyle bir depolamada:

- **Onaylanan, görünürdür.** Snapshot kullanmayan bir okuma, başlamadan önce onaylanmış her yazmayı görür. Snapshot kullanan bir okuma ya da iterator, tam olarak snapshot'ın sıra numarasındaki durumu görür. Snapshot'sız oluşturulan bir iterator, ömrü boyunca oluşturulduğu andaki durumu görür; bu yüzden sonrasında onaylanan yazmalar, üzerine yazmalar ve silmeler ona görünmez.
- **`Always`**, yazma onaylanmadan önce WAL'ı senkronize eder. Yazma, süreç çökmesinden ya da güç kesintisinden sağ çıkar.
- **`Interval`** (varsayılan), WAL'a eklemeden sonra onay verir. Arka plandaki bir zamanlayıcı log'u varsayılan olarak 100 ms'de bir senkronize eder.
- **`None`** kendi adına senkronizasyon planlamaz. Yazma, bir sonraki `Always` yazmasında, `FlushAsync` çağrısında ya da düzgün bir `DisposeAsync` ile kalıcı hale gelir.
- **Çökmeden sonra bir önek kalır.** Kurtarma, batch'leri commit sırasıyla belirli bir noktaya kadar geri getirir. Bu nokta `Always` ile onaylanmış her batch'i içerir ve hiçbir batch kısmen uygulanmaz. `Interval` ve `None` yazmaları yalnızca son kalıcı noktadan sonraki bir son ek olarak kaybolabilir.
- **Yırtık kuyruklar kesilir, diğer hasarlar bildirilir.** En yeni WAL segmentinin sonundaki eksik bir kayıt, ardından gelen her şeyle birlikte atılır. Daha eski bir segmentteki hasar ortam bozulmasıdır: açılış `StratumCorruptionException` ile başarısız olur; `ParanoidChecks` kapatılmışsa hasarlı kayıtlar önek garantisi olmadan atlanır.
- **Başarısız bir senkronizasyon yazmaları durdurur.** Gerekli bir senkronizasyon başarısız olduğunda ya da bir G/Ç hatası WAL veya manifest ilerlemesini belirsiz bıraktığında veritabanı, arkasında duramayacağı bir başarıyı bildirmek yerine sonraki yazmaları ve metadata kurulumunu reddeder; yeniden açılış kurtarmayı çalıştırır.
- **Bir dizinin sahibi tek bir süreçtir.** İkinci bir açılış, aynı süreç içinde bile olsa, `DatabaseLockedException` fırlatır.

Sessiz ortam bozulması, motor dışında değiştirilmiş dosyalar ve flush'ı yok sayan depolama bu sözleşmenin dışındadır; `VerifyAsync` hasarı bulur, çevrimdışı `RepairAsync` hâlâ geçerli olanı önek garantisi olmadan kurtarır. Sözleşmenin kesin hali [mimarinin 9. bölümünde](docs/ARCHITECTURE.md#9-open-recovery-and-crash-contract), her dayanıklılık adımının Unix ve Windows çağrılarına nasıl karşılık geldiği ise [ADR 0010](docs/adr/0010-platform-durability.md)'da anlatılır.

## Proje durumu

Stratum 1.0.0 ilk sürümdür; sürüm notları [docs/releases/v1.0.0.md](docs/releases/v1.0.0.md) dosyasındadır. Kapsam, faz faz ve her düğümün arkasındaki kod, test ve ADR ile birlikte [docs/MINDMAP.md](docs/MINDMAP.md) dosyasında izlenir.

### Bilinen sınırlamalar

- **Metrik dinleyicileri motor iş parçacıklarında çalışır.** `System.Diagnostics.Metrics`, bir `MeterListener`'ı ölçümü kaydeden iş parçacığında eşzamanlı olarak çağırır: yazar döngüsü, bir flush ya da sıkıştırma işi veya bir okumanın iş parçacığı. Bloklayan bir dinleyici o iş parçacığını durdurur; geri çağrıları kısa ve bloklamayan tutun.
- **Snapshot yöneticisi sabitli sürümlerin yalnızca sayısını gösterir.** Genel API kaç sürümün sabitli olduğunu söyler, hangileri olduğunu söylemez; bu yüzden Studio her snapshot'ın canlı tuttuğu sürümleri listeleyemez.
- **Studio arayüzsüz olarak doğrulanır.** Her sayfa iki temada Skia çizimli Avalonia.Headless üzerinden işlenir ve sürülür; gerçek bir masaüstü pencere yöneticisine karşı otomatik test yoktur.
- **Kısa fuzz kampanyaları.** Haftalık kampanya her hedefe birkaç dakika ayırır; bu da onu kapsamlı bir arama değil, düzenli bir denetim yapar.
- **NuGet yayını yok.** Kütüphane paketleri CI'da oluşturulup denetlenir ama yayımlanmaz; projelere başvurun ya da yerelde paketleyin.
- **Yalnızca Windows ve Linux.** Sürüm arşivleri `win-x64` ve `linux-x64` için vardır. Kod macOS için de derlenir, `F_FULLFSYNC` yolu dahil; ama orada hiçbir şey çalıştırılmaz.

## Depo yapısı

```text
Stratum/
├── src/
│   ├── Stratum.Abstractions/            Genel sözleşmeler: seçenekler, karşılaştırıcılar, iterator, snapshot'lar, hatalar, olaylar, istatistikler, inceleme modelleri
│   ├── Stratum.Engine/
│   │   ├── StratumDb*.cs                Genel giriş noktası, yaşam döngüsü koordinasyonu, inceleme, doğrulama ve onarım
│   │   ├── IO/                          Dosya sistemi sözleşmesi, fiziksel ve hata enjekte eden uygulamalar, kilit, dayanıklılık
│   │   ├── Primitives/                  Kodlamalar, iç anahtarlar, arena, sağlama toplamı, hash, karşılaştırıcılar
│   │   ├── Write/                       WriteBatch, kabul kuyruğu, grup commit
│   │   ├── Wal/                         Log çerçeveleme, yazıcı ve okuyucu
│   │   ├── MemTable/                    Skip list MemTable ve iterator'lar
│   │   ├── SSTable/                     Bloklar, filtreler, sıkıştırma, tablo oluşturucu ve okuyucu
│   │   ├── Cache/                       Blok önbelleği ve tablo önbelleği
│   │   ├── Version/                     Manifest, sürümler, yayımlama ve referans muhasebesi
│   │   ├── Compaction/                  Flush, seviyeli seçim, birleştirme ve dosya toplama
│   │   ├── Read/                        Okuma görünümleri, nokta sorguları, birleştiren iterator'lar, snapshot'lar
│   │   ├── Recovery/                    Açılış, WAL yeniden oynatımı, doğrulama ve onarım
│   │   └── Diagnostics/                 Olaylar, istatistikler, metrikler ve dosya inceleme
│   ├── Stratum.Cli/                     stratum komut satırı aracı
│   └── Stratum.Studio/                  Avalonia masaüstü uygulaması: kabuk, servisler, view model'ler, görünümler, özel kontroller
├── tests/
│   ├── Stratum.Engine.Tests/            Bileşenlere göre aynalanmış birim testleri
│   ├── Stratum.Engine.IntegrationTests/ Model tabanlı, çökme enjeksiyonlu ve stres paketleri
│   ├── Stratum.Cli.Tests/               Komut, çıktı ve çıkış kodu testleri
│   └── Stratum.Studio.Tests/            Arayüzsüz görünüm, view model ve servis testleri, README ekran görüntüleri
├── bench/Stratum.Benchmarks/            BenchmarkDotNet paketi
├── fuzz/                                SharpFuzz harness'ı, korpus, regresyon girdileri ve yeniden oynatma testleri
├── docs/                                Mimari, disk formatı, zihin haritası, ayarlama, ADR'ler, sürüm notları, ekran görüntüleri
├── .github/workflows/                   CI, fuzzing ve sürüm
├── Stratum.slnx                         Çözüm dosyası
├── global.json                          SDK sabitlemesi ve test çalıştırıcısı
├── coverage.settings.xml                CI'ın kullandığı kapsam dışlamaları
├── Directory.Build.props                Ortak derleme ayarları, kalite kapıları ve paket metadatası
└── Directory.Packages.props             Merkezi paket sürümleri
```

## Dokümantasyon

Belgeler İngilizcedir.

| Belge | İçerik |
|---|---|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Bileşenler, eşzamanlılık ve kapanış, yazma ve okuma yolları, flush ve sıkıştırma, kurtarma ve çökme sözleşmesi, platform dayanıklılığı, önbellekler, olaylar ve metrikler, genel API, Studio ve CLI tasarımı |
| [docs/FORMAT.md](docs/FORMAT.md) | Bayt düzeyinde formatlar: kurallar, iç anahtarlar, dosya adlandırma, LOCK ve CURRENT, log çerçeveleme, WAL kayıtları ve batch'ler, manifest, SSTable'lar, altın vektörler, sınırlar, uyumluluk |
| [docs/adr/README.md](docs/adr/README.md) | 0001-0013 numaralı ADR'lerin dizini: çalışma zamanı, skip list eşzamanlılığı, grup commit, sağlama toplamı, log çerçeveleme, bloom boyutlandırma, sıkıştırma kodekleri, sıkıştırma seçimi, blok önbelleği, platform dayanıklılığı, Avalonia, unsafe kod politikası, Studio'nun elle çizilen grafikleri |
| [docs/TUNING.md](docs/TUNING.md) | Kıyaslama yöntemi, makine, temel sonuçlar, çalıştırmaların motor metrikleri ve gerileme politikası |
| [docs/MINDMAP.md](docs/MINDMAP.md) | Kapsam sözleşmesi: kapsamdaki her düğüm; fazı, durumu, kod yolu, test yolu ve ADR'siyle |
| [docs/releases/v1.0.0.md](docs/releases/v1.0.0.md) | 1.0.0 sürüm notları |
| [fuzz/README.md](fuzz/README.md) | Fuzz hedefleri, korpus yeniden oynatma, yerel kampanyalar ve haftalık CI kampanyası |

## Katkı

Bu kişisel bir portfolyo projesidir ve şu an dışarıdan katkıya açık değildir; sorun bildirimleri ve öneriler memnuniyetle karşılanır. İş akışı şöyledir: her değişiklik için bir dal, küçük Conventional Commits (`feat`, `fix`, `docs`, `test`, `build`), pull request öncesinde yerelde çalıştırılan yukarıdaki derleme, test ve biçim kapıları ve birleştirmeden önce yeşil CI. Disk formatına dokunan her değişiklik, aynı pull request içinde [docs/FORMAT.md](docs/FORMAT.md) dosyasını ve altın vektörlerini günceller.

## Lisans

[MIT Lisansı](LICENSE) ile yayımlanmıştır. Stratum Studio, Inter ve JetBrains Mono yazı tiplerini SIL Open Font License altında içerir; bkz. [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
