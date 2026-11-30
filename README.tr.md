<div align="center">

# Stratum

**.NET 11 için gömülü, sıralı bir anahtar-değer depolama motoru: C# ile sıfırdan yazılmış bir log-structured merge ağacı; çökme tutarlılığı sözleşmesi testlerle her depolama sınırında denetlenir.**

[English](README.md) | Türkçe

[![CI](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml/badge.svg)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![Build and test (ubuntu-latest)](https://img.shields.io/github/check-runs/ayberkaarda/Stratum/main?nameFilter=Build%20and%20test%20%28ubuntu-latest%29&label=Build%20and%20test%20%28ubuntu-latest%29)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![Build and test (windows-latest)](https://img.shields.io/github/check-runs/ayberkaarda/Stratum/main?nameFilter=Build%20and%20test%20%28windows-latest%29&label=Build%20and%20test%20%28windows-latest%29)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

<img src="docs/images/studio-lsm-visualizer-dark.png" alt="Stratum Studio LSM ağacı görselleştiricisinin koyu temadaki tasarım önizlemesi: L0'dan L6'ya kadar seviyeler anahtar aralığı şeritleri olarak çizilmiş, L1'den L2'ye bir sıkıştırma vurgulanmış; üstte etkin MemTable, değişmez kuyruk ve yazma duraklatma göstergesi, sağda seçili SSTable'ın ayrıntıları, çalışan işler ve motor olayları" width="900">

</div>

**Göz atmaya değer:**

- **Her depolama sınırında denetlenen bir çökme sözleşmesi.** Çökme paketi bir WAL iş yükündeki her yazma, flush, oluşturma, kesme (truncate) ve dizin senkronizasyonunu öncesi ve sonrasıyla kaydeder; ardından üç senkronizasyon kipinin her birinde, her sınırda on hasar çeşidiyle çökme tetikler: senkronize edilmemiş verinin kaybı, 1, 6, 19 ve 32.775 baytlık yırtık yazmalar, sıfırla dolu bir alan, iki sabit sayfa geri yazma maskesi ve tohumlu iki geri yazma sıralaması. Her yeniden açılış, commit edilen batch'lerin atomik bir önekini kurtarmak zorundadır ([`WalCrashTests`](tests/Stratum.Engine.IntegrationTests/WalCrashTests.cs), [mimari bölüm 9](docs/ARCHITECTURE.md#9-open-recovery-and-crash-contract)).
- **Son WAL segmentinin belirli bir ana kadar kurtarılması.** En yeni segmentin yeniden oynatımı ilk sağlama toplamı ya da çerçeve hatasında durur ve sonrasındaki her şeyi atar; senkronize edilmemiş yazmalara ait olabilecekleri için eksiksiz kayıtları bile. Kesilen kısım, yeni yazmalar kabul edilmeden önce kırpılır ve diske yazılır; daha eski, zaten senkronize edilmiş bir segmentteki hasar ise bozulma olarak bildirilir ([ADR 0005](docs/adr/0005-log-block-framing.md), [FORMAT 5.4](docs/FORMAT.md#54-recovery-policy-for-damaged-logs)).
- **Kilitsiz, tek yazarlı bir skip list.** Düğümler, bir arena üzerine kurulu yalnızca eklemeli dilimlere işaret eden tamsayı kimlikleridir; bağlantılar `Volatile.Write` ile yayımlanır ve `Volatile.Read` ile okunur, bu yüzden okuyucular hiçbir zaman kilit almaz. Bir grup, ancak tüm girdileri bağlandıktan sonra son sıra numarası yayımlandığında görünür olur ([ADR 0002](docs/adr/0002-skip-list-concurrency.md)).
- **Hatada duran grup commit.** Tek bir yazar, sınırlı bir kuyruğu (1.024 istek, 64 MiB) en fazla 1 MiB'lık gruplara boşaltır ve her grubu tek bir WAL kaydı olarak yazar. Karışık bir grup içindeki en güçlü senkronizasyon kipine uyar (`Always` > `Interval` > `None`); gerekli bir senkronizasyon başarısız olursa, yeniden denenip sahte bir başarıya dönüştürülmek yerine yazma yolu kalıcı olarak durur ([ADR 0003](docs/adr/0003-write-queue-group-commit.md)).
- **Altın vektörlü, bayt düzeyinde formatlar.** [docs/FORMAT.md](docs/FORMAT.md) diskteki her yerleşimi bayt bayt tanımlar ve baytlarını ve sağlama toplamlarını testlerin yeniden ürettiği çözümlü örneklerle biter: varint'ler, iç anahtarlar, sağlama toplamları ve tek parçalı WAL kaydı ([FORMAT 9](docs/FORMAT.md#9-worked-examples-golden-vectors)).
- **Üçüncü taraf bağımlılık yok.** Motor, temel sınıf kütüphanesini (BCL) ve Microsoft'un `System.IO.Hashing` paketini kullanır. BCL'nin sunmadığı dayanıklılık işlemleri, örneğin dizin `fsync`'i, `F_FULLFSYNC` ve Windows'ta POSIX anlamlı yeniden adlandırma, `LibraryImport` birlikte çalışmasıyla çağrılır; iki proje de AOT uyumlu ve kırpılabilir olarak işaretlidir ([ADR 0010](docs/adr/0010-platform-durability.md), [ADR 0012](docs/adr/0012-unsafe-code-policy.md)).

## Özellikler

### Şu an hazır

Faz 0-2 birleştirildi: temel altyapı ve yazma yolunun tamamı.

- **Atomik yazma batch'leri.** `WriteBatch`, tek bir ardışık sıra numarası aralığı altında birlikte commit edilen put ve delete işlemlerini toplar. Tekil put ve delete işlemleri tek işlemli batch'lerdir; boş bir değer, silmeden farklıdır.
- **Bloklara çerçevelenmiş write-ahead log.** Kayıtlar 32 KiB'lık bloklara parçalar halinde bölünür ve `checksum32` (kırpılmış XxHash3, [ADR 0004](docs/adr/0004-checksum32-xxhash3.md)) ile korunur.
- **Skip list MemTable:** tek yazar ve sayısı sınırsız, kilitsiz eşzamanlı okuyucular.
- **Yazma başına senkronizasyon kipiyle grup commit.** `Always`, `Interval` (varsayılan; 100 ms'de bir senkronize edilir) ve `None`; veritabanı düzeyinde ayarlanır ve her yazmada geçersiz kılınabilir.
- **Veritabanı API'si.** `StratumDb` bir veritabanını açar ya da oluşturur, yazar, çağıranın sahip olduğu bir arabelleğe okur, gezinir (sınırlı, önekli ve iki yönlü, seek ile) ve kapatır. Dizin üzerinde özel bir kilit tutar ve salt okunur kipi destekler.
- **Hata enjekte eden dosya sistemi.** Bellek içi bir dosya sistemi yazmaları yırtabilir, sıfırla dolu alanlar bırakabilir, senkronize edilmemiş veriyi düşürebilir, sayfa geri yazma sırasını değiştirebilir ve senkronize edilmemiş dizin işlemlerini kaybedebilir.
- **Model tabanlı, eşzamanlı ve çökme enjeksiyonlu test paketleri:** rastgele çalıştırmaları sıralı bir referans modele, her çökmeyi de batch öneki sözleşmesine göre denetler.

> Faz 4'e kadar bir veritabanı, WAL segmentleriyle desteklenen tek bir MemTable'dır. Açılışta her segment belleğe yeniden oynatılır, bu yüzden veri kümesi belleğe sığmalıdır. Bkz. [mimarinin Ek A'sı](docs/ARCHITECTURE.md#appendix-a-interim-behavior-by-delivery-phase).

### Yol haritası

Kapsam ve fazlar [docs/MINDMAP.md](docs/MINDMAP.md) dosyasını izler; bu dosya kapsamdaki her düğümü koduna, testlerine ve ADR'sine bağlar.

| Faz | Kapsam |
|---|---|
| 3 | SSTable'lar: yeniden başlama noktalı, önek sıkıştırmalı veri blokları, index ve metaindex blokları, footer ve özellikler, dosya ve önek bloom filtreleri, blok sıkıştırma (None, Deflate, Zstd), parçalı LRU blok önbelleği ve tablo önbelleği, ilk dosya inceleme API'si |
| 4 | Manifest ve sürümler, MemTable döndürme ve flush, seviyeli sıkıştırma (leveled compaction), eskimiş dosyaların toplanması, seviyeler arası birleştiren iterator, sıra numarasına dayalı snapshot'lar, yazma duraklatma ve geri basınç, motor olayları, `System.Diagnostics.Metrics` üzerinden metrikler |
| 5 | Çevrimdışı doğrulama ve onarım, `stratum` komut satırı aracı (Native AOT), BenchmarkDotNet paketi, eşzamanlılık stres testleri, format fuzzing |
| 6A | Stratum Studio: bağlantı ve oturum, anahtar gezgini, değer düzenleyici, snapshot yöneticisi |
| 6B | Stratum Studio: LSM ağacı görselleştiricisi, metrik paneli, SSTable ve WAL denetçileri, iş yükü laboratuvarı, arayüzsüz view-model testleri |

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
        W8 -.-> W9["Dolan MemTable'ı döndür, L0'a<br/>flush et, seviyeli sıkıştırma"]
    end

    subgraph ReadPath["Okuma yolu"]
        direction TB
        R1["TryGet, CreateIterator"] --> R2["Görünür sıra numarasını yakala"]
        R2 --> R3["Etkin MemTable<br/>kilitsiz okuma"]
        R3 -.-> R4["Değişmez MemTable'lar"]
        R4 -.-> R5["L0 SSTable'ları, en yeni önce"]
        R5 -.-> R6["L1-L6<br/>bloom filtresi, index, blok önbelleği"]
    end

    WritePath -- "yayımlanan sıra numarası" --> ReadPath

    classDef planned stroke-dasharray: 5 4
    class R4,R5,R6,W9 planned
```

1. Bir yazma doğrulanır ve bir `WriteBatch`'e kopyalanır, ardından hem istek sayısını hem de tuttukları baytları sınırlayan bir kuyrukta bekler.
2. Tek bir yazar döngüsü kuyruğu bir gruba boşaltır, her batch'e kendi ardışık sıra numarası aralığını verir ve grubun tamamını tek bir WAL kaydı olarak ekler.
3. WAL, gruptaki en güçlü kip istediğinde senkronize edilir: `Always` için hemen, `Interval` için arka plandaki bir zamanlayıcıyla.
4. Grup skip list MemTable'a bağlanır, son sıra numarası yayımlanır ve çağıranlara ancak bundan sonra onay verilir.
5. Bir okuma yayımlanmış sıra numarasını yakalar ve daha yenisini yok sayar; böylece bir grubun yalnızca bir kısmını asla görmez ve hiçbir zaman kilit almaz.

Kesik çizgili düğümler Faz 3 ve 4 ile gelir. Sahiplik ve kapanış, kurtarma, okuma yolu, son genel API ile Studio ve CLI mimarisi dahil tasarımın tamamı [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) dosyasında (İngilizce), arkasındaki kararlar [docs/adr/](docs/adr/README.md) altındadır.

## Ekran görüntüleri

Bunlar çalışan bir uygulamadan alınmış görüntüler değil, tasarım tuvalinden arayüzsüz (headless) olarak işlenmiş Stratum Studio tasarım önizlemeleridir: Avalonia masaüstü uygulaması Faz 6'da gelir. Ekrandaki veriler örnek amaçlıdır.

### LSM ağacı görselleştiricisi

Anahtar aralığı şeritleri olarak çizilmiş seviyeler; flush ve sıkıştırma girdileri ve çıktıları, yazma duraklatma göstergesi, çalışan işler ve motor olay akışı.

| Açık | Koyu |
|---|---|
| ![LSM ağacı görselleştiricisi, açık tema](docs/images/studio-lsm-visualizer-light.png) | ![LSM ağacı görselleştiricisi, koyu tema](docs/images/studio-lsm-visualizer-dark.png) |

### Anahtar gezgini ve değer düzenleyici

Sayfalamalı aralık, önek ve seek taramaları; hex, UTF-8 ve JSON değer görünümü ve atomik olarak uygulanan bekleyen bir batch.

| Açık | Koyu |
|---|---|
| ![Anahtar gezgini ve değer düzenleyici, açık tema](docs/images/studio-key-explorer-light.png) | ![Anahtar gezgini ve değer düzenleyici, koyu tema](docs/images/studio-key-explorer-dark.png) |

### Metrik paneli

Verim, gecikme yüzdelikleri, motor baskısı, yazma, okuma ve alan büyütmesi (amplification), önbellek ve bloom verimliliği.

| Açık | Koyu |
|---|---|
| ![Metrik paneli, açık tema](docs/images/studio-metrics-light.png) | ![Metrik paneli, koyu tema](docs/images/studio-metrics-dark.png) |

### SSTable denetçisi

Dosya yerleşimi, footer, özellikler ve bloom filtresi, blok başına sağlama toplamları ve bir bloğun çözülmüş girdileri.

| Açık | Koyu |
|---|---|
| ![SSTable denetçisi, açık tema](docs/images/studio-sstable-inspector-light.png) | ![SSTable denetçisi, koyu tema](docs/images/studio-sstable-inspector-dark.png) |

### WAL denetçisi

Bir segmentin 32 KiB'lık blok haritası, kayıtları ve parçaları, bir batch'in içeriği ve yırtık kuyruk bulgusu.

| Açık | Koyu |
|---|---|
| ![WAL denetçisi, açık tema](docs/images/studio-wal-inspector-light.png) | ![WAL denetçisi, koyu tema](docs/images/studio-wal-inspector-dark.png) |

### İş yükü laboratuvarı

Genel API üzerinden, karalama amaçlı bir veritabanında çalıştırılan doldurma, okuma, üzerine yazma ve karışık iş yükleri; sonuçlar dışa aktarılabilir.

| Açık | Koyu |
|---|---|
| ![İş yükü laboratuvarı, açık tema](docs/images/studio-workload-lab-light.png) | ![İş yükü laboratuvarı, koyu tema](docs/images/studio-workload-lab-dark.png) |

### Tasarım sistemi

İki tema için renk belirteçleri (token), motor durum renkleri, yazı ölçeği, boşluklar ve kontroller.

![Stratum Studio tasarım sistemi, açık tema](docs/images/studio-design-system-light.png)

## Teknoloji yığını

| Bileşen | Yol | Yığın |
|---|---|---|
| engine | [`src/Stratum.Engine`](src/Stratum.Engine) | .NET 11 üzerinde C# 15, `System.IO.Hashing` 11.0.0, dayanıklılık işlemleri için `LibraryImport` birlikte çalışması, AOT uyumlu ve kırpılabilir |
| abstractions | [`src/Stratum.Abstractions`](src/Stratum.Abstractions) | Genel sözleşmeler (seçenekler, karşılaştırıcılar, iterator, hatalar, olaylar, inceleme modelleri), yalnızca temel sınıf kütüphanesi |
| tests | [`tests`](tests) | Microsoft.Testing.Platform üzerinde xUnit v3 (`xunit.v3.mtp-v2` 4.0.3), `Microsoft.Testing.Extensions.CodeCoverage` 18.12.0 |
| build | [`global.json`](global.json), [`Directory.Build.props`](Directory.Build.props), [`Directory.Packages.props`](Directory.Packages.props) | .NET SDK 11.0.100 (`latestFeature` ileri sarma), geçişli sabitlemeli merkezi paket yönetimi, uyarılar hata olarak, `latest-recommended` çözümleyiciler, derlemede zorunlu kod stili, deterministik derlemeler |
| CI | [`.github/workflows`](.github/workflows) | GitHub Actions: tek `CI` iş akışı, `ubuntu-latest` ve `windows-latest` üzerinde derleme ve test, commit SHA ile sabitlenmiş action'lar |
| studio | planlandı | Avalonia ([ADR 0011](docs/adr/0011-avalonia-over-wpf.md)), Faz 6 |

## Hızlı başlangıç

**Gereksinimler:** `global.json` dosyasında sabitlendiği gibi .NET SDK **11.0.100** ya da daha yeni bir özellik bandı. Başka hiçbir şey gerekmez: kurulacak servis ya da yerel bağımlılık yoktur.

```sh
git clone https://github.com/ayberkaarda/Stratum.git
cd Stratum
dotnet build Stratum.slnx
dotnet test --solution Stratum.slnx
```

Stratum henüz paket olarak yayımlanmadı. Projenizden `src/Stratum.Engine/Stratum.Engine.csproj` dosyasına başvurun; `Stratum.Abstractions` onunla birlikte gelir.

```csharp
using System.Buffers;
using System.Text;
using Stratum;

var options = new StratumOptions { SyncMode = SyncMode.Interval };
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

// Durability barrier for everything acknowledged so far.
await db.FlushAsync();
```

Anahtarlar 1 ile 4.096 bayt, değerler 0 ile 4 MiB arasındadır. Varsayılan karşılaştırıcı işaretsiz baytları sözlük sırasına göre dizer. `StratumDb`'nin tüm üyeleri iş parçacığı açısından güvenlidir; her iterator aynı anda tek bir tüketici tarafından kullanılır.

## Test ve kalite kapıları

| Katman | Komut (depo kökünden) | Notlar |
|---|---|---|
| birim | `dotnet test --project tests/Stratum.Engine.Tests` | Bileşenlere göre aynalanmış: altın vektörlere karşı temel yapılar, WAL yazıcı ve okuyucu, yazma batch'i ve kuyruğu, eşzamanlılık dahil MemTable, dosya sistemleri, kilit ve çökme kalıcılığı |
| entegrasyon | `dotnet test --project tests/Stratum.Engine.IntegrationTests` | `ModelTests` (sabit regresyon tohumlarıyla, sıralı bir referans modele karşı rastgele çalıştırmalar), `ConcurrentModelTests` (bir snapshot modeline karşı eşzamanlı yazarlar ve okuyucular), `WalCrashTests` (her depolama sınırı, on hasar çeşidi), `RecoveryLifecycleTests` (yırtık kuyruklar, kurtarma amaçlı atlama, salt okunur kurtarma, yaşam döngüsü) |
| tek paket | `dotnet test --project tests/Stratum.Engine.IntegrationTests --filter-class Stratum.Engine.IntegrationTests.WalCrashTests` | Herhangi bir test sınıfı bu şekilde seçilebilir |
| kapsam | `dotnet test --solution Stratum.slnx -c Release --coverage --coverage-output-format cobertura` | CI'daki test adımı; Cobertura raporları `TestResults` klasörlerine yazılır |
| derleme | `dotnet build Stratum.slnx -c Release -warnaserror` | Nullable analizi, `latest-recommended` çözümleyiciler ve kod stili hata sayılır |
| biçim | `dotnet format Stratum.slnx --verify-no-changes` | `.editorconfig`'ten herhangi bir biçim ya da stil sapmasında başarısız olur |

### CI

Pull request'ler ve `main`'e yapılan push'lar tek bir iş akışı, `CI`, çalıştırır: `ubuntu-latest` ve `windows-latest` üzerinde matris halinde bir `Build and test` işi; böylece hem Unix hem de Windows dayanıklılık yolları çalıştırılmış olur. Her iş paketleri geri yükler, Release kipinde uyarıları hata sayarak derler, tüm testleri kapsamla çalıştırır, biçimi doğrular ve Cobertura raporlarını yükler. Pull request'ler birleştirilmeden önce CI yeşil olmalıdır.

## Dayanıklılık garantileri

Stratum, diske başarılı bir flush'ı gerçekten uygulayan yerel bir depolama varsayar. Böyle bir depolamada:

- **Onaylanan, görünürdür.** Bir yazma döndükten sonra her okuma ve iterator onu görür.
- **`Always`**, yazma onaylanmadan önce WAL'ı senkronize eder. Yazma, süreç çökmesinden ya da güç kesintisinden sağ çıkar.
- **`Interval`** (varsayılan), WAL'a eklemeden sonra onay verir. Arka plandaki bir zamanlayıcı log'u varsayılan olarak 100 ms'de bir senkronize eder.
- **`None`** kendi adına senkronizasyon planlamaz. Yazma, bir sonraki `Always` yazmasında, `FlushAsync` çağrısında ya da düzgün bir `DisposeAsync` ile kalıcı hale gelir.
- **Çökmeden sonra bir önek kalır.** Kurtarma, batch'leri commit sırasıyla belirli bir noktaya kadar geri getirir. Bu nokta `Always` ile onaylanmış her batch'i içerir ve hiçbir batch kısmen uygulanmaz. `Interval` ve `None` yazmaları yalnızca son kalıcı noktadan sonraki bir son ek olarak kaybolabilir.
- **Yırtık kuyruklar kesilir, diğer hasarlar bildirilir.** En yeni WAL segmentinin sonundaki eksik bir kayıt, ardından gelen her şeyle birlikte atılır. Daha eski bir segmentteki hasar ortam bozulmasıdır: açılış `StratumCorruptionException` ile başarısız olur; `ParanoidChecks` kapatılmışsa hasarlı kayıtlar önek garantisi olmadan atlanır.
- **Başarısız bir senkronizasyon yazmaları durdurur.** Gerekli bir senkronizasyon başarısız olduktan sonra veritabanı, arkasında duramayacağı bir başarıyı bildirmek yerine sonraki yazmaları reddeder.
- **Bir dizinin sahibi tek bir süreçtir.** İkinci bir açılış, aynı süreç içinde bile olsa, `DatabaseLockedException` fırlatır.

Sessiz ortam bozulması, motor dışında değiştirilmiş dosyalar ve flush'ı yok sayan depolama bu sözleşmenin dışındadır. Sözleşmenin kesin hali [mimarinin 9. bölümünde](docs/ARCHITECTURE.md#9-open-recovery-and-crash-contract), her dayanıklılık adımının Unix ve Windows çağrılarına nasıl karşılık geldiği ise [ADR 0010](docs/adr/0010-platform-durability.md)'da anlatılır.

## Depo yapısı

```text
Stratum/
├── src/
│   ├── Stratum.Abstractions/            Genel sözleşmeler: seçenekler, karşılaştırıcılar, iterator, hatalar, olaylar, inceleme modelleri
│   └── Stratum.Engine/
│       ├── StratumDb.cs                 Genel giriş noktası ve yaşam döngüsü koordinasyonu
│       ├── IO/                          Dosya sistemi sözleşmesi, fiziksel ve hata enjekte eden uygulamalar, kilit, dayanıklılık
│       ├── Primitives/                  Kodlamalar, iç anahtarlar, arena, sağlama toplamı, hash, karşılaştırıcılar
│       ├── Write/                       WriteBatch, kabul kuyruğu, grup commit
│       ├── Wal/                         Log çerçeveleme, yazıcı ve okuyucu
│       ├── MemTable/                    Skip list MemTable ve iterator'lar
│       └── Recovery/                    WAL yeniden oynatımı
├── tests/
│   ├── Stratum.Engine.Tests/            Bileşenlere göre aynalanmış birim testleri
│   └── Stratum.Engine.IntegrationTests/ Model tabanlı, eşzamanlı ve çökme enjeksiyonlu paketler
├── docs/                                Mimari, disk formatı, zihin haritası, ADR'ler, ekran görüntüleri
├── .github/workflows/                   CI
├── Stratum.slnx                         Çözüm dosyası
├── global.json                          SDK sabitlemesi ve test çalıştırıcısı
├── Directory.Build.props                Ortak derleme ayarları ve kalite kapıları
└── Directory.Packages.props             Merkezi paket sürümleri
```

## Dokümantasyon

Belgeler İngilizcedir.

| Belge | İçerik |
|---|---|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Bileşenler, eşzamanlılık ve kapanış, yazma ve okuma yolları, flush ve sıkıştırma, kurtarma ve çökme sözleşmesi, platform dayanıklılığı, önbellekler, olaylar ve metrikler, son genel API, Studio ve CLI tasarımı, fazlara göre geçici davranış |
| [docs/FORMAT.md](docs/FORMAT.md) | Bayt düzeyinde formatlar: kurallar, iç anahtarlar, dosya adlandırma, LOCK ve CURRENT, log çerçeveleme, WAL kayıtları ve batch'ler, manifest, SSTable'lar, altın vektörler, sınırlar, uyumluluk |
| [docs/adr/README.md](docs/adr/README.md) | 0001-0012 numaralı ADR'lerin dizini: çalışma zamanı, skip list eşzamanlılığı, grup commit, sağlama toplamı, log çerçeveleme, bloom boyutlandırma, sıkıştırma, sıkıştırma seçimi, blok önbelleği, platform dayanıklılığı, Avalonia, unsafe kod politikası |
| [docs/MINDMAP.md](docs/MINDMAP.md) | Kapsam sözleşmesi: kapsamdaki her düğüm; fazı, durumu, kod yolu, test yolu ve ADR'siyle |

## Katkı

Bu kişisel bir portfolyo projesidir ve şu an dışarıdan katkıya açık değildir; sorun bildirimleri ve öneriler memnuniyetle karşılanır. İş akışı şöyledir: her değişiklik için bir dal, küçük Conventional Commits (`feat`, `fix`, `docs`, `test`, `build`), pull request öncesinde yerelde çalıştırılan yukarıdaki derleme, test ve biçim kapıları ve birleştirmeden önce yeşil CI. Disk formatına dokunan her değişiklik, aynı pull request içinde [docs/FORMAT.md](docs/FORMAT.md) dosyasını ve altın vektörlerini günceller.

## Lisans

[MIT Lisansı](LICENSE) ile yayımlanmıştır.
