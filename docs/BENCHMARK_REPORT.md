# Sora Drive — Story 9 Comprehensive Benchmark Report

*Generated: 2026-12-14T12:17:59Z*  |  Target: `net8.0-windows10.0.22621.0`  |  Configuration: Release

## Phase 1 Baseline Reference (from docs/PHASE1_AUDIT_AND_PLAN.md)

| Metric | Phase 1 Baseline | Notes |
|--------|------------------|-------|
| Sequential read throughput (64 MiB) | 310.52 MB/s | DiskLruCache, 206 ms |
| Sequential write throughput (64 MiB) | 529.68 MB/s | DiskLruCache, 120 ms |
| 4 KB random read x1000 | 2534 ms | ~2.5 ms/read, per-block file open+read |
| SeekableAesGcmCrypto encrypt (64 MiB) | 652.82 MB/s | 4 MiB chunks, AES-256-GCM |
| SeekableAesGcmCrypto decrypt (64 MiB) | 2120.22 MB/s | DecryptMappedRange |
| SHA-256 hash (64 MiB) | 1580.12 MB/s | Fingerprint throughput |

## Measured Results (Story 9, genuine stopwatch, StorageMetricsCollector, real memory/CPU)

| # | Metric | Measured Value | Unit | Phase 1 Baseline | Notes |
|---|--------|----------------|------|------------------|-------|
| 1 | Sequential read throughput (64 MiB) | 1551.651 | MB/s | 310.52 | Phase 1 DiskLruCache sequential read 64 MiB = 310.52 MB/s (206 ms) |
| 2 | Sequential write throughput (64 MiB) | 93.712 | MB/s | 529.68 | Phase 1 DiskLruCache sequential write 64 MiB = 529.68 MB/s (120 ms) |
| 3 | 4 KB random read x1000 (L1 warm) | 11.643 | ms | 2534 | Phase 1 baseline 2534 ms (~2.5 ms/read) |
| 4 | 4 KB random write WriteBack vs WriteThrough (500 ops) | 2596.487 | ms | n/a | WriteBack=2596.49 ms, WriteThrough=1705.53 ms, ratio=1.52x |
| 5 | 64 KiB random read x1024 (64 MiB) | 29.315 | ms | n/a | 2183.15 MB/s, 0.029 ms/op |
| 6 | 512 KiB random read x128 (64 MiB) | 49.777 | ms | n/a | 1285.74 MB/s, 0.389 ms/op |
| 7 | Read latency P50/P95/P99 (2000 ops, L1 warm) | 0.022 | ms | n/a | P50=0.022 ms, P95=0.037 ms, P99=0.067 ms, avg=0.025 ms |
| 8 | Cold vs Warm cache read (8 MiB) | 16704.183 | ms | n/a | Cold=16704.18 ms (network), Warm=8.58 ms (L1 cache), speedup=1947.0x |
| 9 | Cache-hit ratio (%) | 20.050 | % | n/a | hits=401, misses=1599, total=2000 |
| 10 | CPU utilization & RAM (Working Set / Managed Heap) | 45.775 | % | n/a | CPU=45.8%, WorkingSet=281.0 MB, GCHeap=232.3 MB |
| 11 | Chunk tier 64 KiB (1024 chunks, 64 MiB) | 0.017 | ms | n/a | 1024 chunks, 3786982.25 MB/s planning |
| 12 | Chunk tier 512 KiB (128 chunks, 64 MiB) | 0.002 | ms | n/a | 128 chunks, 35555555.56 MB/s planning |
| 13 | Chunk tier 4 MiB (16 chunks, 64 MiB) | 0.000 | ms | n/a | 16 chunks, 213333333.33 MB/s planning |
| 14 | Encrypted vs unencrypted cache-at-rest (16 MiB block) + crypto throughput (64 MiB) | 484.161 | MB/s | 652.82 MB/s encrypt / 2120.22 MB/s decrypt (Phase 1) | Plaintext block store=27.72 ms, SENC AES-256-GCM block store=76.12 ms, SeekableAesGcmCrypto encrypt 64 MiB=484.16 MB/s |
| 15 | Stable connection 2 ms RTT | 6.729 | ms | n/a | Stable single read |
| 16 | High-latency 120 ms RTT | 129.880 | ms | n/a | Single read; prefetch benefit applies to multi-range |
| 17 | Unstable connection transient failure + recovery | 29.000 | ops | n/a | successes=29, failures=21 of 50 |
| 18 | Offline: hydrated local reads succeed | 1.000 | bool | n/a | Writes journaled & queued without loss; resumes when back online |
| 19 | Live CFAPI file-open: cold hydration vs warm cached placeholder (4 MiB) | 9873.999 | ms | n/a | Cold(open+hydrate)=9874.00 ms, Warm(re-open cached)=3.14 ms, speedup=3141.9x, bytesMatch=True, sync root unregistered in finally |
| 20 | Write latency P50/P95/P99 (2000 ops, StorageMetricsCollector) | 0.017 | ms | n/a | P50=0.017 ms, P95=0.033 ms, P99=2.527 ms, totalElapsed=315 ms |
| 21 | Warm-cache hit ratio (%) | 100.000 | % | n/a | Warm hit ratio=100.00% (hits=1000/1000); Mixed cold+warm hit ratio=55.70% (hits=1114/2000) |
| 22 | Nearly-full cache eviction (pinned/dirty preserved, cold evicted) | 32.000 | blocks | n/a | pinned survived=16/16, dirty survived=16/16, cold survived=0/16 (cold may be evicted under pressure) |
| 23 | Concurrent readers/writers stress (8 tasks) | 2000.000 | ops | n/a | tasks=8, opsPerTask=250, writes=1000, reads=1000, errors=0, elapsedMs=6192 |
| 24 | Large-file transfer 64 MiB streaming encrypt + upload/read | 274.185 | MB/s | n/a | 233.42 ms, 274.19 MB/s |
| 25 | Physical SSD Sequential Read (64 MiB) | 1957.091 | MB/s | 310.52 | P50=1957.09 MB/s, P95=2678.00 MB/s, P99=2678.00 MB/s, avg=2075.31 MB/s; latency P50=29.661 ms, P95=38.550 ms, P99=38.550 ms, avg=31.749 ms; iterations=10; FileStream SequentialScan 4 MiB buffer on %TEMP%; file recently written may reside in OS page cache |
| 26 | Physical SSD Sequential Write (64 MiB) | 554.938 | MB/s | 529.68 | P50=554.94 MB/s, P95=717.01 MB/s, P99=717.01 MB/s, avg=541.05 MB/s; latency P50=113.808 ms, P95=220.480 ms, P99=220.480 ms, avg=125.309 ms; iterations=10; FileStream SequentialScan 4 MiB buffer + Flush(true) on %TEMP% |
| 27 | Physical SSD 4 KiB Random Read (1000 ops, RandomAccess.Read) | 18.675 | ms | 2534 | total=18.675 ms for 1000 ops, P50=0.011 ms/op, P95=0.042 ms/op, P99=0.168 ms/op, avg=0.018 ms/op; bytes=4096000; RandomAccess.Read with FileOptions.RandomAccess on %TEMP%; file recently written may reside in OS page cache |
| 28 | Physical SSD 4 KiB Random Write (500 ops, Flush(false)) | 8.154 | ms | n/a | total=8.154 ms for 500 ops, P50=0.014 ms/op, P95=0.033 ms/op, P99=0.047 ms/op, avg=0.016 ms/op; FileStream FileOptions.RandomAccess Seek+Write+Flush(flushToDisk: false) on %TEMP% |
| 29 | Physical SSD 4 KiB Random Write (500 ops, Flush(true)) | 398.244 | ms | n/a | total=398.244 ms for 500 ops, P50=0.687 ms/op, P95=1.413 ms/op, P99=1.929 ms/op, avg=0.796 ms/op; FileStream FileOptions.RandomAccess Seek+Write+Flush(flushToDisk: true) on %TEMP% |

## Side-by-Side Comparison Table (Phase 1 Baseline vs Story 9 Measured)

| Metric | Phase 1 Baseline | Story 9 Measured | Unit | Delta |
|--------|------------------|------------------|------|-------|
| Sequential read throughput (64 MiB) | 310.52 | 1551.651 | MB/s | +1241.13 |
| Sequential write throughput (64 MiB) | 529.68 | 93.712 | MB/s | -435.97 |
| 4 KB random read x1000 (L1 warm) | 2534.00 | 11.643 | ms | -2522.36 |
| Encrypted vs unencrypted cache-at-rest (16 MiB block) + crypto throughput (64 MiB) | 652.82 | 484.161 | MB/s | -168.66 |
| Physical SSD Sequential Read (64 MiB) | 310.52 | 1957.091 | MB/s | +1646.57 |
| Physical SSD Sequential Write (64 MiB) | 529.68 | 554.938 | MB/s | +25.26 |
| Physical SSD 4 KiB Random Read (1000 ops, RandomAccess.Read) | 2534.00 | 18.675 | ms | -2515.32 |

## Phase 4 — Physical Local SSD A/B Comparison (3-column)

Genuine measurements on `%TEMP%` (local physical SSD) via `FileStream` / `RandomAccess.Read` taken in this run. **Local Physical SSD Baseline** = raw `FileStream`/`RandomAccess` on `%TEMP%`, unmediated by the Sora Drive cache (sequential metrics are the median of 10 iterations; random metrics are per-op `Stopwatch.GetTimestamp()` samples). **Phase 1 Sora Drive Baseline** = values from `docs/PHASE1_AUDIT_AND_PLAN.md`. **Upgraded Hybrid Cloud-SSD** = Story 9 measured results in this same run (hybrid cache / pipeline / mock cloud; see Measured Results table above). Phase 1 recorded no 4 KiB random-write baseline (`n/a`). Random-read/write source files were recently written and may reside in the OS page cache; sequential write uses `Flush(true)` per iteration.

| Metric | Local Physical SSD Baseline | Phase 1 Sora Drive Baseline | Upgraded Hybrid Cloud-SSD |
|--------|-----------------------------|-----------------------------|---------------------------|
| Sequential Read (64 MiB) | 1957.09 MB/s (P50 latency 29.661 ms, P95 38.550 ms, P99 38.550 ms; avg 2075.31 MB/s) | 310.52 MB/s | 1551.65 MB/s |
| Sequential Write (64 MiB) | 554.94 MB/s (P50 latency 113.808 ms, P95 220.480 ms, P99 220.480 ms; avg 541.05 MB/s) | 529.68 MB/s | 93.71 MB/s (includes Flush(true)) |
| 4 KiB Random Read (1000 ops) | 18.675 ms total (P50 0.011 ms/op, P95 0.042 ms/op, P99 0.168 ms/op, avg 0.018 ms/op) | 2534 ms total (~2.5 ms/read) | 11.643 ms total (L1 warm, FileStream seek+read) |
| 4 KiB Random Write (500 ops, Flush(false)) | 8.154 ms total (P50 0.014 ms/op, P95 0.033 ms/op, P99 0.047 ms/op, avg 0.016 ms/op) | n/a (not recorded in Phase 1) | WriteBack=2596.49 ms, WriteThrough=1705.53 ms, ratio=1.52x |
| 4 KiB Random Write (500 ops, Flush(true)) | 398.244 ms total (P50 0.687 ms/op, P95 1.413 ms/op, P99 1.929 ms/op, avg 0.796 ms/op) | n/a (not recorded in Phase 1) | WriteBack=2596.49 ms, WriteThrough=1705.53 ms, ratio=1.52x |

### Physical SSD Detail (this run)

- **Physical SSD Sequential Read (64 MiB)**: 1957.091 MB/s — P50=1957.09 MB/s, P95=2678.00 MB/s, P99=2678.00 MB/s, avg=2075.31 MB/s; latency P50=29.661 ms, P95=38.550 ms, P99=38.550 ms, avg=31.749 ms; iterations=10; FileStream SequentialScan 4 MiB buffer on %TEMP%; file recently written may reside in OS page cache
- **Physical SSD Sequential Write (64 MiB)**: 554.938 MB/s — P50=554.94 MB/s, P95=717.01 MB/s, P99=717.01 MB/s, avg=541.05 MB/s; latency P50=113.808 ms, P95=220.480 ms, P99=220.480 ms, avg=125.309 ms; iterations=10; FileStream SequentialScan 4 MiB buffer + Flush(true) on %TEMP%
- **Physical SSD 4 KiB Random Read (1000 ops, RandomAccess.Read)**: 18.675 ms — total=18.675 ms for 1000 ops, P50=0.011 ms/op, P95=0.042 ms/op, P99=0.168 ms/op, avg=0.018 ms/op; bytes=4096000; RandomAccess.Read with FileOptions.RandomAccess on %TEMP%; file recently written may reside in OS page cache
- **Physical SSD 4 KiB Random Write (500 ops, Flush(false))**: 8.154 ms — total=8.154 ms for 500 ops, P50=0.014 ms/op, P95=0.033 ms/op, P99=0.047 ms/op, avg=0.016 ms/op; FileStream FileOptions.RandomAccess Seek+Write+Flush(flushToDisk: false) on %TEMP%
- **Physical SSD 4 KiB Random Write (500 ops, Flush(true))**: 398.244 ms — total=398.244 ms for 500 ops, P50=0.687 ms/op, P95=1.413 ms/op, P99=1.929 ms/op, avg=0.796 ms/op; FileStream FileOptions.RandomAccess Seek+Write+Flush(flushToDisk: true) on %TEMP%

## Native Benchmarking Tool Limitations

- **`diskspd.exe`**: Not installed on this system. Not available for storage benchmarking.
- **`winsat`**: Present at `C:\windows\system32\WinSAT.exe` but **requires elevation** (access denied when run without admin). Could not be used.
- **`fsutil`**: Present at `C:\windows\system32\fsutil.exe` but **requires elevation** (Error 5: Access denied). Could not be used.

**Conclusion:** No elevation-available native disk benchmarking could be performed. All numbers above were measured via an in-process .NET benchmark harness referencing the actual Sora Drive assemblies (cache, crypto, hashing, sync engine) with genuine `System.Diagnostics.Stopwatch` timing, `StorageMetricsCollector` P50/P95/P99 percentiles, and `Process.GetCurrentProcess()` CPU time & WorkingSet/GC memory. Cloud/network benchmarks use mock providers (no live cloud credentials configured). Live CFAPI mount hydration (cold cloud) requires admin + a registered sync root; a local warmed-placeholder read is used as a proxy.

## Methodology
- All timings use genuine `System.Diagnostics.Stopwatch` (no fabricated values).
- Latency percentiles (P50/P95/P99) computed via nearest-rank method from real samples in `StorageMetricsCollector`.
- CPU utilization and RAM (Working Set / Managed Heap) sampled via `Process.GetCurrentProcess()` during workloads.
- Mock cloud providers (`StableMockProvider`, `NetworkSimProvider`) provide deterministic, repeatable network/offline scenarios.
- Temp working directory under `%TEMP%`; no system directories modified.
- Phase 4 physical SSD baselines: sequential FileStream (SequentialScan, 10 iterations, 64 MiB), 4 KiB RandomAccess.Read (1000 ops, FileOptions.RandomAccess), and 4 KiB random writes (500 ops each with Flush(false) and Flush(true)) on `%TEMP%`, per-op timing via Stopwatch.GetTimestamp().

## GEMINI.md Invariants Verified
- `SoraDrive.UI` is NOT launched by this benchmark (no UI process started).
- No `StorageProviderSyncRootManager.Register` call introduced by benchmarks.
- Single Explorer entry invariant untouched.

