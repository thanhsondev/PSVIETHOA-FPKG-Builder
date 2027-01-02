//! Khối 256 KiB ↔ frame zstd.

use zstd::{
    bulk::{Compressor, Decompressor},
    zstd_safe::CParameter,
};

use super::{
    CHUNK_SHIFT, CHUNK_SIZE, bad,
    bytes::{le16, le32, le64},
};
use crate::{Error, Result};

const MAGIC: u32 = 0xFD2F_B528;
const CHECKSUM: u8 = 0x04;
const DICTIONARY: u8 = 0x03;
const SINGLE_SEGMENT: u8 = 0x20;

fn zstd_error(e: &std::io::Error) -> Error {
    Error::corrupt(format!("ZSTD: {e}"))
}

pub(super) fn compressor(level: u8) -> Result<Compressor<'static>> {
    let mut c = Compressor::new(i32::from(level)).map_err(|e| zstd_error(&e))?;
    for p in [CParameter::WindowLog(CHUNK_SHIFT), CParameter::ChecksumFlag(true), CParameter::ContentSizeFlag(true)] {
        c.set_parameter(p).map_err(|e| zstd_error(&e))?;
    }
    Ok(c)
}

/// Nén một khối vào `out`. `None` nếu frame không nhỏ hơn khối: khi đó để thô.
pub(super) fn compress(c: &mut Compressor<'_>, raw: &[u8], out: &mut [u8]) -> Result<Option<usize>> {
    if raw.len() <= 1 {
        return Ok(None);
    }
    match c.compress_to_buffer(raw, &mut out[..raw.len() - 1]) {
        Ok(n) => Ok(Some(n)),
        Err(e) if e.to_string().contains("too small") => Ok(None),
        Err(e) => Err(zstd_error(&e)),
    }
}

struct Header {
    window: u64,
    content_size: Option<u64>,
}

fn parse_header(f: &[u8]) -> Result<Header> {
    if f.len() < 6 || le32(f, 0) != MAGIC {
        return Err(bad("frame ZSTD"));
    }
    let descriptor = f[4];
    if descriptor & CHECKSUM == 0 || descriptor & DICTIONARY != 0 {
        return Err(bad("frame ZSTD thiếu checksum / có dictionary"));
    }
    let single = descriptor & SINGLE_SEGMENT != 0;
    let (mut at, mut window) = (5, 0);
    if !single {
        let base = 1u64 << (10 + (f[5] >> 3));
        window = base + base / 8 * u64::from(f[5] & 7);
        at = 6;
    }
    let size_len = match descriptor >> 6 {
        0 => usize::from(single),
        1 => 2,
        2 => 4,
        _ => 8,
    };
    if f.len() < at + size_len {
        return Err(bad("frame ZSTD bị cụt"));
    }
    let content_size = match size_len {
        0 => None,
        1 => Some(u64::from(f[at])),
        2 => Some(u64::from(le16(f, at)) + 256),
        4 => Some(u64::from(le32(f, at))),
        _ => Some(le64(f, at)),
    };
    Ok(Header { window, content_size })
}

/// Giải một khối vào đúng `out.len()` byte. Khối zstd phải là đúng một frame theo luật của runtime:
/// có content size bằng cỡ khối, có checksum, không dictionary, cửa sổ ≤ 256 KiB.
pub(super) fn decode(d: &mut Decompressor<'_>, stored: &[u8], zstd: bool, out: &mut [u8]) -> Result<()> {
    if !zstd {
        if stored.len() != out.len() {
            return Err(bad("cỡ khối thô"));
        }
        out.copy_from_slice(stored);
        return Ok(());
    }
    let header = parse_header(stored)?;
    if header.window > CHUNK_SIZE as u64 {
        return Err(bad("cửa sổ ZSTD lớn hơn 1 khối"));
    }
    match header.content_size {
        None => return Err(bad("frame ZSTD không ghi content size")),
        Some(n) if n != out.len() as u64 => return Err(bad("content size của frame")),
        Some(_) => {}
    }
    let n = d.decompress_to_buffer(stored, out).map_err(|e| bad(format_args!("frame ZSTD / checksum: {e}")))?;
    if n == out.len() { Ok(()) } else { Err(bad("cỡ khối sau giải nén")) }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample(len: usize) -> Vec<u8> {
        // Nén được nhưng không quá dễ: chữ lặp có nhiễu.
        let mut x = 0x1234_5678u32;
        (0..len)
            .map(|i| {
                x = x.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                if i % 3 == 0 { x.to_be_bytes()[0] } else { b"PSVIETHOA"[i % 9] }
            })
            .collect()
    }

    fn round_trip(stored: &[u8], zstd: bool, len: usize) -> Result<Vec<u8>> {
        let mut out = vec![0; len];
        decode(&mut Decompressor::new().expect("zstd"), stored, zstd, &mut out)?;
        Ok(out)
    }

    /// Bản khác nén ra tệp khác với Studio C#. `Cargo.lock` từng tự trôi lên 1.6.0.
    #[test]
    fn zstd_stays_at_the_version_csharp_uses() {
        assert_eq!(zstd::zstd_safe::version_string(), "1.5.7");
    }

    #[test]
    fn compressed_chunk_round_trips_at_every_size_class() {
        for len in [2, 100, 255, 256, 65_791, 65_792, CHUNK_SIZE] {
            let raw = vec![7; len];
            let mut out = vec![0; CHUNK_SIZE];
            match compress(&mut compressor(5).expect("zstd"), &raw, &mut out).expect("nén") {
                Some(n) => assert_eq!(round_trip(&out[..n], true, len).expect("giải"), raw),
                None => assert!(len < 32, "{len}"),
            }
        }
    }

    #[test]
    fn incompressible_chunk_is_stored_raw() {
        let mut raw = vec![0; 4096];
        getrandom::fill(&mut raw).expect("ngẫu nhiên");
        assert_eq!(compress(&mut compressor(5).expect("zstd"), &raw, &mut vec![0; 4096]).expect("nén"), None);
    }

    #[test]
    fn corrupted_frame_is_rejected() {
        let raw = sample(10_000);
        let mut out = vec![0; CHUNK_SIZE];
        let n = compress(&mut compressor(5).expect("zstd"), &raw, &mut out).expect("nén").expect("nén được");
        out[n - 1] ^= 1; // checksum
        assert!(round_trip(&out[..n], true, raw.len()).is_err());
        assert!(round_trip(&out[..n], true, raw.len() + 1).is_err());
        assert!(round_trip(b"khong phai zstd", true, 5).is_err());
    }
}
