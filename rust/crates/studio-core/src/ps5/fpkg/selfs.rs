//! Sửa header SELF mà Publishing Tools từ chối: mã nhận dạng kiểu PS4 và bảng `.sceversion` lệch căn 16 byte.
//! Không bao giờ ghi vào tệp của game; bản đã sửa nằm trong thư mục tạm.

use std::{
    fs::{self, File},
    io::{Read as _, Write as _},
    path::Path,
};

use crate::{
    Error, Result,
    bytes::{u16_at, u64_at},
    error::IoContext as _,
    fsutil::{create_new, create_parent, open_read, read_exact_at},
    job::CancelToken,
};

const PROSPERO: [u8; 4] = [0x54, 0x14, 0xF5, 0xEE];
const LEGACY: [u8; 4] = [0x4F, 0x15, 0x3D, 0x1D];
const HEADER: usize = 0x20;
const MAX_TRAILER: u64 = 64 << 20;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct Repair {
    rewrite_magic: bool,
    trailer_at: u64,
    padding: usize,
}

impl Repair {
    pub(super) fn describe(self) -> String {
        let mut parts = Vec::new();
        if self.rewrite_magic {
            parts.push("mã nhận dạng Prospero".to_owned());
        }
        if self.padding > 0 {
            parts.push(format!("căn lại .sceversion +{} byte", self.padding));
        }
        parts.join(", ")
    }
}

/// Các bản ghi `.sceversion` nối nhau cho tới hết dữ liệu; trả về phiên bản SDK cao nhất.
fn sce_versions(records: &[u8]) -> Option<u64> {
    let mut rest = records;
    let mut highest = None;
    while !rest.is_empty() {
        if rest.len() < 5 || rest[..2] != [0, 0] || rest[4] != 8 {
            return None;
        }
        let payload = usize::from(u16_at(rest, 2));
        if payload < 18 {
            return None;
        }
        let record = rest.get(..payload + 4)?;
        let (name, versions) = record[5..].split_at(payload - 17);
        if name.last() != Some(&b':') || name.iter().any(|b| !matches!(b, 0x20..=0x7E)) || versions[..8] != versions[8..16] {
            return None;
        }
        let version = u64_at(versions, 0).swap_bytes();
        highest = highest.max(Some(version));
        rest = &rest[payload + 4..];
    }
    highest
}

struct Trailer {
    legacy: bool,
    size: u64,
    /// Vị trí bảng ghi trong header, số byte phải lùi lại, phiên bản SDK cao nhất.
    versions: Option<(u64, usize, u64)>,
}

/// `None` khi tệp không phải SELF.
fn inspect(path: &Path) -> Result<Option<Trailer>> {
    let file = open_read(path)?;
    let size = file.metadata().at(path)?.len();
    if size < HEADER as u64 {
        return Ok(None);
    }
    let mut header = [0u8; HEADER];
    read_exact_at(&file, &mut header, 0).at(path)?;
    let legacy = header.starts_with(&LEGACY);
    if !legacy && !header.starts_with(&PROSPERO) {
        return Ok(None);
    }
    let boundary = u64_at(&header, 0x10);
    let versions = if (HEADER as u64..=size).contains(&boundary) { find_versions(&file, path, boundary, size)? } else { None };
    Ok(Some(Trailer { legacy, size, versions }))
}

fn find_versions(file: &File, path: &Path, boundary: u64, size: u64) -> Result<Option<(u64, usize, u64)>> {
    let start = boundary.saturating_sub(0x0F);
    let length = size - start;
    if length == 0 || length > MAX_TRAILER {
        return Ok(None);
    }
    #[expect(clippy::cast_possible_truncation, reason = "đã chặn ở 64 MiB")]
    let mut tail = vec![0u8; length as usize];
    read_exact_at(file, &mut tail, start).at(path)?;
    #[expect(clippy::cast_possible_truncation, reason = "tối đa 15")]
    let local = (boundary - start) as usize;
    Ok((0..=local.min(0x0F)).find_map(|back| sce_versions(&tail[local - back..]).map(|version| (boundary, back, version))))
}

/// Việc cần sửa, `None` khi tệp đã đúng hoặc không phải SELF.
pub(super) fn plan(path: &Path) -> Result<Option<Repair>> {
    Ok(inspect(path)?.and_then(|t| match t.versions {
        Some((boundary, padding, _)) => (t.legacy || padding > 0).then_some(Repair { rewrite_magic: t.legacy, trailer_at: boundary - padding as u64, padding }),
        None => t.legacy.then_some(Repair { rewrite_magic: true, trailer_at: t.size, padding: 0 }),
    }))
}

/// Phiên bản SDK (hai byte cao) mà tệp thực thi được dựng.
pub(super) fn sdk_version(path: &Path) -> Result<Option<u64>> {
    Ok(inspect(path)?.and_then(|t| t.versions).map(|(_, _, version)| version & 0xFFFF_0000_0000_0000))
}

pub(super) fn write(source: &Path, target: &Path, repair: Repair, cancel: &CancelToken) -> Result<()> {
    create_parent(target)?;
    let mut input = open_read(source)?;
    let mut output = create_new(target)?;
    let mut buf = vec![0u8; 1 << 20];
    let mut left = repair.trailer_at;
    let mut first = true;
    loop {
        cancel.check()?;
        let want = if left > 0 { usize::try_from(left).unwrap_or(usize::MAX).min(buf.len()) } else { buf.len() };
        let n = input.read(&mut buf[..want]).at(source)?;
        if n == 0 {
            break;
        }
        if first && repair.rewrite_magic && n >= 4 {
            buf[..4].copy_from_slice(&PROSPERO);
        }
        first = false;
        output.write_all(&buf[..n]).at(target)?;
        if left > 0 {
            left -= n as u64;
            if left == 0 {
                output.write_all(&vec![0; repair.padding]).at(target)?;
            }
        }
    }
    if left > 0 {
        return Err(Error::corrupt(format!("{} bị cụt trong lúc sửa header.", source.display())));
    }
    let modified = fs::metadata(source).and_then(|m| m.modified()).at(source)?;
    output.set_modified(modified).at(target)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn record(name: &str, version: u64) -> Vec<u8> {
        let payload = u16::try_from(name.len() + 17).expect("ngắn");
        let mut r = vec![0, 0];
        r.extend(payload.to_le_bytes());
        r.push(8);
        r.extend(name.as_bytes());
        r.extend(version.to_be_bytes());
        r.extend(version.to_be_bytes());
        r
    }

    fn self_file(magic: [u8; 4], shift: usize) -> Vec<u8> {
        let mut f = vec![0xAA; 0x100 - shift];
        f[..4].copy_from_slice(&magic);
        f[0x10..0x18].copy_from_slice(&0x100u64.to_le_bytes());
        f.extend(record("libc:", 0x0700_0000_0000_0000));
        f.extend(record("eboot:", 0x0902_0011_0000_0000));
        f
    }

    fn repaired(data: &[u8]) -> (Option<Repair>, Option<u64>, Vec<u8>) {
        let t = tempfile::tempdir().expect("tạm");
        let (from, to) = (t.path().join("a"), t.path().join("n/a"));
        fs::write(&from, data).expect("ghi");
        let plan = plan(&from).expect("xem");
        if let Some(r) = plan {
            write(&from, &to, r, &CancelToken::new()).expect("sửa");
        }
        (plan, sdk_version(&from).expect("xem"), fs::read(&to).unwrap_or_default())
    }

    #[test]
    fn good_self_is_left_alone() {
        let (plan, version, _) = repaired(&self_file(PROSPERO, 0));
        assert_eq!((plan, version), (None, Some(0x0902_0000_0000_0000)));
        assert_eq!(repaired(b"khong phai SELF, chi la du lieu dai hon 32 byte").0, None);
        assert_eq!(repaired(b"ngan").0, None);
    }

    #[test]
    fn legacy_magic_and_shifted_versions_are_fixed() {
        let (plan, version, out) = repaired(&self_file(LEGACY, 5));
        assert_eq!(plan, Some(Repair { rewrite_magic: true, trailer_at: 0xFB, padding: 5 }));
        assert_eq!(version, Some(0x0902_0000_0000_0000));
        let mut want = self_file(PROSPERO, 5);
        want.splice(0xFB..0xFB, [0; 5]);
        assert_eq!(out, want);
        assert_eq!(repaired(&out).0, None, "sửa xong thì không còn gì để sửa");
    }

    #[test]
    fn legacy_magic_without_versions_keeps_the_body() {
        let mut data = vec![7u8; 100];
        data[..4].copy_from_slice(&LEGACY);
        let (plan, version, out) = repaired(&data);
        assert_eq!((plan.map(|p| p.padding), version), (Some(0), None));
        assert_eq!((&out[..4], &out[4..]), (&PROSPERO[..], &data[4..]));
    }
}
