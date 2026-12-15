//! Integrity and at-rest cryptography (port of the .NET crypto surface
//! used by the cache: `SeekableAesGcmCrypto` framing inputs,
//! `ContentAddressedBlockStore` SENC packages, `LocalCacheKeyProvider`
//! DPAPI sealing, and `Sha256ChecksumProvider`).
//!
//! SENC package layout (byte-compatible with .NET):
//! `[b"SENC" 4B][nonce 12B][tag 16B][ciphertext]`, AES-256-GCM with the
//! raw 32 bytes of the content-addressed SHA-256 hash as AAD. A swapped,
//! truncated, or bit-rotted block therefore fails authentication and is
//! treated as corruption (purged and re-fetched by the cache layer).

use std::fs::OpenOptions;
use std::io::{Seek, SeekFrom, Write};
use std::path::Path;

use aes_gcm::aead::{Aead, Payload};
use aes_gcm::{Aes256Gcm, KeyInit, Nonce};
use rand::RngCore;
use sha2::{Digest, Sha256 as Sha256Algorithm};

use crate::error::{Result, SoraError};

/// SENC encryption-at-rest magic (first 4 bytes of every encrypted block).
pub const SENC_MAGIC: &[u8; 4] = b"SENC";
/// AES-GCM nonce length in the SENC framing.
pub const NONCE_LEN: usize = 12;
/// AES-GCM tag length in the SENC framing.
pub const TAG_LEN: usize = 16;
/// AES-256 key length.
pub const KEY_LEN: usize = 32;
const SENC_HEADER_LEN: usize = 4 + NONCE_LEN + TAG_LEN;

// ---------------------------------------------------------------------------
// SHA-256
// ---------------------------------------------------------------------------

/// One-shot SHA-256 of `data` as raw bytes.
pub fn sha256(data: &[u8]) -> [u8; 32] {
    let digest = Sha256Algorithm::digest(data);
    let mut out = [0u8; 32];
    out.copy_from_slice(&digest);
    out
}

/// One-shot SHA-256 of `data` as lowercase hex (the CAS addressing form).
pub fn sha256_hex(data: &[u8]) -> String {
    hex::encode(sha256(data))
}

/// Incremental SHA-256 hasher (streaming counterpart of [`sha256_hex`]).
#[derive(Debug, Clone)]
pub struct Sha256Hasher {
    inner: Sha256Algorithm,
}

impl Sha256Hasher {
    pub fn new() -> Self {
        Sha256Hasher {
            inner: Sha256Algorithm::new(),
        }
    }

    pub fn update(&mut self, data: &[u8]) {
        self.inner.update(data);
    }

    pub fn finalize(self) -> [u8; 32] {
        let digest = self.inner.finalize();
        let mut out = [0u8; 32];
        out.copy_from_slice(&digest);
        out
    }

    pub fn finalize_hex(self) -> String {
        hex::encode(self.finalize())
    }
}

impl Default for Sha256Hasher {
    fn default() -> Self {
        Sha256Hasher::new()
    }
}

// ---------------------------------------------------------------------------
// SENC AES-256-GCM encryption at rest
// ---------------------------------------------------------------------------

fn content_hash_aad(content_hash_hex: &str) -> Result<Vec<u8>> {
    let bytes = hex::decode(content_hash_hex).map_err(|e| {
        SoraError::Corruption {
            path: None,
            message: format!("content hash is not valid hex: {e}"),
        }
    })?;
    if bytes.len() != 32 {
        return Err(SoraError::Corruption {
            path: None,
            message: format!(
                "content hash must decode to 32 bytes, got {} bytes",
                bytes.len()
            ),
        });
    }
    Ok(bytes)
}

fn senc_cipher(key: &[u8]) -> Result<Aes256Gcm> {
    if key.len() != KEY_LEN {
        return Err(SoraError::InvalidArgument(format!(
            "AES-256-GCM key must be {KEY_LEN} bytes, got {}",
            key.len()
        )));
    }
    Aes256Gcm::new_from_slice(key)
        .map_err(|e| SoraError::Crypto(format!("invalid AES-256-GCM key: {e}")))
}

/// Encrypts `plaintext` into a SENC package:
/// `[SENC][nonce 12B][tag 16B][ciphertext]`, authenticating the
/// content-hash bytes as AAD. A fresh random nonce is generated per call.
pub fn encrypt_senc(key: &[u8], content_hash_hex: &str, plaintext: &[u8]) -> Result<Vec<u8>> {
    let mut nonce = [0u8; NONCE_LEN];
    rand::thread_rng().fill_bytes(&mut nonce);
    encrypt_senc_with_nonce(key, content_hash_hex, plaintext, &nonce)
}

/// Deterministic-nonce variant of [`encrypt_senc`] (test vectors / fixtures).
/// Production callers should prefer [`encrypt_senc`]; nonce reuse with the
/// same key would be catastrophic for GCM confidentiality.
pub(crate) fn encrypt_senc_with_nonce(
    key: &[u8],
    content_hash_hex: &str,
    plaintext: &[u8],
    nonce: &[u8; NONCE_LEN],
) -> Result<Vec<u8>> {
    let cipher = senc_cipher(key)?;
    let aad = content_hash_aad(content_hash_hex)?;
    let ciphertext_with_tag = cipher
        .encrypt(
            Nonce::from_slice(nonce),
            Payload {
                msg: plaintext,
                aad: &aad,
            },
        )
        .map_err(|e| SoraError::Crypto(format!("SENC encryption failed: {e}")))?;

    if ciphertext_with_tag.len() < TAG_LEN {
        return Err(SoraError::Internal(
            "aes-gcm returned a ciphertext shorter than its tag".to_string(),
        ));
    }
    let (ciphertext, tag) = ciphertext_with_tag.split_at(ciphertext_with_tag.len() - TAG_LEN);

    let mut package = Vec::with_capacity(SENC_HEADER_LEN + ciphertext.len());
    package.extend_from_slice(SENC_MAGIC);
    package.extend_from_slice(nonce);
    package.extend_from_slice(tag);
    package.extend_from_slice(ciphertext);
    Ok(package)
}

/// Decrypts a SENC package. Any framing, wrong-key, wrong-AAD, or tamper
/// failure is reported as [`SoraError::Corruption`] (the cache layer purges
/// the block and re-fetches verified bytes; it must never use the output).
pub fn decrypt_senc(key: &[u8], content_hash_hex: &str, package: &[u8]) -> Result<Vec<u8>> {
    let cipher = senc_cipher(key)?;
    if package.len() < SENC_HEADER_LEN {
        return Err(SoraError::Corruption {
            path: None,
            message: format!(
                "SENC package too short: {} bytes (minimum {SENC_HEADER_LEN})",
                package.len()
            ),
        });
    }
    if &package[0..4] != SENC_MAGIC {
        return Err(SoraError::Corruption {
            path: None,
            message: "SENC package has bad magic".to_string(),
        });
    }
    let nonce = &package[4..4 + NONCE_LEN];
    let tag = &package[4 + NONCE_LEN..SENC_HEADER_LEN];
    let ciphertext = &package[SENC_HEADER_LEN..];

    // aes-gcm expects ciphertext || tag; the framing stores tag first.
    let mut ciphertext_with_tag = Vec::with_capacity(ciphertext.len() + TAG_LEN);
    ciphertext_with_tag.extend_from_slice(ciphertext);
    ciphertext_with_tag.extend_from_slice(tag);

    let aad = content_hash_aad(content_hash_hex)?;
    cipher
        .decrypt(
            Nonce::from_slice(nonce),
            Payload {
                msg: &ciphertext_with_tag,
                aad: &aad,
            },
        )
        .map_err(|e| SoraError::Corruption {
            path: None,
            message: format!("SENC authentication failed (wrong key or corrupted block): {e}"),
        })
}

// ---------------------------------------------------------------------------
// DPAPI key sealing (Windows CryptProtectData / CryptUnprotectData)
// ---------------------------------------------------------------------------

/// Seals `data` with DPAPI `CurrentUser` scope (same scope the .NET
/// `ProtectedData.Protect(..., CurrentUser)` calls use, so sealed keys are
/// interchangeable between the two engines running as the same user).
#[cfg(windows)]
pub fn dpapi_protect(data: &[u8]) -> Result<Vec<u8>> {
    use std::ptr;
    use windows_sys::Win32::Security::Cryptography::{
        CryptProtectData, CRYPTPROTECT_UI_FORBIDDEN, CRYPT_INTEGER_BLOB as DATA_BLOB,
    };
    use windows_sys::Win32::Foundation::LocalFree;

    if data.is_empty() {
        return Ok(Vec::new());
    }
    let input = DATA_BLOB {
        cbData: data.len() as u32,
        pbData: data.as_ptr() as *mut u8,
    };
    let mut output = DATA_BLOB {
        cbData: 0,
        pbData: ptr::null_mut(),
    };
    // SAFETY: input/out blobs point to valid buffers for the call duration;
    // szDataDescr/entropy/reserved/prompt are null and UI is forbidden, so
    // the call never blocks on a prompt. On success `output` owns a
    // LocalAlloc buffer that is copied out and freed below.
    let ok = unsafe {
        CryptProtectData(
            &input,
            ptr::null_mut(),
            ptr::null_mut(),
            ptr::null_mut(),
            ptr::null_mut(),
            CRYPTPROTECT_UI_FORBIDDEN,
            &mut output,
        )
    };
    if ok == 0 {
        return Err(SoraError::Crypto(format!(
            "CryptProtectData failed (Win32 error {})",
            std::io::Error::last_os_error()
        )));
    }
    let result = if output.pbData.is_null() {
        Err(SoraError::Crypto(
            "CryptProtectData returned a null output buffer".to_string(),
        ))
    } else {
        // SAFETY: on success DPAPI guarantees cbData bytes at pbData.
        let sealed =
            unsafe { std::slice::from_raw_parts(output.pbData, output.cbData as usize) }.to_vec();
        Ok(sealed)
    };
    if !output.pbData.is_null() {
        // SAFETY: pbData came from CryptProtectData (LocalAlloc); freed once.
        unsafe {
            LocalFree(output.pbData as *mut std::ffi::c_void);
        }
    }
    result
}

/// Unseals data produced by [`dpapi_protect`] (or .NET `ProtectedData`).
#[cfg(windows)]
pub fn dpapi_unprotect(data: &[u8]) -> Result<Vec<u8>> {
    use std::ptr;
    use windows_sys::Win32::Security::Cryptography::{
        CryptUnprotectData, CRYPTPROTECT_UI_FORBIDDEN, CRYPT_INTEGER_BLOB as DATA_BLOB,
    };
    use windows_sys::Win32::Foundation::LocalFree;

    if data.is_empty() {
        return Ok(Vec::new());
    }
    let input = DATA_BLOB {
        cbData: data.len() as u32,
        pbData: data.as_ptr() as *mut u8,
    };
    let mut output = DATA_BLOB {
        cbData: 0,
        pbData: ptr::null_mut(),
    };
    // SAFETY: same contract as dpapi_protect; null entropy matches the
    // .NET Protect(data, null, CurrentUser) calls, so blobs cross-seal.
    let ok = unsafe {
        CryptUnprotectData(
            &input,
            ptr::null_mut(),
            ptr::null_mut(),
            ptr::null_mut(),
            ptr::null_mut(),
            CRYPTPROTECT_UI_FORBIDDEN,
            &mut output,
        )
    };
    if ok == 0 {
        return Err(SoraError::Crypto(format!(
            "CryptUnprotectData failed (Win32 error {})",
            std::io::Error::last_os_error()
        )));
    }
    let result = if output.pbData.is_null() {
        Err(SoraError::Crypto(
            "CryptUnprotectData returned a null output buffer".to_string(),
        ))
    } else {
        // SAFETY: on success DPAPI guarantees cbData bytes at pbData.
        let plain =
            unsafe { std::slice::from_raw_parts(output.pbData, output.cbData as usize) }.to_vec();
        Ok(plain)
    };
    if !output.pbData.is_null() {
        // SAFETY: pbData came from CryptUnprotectData (LocalAlloc).
        unsafe {
            LocalFree(output.pbData as *mut std::ffi::c_void);
        }
    }
    result
}

/// Non-Windows stub: DPAPI does not exist off Windows. The .NET code treats
/// this as "unavailable", so callers must handle the error explicitly
/// rather than silently storing keys unsealed.
#[cfg(not(windows))]
pub fn dpapi_protect(_data: &[u8]) -> Result<Vec<u8>> {
    Err(SoraError::Crypto(
        "DPAPI (CryptProtectData) is only available on Windows".to_string(),
    ))
}

/// Non-Windows stub; see [`dpapi_protect`].
#[cfg(not(windows))]
pub fn dpapi_unprotect(_data: &[u8]) -> Result<Vec<u8>> {
    Err(SoraError::Crypto(
        "DPAPI (CryptUnprotectData) is only available on Windows".to_string(),
    ))
}

/// Loads the DPAPI-sealed 32-byte cache key at `sealed_path`, generating
/// and sealing a fresh random key when none exists or the sealed blob can
/// no longer be unprotected (profile changed) — mirroring
/// `LocalCacheKeyProvider.GetOrCreateCacheKey` in .NET.
pub fn get_or_create_cache_key(sealed_path: &Path) -> Result<[u8; 32]> {
    // A sealed blob that can no longer be unprotected (profile changed,
    // corrupt file) falls through to a fresh key, mirroring .NET.
    match load_cache_key(sealed_path) {
        Ok(Some(key)) => return Ok(key),
        Ok(None) | Err(_) => {}
    }
    let mut key = [0u8; KEY_LEN];
    rand::thread_rng().fill_bytes(&mut key);
    let sealed = dpapi_protect(&key)?;
    if let Some(parent) = sealed_path.parent() {
        if !parent.as_os_str().is_empty() {
            std::fs::create_dir_all(parent)?;
        }
    }
    let tmp_path = {
        let mut tmp = sealed_path.as_os_str().to_os_string();
        tmp.push(format!(".{}.tmp", std::process::id()));
        std::path::PathBuf::from(tmp)
    };
    let write_result = (|| -> Result<()> {
        std::fs::write(&tmp_path, &sealed)?;
        std::fs::rename(&tmp_path, sealed_path)?;
        Ok(())
    })();
    if write_result.is_err() {
        let _ = std::fs::remove_file(&tmp_path);
    }
    write_result?;
    Ok(key)
}

/// Loads an already-sealed cache key, or `None` when no sealed file exists.
pub fn load_cache_key(sealed_path: &Path) -> Result<Option<[u8; 32]>> {
    if !sealed_path.exists() {
        return Ok(None);
    }
    let sealed = std::fs::read(sealed_path)?;
    let plain = dpapi_unprotect(&sealed)?;
    if plain.len() != KEY_LEN {
        // Stale/foreign sealed blob: report None so the caller regenerates,
        // exactly like the .NET provider falling through to a fresh key.
        return Ok(None);
    }
    let mut key = [0u8; KEY_LEN];
    key.copy_from_slice(&plain);
    Ok(Some(key))
}

// ---------------------------------------------------------------------------
// Secure overwrite + delete
// ---------------------------------------------------------------------------

/// Overwrites every byte of `path` in place (random fill, or zeros when
/// `overwrite_with_random` is false), flushes to disk, then truncates.
///
/// Best-effort scrub semantics mirror .NET `SecureDeleteBlock`: callers that
/// only need the file gone should use [`secure_delete_file`].
pub fn secure_overwrite_file(path: &Path, overwrite_with_random: bool) -> Result<()> {
    let mut file = OpenOptions::new().write(true).open(path)?;
    let len = file.metadata()?.len();
    file.seek(SeekFrom::Start(0))?;
    let mut scrub = [0u8; 8192];
    let mut remaining = len;
    while remaining > 0 {
        let chunk = remaining.min(scrub.len() as u64) as usize;
        if overwrite_with_random {
            rand::thread_rng().fill_bytes(&mut scrub[..chunk]);
        } else {
            scrub[..chunk].fill(0);
        }
        file.write_all(&scrub[..chunk])?;
        remaining -= chunk as u64;
    }
    file.sync_all()?;
    file.set_len(0)?;
    file.sync_all()?;
    Ok(())
}

/// Overwrites `path` with random bytes, flushes, then deletes the file so
/// the previous contents are not recoverable from free space by simple
/// sector carving. A missing file is not an error.
pub fn secure_delete_file(path: &Path) -> Result<()> {
    if !path.exists() {
        return Ok(());
    }
    secure_overwrite_file(path, true)?;
    std::fs::remove_file(path)?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

    fn unique_temp_dir(test_name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sora-engine-integrity-{test_name}-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    #[test]
    fn sha256_known_vectors() {
        // FIPS 180-4 examples.
        assert_eq!(
            sha256_hex(b""),
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
        );
        assert_eq!(
            sha256_hex(b"abc"),
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
        let mut hasher = Sha256Hasher::new();
        hasher.update(b"a");
        hasher.update(b"bc");
        assert_eq!(
            hasher.finalize_hex(),
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
        assert_eq!(sha256(b"abc"), sha256(b"abc"));
        assert_ne!(sha256(b"abc"), sha256(b"abd"));
    }

    #[test]
    fn senc_roundtrip_and_framing() {
        let key = [42u8; 32];
        let plaintext = b"Sora Drive block contents, sufficiently long to matter";
        let hash = sha256_hex(plaintext);

        let package = encrypt_senc(&key, &hash, plaintext).expect("encrypt");
        assert_eq!(&package[0..4], b"SENC");
        assert_eq!(package.len(), 4 + NONCE_LEN + TAG_LEN + plaintext.len());

        let decrypted = decrypt_senc(&key, &hash, &package).expect("decrypt");
        assert_eq!(decrypted, plaintext);

        // Fresh nonce per call: same input encrypts differently each time.
        let package2 = encrypt_senc(&key, &hash, plaintext).expect("encrypt again");
        assert_ne!(package, package2);
        assert_eq!(
            decrypt_senc(&key, &hash, &package2).expect("decrypt second"),
            plaintext
        );

        // Deterministic-nonce variant decrypts identically and matches the
        // documented [magic][nonce][tag][ciphertext] layout byte positions.
        let nonce = [7u8; NONCE_LEN];
        let fixed = encrypt_senc_with_nonce(&key, &hash, plaintext, &nonce).expect("encrypt fixed");
        assert_eq!(&fixed[4..4 + NONCE_LEN], &[7u8; NONCE_LEN]);
        assert_eq!(decrypt_senc(&key, &hash, &fixed).expect("decrypt fixed"), plaintext);
    }

    #[test]
    fn senc_rejects_wrong_key_wrong_aad_and_bad_key_len() {
        let key = [1u8; 32];
        let wrong_key = [2u8; 32];
        let plaintext = b"classified block bytes";
        let hash = sha256_hex(plaintext);
        let package = encrypt_senc(&key, &hash, plaintext).expect("encrypt");

        let err = decrypt_senc(&wrong_key, &hash, &package).expect_err("wrong key must fail");
        assert!(matches!(err, SoraError::Corruption { .. }), "got {err:?}");

        // Block-swap attack: a different block's hash as AAD must fail.
        let other_hash = sha256_hex(b"some other block");
        let err = decrypt_senc(&key, &other_hash, &package).expect_err("wrong AAD must fail");
        assert!(matches!(err, SoraError::Corruption { .. }), "got {err:?}");

        let err = encrypt_senc(&key[..31], &hash, plaintext).expect_err("short key must fail");
        assert!(matches!(err, SoraError::InvalidArgument(_)), "got {err:?}");

        let err = encrypt_senc(&key, "not-hex", plaintext).expect_err("bad hash must fail");
        assert!(matches!(err, SoraError::Corruption { .. }), "got {err:?}");
    }

    #[test]
    fn senc_rejects_single_bit_tamper() {
        let key = [9u8; 32];
        let plaintext = b"tamper-evidence test vector 0123456789";
        let hash = sha256_hex(plaintext);
        let package = encrypt_senc(&key, &hash, plaintext).expect("encrypt");

        // Flip one bit in the ciphertext body.
        let mut tampered = package.clone();
        let last = tampered.len() - 1;
        tampered[last] ^= 0x01;
        let err = decrypt_senc(&key, &hash, &tampered).expect_err("ciphertext bit flip must fail");
        assert!(matches!(err, SoraError::Corruption { .. }), "got {err:?}");

        // Flip one bit in the authentication tag.
        let mut tampered = package.clone();
        tampered[4 + NONCE_LEN] ^= 0x80;
        let err = decrypt_senc(&key, &hash, &tampered).expect_err("tag bit flip must fail");
        assert!(matches!(err, SoraError::Corruption { .. }), "got {err:?}");

        // Flip one bit in the nonce.
        let mut tampered = package;
        tampered[4] ^= 0x01;
        let err = decrypt_senc(&key, &hash, &tampered).expect_err("nonce bit flip must fail");
        assert!(matches!(err, SoraError::Corruption { .. }), "got {err:?}");
    }

    #[test]
    fn senc_rejects_truncated_and_bad_magic() {
        let key = [3u8; 32];
        let plaintext = b"short block";
        let hash = sha256_hex(plaintext);
        let package = encrypt_senc(&key, &hash, plaintext).expect("encrypt");

        let err = decrypt_senc(&key, &hash, &package[..10]).expect_err("truncated must fail");
        assert!(matches!(err, SoraError::Corruption { .. }), "got {err:?}");

        let mut bad_magic = package.clone();
        bad_magic[0] = b'X';
        let err = decrypt_senc(&key, &hash, &bad_magic).expect_err("bad magic must fail");
        assert!(matches!(err, SoraError::Corruption { .. }), "got {err:?}");
    }

    #[test]
    fn secure_delete_removes_file() {
        let dir = unique_temp_dir("secure-delete");
        let path = dir.join("secret.chk");
        std::fs::write(&path, b"top secret bytes that must not survive").expect("write fixture");
        assert!(path.exists());

        secure_delete_file(&path).expect("secure delete");
        assert!(!path.exists(), "file must be gone after secure delete");

        // Deleting an already-missing file is a no-op, not an error.
        secure_delete_file(&path).expect("secure delete of missing file");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[cfg(windows)]
    #[test]
    fn dpapi_roundtrip() {
        let secret = b"cache-key-material-for-test";
        let sealed = dpapi_protect(secret).expect("protect");
        assert_ne!(sealed, secret);
        let unsealed = dpapi_unprotect(&sealed).expect("unprotect");
        assert_eq!(unsealed, secret);
        assert!(dpapi_protect(b"").expect("empty protect").is_empty());
    }
}
