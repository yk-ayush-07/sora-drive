//! Binary crash-safe write-ahead log (port of
//! `CrashSafeWriteAheadJournal<T>`).
//!
//! Frame format (little-endian):
//! ```text
//! [magic "SRWL" 4B][version u16 = 1]              <- file header, once
//! per frame:
//! [frame_type u8 (1=data, 2=checkpoint)]
//! [sequence u64][payload_length u32][payload][crc32 u32]
//! ```
//! The CRC32 (IEEE, via `crc32fast`) covers the frame header plus payload.
//! Every `append` ends in `sync_all()` — on Windows `std` implements that
//! with `FlushFileBuffers` — so a returned sequence number is durable.
//!
//! Recovery: opening a journal scans frames, stops at the first torn or
//! corrupt tail (short header/payload, implausible length, bad CRC), and
//! truncates the file to the last good frame. Partial frames from a crash
//! can therefore never corrupt committed entries. Note the Rust magic is
//! `SRWL` rather than the .NET `SORA`: the two engines must never replay
//! each other's journals by accident (a foreign magic is a hard error on
//! open, not silent truncation).

use std::fs::{File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};

use crate::error::{Result, SoraError};

/// File magic identifying a Rust-engine journal.
pub const JOURNAL_MAGIC: &[u8; 4] = b"SRWL";
/// On-disk format version written by this implementation.
pub const JOURNAL_VERSION: u16 = 1;
/// Frame type: ordinary payload record.
pub const FRAME_TYPE_DATA: u8 = 0x01;
/// Frame type: checkpoint marker (accepted on replay, payload opaque).
pub const FRAME_TYPE_CHECKPOINT: u8 = 0x02;

const FILE_HEADER_LEN: u64 = 6; // magic (4) + version (2)
const FRAME_HEADER_LEN: usize = 1 + 8 + 4; // type + sequence + length
const CRC_LEN: usize = 4;
/// Upper bound accepted for a single payload (parity with the .NET guard).
pub const MAX_PAYLOAD_LEN: u32 = 100_000_000;

/// One committed journal entry recovered by [`WriteAheadJournal::replay`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct JournalEntry {
    pub sequence: u64,
    pub payload: Vec<u8>,
}

/// Append-only crash-safe WAL over a single file. All mutating methods take
/// `&mut self`; share one writer per journal path.
#[derive(Debug)]
pub struct WriteAheadJournal {
    path: PathBuf,
    // Option so compaction can drop the handle before renaming over the
    // path (Windows cannot replace an open file).
    file: Option<File>,
    next_sequence: u64,
    last_good_end_offset: u64,
}

impl WriteAheadJournal {
    /// Opens (creating and initializing if needed) the journal at `path`,
    /// recovers the last good frame, and truncates any torn tail.
    pub fn open(path: impl AsRef<Path>) -> Result<Self> {
        let path = path.as_ref().to_path_buf();
        if let Some(parent) = path.parent() {
            if !parent.as_os_str().is_empty() {
                std::fs::create_dir_all(parent)?;
            }
        }

        let mut file = OpenOptions::new()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(&path)?;

        let len = file.metadata()?.len();
        if len == 0 {
            write_file_header(&mut file)?;
            file.sync_all()?;
            return Ok(WriteAheadJournal {
                path,
                file: Some(file),
                next_sequence: 1,
                last_good_end_offset: FILE_HEADER_LEN,
            });
        }
        if len < FILE_HEADER_LEN {
            // Torn file header (crash during creation): no committed frame
            // can exist yet, so reinitializing is safe.
            file.set_len(0)?;
            file.seek(SeekFrom::Start(0))?;
            write_file_header(&mut file)?;
            file.sync_all()?;
            return Ok(WriteAheadJournal {
                path,
                file: Some(file),
                next_sequence: 1,
                last_good_end_offset: FILE_HEADER_LEN,
            });
        }

        let mut header = [0u8; 6];
        file.seek(SeekFrom::Start(0))?;
        file.read_exact(&mut header)?;
        if &header[0..4] != JOURNAL_MAGIC {
            return Err(SoraError::Corruption {
                path: Some(path.clone()),
                message: format!(
                    "journal magic mismatch: expected {:?}, found {:?} (refusing to truncate a foreign file)",
                    JOURNAL_MAGIC, &header[0..4]
                ),
            });
        }
        let version = u16::from_le_bytes([header[4], header[5]]);
        if version != JOURNAL_VERSION {
            return Err(SoraError::Corruption {
                path: Some(path.clone()),
                message: format!(
                    "unsupported journal version {version} (expected {JOURNAL_VERSION})"
                ),
            });
        }

        let (_entries, last_good, next_sequence) = scan_frames(&mut file, len)?;
        if last_good < len {
            file.set_len(last_good)?;
            file.sync_all()?;
        }
        Ok(WriteAheadJournal {
            path,
            file: Some(file),
            next_sequence,
            last_good_end_offset: last_good,
        })
    }

    fn file_mut(&mut self) -> &mut File {
        self.file
            .as_mut()
            .expect("journal file handle must be present outside compaction")
    }

    /// Appends one durable frame and returns its sequence number.
    /// The write is `sync_all()`-ed before returning.
    pub fn append(&mut self, payload: &[u8]) -> Result<u64> {
        self.append_frame(FRAME_TYPE_DATA, payload)
    }

    /// Appends a checkpoint frame (accepted by replay; payload opaque).
    pub fn append_checkpoint(&mut self, payload: &[u8]) -> Result<u64> {
        self.append_frame(FRAME_TYPE_CHECKPOINT, payload)
    }

    fn append_frame(&mut self, frame_type: u8, payload: &[u8]) -> Result<u64> {
        if payload.len() > MAX_PAYLOAD_LEN as usize {
            return Err(SoraError::InvalidArgument(format!(
                "journal payload length {} exceeds maximum {MAX_PAYLOAD_LEN}",
                payload.len()
            )));
        }
        let sequence = self.next_sequence;
        let frame = build_frame(frame_type, sequence, payload);

        let offset = self.last_good_end_offset;
        let file = self.file_mut();
        file.seek(SeekFrom::Start(offset))?;
        file.write_all(&frame)?;
        file.sync_all()?;

        self.next_sequence += 1;
        self.last_good_end_offset += frame.len() as u64;
        Ok(sequence)
    }

    /// Replays every committed frame in sequence order. Reading stops at
    /// the first torn/corrupt frame, exactly as recovery does.
    pub fn replay(&mut self) -> Result<Vec<JournalEntry>> {
        let file = self.file_mut();
        let len = file.metadata()?.len();
        let (entries, _last_good, _next) = scan_frames(file, len)?;
        Ok(entries)
    }

    /// Rewrites the journal containing only committed entries: steps the
    /// torn tail away and drops any garbage past the last good frame.
    /// Original sequence numbers are preserved.
    pub fn compact(&mut self) -> Result<()> {
        let entries = self.replay()?;

        let tmp_path = {
            let mut tmp = self.path.as_os_str().to_os_string();
            tmp.push(format!(".compact-{}.tmp", std::process::id()));
            PathBuf::from(tmp)
        };

        {
            let mut tmp_file = OpenOptions::new()
                .read(true)
                .write(true)
                .create(true)
                .truncate(true)
                .open(&tmp_path)?;
            write_file_header(&mut tmp_file)?;
            for entry in &entries {
                let frame = build_frame(FRAME_TYPE_DATA, entry.sequence, &entry.payload);
                tmp_file.write_all(&frame)?;
            }
            tmp_file.sync_all()?;
        }

        // Close the live handle before replacing the path (required on
        // Windows, harmless elsewhere), then rename over it.
        drop(self.file.take());

        if let Err(e) = std::fs::rename(&tmp_path, &self.path) {
            let _ = std::fs::remove_file(&tmp_path);
            // Restore a handle on the untouched original journal.
            if let Ok(mut restored) = OpenOptions::new().read(true).write(true).open(&self.path) {
                let len = restored.metadata().map(|m| m.len()).unwrap_or(0);
                if let Ok((_, last_good, next_sequence)) = scan_frames(&mut restored, len) {
                    self.last_good_end_offset = last_good;
                    self.next_sequence = next_sequence;
                }
                self.file = Some(restored);
            }
            return Err(SoraError::Io(e));
        }

        let mut file = OpenOptions::new().read(true).write(true).open(&self.path)?;
        let len = file.metadata()?.len();
        let (_entries, last_good, next_sequence) = scan_frames(&mut file, len)?;
        self.file = Some(file);
        self.last_good_end_offset = last_good;
        self.next_sequence = next_sequence;
        Ok(())
    }

    /// Flushes OS buffers to disk (`FlushFileBuffers` on Windows).
    pub fn flush(&mut self) -> Result<()> {
        self.file_mut().sync_all()?;
        Ok(())
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    /// Sequence number the next appended frame will receive.
    pub fn next_sequence(&self) -> u64 {
        self.next_sequence
    }

    /// Byte offset just past the last committed frame (committed length).
    pub fn committed_len(&self) -> u64 {
        self.last_good_end_offset
    }
}

fn write_file_header(file: &mut File) -> Result<()> {
    file.write_all(JOURNAL_MAGIC)?;
    file.write_all(&JOURNAL_VERSION.to_le_bytes())?;
    Ok(())
}

fn frame_crc(frame_header: &[u8; FRAME_HEADER_LEN], payload: &[u8]) -> u32 {
    let mut hasher = crc32fast::Hasher::new();
    hasher.update(frame_header);
    hasher.update(payload);
    hasher.finalize()
}

fn build_frame(frame_type: u8, sequence: u64, payload: &[u8]) -> Vec<u8> {
    let mut header = [0u8; FRAME_HEADER_LEN];
    header[0] = frame_type;
    header[1..9].copy_from_slice(&sequence.to_le_bytes());
    header[9..13].copy_from_slice(&(payload.len() as u32).to_le_bytes());
    let crc = frame_crc(&header, payload);

    let mut frame = Vec::with_capacity(FRAME_HEADER_LEN + payload.len() + CRC_LEN);
    frame.extend_from_slice(&header);
    frame.extend_from_slice(payload);
    frame.extend_from_slice(&crc.to_le_bytes());
    frame
}

/// Scans frames from just after the file header. Returns the committed
/// entries, the offset just past the last good frame, and the next
/// sequence. Stops (without error) at the first incomplete/corrupt frame.
fn scan_frames(file: &mut File, file_len: u64) -> Result<(Vec<JournalEntry>, u64, u64)> {
    let mut entries = Vec::new();
    let mut offset = FILE_HEADER_LEN;
    let mut next_sequence: u64 = 1;

    file.seek(SeekFrom::Start(offset))?;
    while offset < file_len {
        let remaining = file_len - offset;
        if remaining < FRAME_HEADER_LEN as u64 {
            break; // torn tail: partial frame header
        }
        let mut header = [0u8; FRAME_HEADER_LEN];
        if file.read_exact(&mut header).is_err() {
            break;
        }
        let frame_type = header[0];
        if frame_type != FRAME_TYPE_DATA && frame_type != FRAME_TYPE_CHECKPOINT {
            break; // corrupt type byte
        }
        let sequence = u64::from_le_bytes(header[1..9].try_into().expect("8-byte slice"));
        let payload_len = u32::from_le_bytes(header[9..13].try_into().expect("4-byte slice"));
        if payload_len > MAX_PAYLOAD_LEN {
            break; // corrupt/implausible length
        }
        let frame_total = FRAME_HEADER_LEN as u64 + payload_len as u64 + CRC_LEN as u64;
        if remaining < frame_total {
            break; // torn tail: payload/CRC truncated
        }
        let mut payload = vec![0u8; payload_len as usize];
        if file.read_exact(&mut payload).is_err() {
            break;
        }
        let mut crc_bytes = [0u8; CRC_LEN];
        if file.read_exact(&mut crc_bytes).is_err() {
            break;
        }
        let stored_crc = u32::from_le_bytes(crc_bytes);
        if stored_crc != frame_crc(&header, &payload) {
            break; // corrupt frame: stop replay here
        }

        offset += frame_total;
        if sequence >= next_sequence {
            next_sequence = sequence.saturating_add(1);
        }
        entries.push(JournalEntry { sequence, payload });
    }

    Ok((entries, offset, next_sequence))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn unique_temp_dir(test_name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sora-engine-journal-{test_name}-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    #[test]
    fn append_and_replay_roundtrip() {
        let dir = unique_temp_dir("roundtrip");
        let path = dir.join("wal.srwl");

        let mut journal = WriteAheadJournal::open(&path).expect("open");
        assert_eq!(journal.next_sequence(), 1);
        assert!(journal.replay().expect("empty replay").is_empty());

        assert_eq!(journal.append(b"first").expect("append 1"), 1);
        assert_eq!(journal.append(b"").expect("append empty"), 2);
        assert_eq!(journal.append(b"third record").expect("append 3"), 3);
        assert_eq!(journal.next_sequence(), 4);

        let entries = journal.replay().expect("replay");
        assert_eq!(entries.len(), 3);
        assert_eq!(entries[0].sequence, 1);
        assert_eq!(entries[0].payload, b"first");
        assert_eq!(entries[1].sequence, 2);
        assert_eq!(entries[1].payload, b"");
        assert_eq!(entries[2].sequence, 3);
        assert_eq!(entries[2].payload, b"third record");

        // Reopening a clean journal preserves entries and sequence state.
        drop(journal);
        let mut reopened = WriteAheadJournal::open(&path).expect("reopen");
        assert_eq!(reopened.next_sequence(), 4);
        assert_eq!(reopened.replay().expect("replay after reopen").len(), 3);
        assert_eq!(reopened.append(b"fourth").expect("append after reopen"), 4);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn torn_tail_is_truncated_on_open() {
        let dir = unique_temp_dir("torn-tail");
        let path = dir.join("wal.srwl");

        let committed_len;
        {
            let mut journal = WriteAheadJournal::open(&path).expect("open");
            journal.append(b"alpha").expect("append alpha");
            journal.append(b"beta").expect("append beta");
            committed_len = journal.committed_len();
        }

        // Simulate a crash mid-write: partial frame bytes after the tail.
        {
            let mut file = OpenOptions::new()
                .append(true)
                .open(&path)
                .expect("raw append");
            file.write_all(&[FRAME_TYPE_DATA, 3, 0, 0])
                .expect("write garbage");
            file.write_all(b"partial-payl")
                .expect("write garbage payload");
            file.sync_all().expect("sync garbage");
        }
        assert!(std::fs::metadata(&path).expect("metadata").len() > committed_len);

        let mut journal = WriteAheadJournal::open(&path).expect("reopen recovers");
        assert_eq!(
            std::fs::metadata(&path)
                .expect("metadata after recovery")
                .len(),
            committed_len,
            "torn tail must be truncated to the last good frame"
        );
        assert_eq!(journal.next_sequence(), 3);
        let entries = journal.replay().expect("replay recovered");
        assert_eq!(entries.len(), 2);
        assert_eq!(entries[0].payload, b"alpha");
        assert_eq!(entries[1].payload, b"beta");

        // Appending after recovery continues cleanly (no garbage gap).
        assert_eq!(journal.append(b"gamma").expect("append gamma"), 3);
        let entries = journal.replay().expect("replay final");
        assert_eq!(entries.len(), 3);
        assert_eq!(entries[2].payload, b"gamma");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn corrupt_checksum_tail_is_truncated_on_open() {
        let dir = unique_temp_dir("corrupt-tail");
        let path = dir.join("wal.srwl");

        let good_len;
        {
            let mut journal = WriteAheadJournal::open(&path).expect("open");
            journal.append(b"good").expect("append good");
            good_len = journal.committed_len();
        }

        // Append a structurally complete frame with a wrong CRC.
        {
            let mut bad = build_frame(FRAME_TYPE_DATA, 2, b"evil");
            let crc_at = bad.len() - 1;
            bad[crc_at] ^= 0xFF;
            let mut file = OpenOptions::new()
                .append(true)
                .open(&path)
                .expect("raw append");
            file.write_all(&bad).expect("write bad frame");
            file.sync_all().expect("sync");
        }

        let mut journal = WriteAheadJournal::open(&path).expect("reopen recovers");
        assert_eq!(std::fs::metadata(&path).expect("len").len(), good_len);
        let entries = journal.replay().expect("replay");
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].payload, b"good");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn compaction_preserves_committed_entries() {
        let dir = unique_temp_dir("compact");
        let path = dir.join("wal.srwl");

        {
            let mut journal = WriteAheadJournal::open(&path).expect("open");
            journal.append(b"one").expect("append one");
            journal.append(b"two").expect("append two");
        }
        // Torn garbage tail, then recover + compact.
        {
            let mut file = OpenOptions::new()
                .append(true)
                .open(&path)
                .expect("raw append");
            file.write_all(b"\x01\x09\x00").expect("garbage");
            file.sync_all().expect("sync");
        }

        let mut journal = WriteAheadJournal::open(&path).expect("reopen");
        let len_before = std::fs::metadata(&path).expect("len before").len();
        journal.compact().expect("compact");
        let len_after = std::fs::metadata(&path).expect("len after").len();
        assert!(
            len_after <= len_before,
            "compaction must not grow the journal"
        );

        let entries = journal.replay().expect("replay after compact");
        assert_eq!(entries.len(), 2);
        assert_eq!(entries[0].sequence, 1);
        assert_eq!(entries[0].payload, b"one");
        assert_eq!(entries[1].sequence, 2);
        assert_eq!(entries[1].payload, b"two");
        assert_eq!(journal.next_sequence(), 3);
        assert_eq!(journal.append(b"three").expect("append after compact"), 3);

        // The compacted file is a valid journal standalone.
        drop(journal);
        let mut reopened = WriteAheadJournal::open(&path).expect("reopen compacted");
        assert_eq!(reopened.replay().expect("replay compacted").len(), 3);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn foreign_magic_is_rejected_not_truncated() {
        let dir = unique_temp_dir("foreign");
        let path = dir.join("foreign.bin");
        std::fs::write(&path, b"SORA\x01\x00not a rust journal").expect("write foreign file");

        let err = WriteAheadJournal::open(&path).expect_err("foreignmagic must be rejected");
        assert!(matches!(err, SoraError::Corruption { .. }), "got {err:?}");
        // The foreign file is untouched.
        assert_eq!(
            std::fs::read(&path).expect("read foreign"),
            b"SORA\x01\x00not a rust journal"
        );

        let _ = std::fs::remove_dir_all(&dir);
    }
}
