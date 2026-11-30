<div align="right"><a href="README.md">English</a></div>

# Stratum

**Log-structured merge tree üzerine kurulu, C# ile .NET 11 için sıfırdan yazılmış, gömülü ve sıralı bir anahtar-değer depolama motoru.**

[![CI](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/ayberkaarda/Stratum/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4.svg)](https://dotnet.microsoft.com/)

![Stratum Studio LSM ağacı görselleştiricisi, koyu tema](docs/images/studio-lsm-visualizer-dark.png)

<p align="center"><sub><b>Stratum Studio — tasarım önizlemesi (masaüstü uygulaması geliştirme aşamasında)</b></sub></p>

## Nedir

Stratum, bir .NET sürecine gömülen ve bayt anahtarlarla değerleri tek bir dizin içinde sıralı olarak saklayan bir kütüphanedir. Atomik yazma grupları (batch), çökme kurtarmalı bir write-ahead log (WAL), kilitsiz okumalar ve sıralı gezinme sunar; SSTable'lar, compaction, önbellekler ve snapshot'larla tam bir seviyeli (leveled) LSM ağacına doğru büyümektedir. Motor yalnızca .NET temel sınıf kütüphanesine ve `System.IO.Hashing` paketine bağımlıdır. Log çerçevelemesinden tablo düzenine kadar her disk formatı bu depoda tanımlanır ve burada gerçeklenir; üçüncü taraf depolama kütüphanesi kullanılmaz.

**Stratum Studio**, Avalonia ile yazılacak planlı masaüstü yardımcı uygulamadır. Bir veritabanını açar ve motorun ne yaptığını gösterir: canlı LSM ağacı görselleştiricisi, anahtar gezgini ve değer düzenleyici, metrik paneli, SSTable ve WAL inceleyicileri, iş yükü laboratuvarı ve snapshot yöneticisi. Bu README'deki ekran görüntüleri tasarım önizlemeleridir. Uygulamanın kendisi Faz 6'da gelecek.

## Özellikler

### Şu an kullanılabilir

Faz 0-2 birleştirildi: temel altyapı ve yazma yolunun tamamı.

- **Atomik yazma grupları.** `WriteBatch`, tek bir ardışık sıra numarası aralığında birlikte işlenen put ve delete işlemlerini toplar. Tekil put ve delete işlemleri tek işlemli gruplardır. Boş değer, silmeden ayrı bir durumdur.
- **Blok çerçeveli write-ahead log.** Kayıtlar 32 KiB'lık bloklara yayılan parçalara bölünür ve `checksum32` (kırpılmış XxHash3) ile korunur. Kurtarma belirli bir ana kadardır: en yeni segmentteki yarım kalmış kuyruk kesilir ve kusurdan sonraki hiçbir şey uygulanmaz.
- **Kilitsiz skip-list MemTable.** Tek bir yazıcı ve istenen sayıda eşzamanlı okuyucu, okuma yolunda kilit olmadan arena destekli bir skip list'i paylaşır.
- **Grup commit.** İstek sayısı ve bayt miktarıyla sınırlanan bir kabul kuyruğu, bekleyen grupları tek bir WAL kaydında birleştiren tek bir yazıcı döngüsünü besler. Her yazma bir senkronizasyon modu seçer (`Always`, `Interval` veya `None`); bir grup, içerdiği en güçlü moda uyar.
- **Çökmeye dayanıklı veritabanı API'si.** `StratumDb` bir veritabanını açar, oluşturur, yazar, okur, gezer (sınırlı, prefix'li ve çift yönlü, seek destekli) ve kapatır. Dizin üzerinde özel bir kilit tutar ve salt okunur modu destekler.
- **Hata enjekte eden dosya sistemi.** Bellek içi bir dosya sistemi yazmaları yarıda kesebilir, sıfırla dolu bölgeler bırakabilir, senkronize edilmemiş veriyi düşürebilir, sayfa geri yazım sırasını değiştirebilir ve senkronize edilmemiş dizin işlemlerini kaybedebilir.
- **Model tabanlı ve çökme enjeksiyonlu testler.** Rastgele çalıştırmalar, eşzamanlı yazıcılar ve okuyucular dahil, sıralı bir referans modelle karşılaştırılır. Çökme testleri her depolama sınırında bir çökme simüle eder ve yeniden açılışın, yarım grup içermeyen kalıcı bir önek (prefix) kurtardığını doğrular.
- **Windows ve Ubuntu üzerinde CI.** Uyarılar hata sayılır, testler kapsam ölçümüyle çalışır ve kod biçimi doğrulanır.

> Faz 4'e kadar bir veritabanı, WAL segmentleriyle desteklenen tek bir MemTable'dır. Açılışta tüm segmentler belleğe yeniden oynatılır, bu yüzden veri kümesinin belleğe sığması gerekir. Bkz. [mimari belgesinin Ek A bölümü](docs/ARCHITECTURE.md#appendix-a-interim-behavior-by-delivery-phase).

### Yol haritası

Kapsam ve fazlar [docs/MINDMAP.md](docs/MINDMAP.md) dosyasını izler.

| Faz | Kapsam |
|---|---|
| 3 | SSTable'lar: restart noktalı, prefix sıkıştırmalı veri blokları, index ve metaindex blokları, footer ve properties, dosya geneli ve prefix bloom filtreleri, blok sıkıştırma (None, Deflate, Zstd), parçalı (sharded) LRU blok önbelleği ve tablo önbelleği, ilk dosya inceleme API'si |
| 4 | Manifest ve sürümler, MemTable rotasyonu ve flush, seviyeli compaction, eski dosyaların toplanması, seviyeler arası birleştiren iterator, sıra numarası tabanlı snapshot'lar, yazma duraklatma ve geri basınç, motor olayları, `System.Diagnostics.Metrics` üzerinden metrikler |
| 5 | Çevrimdışı doğrulama ve onarım, `stratum` komut satırı aracı (Native AOT), BenchmarkDotNet paketi, eşzamanlılık stres testleri, format fuzzing |
| 6A | Studio: bağlantı ve oturum, anahtar gezgini, değer düzenleyici, snapshot yöneticisi |
| 6B | Studio: LSM ağacı görselleştiricisi, metrik paneli, SSTable ve WAL inceleyicileri, iş yükü laboratuvarı, ekransız (headless) view-model testleri |

Bilinçli olarak kapsam dışı: SQL, ağ sunucusu veya replikasyon, atomik grupların ötesinde çok anahtarlı transaction'lar, aralık silme, merge operatörleri, column family'ler, diskte şifreleme ve çok süreçli erişim.

## Mimari

Yazmalar sınırlı bir kuyruktan ve tek bir yazıcı döngüsünden geçer. Okumalar hiçbir zaman kilit almaz: yayımlanmış sıra numarasını yakalar ve daha yenisini yok sayar. Kesikli çizgili düğümler yol haritasındadır.

```mermaid
flowchart LR
    subgraph WritePath["Yazma yolu"]
        direction TB
        W1["PutAsync, DeleteAsync, WriteAsync"] --> W2["Grubu doğrula ve kopyala"]
        W2 --> W3["Sınırlı kabul kuyruğu<br/>istek sayısı ve bayt bütçesi"]
        W3 --> W4["Grup commit<br/>FIFO gruplar, ardışık sıra numaraları"]
        W4 --> W5["Tek bir WAL kaydı ekle<br/>32 KiB bloklar, checksum32"]
        W5 --> W6["En güçlü moda göre senkronize et<br/>Always, Interval, None"]
        W6 --> W7["Skip-list MemTable'a ekle"]
        W7 --> W8["Görünür sıra numarasını yayımla<br/>ardından çağıranlara onay ver"]
        W8 -.-> W9["Dolan MemTable'ı döndür, L0'a flush et,<br/>seviyeli compaction"]
    end

    subgraph ReadPath["Okuma yolu"]
        direction TB
        R1["TryGet, CreateIterator"] --> R2["Görünür sıra numarasını yakala"]
        R2 --> R3["Aktif MemTable<br/>kilitsiz okumalar"]
        R3 -.-> R4["Değişmez MemTable'lar"]
        R4 -.-> R5["L0 SSTable'lar, en yeni önce"]
        R5 -.-> R6["L1-L6<br/>bloom filtresi, index, blok önbelleği"]
    end

    WritePath -- "yayımlanan sıra numarası" --> ReadPath

    classDef planned stroke-dasharray: 5 4
    class R4,R5,R6,W9 planned
```

Eşzamanlılık, kurtarma, okuma yolu ve nihai genel API dahil tasarımın tamamı [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) dosyasındadır. Bayt düzeyindeki yerleşimler [docs/FORMAT.md](docs/FORMAT.md) dosyasındadır.

## Hızlı başlangıç

Gereksinim: .NET SDK 11.0.100 veya daha yeni bir özellik bandı (`global.json` içinde sabitlenmiştir).

```shell
dotnet build Stratum.slnx
dotnet test --solution Stratum.slnx
```

Stratum henüz paket olarak yayımlanmadı. Projenizden `src/Stratum.Engine` projesine referans verin; `src/Stratum.Abstractions` onunla birlikte gelir.

```csharp
using System.Buffers;
using System.Text;
using Stratum;

var options = new StratumOptions { SyncMode = SyncMode.Interval };
await using StratumDb db = await StratumDb.OpenAsync("data/orders", options);

// Single writes are one-operation atomic batches.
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
using StratumIterator it = db.CreateIterator(new ReadOptions
{
    LowerBound = "order:"u8.ToArray(),
    UpperBound = "order;"u8.ToArray(),
});
for (it.SeekToFirst(); it.IsValid; it.Next())
{
    Console.WriteLine($"{Encoding.UTF8.GetString(it.Key)} = {Encoding.UTF8.GetString(it.Value)}");
}

// Durability barrier for everything acknowledged so far.
await db.FlushAsync();
```

Anahtarlar 1 ile 4.096 bayt, değerler 0 ile 4 MiB arasındadır. Varsayılan karşılaştırıcı işaretsiz baytları sözlük sırasına göre dizer. `StratumDb` üyelerinin tamamı thread-safe'tir; her iterator aynı anda tek bir tüketici tarafından kullanılır.

## Kalıcılık garantileri

Stratum, başarılı bir diske yazma (flush) çağrısını gerçekten yerine getiren bir depolama varsayar. Böyle bir depolamada:

- **Onaylanan yazma görünürdür.** Bir yazma döndükten sonra sonraki her okuma ve iterator onu görür.
- **`Always`**, yazma onaylanmadan önce WAL'ı senkronize eder. Yazma, süreç çökmesinden veya elektrik kesintisinden sağ çıkar.
- **`Interval`** (varsayılan), WAL'a ekleme yapıldıktan sonra onay verir. Arka plandaki bir zamanlayıcı log'u senkronize eder; varsayılan aralık 100 ms'dir.
- **`None`** kendi adına senkronizasyon planlamaz. Yazma; bir sonraki `Always` yazmasında, `FlushAsync` çağrısında veya temiz bir `DisposeAsync` kapanışında kalıcı hale gelir.
- **Çökmeden sonra bir önek elde edersiniz.** Kurtarma, grupları commit sırasıyla belirli bir noktaya kadar geri getirir. Bu nokta `Always` ile onaylanan her grubu kapsar. Hiçbir grup yarım uygulanmaz. `Interval` ve `None` yazmaları yalnızca son kalıcı noktadan sonraki bir sonek olarak kaybolabilir.
- **Yarım kuyruklar kesilir, diğer hasarlar bildirilir.** En yeni WAL segmentinin sonundaki eksik bir kayıt, ardından gelen her şeyle birlikte atılır. Daha eski bir segmentteki hasar ortam bozulmasıdır: açılış `StratumCorruptionException` ile başarısız olur; `ParanoidChecks` kapatılmışsa hasarlı kayıtlar atlanır.
- **Bir dizinin sahibi tek bir süreçtir.** Aynı süreç içinden bile yapılan ikinci açılış `DatabaseLockedException` fırlatır.

Sessiz ortam bozulması, motor dışında değiştirilen dosyalar ve flush çağrılarını yok sayan depolamalar bu sözleşmenin kapsamı dışındadır. Kesin sözleşme [mimari belgesinin 9. bölümündedir](docs/ARCHITECTURE.md#9-open-recovery-and-crash-contract).

## Proje yapısı

```text
Stratum.slnx
src/
  Stratum.Abstractions/            public contracts: options, comparers, iterator, errors, events, inspection models
  Stratum.Engine/
    StratumDb.cs                   public entry point and lifetime coordination
    IO/                            file system contract, physical and fault-injecting implementations, lock, durability
    Primitives/                    encodings, internal keys, arena, checksum, hashing, comparers
    Write/                         WriteBatch, admission queue, group commit
    Wal/                           log framing, writer and reader
    MemTable/                      skip-list MemTable and iterators
    Recovery/                      WAL replay
tests/
  Stratum.Engine.Tests/            unit tests mirrored by component
  Stratum.Engine.IntegrationTests/ model-based, concurrent and crash-injection suites
docs/
  ARCHITECTURE.md, FORMAT.md, MINDMAP.md, adr/, images/
```

## Belgeler

- [Mimari](docs/ARCHITECTURE.md): bileşenler, eşzamanlılık, yazma ve okuma yolları, kurtarma, genel API, Studio ve CLI tasarımı
- [Disk formatı](docs/FORMAT.md): iç anahtarlar, log çerçevelemesi, WAL kayıtları, manifest, SSTable'lar
- [Mimari karar kayıtları](docs/adr/README.md): çalışma zamanı, skip-list eşzamanlılığı, grup commit, checksum, bloom boyutlandırma, sıkıştırma, compaction, önbellekler, platform kalıcılığı, Avalonia, unsafe kod politikası
- [Zihin haritası ve izlenebilirlik](docs/MINDMAP.md): kapsamdaki her düğüm, fazı, durumu, kodu ve testleri

## Stratum Studio tasarım önizlemeleri

Bunlar planlı masaüstü uygulamasının açık ve koyu temalardaki tasarım önizlemeleridir.

<table>
  <tr>
    <td width="50%"><img src="docs/images/studio-key-explorer-light.png" alt="Hex değer görünümü ve bekleyen grupla anahtar gezgini, açık tema"><br><sub><b>Anahtar gezgini ve değer düzenleyici</b>: sayfalamalı aralık taramaları, hex, UTF-8 ve JSON görünümleri, atomik grup düzenleme.</sub></td>
    <td width="50%"><img src="docs/images/studio-metrics-dark.png" alt="Metrik paneli, koyu tema"><br><sub><b>Metrik paneli</b>: verim, gecikme yüzdelikleri, amplifikasyon, önbellek ve bloom verimliliği, L0 baskısı.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/images/studio-sstable-inspector-light.png" alt="SSTable inceleyicisi, açık tema"><br><sub><b>SSTable inceleyicisi</b>: dosya yerleşimi, footer, properties, bloom filtresi, bloklar ve checksum doğrulaması.</sub></td>
    <td width="50%"><img src="docs/images/studio-wal-inspector-dark.png" alt="WAL inceleyicisi, koyu tema"><br><sub><b>WAL inceleyicisi</b>: 32 KiB blok haritası, kayıtlar, grup içerikleri ve yarım kuyruk bulguları.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/images/studio-workload-lab-dark.png" alt="İş yükü laboratuvarı, koyu tema"><br><sub><b>İş yükü laboratuvarı</b>: genel API üzerinden doldurma, okuma, üzerine yazma ve karma iş yükleri; sonuçlar dışa aktarılabilir.</sub></td>
    <td width="50%"><img src="docs/images/studio-design-system-light.png" alt="Stratum Studio tasarım sistemi, açık tema"><br><sub><b>Tasarım sistemi</b>: iki tema için renk token'ları, motor durum renkleri, yazı ölçeği, boşluklar ve kontroller.</sub></td>
  </tr>
</table>

## Lisans

Stratum [MIT Lisansı](LICENSE) ile yayımlanmaktadır.
