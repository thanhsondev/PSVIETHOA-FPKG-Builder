//! `ampr_emu.index` (AMPRIDX3): runtime trả `stat()` theo bảng này, file không có trong bảng thì game không thấy.

use std::{
    collections::{BTreeMap, HashMap, HashSet},
    fs,
    path::{Path, PathBuf},
};

use super::{
    EMU_INDEX_NAME, Index, Info, JOURNAL_NAME,
    bytes::{fnv1a, le32, le64, put},
    is_pack_name, local_stamp, now_unix,
    rules::is,
};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{walk, write_atomic},
    text::{fold_case, group_digits},
};

const MAGIC: &[u8; 8] = b"AMPRIDX3";
const HEADER: usize = 0x30;
const RECORD: usize = 24;
const SLOT: usize = 16;
/// Basis của định dạng: FNV-64 chuẩn bị bỏ mất chữ số cuối. ampr_emu tính như vậy nên phải theo.
const BASIS: u64 = 1_469_598_103_934_665_603;
const SHARED_HASH: u32 = 1;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EmuEntry {
    /// Đường dẫn trong game, không có `/app0/`.
    pub path: String,
    pub size: u64,
    pub mtime: i64,
}

/// Khoá so tên của runtime: chỉ hạ chữ hoa ASCII.
fn key(path: &str) -> Vec<u8> {
    path.bytes().map(|b| if b == b'\\' { b'/' } else { b.to_ascii_lowercase() }).collect()
}

fn hash(key: &[u8]) -> u64 {
    fnv1a(BASIS, key.iter().copied()).max(1)
}

/// Dựng bảng cho `(đường dẫn, cỡ)`; mọi bản ghi cùng `mtime`.
pub fn build<'a>(files: impl IntoIterator<Item = (&'a str, u64)>, mtime: i64) -> Result<Vec<u8>> {
    let too_big = |_| Error::invalid(format!("{EMU_INDEX_NAME}: quá nhiều file."));
    let mut rows: Vec<(Vec<u8>, String, u64)> = files
        .into_iter()
        .map(|(path, size)| {
            let p = format!("/app0/{}", path.trim_start_matches('/'));
            (key(&p), p, size)
        })
        .collect();
    rows.sort_by(|a, b| a.0.cmp(&b.0));
    if let Some(w) = rows.windows(2).find(|w| w[0].0 == w[1].0) {
        return Err(Error::invalid(format!("{} và {} chỉ khác hoa thường — {EMU_INDEX_NAME} không phân biệt được, đổi tên một file.", w[0].1, w[1].1)));
    }

    let paths_len: usize = rows.iter().map(|r| r.1.len() + 1).sum();
    let slot_count = (rows.len() * 2).max(2).next_power_of_two();
    let slots_at = (HEADER + rows.len() * RECORD + paths_len).next_multiple_of(SLOT);
    let mut out = vec![0; slots_at + slot_count * SLOT];
    put(&mut out, 0, MAGIC);
    put(&mut out, 8, &3u32.to_le_bytes());
    put(&mut out, 12, &24u32.to_le_bytes());
    put(&mut out, 0x10, &(rows.len() as u64).to_le_bytes());
    put(&mut out, 0x18, &(paths_len as u64).to_le_bytes());
    put(&mut out, 0x20, &(slots_at as u64).to_le_bytes());
    put(&mut out, 0x28, &16u32.to_le_bytes());
    put(&mut out, 0x2C, &u32::try_from(slot_count).map_err(too_big)?.to_le_bytes());

    let paths_at = HEADER + rows.len() * RECORD;
    let mut path_at = 0;
    for (i, (_, path, size)) in rows.iter().enumerate() {
        let r = HEADER + i * RECORD;
        put(&mut out, r, &u32::try_from(path_at).map_err(too_big)?.to_le_bytes());
        put(&mut out, r + 4, &u32::try_from(path.len()).map_err(too_big)?.to_le_bytes());
        put(&mut out, r + 8, &size.to_le_bytes());
        put(&mut out, r + 16, &mtime.to_le_bytes());
        put(&mut out, paths_at + path_at, path.as_bytes());
        path_at += path.len() + 1;
    }

    // Bảng băm dò tuyến tính; số thứ tự bắt đầu từ 1, 0 = ô trống.
    let mut slots = vec![(0u64, 0u32, 0u32); slot_count];
    for (number, (key, _, _)) in (1u32..).zip(&rows) {
        let h = hash(key);
        #[expect(clippy::cast_possible_truncation, reason = "chỉ cần các bit thấp, đã che bằng slot_count")]
        let mut at = h as usize & (slot_count - 1);
        let mut flags = 0;
        while slots[at].1 != 0 {
            if slots[at].0 == h {
                slots[at].2 |= SHARED_HASH;
                flags = SHARED_HASH;
            }
            at = (at + 1) & (slot_count - 1);
        }
        slots[at] = (h, number, flags);
    }
    for (i, (h, number, flags)) in slots.iter().enumerate() {
        let s = slots_at + i * SLOT;
        put(&mut out, s, &h.to_le_bytes());
        put(&mut out, s + 8, &number.to_le_bytes());
        put(&mut out, s + 12, &flags.to_le_bytes());
    }
    Ok(out)
}

/// Đọc bảng; `None` nếu file thiếu hoặc hỏng.
#[must_use]
pub fn read(file: &Path) -> Option<Vec<EmuEntry>> {
    parse(&fs::read(file).ok()?)
}

fn parse(b: &[u8]) -> Option<Vec<EmuEntry>> {
    if b.len() < HEADER || !b.starts_with(MAGIC) {
        return None;
    }
    let record = le32(b, 12) as usize;
    if record < RECORD {
        return None;
    }
    let count = usize::try_from(le64(b, 0x10)).ok()?;
    let paths_at = HEADER.checked_add(count.checked_mul(record)?)?;
    let paths_end = paths_at.checked_add(usize::try_from(le64(b, 0x18)).ok()?)?;
    let paths = b.get(paths_at..paths_end)?;
    b[HEADER..paths_at]
        .chunks_exact(record)
        .map(|r| {
            let at = le32(r, 0) as usize;
            let raw = paths.get(at..at.checked_add(le32(r, 4) as usize)?)?;
            let path = String::from_utf8_lossy(raw);
            let path = match path.get(..6) {
                Some(root) if root.eq_ignore_ascii_case("/app0/") => &path[6..],
                _ => &path,
            };
            Some(EmuEntry { path: path.to_owned(), size: le64(r, 8), mtime: le64(r, 16).cast_signed() })
        })
        .collect()
}

/// Kết quả so bảng với file thật. Rỗng = khớp.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct EmuReport {
    pub issues: Vec<String>,
    pub summary: String,
}

fn ignored(rel: &str) -> bool {
    let lower = rel.to_ascii_lowercase();
    is_pack_name(rel) || is(rel, EMU_INDEX_NAME) || is(rel, JOURNAL_NAME) || lower.ends_with(".log") || lower.ends_with(".vhnew")
}

/// Sửa file rời sau khi đóng gói mà không ghi lại bảng làm game đọc cụt file hoặc không thấy file mới.
pub(super) fn check(info: &Info) -> EmuReport {
    let whole = |s: String| EmuReport { issues: vec![s.clone()], summary: s };
    let path = info.folder.join(EMU_INDEX_NAME);
    if !path.is_file() {
        return whole(format!("thiếu {EMU_INDEX_NAME}"));
    }
    let Some(listed) = read(&path) else { return whole(format!("{EMU_INDEX_NAME} hỏng")) };

    let mut real: HashMap<String, (&str, u64)> = info.loose.iter().filter(|e| !ignored(&e.path)).map(|e| (fold_case(&e.path), (e.path.as_str(), e.size))).collect();
    real.extend(info.index.iter().flat_map(|ix| &ix.files).map(|f| (fold_case(&f.path), (f.path.as_str(), f.size))));

    let (mut issues, mut wrong, mut gone) = (Vec::new(), 0, 0);
    let mut seen = HashSet::new();
    for e in &listed {
        let k = fold_case(&e.path);
        match real.get(&k) {
            None if !ignored(&e.path) => {
                gone += 1;
                issues.push(format!("không còn file: {}", e.path));
            }
            Some((_, size)) if *size != e.size => {
                wrong += 1;
                issues.push(format!("sai cỡ: {} — index {} byte, thật {} byte", e.path, group_digits(e.size), group_digits(*size)));
            }
            _ => {}
        }
        seen.insert(k);
    }
    let missing: BTreeMap<&str, ()> = real.iter().filter(|(k, _)| !seen.contains(*k)).map(|(_, (p, _))| (*p, ())).collect();
    issues.extend(missing.keys().map(|p| format!("chưa có trong index: {p}")));
    if issues.is_empty() {
        return EmuReport::default();
    }
    let parts: Vec<String> = [(wrong, "sai cỡ"), (missing.len(), "chưa có"), (gone, "đã mất")].iter().filter(|(n, _)| *n > 0).map(|(n, what)| format!("{n} file {what}")).collect();
    EmuReport { issues, summary: format!("{EMU_INDEX_NAME} lệch: {}", parts.join(", ")) }
}

/// Ghi bảng mới theo file rời đang có và file trong gói.
pub(super) fn write_for_game(game: &Path, index: &Index, mtime: i64) -> Result<usize> {
    let tree = walk(game)?;
    let loose = tree.files.iter().filter(|f| !is_pack_name(&f.rel) && !is(&f.rel, EMU_INDEX_NAME) && !f.rel.to_ascii_lowercase().ends_with(".vhnew"));
    let rows: Vec<(&str, u64)> = loose.map(|f| (f.rel.as_str(), f.size)).chain(index.files.iter().map(|f| (f.path.as_str(), f.size))).collect();
    write_atomic(&game.join(EMU_INDEX_NAME), &build(rows.iter().copied(), mtime)?)?;
    Ok(rows.len())
}

/// Ghi lại bảng của game đã đóng ZSTD theo file hiện có, giữ mtime cũ. Trả đường dẫn bản sao lưu nếu có bản cũ.
pub fn repair(game: &Path, log: &dyn Fn(&str)) -> Result<Option<PathBuf>> {
    const SHOWN: usize = 20;
    let info = Info::read(game)?;
    let index = info.usable_index()?;
    let path = info.folder.join(EMU_INDEX_NAME);
    let mut mtime = now_unix();
    let mut backup = None;
    if path.is_file() {
        if let Some(first) = read(&path).as_deref().and_then(<[EmuEntry]>::first) {
            mtime = first.mtime;
        }
        let mut name = info.folder.clone().into_os_string();
        name.push(format!("_{EMU_INDEX_NAME}.{}.bak", local_stamp()));
        let to = PathBuf::from(name);
        fs::copy(&path, &to).at(&to)?;
        backup = Some(to);
    }
    for issue in info.emu.issues.iter().take(SHOWN) {
        log(&format!("  {issue}"));
    }
    if info.emu.issues.len() > SHOWN {
        log(&format!("  … và {} mục nữa", info.emu.issues.len() - SHOWN));
    }
    let count = write_for_game(&info.folder, index, mtime)?;
    let after = Info::read(game)?;
    if !after.emu.issues.is_empty() {
        return Err(Error::corrupt(format!("Ghi lại xong mà vẫn lệch: {}", after.emu.summary)));
    }
    let kept = backup.as_ref().map(|b| format!(" · bản cũ: {}", b.display())).unwrap_or_default();
    log(&format!("Đã ghi lại {EMU_INDEX_NAME}: {} file khớp cỡ thật{kept}.", group_digits(count as u64)));
    Ok(backup)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn table_round_trips_sorted_by_lowercase_key() {
        let b = build([("Zed.bin", 5), ("data/a.bin", 7), ("EBOOT.BIN", 9)], 1234).expect("dựng");
        let got = parse(&b).expect("đọc");
        assert_eq!(got.iter().map(|e| (e.path.as_str(), e.size, e.mtime)).collect::<Vec<_>>(), [("data/a.bin", 7, 1234), ("EBOOT.BIN", 9, 1234), ("Zed.bin", 5, 1234)]);
    }

    #[test]
    fn every_file_is_reachable_through_the_hash_table() {
        let names: Vec<String> = (0..500).map(|i| format!("dir{}/File{i}.bin", i % 7)).collect();
        let b = build(names.iter().map(|n| (n.as_str(), 1)), 0).expect("dựng");
        let (slots_at, count) = (usize::try_from(le64(&b, 0x20)).expect("nhỏ"), le32(&b, 0x2C) as usize);
        assert_eq!((slots_at % 16, count), (0, 1024));
        for (number, e) in (1u32..).zip(parse(&b).expect("đọc")) {
            let h = hash(&key(&format!("/app0/{}", e.path)));
            let mut at = usize::try_from(h % count as u64).expect("nhỏ");
            while le32(&b, slots_at + at * 16 + 8) != number {
                assert_ne!(le32(&b, slots_at + at * 16 + 8), 0, "{}", e.path);
                at = (at + 1) % count;
            }
        }
    }

    #[test]
    fn names_differing_only_by_case_are_refused() {
        assert!(build([("a/B.bin", 1), ("A/b.BIN", 1)], 0).is_err());
    }

    #[test]
    fn damaged_table_reads_as_none() {
        let b = build([("a", 1)], 0).expect("dựng");
        assert!(parse(&b[..40]).is_none());
        let mut huge = b;
        put(&mut huge, 0x10, &u64::MAX.to_le_bytes());
        assert!(parse(&huge).is_none());
    }
}
