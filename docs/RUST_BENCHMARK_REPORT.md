# Sora Drive — Rust `sora-engine` Release Build & Benchmark Report (Phase 3B)

*Generated: 2026-12-14T13:56:23Z*  |  Engine: `sora-engine` (Rust, `cargo bench` profile = optimized/Release)  |  Host: Windows NT 10.0.26300.0, 8 logical cores  |  Toolchain: `rustc 1.100.1 (20ddd0171 2026-11-25)`, `cargo 1.100.1 (3acc79c0c 2026-11-05)`

All Rust numbers below were **measured genuinely in this run** by `rust/sora-engine/benches/storage_bench.rs` (`harness = false`) using `std::time::Instant`, `MetricsCollector` nearest-rank P50/P95/P99, and Windows `GetProcessTimes` / `GetProcessMemoryInfo`. No value is fabricated. Every read/write workload byte-verifies its data (all `mismatches=0`, `errors=0` — see raw output in the appendix).

## Release binary

| Item | Value |
|---|---|
| Build command | `cargo build --manifest-path rust/sora-engine/Cargo.toml --release` |
| Result | `Finished release profile [optimized]`, **0 warnings / 0 errors** |
| Binary | `rust/target/release/sora-engine.exe` |
| **Exact size** | **2,558,464 bytes (2.44 MiB)** |
| SHA-256 | `6718BCD9CA427E75BB53BBBBF127A3A17D9C123B2763D2AEA2CCC0320F049E21` |

## Measured Rust Results (primary run)

Rust throughput units are **MiB/s** (bytes / 2²⁰ / s), matching the `.NET` report's "MB/s" convention. Percentiles are per-operation samples from a fresh `MetricsCollector` per section (bounded 4,096-sample ring).

| # | Metric | Measured (Rust `sora-engine`) | Detail |
|---|--------|-------------------------------|--------|
| 1 | Sequential write throughput (64 MiB) | **63.578 MiB/s** (total 1006.632 ms) | Hybrid cache, 64 × aligned 1 MiB `write_range` blocks; per-block SHA-256 + CAS `sync_all`. P50=8.924 ms, P95=30.341 ms, P99=36.569 ms (64 samples) |
| 2 | Sequential read throughput (64 MiB) | **2464.458 MiB/s** (total 25.969 ms) | Same cache, 64 × 1 MiB `try_read_range`; L1 hits=64, L2 hits=0 (RAM-resident). P50=0.237 ms, P95=0.433 ms, P99=0.445 ms; mismatches=0 |
| 3 | 4 KiB random read ×1000 (L1 warm) | **1.411 ms** sum-of-ops (wall 1.879 ms) | P50=0.001 ms, P95=0.002 ms, P99=0.002 ms; mismatches=0 |
| 4 | 4 KiB random read ×1000 (L2 NVMe, cold-L1) | **87.577 ms** sum-of-ops (wall 88.283 ms) | Cache root reopened with 64 KiB L1 → L1 hits=0, L2 hits=1000, L2 misses=0. P50=0.084 ms, P95=0.099 ms, P99=0.129 ms; mismatches=0 |
| 5 | 4 KiB random write ×500 — WriteBack (WAL) | **5817.977 ms** sum-of-ops (wall 5818.968 ms) | Full `WriteCacheEngine` path (CAS write + durable WAL append `sync_all`). P50=10.623 ms, P95=24.432 ms, P99=32.791 ms; bad states=0 |
| 6 | 4 KiB random write ×500 — WriteThrough | **5470.826 ms** sum-of-ops (wall 5472.546 ms) | Same + mock-cloud upload + WAL ack append. P50=9.820 ms, P95=27.286 ms, P99=32.831 ms; bad states=0 |
| 7 | Cold-cache read (8 MiB, local mock provider) | **133.968 ms** (59.716 MiB/s) | Confirmed cache miss, then mock fetch (8 × 1 MiB) + cache populate. No artificial network delay (local in-memory mock) |
| 8 | Warm-cache read (8 MiB) | **4.279 ms** (1869.683 MiB/s), **31.31×** vs cold | Single `try_read_range` hit; bytes match source |
| 9 | Concurrent readers/writers (8 Tokio tasks, 2000 ops) | ops=2000, **errors=0**, wall 7386.136 ms | 1000 writes + 1000 verified reads, per-task file. Read P50=0.307 / P95=5.413 / P99=9.711 ms; Write P50=56.744 / P95=82.775 / P99=95.928 ms |
| 10 | SENC AES-256-GCM encrypt (64 MiB) | **289.374 MiB/s** (221.167 ms) | 16 × 4 MiB `encrypt_senc` blocks; includes per-chunk SHA-256 AAD hashing |
| 11 | SENC AES-256-GCM decrypt (64 MiB) | **467.022 MiB/s** (137.038 ms) | `decrypt_senc` only; every chunk byte-verified (mismatches=0) |
| 12 | WAL crash recovery latency (100 dirty blocks) | **41.589 ms** | 100 WriteBack writes → drop engine → torn tail appended → `WriteAheadJournal::open` (scan + truncate to 571,965 B from 571,989 B) + `replay` (100 entries) + `WriteCacheEngine::recover_pending_writes` = **100 recovered** |
| 13 | Gaming: readiness (hydrated `.pak`) | 4/4 files hydrated, 67,108,864 bytes, `is_ready=true` | Via `GamingModeManager::pin_game` + `hydrate_game` + `verify_game_readiness` |
| 14 | Gaming: sequential read (64 MiB of `.pak`) | **4095.397 MiB/s** (15.627 ms) | 64 × 1 MiB reads on hydrated local files (recently written → OS page cache warm). P50=0.220 ms, P95=0.294 ms, P99=0.499 ms; mismatches=0 |
| 15 | Gaming: 4 KiB random read ×1000 | **5.690 ms** sum-of-ops (wall 10.896 ms) | P50=0.005 ms, P95=0.011 ms, P99=0.017 ms; mismatches=0 |
| 16 | Gaming: 4-way concurrent 4 KiB reads | ops=1000, **errors=0**, wall 5.550 ms | 4 tasks × 250 reads, one file handle per task. P50=0.009 ms, P95=0.018 ms, P99=0.038 ms |
| 17 | Process CPU & RAM | **CPU 10.302 %** overall (8-core normalised, wall 21,706.889 ms); crypto-window CPU 11.995 % | `GetProcessTimes` user+kernel ÷ (wall × cores). RAM (`GetProcessMemoryInfo`): Working Set 9.039 MB at end (**peak 144.543 MB**), Private Bytes 2.914 MB at end (start: WS 6.133 MB / Private 1.086 MB) |

## Side-by-Side Comparison — Rust vs .NET 8 Hybrid vs Physical Local SSD

`.NET 8 Hybrid` and `Physical Local SSD` columns are taken verbatim from `docs/BENCHMARK_REPORT.md` (Story 9 + Phase 4, same host class, `%TEMP%`). Rust methodology is deliberately **not** identical layer-for-layer (see Methodology/Caveats) — read the notes column before drawing conclusions.

| Metric | Rust `sora-engine` (this run) | .NET 8 Hybrid (`docs/BENCHMARK_REPORT.md`) | Physical Local SSD (`docs/BENCHMARK_REPORT.md`) |
|--------|-------------------------------|--------------------------------------------|--------------------------------------------------|
| Sequential read (64 MiB) | **2464.46 MiB/s** — L1-hit RAM copies (P50 lat 0.237 ms) | 1551.65 MB/s | 1957.09 MB/s median (P50 lat 29.661 ms); may reside in OS page cache |
| Sequential write (64 MiB) | **63.58 MiB/s** — CAS block write + `sync_all` + index save per 1 MiB block (P50 lat 8.924 ms) | 93.71 MB/s (includes `Flush(true)`) | 554.94 MB/s median, `Flush(true)` per iteration (P50 lat 113.808 ms) |
| 4 KiB random read ×1000 | **L1 warm 1.411 ms** sum / **L2 cold-L1 87.577 ms** sum-of-ops (wall 88.283 ms) | 11.643 ms total (L1 warm) | 18.675 ms total (P50 0.011 / P95 0.042 / P99 0.168 ms/op) |
| Random read latency P50/P95/P99 | Warm **0.001 / 0.002 / 0.002 ms**; L2 cold-L1 **0.084 / 0.099 / 0.129 ms** | 0.022 / 0.037 / 0.067 ms (2000 ops, L1 warm) | 0.011 / 0.042 / 0.168 ms |
| 4 KiB random write ×500 | WriteBack **5817.977 ms**, WriteThrough **5470.826 ms** (sum-of-ops; full cache+WAL fsync path, local mock upload) | WriteBack=2596.49 ms, WriteThrough=1705.53 ms, ratio=1.52× | Flush(false)=8.154 ms; Flush(true)=398.244 ms (raw file, no cache/WAL layer) |
| Cold vs warm read (8 MiB) | Cold **133.968 ms** → Warm **4.279 ms** = **31.31×** (local mock, no injected network latency) | Cold=16704.18 ms (network mock) → Warm=8.58 ms = 1947.0× | n/a |
| Concurrent readers/writers (8 tasks, 2000 ops) | **errors=0**, wall **7386.136 ms** (write P50 56.744 ms — CAS index/`sync_all` contention) | errors=0, elapsed 6192 ms | n/a |
| SENC AES-256-GCM encrypt (64 MiB) | **289.37 MiB/s** (221.167 ms; incl. per-chunk SHA-256 AAD) | 484.16 MB/s (SeekableAesGcmCrypto, 4 MiB chunks) | n/a (Phase 1 audit: 652.82 MB/s encrypt) |
| SENC AES-256-GCM decrypt (64 MiB) | **467.02 MiB/s** (137.038 ms) | Not measured in Story 9 (Phase 1 baseline: 2120.22 MB/s `DecryptMappedRange`) | n/a |
| WAL crash recovery (100 dirty blocks) | **41.589 ms**, 100/100 pending writes recovered, torn tail truncated | n/a (no WAL-recovery latency row in Story 9 report) | n/a |
| Gaming workload (`.pak`) | Seq **4095.40 MiB/s**; 4 KiB rand ×1000 **5.690 ms** sum; 4-way concurrent ×1000 **errors=0** in 5.550 ms; ready 4/4 hydrated | n/a (no gaming-asset workload row) | n/a |
| CPU utilisation & RAM | CPU **10.302 %** overall (8-core normalised); Working Set 9.039 MB end / **144.543 MB peak**; Private Bytes 2.914 MB | CPU 45.8 %; Working Set 281.0 MB; GC heap 232.3 MB | n/a |

### Reading the comparison honestly

- **Sequential write is the Rust outlier on the low side (63.58 MiB/s)** vs .NET hybrid 93.71 and physical 554.94: every 1 MiB CAS block does SHA-256, temp-file write, `sync_all`, rename, and a full `cas-index.json` rewrite. That is a durability-first write path, not a buffered stream — the gap is architectural (per-block fsync + index persistence), and it also explains the ~10 ms P50 on 4 KiB random writes (each op pays CAS `sync_all` + WAL `sync_all`).
- **WriteBack measured slower than WriteThrough in both runs** (run 1: 6067.812 vs 4647.413 ms; run 2: 5817.977 vs 5470.826 ms). The WriteThrough "upload" here is a local in-memory mock (a memcpy), so the expected WriteThrough penalty is near-zero and the delta is dominated by fsync/index variance and dirty-block retention in WriteBack. Do not read a mode ordering into this; read it as "local-mock upload cost is negligible next to per-op fsync cost".
- **Sequential read / gaming sequential numbers are cache hits, not raw NVMe**: Rust seq-read hit L1 64/64 times; gaming files were just written and sit in the OS page cache (same caveat the .NET report applies to its physical baselines). The honest device-level Rust numbers are the L2 cold-L1 random reads (0.084 ms P50) and the CAS-backed sequential write.
- **Cold-cache numbers are not comparable across engines**: Rust cold = local mock fetch + populate (133.968 ms, no injected latency); .NET cold = network-simulated mock (16,704 ms). Warm numbers *are* comparable in kind (Rust 4.279 ms vs .NET 8.58 ms for 8 MiB).
- **Crypto**: Rust encrypt (289.37 MiB/s, including SHA-256 AAD per chunk) trails .NET SeekableAesGcmCrypto encrypt (484.16 MB/s); Rust decrypt measured 467.02 MiB/s (single-shot `aes-gcm` crate path, chunked 4 MiB). Both are single-threaded (crypto-window CPU 11.995 % ≈ 1 core of 8).

## Run-to-run variance (verification repeat)

The bench was executed twice (`cargo bench`, exit 0 both times). Primary table = run 2. Run 1 differed within normal fsync/system variance; all correctness counters (`mismatches=0`, `errors=0`, recovered=100) were identical:

| Metric | Run 1 | Run 2 (primary) |
|--------|-------|-----------------|
| Sequential write | 70.651 MiB/s (905.862 ms) | 63.578 MiB/s (1006.632 ms) |
| Sequential read | 2462.903 MiB/s | 2464.458 MiB/s |
| Random read L2 cold-L1 | 92.368 ms sum (P50 0.086 ms) | 87.577 ms sum (P50 0.084 ms) |
| Random write WB / WT | 6067.812 / 4647.413 ms | 5817.977 / 5470.826 ms |
| Cold / warm (8 MiB) | 120.794 / 2.505 ms (48.23×) | 133.968 / 4.279 ms (31.31×) |
| Concurrent wall | 7221.445 ms | 7386.136 ms |
| SENC encrypt / decrypt | 360.760 / 535.318 MiB/s | 289.374 / 467.022 MiB/s |
| WAL recovery | 42.733 ms | 41.589 ms |
| CPU overall / peak WS | 10.544 % / 145.859 MB | 10.302 % / 144.543 MB |

## Methodology

- Harness: `rust/sora-engine/benches/storage_bench.rs`, `[[bench]] harness = false`, run via `cargo bench --manifest-path rust/sora-engine/Cargo.toml` (optimized bench profile). All work under `%TEMP%\sora-storage-bench-<pid>`, removed afterwards.
- Cache block sizes are per-section and disclosed: sequential + cold/warm = 1 MiB blocks; random-write / concurrent / WAL = 64 KiB blocks. Production default is 4 MiB (`CacheConfig::default`).
- Offsets come from a fixed-seed xorshift PRNG (reproducible); data patterns are a deterministic function of absolute offset and **every read is byte-verified** against the source pattern.
- Percentiles: `MetricsCollector` (nearest-rank, 4096-sample ring) fed by per-op `Instant` measurements; cache-attached collectors used where the cache records internally.
- WriteBack/WriteThrough: real `WriteCacheEngine` against a local in-memory generation-aware mock `CloudStorageClient`; engines created outside the Tokio runtime so no background flusher interferes with per-op timing. No `SoraDrive.UI`, no sync-root registration.
- CPU % = (`GetProcessTimes` user+kernel delta) ÷ (wall × logical cores) × 100. RAM from `GetProcessMemoryInfo` (`PROCESS_MEMORY_COUNTERS_EX`): Working Set, Private Bytes (`PrivatePageCount`), and Peak Working Set.
- Mock cloud is local/in-memory only — no network, no credentials, no artificial latency injected.

## Appendix — raw bench output (primary run)

```text
BENCH_START|cores=8|ram_start_ws_mb=6.133|ram_start_private_mb=1.086
SEQ_WRITE|bytes=67108864|total_ms=1006.632|mib_per_s=63.578|p50_ms=8.924|p95_ms=30.341|p99_ms=36.569|samples=64|chunks=64
SEQ_READ|bytes=67108864|total_ms=25.969|mib_per_s=2464.458|p50_ms=0.237|p95_ms=0.433|p99_ms=0.445|samples=64|mismatches=0|l1_hits=64|l2_hits=0
RAND_READ_L1_WARM|ops=1000|bytes=4096000|sum_op_ms=1.411|wall_ms=1.879|p50_ms=0.001|p95_ms=0.002|p99_ms=0.002|mismatches=0
RAND_READ_L2_COLDL1|ops=1000|bytes=4096000|sum_op_ms=87.577|wall_ms=88.283|p50_ms=0.084|p95_ms=0.099|p99_ms=0.129|mismatches=0|l1_hits=0|l2_hits=1000|l2_misses=0
RAND_WRITE_WRITEBACK|ops=500|span_bytes=16777216|sum_op_ms=5817.977|wall_ms=5818.968|p50_ms=10.623|p95_ms=24.432|p99_ms=32.791|bad_states=0
RAND_WRITE_WRITETHROUGH|ops=500|span_bytes=16777216|sum_op_ms=5470.826|wall_ms=5472.546|p50_ms=9.820|p95_ms=27.286|p99_ms=32.831|bad_states=0
COLD_VS_WARM|bytes=8388608|cold_ms=133.968|warm_ms=4.279|speedup=31.31|cold_was_miss=true|warm_matches=true|cold_mib_per_s=59.716|warm_mib_per_s=1869.683
CONCURRENT|tasks=8|ops_completed=2000|errors=0|wall_ms=7386.136|read_p50_ms=0.307|read_p95_ms=5.413|read_p99_ms=9.711|write_p50_ms=56.744|write_p95_ms=82.775|write_p99_ms=95.928
SENC_64MIB|bytes=67108864|encrypt_ms=221.167|encrypt_mib_per_s=289.374|decrypt_ms=137.038|decrypt_mib_per_s=467.022|chunks=16|mismatches=0|crypto_window_cpu_percent=11.995
WAL_RECOVERY|dirty_blocks=100|journal_entries=100|recovered_pending=100|recovery_ms=41.589|committed_bytes=571965|torn_bytes=571989|after_recovery_bytes=571965|torn_truncated=true
GAMING_READINESS|total_files=4|hydrated_files=4|missing=0|corrupt=0|total_bytes=67108864|hydrated_bytes=67108864|is_ready=true
GAMING_SEQ|bytes=67108864|total_ms=15.627|mib_per_s=4095.397|p50_ms=0.220|p95_ms=0.294|p99_ms=0.499|mismatches=0
GAMING_RAND4K|ops=1000|sum_op_ms=5.690|wall_ms=10.896|p50_ms=0.005|p95_ms=0.011|p99_ms=0.017|mismatches=0
GAMING_CONCURRENT4|tasks=4|ops_completed=1000|errors=0|wall_ms=5.550|p50_ms=0.009|p95_ms=0.018|p99_ms=0.038
PROCESS|wall_ms=21706.889|cpu_percent_overall=10.302|cores=8|working_set_mb=9.039|private_bytes_mb=2.914|peak_working_set_mb=144.543
BENCH_DONE
```
