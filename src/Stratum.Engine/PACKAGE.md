# Stratum.Engine

Stratum is an embeddable LSM-tree key-value storage engine for .NET with no native dependencies. It provides a write-ahead log, a MemTable, immutable sorted tables, leveled compaction, snapshots, ordered bidirectional iterators, and verification and repair tooling.

## Quick start

```csharp
using System.Text;
using Stratum;

await using StratumDb db = await StratumDb.OpenAsync("data/mydb", new StratumOptions());

// Single writes.
await db.PutAsync("greeting"u8.ToArray(), "hello"u8.ToArray());

// Atomic batch with a stronger durability requirement.
using var batch = new WriteBatch();
batch.Put("a"u8, "1"u8).Put("b"u8, "2"u8).Delete("greeting"u8);
await db.WriteAsync(batch, new WriteOptions { SyncMode = SyncMode.Always });

// Consistent range scan over a snapshot.
using Snapshot snapshot = db.AcquireSnapshot();
using StratumIterator it = db.CreateIterator(new ReadOptions { Snapshot = snapshot });
for (it.SeekToFirst(); it.IsValid; it.Next())
{
    Console.WriteLine($"{Encoding.UTF8.GetString(it.Key)} = {Encoding.UTF8.GetString(it.Value)}");
}
```

`StratumDb.VerifyAsync` checks a database without changing it, and `StratumDb.RepairAsync` rebuilds a damaged closed database without deleting any file.

The package ships complete XML documentation with durability (`SyncMode`), thread-safety and lifetime notes for every public member. Architecture, file formats, recovery and benchmarks are documented in the repository: https://github.com/ayberkaarda/Stratum
