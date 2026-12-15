# Stage 3a Benchmark Validation

**Host Hardware:**
- OS: Windows 11 Home 10.0.26300
- CPU: Intel Core i5-1135G7 (4C/8T)
- RAM: 8 GB (8123000 KB reported)
- SSD: NVMe KINGSTON OM8SBP3512K-AH (475.49 GiB)
- DiskSpd.exe: NOT TESTED — not installed

---

## SSD Benchmark Results (ssd_benchmark.log)

### NTFS Buffered Results (backend=ssd_ntfs)

| Throughput MiB/s | IOPS | P50 us | P95 us | P99 us | CPU % | Peak WS RAM MiB | Net Bytes | API Req | Cache Hit Ratio | Backend/Workload | Note |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 463.354 | 463.4 | 2113.2 | 3289.5 | 3650.7 | 11.31 | 38.9 | 0 | 0 | n/a | ssd_ntfs / seq_write_32mib | buffered NTfs write, no per-op fsync |
| 0.000 | 8.0 | 125317.2 | 125317.2 | 125317.2 | 3.12 | 38.9 | 0 | 0 | n/a | ssd_ntfs / seq_write_32mib_flush | FlushFileBuffers only for the 32 MiB file |
| 216.007 | 216.0 | 2800.8 | 4429.3 | 5644.3 | 6.59 | 39.9 | 0 | 0 | n/a | ssd_ntfs / seq_read_32mib | 1 MiB read_exact chunks from the OS page cache/NTFS |
| 379.512 | 379.5 | 1657.9 | 2875.6 | 5106.2 | 4.63 | 39.9 | 0 | 0 | n/a | ssd_ntfs / seq_read_32mib_nobuffering | FILE_FLAG_NO_BUFFERING with 4096-aligned 1 MiB buffers |
| 154.322 | 39506.5 | 16.0 | 47.3 | 126.7 | 7.72 | 47.7 | 0 | 0 | n/a | ssd_ntfs / rand_read_4kib_1000 | 8 MiB file, mismatches=0 |
| 103.472 | 26488.9 | 23.2 | 71.6 | 277.2 | 10.35 | 47.7 | 0 | 0 | n/a | ssd_ntfs / rand_write_4kib_1000 | buffered NTFS write, no per-op fsync |
| 479.301 | 7668.8 | 67.3 | 226.2 | 518.5 | 8.99 | 55.8 | 0 | 0 | n/a | ssd_ntfs / rand_read_64kib_500 | 16 MiB file, mismatches=0 |
| 238.096 | 238.1 | 1572.6 | 3638.3 | 5067.6 | 5.81 | 72.8 | 0 | 0 | n/a | ssd_ntfs / large_transfer_32mib_wr_rd | 32 MiB write+fsync + 32 MiB read; latencies are 1 MiB ops |
| 0.572 | 146.5 | 2333.8 | 23908.0 | 36379.4 | 4.44 | 72.8 | 0 | 0 | n/a | ssd_ntfs / small_files_200x8kib_create_read | 200 files, one 8 KiB write then one 8 KiB read each |
| 173.913 | 44521.8 | 18.0 | 104.9 | 458.5 | 21.74 | 72.8 | 0 | 0 | n/a | ssd_ntfs / concurrent_reads_4x500x4kib | 4 threads, 8 MiB shared file, errors=0 |
| 305.307 | 305.3 | 1339.4 | 5122.6 | 7596.3 | 24.22 | 72.8 | 0 | 0 | n/a | ssd_ntfs / concurrent_writes_4x8mib | 4 threads x 8 MiB distinct files, each fsynced, errors=0 |

### CFAPI Cold Results (backend=cfapi_cold)

| Throughput MiB/s | IOPS | P50 us | P95 us | P99 us | CPU % | Peak WS RAM MiB | Net Bytes | API Req | Cache Hit Ratio | Backend/Workload | Note |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 61.120 | 61.1 | 367.0 | 4141.8 | 4987.8 | 6.34 | 118.1 | 33554432 | 8 | 0.0000 | cfapi_cold / seq_read_32mib | fresh 0-byte placeholder, first-touch kernel hydration, backing=in-process deterministic source + HybridCache 4MiB blocks |
| 26.417 | 6762.9 | 154.6 | 328.2 | 562.0 | 6.60 | 126.1 | 0 | 0 | n/a | cfapi_cold / rand_read_4kib_1000 | 8 MiB fresh placeholder, errors=0, first touch hydrates 4 MiB cache blocks |
| 248.285 | 3972.6 | 131.0 | 573.5 | 1149.3 | 4.66 | 142.2 | 0 | 0 | n/a | cfapi_cold / rand_read_64kib_500 | 16 MiB fresh placeholder, errors=0 |
| 0.249 | 31.9 | 23279.1 | 83179.0 | 115377.0 | 3.73 | 142.2 | 1638400 | 200 | 0.0000 | cfapi_cold / small_files_200x8kib_create_read | placeholder creation measured separately in SETUP line; 200 first-touch 8 KiB reads |

### CFAPI Warm Results (backend=cfapi_warm)

| Throughput MiB/s | IOPS | P50 us | P95 us | P99 us | CPU % | Peak WS RAM MiB | Net Bytes | API Req | Cache Hit Ratio | Backend/Workload | Note |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 2532.106 | 2532.1 | 332.5 | 502.6 | 1039.6 | 15.45 | 142.2 | 0 | 0 | n/a | cfapi_warm / seq_read_32mib | fully hydrated placeholder re-read; expect 0 fetch_range callbacks |
| 476.070 | 121873.9 | 6.1 | 17.5 | 35.1 | 23.80 | 142.2 | 0 | 0 | n/a | cfapi_warm / rand_read_4kib_1000 | hydrated 8 MiB placeholder, errors=0, fetch callbacks must be 0 |
| 2693.455 | 43095.3 | 17.5 | 50.1 | 113.5 | 16.83 | 142.2 | 0 | 0 | n/a | cfapi_warm / rand_read_64kib_500 | hydrated 16 MiB placeholder, errors=0 |
| 8.269 | 1058.4 | 300.2 | 3446.8 | 8014.3 | 10.34 | 142.2 | 0 | 0 | n/a | cfapi_warm / small_files_200x8kib_create_read | 200 hydrated 8 KiB placeholder re-reads |
| 486.115 | 124445.4 | 14.2 | 85.0 | 146.3 | 24.31 | 152.4 | 0 | 0 | n/a | cfapi_warm / concurrent_reads_4x500x4kib | hydrated 8 MiB placeholder, 4 threads, errors=0 |

### CFAPI NOT TESTED Entries

| Backend | Workload | Reason |
|---|---|---|
| cfapi | seq_write_32mib | provider registers no modify/upload callback; writes would measure plain NTFS, not a cloud path |
| cfapi | rand_write_4kib_1000 | provider registers no modify/upload callback; writes would measure plain NTFS, not a cloud path |
| cfapi | large_transfer_32mib_wr_rd | provider registers no modify/upload callback; writes would measure plain NTFS, not a cloud path |
| cfapi | concurrent_writes_4x8mib | provider registers no modify/upload callback; writes would measure plain NTFS, not a cloud path |
| cfapi_cold | concurrent_reads_4x500x4kib | cold concurrent hydration not measured to avoid kernel serialization stalls; warm concurrent reads measured instead |

### CFAPI HybridCache Warm Results (backend=cfapi_hybridcache_warm)

| Throughput MiB/s | IOPS | P50 us | P95 us | P99 us | CPU % | Peak WS RAM MiB | Net Bytes | API Req | Cache Hit Ratio | Backend/Workload | Note |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 1463.546 | 1463.5 | 543.8 | 721.2 | 756.4 | 8.93 | 152.4 | 0 | 0 | n/a | cfapi_hybridcache_warm / seq_read_32mib_l1 | direct HybridCache L1 reads (32 MiB < 256 MiB L1), 0 source fetches |
| 15.223 | 3897.0 | 244.5 | 394.1 | 542.4 | 12.94 | 152.4 | 0 | 0 | 1.0000 | cfapi_hybridcache_warm / rand_read_4kib_1000_l2 | reopened cache with 64 KiB L1 (no promotion): L2 CAS reads, 0 source fetches |

### SETUP Lines

| Key | Value |
|---|---|
| cfapi | placeholder_create | count=204 | files=204 | ms=134.783 |

---

## Cargo Bench Results (cargo_bench.log)

| Benchmark | Params | Result |
|---|---|---|
| SEQ_WRITE | bytes=67108864, total_ms=1159.748, mib_per_s=55.184, p50_ms=10.185, p95_ms=40.112, p99_ms=71.195, samples=64, chunks=64 | |
| SEQ_READ | bytes=67108864, total_ms=54.247, mib_per_s=1179.780, p50_ms=0.540, p95_ms=0.751, p99_ms=0.882, samples=64, mismatches=0, l1_hits=64, l2_hits=0 | |
| RAND_READ_L1_WARM | ops=1000, bytes=4096000, sum_op_ms=3.266, wall_ms=4.059, p50_ms=0.004, p95_ms=0.004, p99_ms=0.005, mismatches=0 | |
| RAND_READ_L2_COLDL1 | ops=1000, bytes=4096000, sum_op_ms=168.864, wall_ms=169.761, p50_ms=0.150, p95_ms=0.251, p99_ms=0.291, mismatches=0, l1_hits=0, l2_hits=1000, l2_misses=0 | |
| RAND_WRITE_WRITEBACK | ops=500, span_bytes=16777216, sum_op_ms=7751.168, wall_ms=7752.337, p50_ms=12.948, p95_ms=34.889, p99_ms=71.352, bad_states=0 | |
| RAND_WRITE_WRITETHROUGH | ops=500, span_bytes=16777216, sum_op_ms=6162.537, wall_ms=6164.478, p50_ms=10.097, p95_ms=29.770, p99_ms=127.192, bad_states=0 | |
| COLD_VS_WARM | bytes=8388608, cold_ms=89.731, warm_ms=4.778, speedup=18.78, cold_was_miss=true, warm_matches=true, cold_mib_per_s=89.155, warm_mib_per_s=1674.306 | |
| CONCURRENT | tasks=8, ops_completed=2000, errors=0, wall_ms=9893.936, read_p50_ms=0.203, read_p95_ms=5.492, read_p99_ms=10.006, write_p50_ms=68.105, write_p95_ms=192.586, write_p99_ms=234.077 | |
| SENC_64MIB | bytes=67108864, encrypt_ms=345.731, encrypt_mib_per_s=185.115, decrypt_ms=162.931, decrypt_mib_per_s=392.803, chunks=16, mismatches=0, crypto_window_cpu_percent=11.903 | |
| WAL_RECOVERY | dirty_blocks=100, journal_entries=100, recovered_pending=100, recovery_ms=76.234, committed_bytes=571965, torn_bytes=571989, after_recovery_bytes=571965, torn_truncated=true | |
| GAMING_READINESS | total_files=4, hydrated_files=4, missing=0, corrupt=0, total_bytes=67108864, hydrated_bytes=67108864, is_ready=true | |
| GAMING_SEQ | bytes=67108864, total_ms=14.033, mib_per_s=4560.646, p50_ms=0.197, p95_ms=0.247, p99_ms=0.490, mismatches=0 | |
| GAMING_RAND4K | ops=1000, sum_op_ms=8.008, wall_ms=15.138, p50_ms=0.007, p95_ms=0.016, p99_ms=0.026, mismatches=0 | |
| GAMING_CONCURRENT4 | tasks=4, ops_completed=1000, errors=0, wall_ms=5.197, p50_ms=0.008, p95_ms=0.016, p99_ms=0.025 | |
| PROCESS | wall_ms=27430.712, cpu_percent_overall=9.634, cores=8, working_set_mb=9.109, private_bytes_mb=2.945, peak_working_set_mb=144.805 | |

---

## Engineering Caveats

1. **OS Page Cache vs `FILE_FLAG_NO_BUFFERING`**: The NTFS `seq_read_32mib` result (216.007 MiB/s) reads from the OS page cache, while `seq_read_32mib_nobuffering` using `FILE_FLAG_NO_BUFFERING` achieves 379.512 MiB/s — a ~75% throughput improvement when bypassing cache. However, `FILE_FLAG_NO_BUFFERING` requires 4 KiB-aligned buffers and eliminates the page cache as a read path, which changes the workload character significantly.

2. **CFAPI Write Omissions**: All `NOT_TESTED` entries for `backend=cfapi` write workloads (`seq_write_32mib`, `rand_write_4kib_1000`, `large_transfer_32mib_wr_rd`, `concurrent_writes_4x8mib`) are omitted because the test provider does not register a modify/upload callback. Without this callback, writes would measure plain NTFS local path performance, not the cloud-backed path. This is a fundamental limitation of the test instrumentation, not an SSD performance characteristic.

3. **L1 RAM Hits vs L2 CAS SENC Reads vs CFAPI Hydration vs Physical NVMe SSD**: 
   - The cargo bench `SEQ_READ` shows 1179.780 MiB/s with `l1_hits=64` (all 64 samples hit L1 RAM cache).
   - The `RAND_READ_L2_COLDL1` benchmark shows L2 cache hits at 1000/1000 (l2_hits=1000, l1_hits=0), demonstrating L2 as the next level after L1 misses.
   - The `cfapi_warm` random 4 KiB reads achieve 121873.9 IOPS — this is CFAPI-over-hydrated placeholder performance, not physical NVMe SSD speed. The underlying SSD (KINGSTON OM8SBP3512K-AH) is capable of far higher throughput, but the CFAPI layer introduces indirection.
   - The `ssd_ntfs` sequential write achieves 463.354 MiB/s through the NTFS filesystem stack on this NVMe SSD, which is a realistic application-level throughput figure.
   - `SENC_64MIB` crypto throughput (185.115 encrypt / 392.803 decrypt MiB/s) consumes ~12% CPU window percent, showing that encryption is a significant but not dominant cost factor.

4. **DiskSpd not installed**: DiskSpd was unavailable for these benchmarks. All SSD measurements go through the ssa_benchmark example binary and the CFAPI/hybridcache instrumented paths.

5. **Memory constraints**: 8 GB RAM limits concurrent workloads; peak working set observed at 144.805 MiB during cargo bench, with WS RAM growing under sustained load. The ssd_benchmark peak WS RAM ranged from 38.9 to 72.8 MiB per backend.

6. **Cache effects**: The cfapi_hybridcache_warm L2 CAS reads (cache_hit_ratio=1.0000) demonstrate that once data is promoted into the HybridCache L2, random 4 KiB read throughput is competitive (15.223 MiB/s at 3897 IOPS), but this is far from the physical NVMe SSD's capabilities due to the indirection layer.

7. **Warm vs Cold**: The `COLD_VS_WARM` cargo benchmark shows an 18.78x speedup when moving from cold to warm state (89.155 vs 1674.306 MiB/s), highlighting the dominant role of storage stack caching.

---