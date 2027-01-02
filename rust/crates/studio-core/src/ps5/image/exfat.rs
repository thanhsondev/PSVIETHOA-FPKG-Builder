//! Đọc ảnh đĩa exFAT: volume trần, hoặc đĩa có bảng phân vùng MBR / GPT.

use std::{collections::HashSet, sync::OnceLock, time::SystemTime};

use super::{
    Item, MAX_DEPTH, What,
    source::{Extents, Source, read_vec, try_read},
};
use crate::{
    Error, Result,
    bytes::{u16_at, u32_at, u64_at},
    job::CancelToken,
    ps5::fpkg::rules::is_junk_dir,
};

const SIGNATURE: &[u8] = b"EXFAT   ";
const ENTRY: usize = 32;
/// Giới hạn của chính định dạng exFAT cho một thư mục.
const MAX_DIR: u64 = 256 << 20;
const MAX_FAT: u64 = 1 << 30;
const NO_FAT_CHAIN: u8 = 2;
/// Vài công cụ dump bỏ bảng phân vùng nhưng giữ khoảng trống đầu đĩa.
const COMMON_STARTS: [u64; 8] = [63 << 9, 2048 << 9, 34 << 9, 40 << 9, 4096 << 9, 1 << 20, 2 << 20, 16 << 20];

/// Volume exFAT nằm ở byte nào của nguồn.
pub(super) fn locate(source: &dyn Source) -> Result<Option<u64>> {
    let Some(head) = try_read::<512>(source, 0)? else { return Ok(None) };
    if &head[3..11] == SIGNATURE {
        return Ok(Some(0));
    }
    let is_volume = |at: u64| -> Result<bool> { Ok(at.checked_add(512).is_some_and(|end| end <= source.len()) && try_read::<8>(source, at + 3)?.is_some_and(|s| s == SIGNATURE)) };
    if head[510..] == [0x55, 0xAA] {
        for sector in [512, 4096] {
            for entry in head[446..510].as_chunks::<16>().0 {
                let (kind, first) = (entry[4], u64::from(u32_at(entry, 8)));
                if kind == 0 || first == 0 || first == u64::from(u32::MAX) {
                    continue;
                }
                if kind == 0xEE {
                    if let Some(at) = locate_gpt(source, sector, is_volume)? {
                        return Ok(Some(at));
                    }
                } else if is_volume(first * sector)? {
                    return Ok(Some(first * sector));
                }
            }
        }
    }
    for at in COMMON_STARTS {
        if is_volume(at)? {
            return Ok(Some(at));
        }
    }
    Ok(None)
}

fn locate_gpt(source: &dyn Source, sector: u64, is_volume: impl Fn(u64) -> Result<bool>) -> Result<Option<u64>> {
    let Some(head) = try_read::<92>(source, sector)?.filter(|h| h.starts_with(b"EFI PART")) else { return Ok(None) };
    let (table, count, size) = (u64_at(&head, 72), u32_at(&head, 80).min(128), u64::from(u32_at(&head, 84)));
    if !(128..=4096).contains(&size) {
        return Ok(None);
    }
    for i in 0..u64::from(count) {
        let Some(entry) = table.checked_mul(sector).and_then(|at| at.checked_add(i * size)).map_or(Ok(None), |at| try_read::<48>(source, at))? else { break };
        let first = u64_at(&entry, 32).checked_mul(sector).filter(|_| entry[..16] != [0; 16]);
        if let Some(first) = first
            && is_volume(first)?
        {
            return Ok(Some(first));
        }
    }
    Ok(None)
}

/// Dữ liệu của một tệp trong bảng thư mục.
#[derive(Debug, Clone, Copy)]
pub(super) struct Place {
    cluster: u32,
    /// Các cụm nằm liền nhau, không ghi trong FAT.
    contiguous: bool,
    size: u64,
    /// Byte đã thật sự ghi; phần sau đọc ra số 0.
    valid: u64,
}

pub(super) struct ExFat<'a> {
    source: &'a dyn Source,
    fat_at: u64,
    fat_len: u64,
    heap_at: u64,
    cluster: u64,
    clusters: u32,
    root: u32,
    fat: OnceLock<Vec<u8>>,
}

impl<'a> ExFat<'a> {
    pub(super) fn open(source: &'a dyn Source, at: u64) -> Result<Self> {
        let bad = || Error::corrupt("đầu volume exFAT hỏng");
        let boot = try_read::<512>(source, at)?.ok_or_else(bad)?;
        let (sector, per_cluster) = (u32::from(boot[108]), u32::from(boot[109]));
        if !(9..=12).contains(&sector) || sector + per_cluster > 25 {
            return Err(bad());
        }
        let (fat, fat_len, heap, clusters, root) = (u32_at(&boot, 80), u32_at(&boot, 84), u32_at(&boot, 88), u32_at(&boot, 92), u32_at(&boot, 96));
        if fat == 0 || heap == 0 || clusters == 0 || clusters > 0xFFFF_FFF5 || !(2..clusters + 2).contains(&root) {
            return Err(bad());
        }
        Ok(Self {
            source,
            fat_at: at + (u64::from(fat) << sector),
            fat_len: (u64::from(fat_len) << sector).min((u64::from(clusters) + 2) * 4),
            heap_at: at + (u64::from(heap) << sector),
            cluster: 1 << (sector + per_cluster),
            clusters,
            root,
            fat: OnceLock::new(),
        })
    }

    /// Mọi tệp và thư mục (trừ thứ nằm trong thư mục rác), cùng nhãn ổ.
    pub(super) fn items(&self, cancel: &CancelToken) -> Result<(Vec<Item<Place>>, Option<String>)> {
        let root = Place { cluster: self.root, contiguous: false, size: 0, valid: 0 };
        let table = self.dir(root)?;
        let label = table.as_chunks::<ENTRY>().0.iter().take_while(|e| e[0] != 0).find(|e| e[0] == 0x83).map(|e| utf16(&e[2..2 + usize::from(e[1].min(11)) * 2]));
        let mut out = Vec::new();
        self.walk(&table, "", 0, &mut HashSet::from([self.root]), &mut out, cancel)?;
        Ok((out, label.map(|l| l.trim_end().to_owned()).filter(|l| !l.is_empty())))
    }

    fn walk(&self, table: &[u8], prefix: &str, depth: usize, seen: &mut HashSet<u32>, out: &mut Vec<Item<Place>>, cancel: &CancelToken) -> Result<()> {
        cancel.check()?;
        for (name, is_dir, modified, place) in entries(table) {
            let path = if prefix.is_empty() { name.clone() } else { format!("{prefix}/{name}") };
            let what = if is_dir { What::Dir } else { What::File(place) };
            out.push(Item { path: path.clone(), size: if is_dir { 0 } else { place.size }, modified, what });
            if !is_dir || is_junk_dir(&name) || place.cluster == 0 {
                continue;
            }
            if depth >= MAX_DEPTH || !seen.insert(place.cluster) {
                return Err(Error::corrupt(format!("thư mục {path} bị vòng")));
            }
            let table = self.dir(place)?;
            self.walk(&table, &path, depth + 1, seen, out, cancel)?;
        }
        Ok(())
    }

    fn dir(&self, place: Place) -> Result<Vec<u8>> {
        // Cỡ 0: thư mục gốc, hoặc ảnh do công cụ cũ ghi. Khi đó chỉ chuỗi FAT biết thư mục dài bao nhiêu.
        let chain = if place.size == 0 { self.chain(place, MAX_DIR)? } else { self.pieces(place)? };
        let total: u64 = chain.iter().map(|p| p.1).sum();
        if total > MAX_DIR {
            return Err(Error::corrupt("thư mục exFAT quá lớn"));
        }
        let mut out = Vec::new();
        for (at, len) in chain {
            out.extend(read_vec(self.source, at, len)?);
        }
        Ok(out)
    }

    fn fat(&self) -> Result<&[u8]> {
        if let Some(fat) = self.fat.get() {
            return Ok(fat);
        }
        if self.fat_len > MAX_FAT {
            return Err(Error::corrupt("bảng FAT quá lớn"));
        }
        let fat = read_vec(self.source, self.fat_at, self.fat_len)?;
        Ok(self.fat.get_or_init(|| fat))
    }

    fn at(&self, cluster: u32) -> Result<u64> {
        if !(2..self.clusters + 2).contains(&cluster) {
            return Err(Error::corrupt(format!("số cụm {cluster} nằm ngoài ổ")));
        }
        Ok(self.heap_at + u64::from(cluster - 2) * self.cluster)
    }

    fn pieces(&self, place: Place) -> Result<Vec<(u64, u64)>> {
        if !place.contiguous {
            return self.chain(place, place.size);
        }
        let count = place.size.div_ceil(self.cluster);
        if count > u64::from(self.clusters + 2 - place.cluster.clamp(2, self.clusters + 1)) {
            return Err(Error::corrupt("tệp dài hơn ổ"));
        }
        Ok(vec![(self.at(place.cluster)?, count * self.cluster)])
    }

    /// Các đoạn liền nhau theo chuỗi FAT, tới hết chuỗi hoặc khi đủ `wanted` byte.
    fn chain(&self, place: Place, wanted: u64) -> Result<Vec<(u64, u64)>> {
        let mut out: Vec<(u64, u64)> = Vec::new();
        let (mut cluster, mut done) = (place.cluster, 0);
        if place.contiguous {
            return Ok(vec![(self.at(cluster)?, self.cluster)]);
        }
        let fat = self.fat()?;
        for _ in 0..self.clusters {
            let at = self.at(cluster)?;
            match out.last_mut() {
                Some((start, len)) if *start + *len == at => *len += self.cluster,
                _ => out.push((at, self.cluster)),
            }
            done += self.cluster;
            let index = cluster as usize * 4;
            cluster = if index + 4 <= fat.len() { u32_at(fat, index) } else { u32::MAX };
            // 0xFFFFFFFF là hết chuỗi, 0xFFFFFFF7 là cụm hỏng: cả hai đều nằm ngoài ổ.
            if done >= wanted || cluster >= 0xFFFF_FFF7 {
                return Ok(out);
            }
        }
        Err(Error::corrupt("chuỗi cụm bị vòng"))
    }

    pub(super) fn extents(&self, place: &Place) -> Result<Extents> {
        let pieces = if place.size == 0 { Vec::new() } else { self.pieces(*place)? };
        Extents::new(pieces.into_iter().map(|(at, len)| (Some(at), len)), place.size, place.valid, self.source.len())
    }

    /// Hai tệp không bao giờ chung cụm, nên tổng số đoạn không thể vượt số này.
    pub(super) fn max_runs(&self) -> usize {
        self.clusters as usize
    }
}

/// Các bộ mục "tệp" trong một bảng thư mục: tên, là thư mục, giờ sửa, chỗ nằm.
fn entries(table: &[u8]) -> Vec<(String, bool, Option<SystemTime>, Place)> {
    let mut out = Vec::new();
    let mut rest = table.as_chunks::<ENTRY>().0;
    while let [first, tail @ ..] = rest {
        rest = tail;
        if first[0] == 0 {
            break;
        }
        if first[0] != 0x85 {
            continue;
        }
        let Some((set, after)) = tail.split_at_checked(usize::from(first[1])) else { break };
        rest = after;
        let Some(stream) = set.iter().find(|e| e[0] == 0xC0) else { continue };
        let name: Vec<u8> = set.iter().filter(|e| e[0] == 0xC1).flat_map(|e| &e[2..]).copied().take(usize::from(stream[3]) * 2).collect();
        let name = utf16(&name);
        if name.is_empty() || name == "." || name == ".." {
            continue;
        }
        let place = Place { cluster: u32_at(stream, 20), contiguous: stream[1] & NO_FAT_CHAIN != 0, valid: u64_at(stream, 8), size: u64_at(stream, 24) };
        out.push((name, u16_at(first, 4) & 0x10 != 0, time(u32_at(first, 12), first[21], first[23]), place));
    }
    out
}

fn utf16(raw: &[u8]) -> String {
    let units: Vec<u16> = raw.as_chunks::<2>().0.iter().map(|b| u16::from_le_bytes(*b)).take_while(|c| *c != 0).collect();
    String::from_utf16_lossy(&units)
}

/// Giờ kiểu DOS, thêm phần 10 ms và múi giờ (đơn vị 15 phút, bit 7 báo có ghi). Không ghi múi giờ thì coi là UTC.
fn time(stamp: u32, tens: u8, zone: u8) -> Option<SystemTime> {
    let field = |at: u32, bits: u32| i8::try_from((stamp >> at) & ((1 << bits) - 1)).ok();
    let year = 1980 + i16::try_from(stamp >> 25).ok()?;
    let local = jiff::civil::DateTime::new(year, field(21, 4)?, field(16, 5)?, field(11, 5)?, field(5, 6)?, field(0, 5)? * 2, 0).ok()?;
    let offset = if zone & 0x80 == 0 { 0 } else { i64::from((zone << 1).cast_signed() >> 1) * 15 * 60 };
    let utc = local.to_zoned(jiff::tz::TimeZone::UTC).ok()?.timestamp();
    Some((utc + jiff::SignedDuration::from_millis(i64::from(tens.min(199)) * 10 - offset * 1000)).into())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn time_zone_is_applied_when_present() {
        // 2026-12-31 08:30:10
        let stamp = (46 << 25) | (12 << 21) | (31 << 16) | (8 << 11) | (30 << 5) | 5;
        let seconds = |t: Option<SystemTime>| t.expect("có giờ").duration_since(SystemTime::UNIX_EPOCH).expect("sau 1970").as_millis();
        let utc = seconds(time(stamp, 0, 0));
        assert_eq!(utc, 1_798_705_810_000);
        assert_eq!(seconds(time(stamp, 150, 0x80 | 28)), utc + 1500 - 7 * 3_600_000, "UTC+7");
        assert_eq!(seconds(time(stamp, 0, 0x80 | (0x80 - 4))), utc + 3_600_000, "UTC-1");
        assert!(time(0, 0, 0).is_none(), "tháng 0");
    }
}
