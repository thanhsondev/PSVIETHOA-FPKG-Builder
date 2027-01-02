//! Đọc bố cục PlayGo của gói gốc từ ba tệp `sce_sys/playgo-*.dat`: có bao nhiêu chunk, chunk nào cho ngôn ngữ nào,
//! tệp nào nằm ở chunk nào.

use std::{collections::HashMap, fs, path::Path};

use super::playgo::LANGUAGES;
use crate::{
    Result,
    bytes::{u16_at, u32_at, u64_at},
    error::IoContext as _,
};

pub(super) const MAX_CHUNKS: usize = 800;
pub(super) const MAX_SCENARIOS: usize = 5;
const ATTRIBUTE: usize = 0x20;

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct SourceChunk {
    pub label: String,
    pub languages: Vec<&'static str>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct SourceScenario {
    pub label: String,
    pub initial: usize,
    pub chunks: Vec<usize>,
}

#[derive(Debug, Clone)]
pub(super) struct SourceLayout {
    pub chunks: Vec<SourceChunk>,
    /// `None` khi bảng kịch bản hỏng: mỗi kịch bản sẽ gồm mọi chunk.
    pub scenarios: Option<Vec<SourceScenario>>,
    pub files: HashMap<u64, usize>,
    seed: u64,
    key: u64,
}

impl SourceLayout {
    pub(super) fn hash(&self, path: &str) -> u64 {
        path_hash(path, self.seed, self.key)
    }

    /// Ngôn ngữ có mặt, theo thứ tự bảng ngôn ngữ của Sony.
    pub(super) fn languages(&self) -> Vec<&'static str> {
        LANGUAGES.into_iter().filter(|l| self.chunks.iter().any(|c| c.languages.contains(l))).collect()
    }
}

/// Số chunk ghi trong playgo-chunk.dat; `Err` là câu nói vì sao không dùng được.
pub(super) fn chunk_count(chunk: &[u8]) -> Result<usize, String> {
    let ok = chunk.len() >= 0x100 && chunk.starts_with(b"plgx") && u16_at(chunk, 4) == 0x1000 && u16_at(chunk, 6) == 0 && u32_at(chunk, 0x10) as usize == chunk.len();
    if !ok {
        return Err("playgo-chunk.dat không đúng dạng PS5".into());
    }
    let (chunks, scenarios) = (usize::from(u16_at(chunk, 0x0A)), usize::from(u16_at(chunk, 0x0E)));
    if !(1..=MAX_CHUNKS).contains(&chunks) || !(1..=MAX_SCENARIOS).contains(&scenarios) {
        return Err(format!("playgo-chunk.dat ghi {chunks} chunk và {scenarios} kịch bản, ngoài mức hỗ trợ"));
    }
    Ok(chunks)
}

/// `Ok(None)` khi thiếu bảng tệp hoặc mọi tệp đều ở chunk 0: không có gì để giữ.
pub(super) fn read_layout(sce_sys: &Path, chunk: &[u8], count: usize, log: &mut Vec<String>) -> Result<Result<Option<SourceLayout>, String>> {
    let mut tables = Vec::with_capacity(2);
    for name in ["playgo-hash-table.dat", "playgo-ficm.dat"] {
        let path = sce_sys.join(name);
        if !path.is_file() {
            return Ok(Ok(None));
        }
        tables.push(fs::read(&path).at(&path)?);
    }
    Ok(parse_layout(chunk, &tables[0], &tables[1], count, log))
}

fn parse_layout(chunk: &[u8], hashes: &[u8], ficm: &[u8], count: usize, log: &mut Vec<String>) -> Result<Option<SourceLayout>, String> {
    let bad_hashes = || "playgo-hash-table.dat không đúng dạng".to_owned();
    if hashes.len() < 0x38 || u32_at(hashes, 0) != 1 || hashes[0x18..0x1C] != *b"\x7fFLT" || u32_at(hashes, 8) != 0x38 {
        return Err(bad_hashes());
    }
    let files = u32_at(hashes, 0x24) as usize;
    if u32_at(hashes, 0x0C) as usize != files * 8 || hashes.len() != 0x38 + files * 8 {
        return Err(bad_hashes());
    }
    if ficm.len() != 0x10 + files * 2 || u32_at(ficm, 0) != 1 || u32_at(ficm, 8) != 0x10 || u32_at(ficm, 0x0C) as usize != files * 2 {
        return Err(format!("playgo-ficm.dat không khớp với {files} tệp"));
    }
    let mut map = HashMap::with_capacity(files);
    let mut previous = None;
    for i in 0..files {
        let (hash, id) = (u64_at(hashes, 0x38 + i * 8), usize::from(u16_at(ficm, 0x10 + i * 2)));
        if previous.is_some_and(|p| hash <= p) {
            return Err("playgo-hash-table.dat không xếp tăng dần".into());
        }
        if id >= count {
            return Err(format!("playgo-ficm.dat trỏ tới chunk {id} không có"));
        }
        previous = Some(hash);
        map.insert(hash, id);
    }
    if count > 1 && map.values().all(|id| *id == 0) {
        return Ok(None);
    }
    Ok(Some(SourceLayout {
        chunks: read_chunks(chunk, count, log)?,
        scenarios: read_scenarios(chunk, count).inspect_err(|why| log.push(format!("! PlayGo: bỏ bảng kịch bản gốc ({why}), mỗi kịch bản gồm mọi chunk."))).ok(),
        files: map,
        seed: u64_at(hashes, 0x28),
        key: u64_at(hashes, 0x30),
    }))
}

fn section(chunk: &[u8], pointer: usize) -> Option<&[u8]> {
    let (at, size) = (u32_at(chunk, pointer) as usize, u32_at(chunk, pointer + 4) as usize);
    if at < 0x100 { None } else { chunk.get(at..at.checked_add(size)?) }
}

/// Nhãn kết thúc bằng NUL, UTF-8, ghi được vào XML.
fn label(labels: &[u8], at: usize) -> Option<&str> {
    let raw = labels.get(at..)?;
    let text = std::str::from_utf8(&raw[..raw.iter().position(|b| *b == 0)?]).ok()?;
    let ok = text.chars().all(|c| (c >= ' ' || matches!(c, '\t' | '\n' | '\r')) && !matches!(c, '\u{FFFE}' | '\u{FFFF}'));
    ok.then_some(text)
}

fn read_chunks(chunk: &[u8], count: usize, log: &mut Vec<String>) -> Result<Vec<SourceChunk>, String> {
    let attributes = section(chunk, 0xC0).filter(|a| a.len() == count * ATTRIBUTE).ok_or("playgo-chunk.dat: bảng chunk không khớp")?;
    let labels = section(chunk, 0xD0).ok_or("playgo-chunk.dat: bảng tên chunk nằm ngoài tệp")?;
    let known = LANGUAGES.iter().enumerate().fold(0u64, |m, (i, _)| m | 1 << (63 - i));
    let mut chunks = Vec::with_capacity(count);
    for (id, entry) in attributes.as_chunks::<ATTRIBUTE>().0.iter().enumerate() {
        let mask = u64_at(entry, 0x10);
        let name = label(labels, u32_at(entry, 0x1C) as usize).ok_or_else(|| format!("playgo-chunk.dat: tên chunk {id} hỏng"))?;
        let languages: Vec<_> = LANGUAGES.iter().enumerate().filter(|(i, _)| mask >> (63 - i) & 1 != 0).map(|(_, l)| *l).collect();
        if mask & !known != 0 && mask != u64::MAX {
            log.push(format!("! PlayGo: chunk {id} có mã ngôn ngữ lạ, chỉ giữ các ngôn ngữ đã biết."));
        }
        let label = match name {
            "" if languages.is_empty() => String::new(),
            "" => format!("Chunk #{id}"),
            name => name.to_owned(),
        };
        chunks.push(SourceChunk { label, languages });
    }
    Ok(chunks)
}

fn read_scenarios(chunk: &[u8], count: usize) -> Result<Vec<SourceScenario>, String> {
    let total = usize::from(u16_at(chunk, 0x0E));
    let table = section(chunk, 0xE0).filter(|t| t.len() == total * ATTRIBUTE).ok_or("bảng kịch bản không khớp header")?;
    let (lists, names) = (section(chunk, 0xE8).ok_or("danh sách chunk nằm ngoài tệp")?, section(chunk, 0xF0).ok_or("tên kịch bản nằm ngoài tệp")?);
    table
        .as_chunks::<ATTRIBUTE>()
        .0
        .iter()
        .enumerate()
        .map(|(i, e)| {
            let (initial, len, at) = (usize::from(u16_at(e, 0x14)), usize::from(u16_at(e, 0x16)), u32_at(e, 0x18) as usize);
            let list = lists.get(at..at + len * 2).filter(|_| initial <= len).ok_or_else(|| format!("kịch bản {i} trỏ ra ngoài"))?;
            let chunks: Vec<_> = (0..len).map(|n| usize::from(u16_at(list, n * 2))).collect();
            let mut seen = vec![false; count];
            if !chunks.iter().all(|c| *c < count && !std::mem::replace(&mut seen[*c], true)) {
                return Err(format!("kịch bản {i} có danh sách chunk sai"));
            }
            let label = label(names, u32_at(e, 0x1C) as usize).ok_or_else(|| format!("tên kịch bản {i} hỏng"))?;
            Ok(SourceScenario { label: label.to_owned(), initial, chunks })
        })
        .collect()
}

/// Mã băm đường dẫn của Sony (hoán vị kiểu Keccak trên ba từ 64 bit); không phân biệt hoa thường ASCII.
fn path_hash(path: &str, seed: u64, key: u64) -> u64 {
    fn mix(a: u64, b: u64, c: u64) -> (u64, u64, u64) {
        let x = ((c ^ b).rotate_left(5) ^ a).rotate_left(53);
        let y = ((c ^ a).rotate_left(17) ^ b).rotate_left(11);
        let z = ((b ^ a).rotate_left(1) ^ c).rotate_left(59);
        ((!y & z) ^ x ^ 0x8000_0000_8000_8081, (!z & x) ^ y, (!x & y) ^ z)
    }
    let data = path.to_ascii_uppercase().into_bytes();
    let (mut a, mut b, mut c) = (seed, seed.rotate_left(11), seed.rotate_left(23));
    // Khối cuối luôn còn 1..8 byte, kể cả khi độ dài chia hết cho 8.
    let split = data.len().saturating_sub(1) / 8 * 8;
    for block in data[..split].as_chunks::<8>().0 {
        a ^= u64::from_le_bytes(*block);
        (a, b, c) = mix(a, b, c);
    }
    let tail = data[split..].iter().rev().fold(0u64, |t, byte| t << 8 | u64::from(*byte));
    mix(tail ^ a ^ key, b, c).0
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Bảng ba chunk: chung, tiếng Nhật, tiếng Anh; một kịch bản "2 0 1".
    fn tables(files: &[(&str, u16)]) -> (Vec<u8>, Vec<u8>, Vec<u8>) {
        let (seed, key) = (0x0123_4567_89AB_CDEF, 0xFEDC_BA98_7654_3210);
        let mut c = vec![0u8; 0x100];
        c[..4].copy_from_slice(b"plgx");
        c[4..6].copy_from_slice(&0x1000u16.to_le_bytes());
        c[0x0A] = 3;
        c[0x0E] = 1;
        let mut add = |pointer: usize, data: &[u8]| {
            let at = u32::try_from(c.len()).expect("nhỏ");
            c[pointer..pointer + 4].copy_from_slice(&at.to_le_bytes());
            c[pointer + 4..pointer + 8].copy_from_slice(&u32::try_from(data.len()).expect("nhỏ").to_le_bytes());
            c.extend(data);
        };
        let mut attributes = vec![0u8; 0x60];
        for (i, mask) in [u64::MAX, 1 << 63, 1 << 62].into_iter().enumerate() {
            attributes[i * 0x20 + 0x10..i * 0x20 + 0x18].copy_from_slice(&mask.to_le_bytes());
        }
        attributes[0x3C] = 1;
        add(0xC0, &attributes);
        add(0xD0, b"\0Japan\0");
        let mut scenario = vec![0u8; 0x20];
        scenario[0x14] = 2;
        scenario[0x16] = 3;
        add(0xE0, &scenario);
        add(0xE8, &[2, 0, 0, 0, 1, 0]);
        add(0xF0, b"Main\0");
        let size = u32::try_from(c.len()).expect("nhỏ");
        c[0x10..0x14].copy_from_slice(&size.to_le_bytes());

        let mut rows: Vec<_> = files.iter().map(|(p, chunk)| (path_hash(p, seed, key), *chunk)).collect();
        rows.sort_unstable();
        let n = u32::try_from(rows.len()).expect("ít");
        let mut h = vec![0u8; 0x38];
        h[0] = 1;
        h[8] = 0x38;
        h[0x0C..0x10].copy_from_slice(&(n * 8).to_le_bytes());
        h[0x18..0x1C].copy_from_slice(b"\x7fFLT");
        h[0x24..0x28].copy_from_slice(&n.to_le_bytes());
        h[0x28..0x30].copy_from_slice(&seed.to_le_bytes());
        h[0x30..0x38].copy_from_slice(&key.to_le_bytes());
        let mut f = vec![0u8; 0x10];
        f[0] = 1;
        f[8] = 0x10;
        f[0x0C..0x10].copy_from_slice(&(n * 2).to_le_bytes());
        for (hash, chunk) in rows {
            h.extend(hash.to_le_bytes());
            f.extend(chunk.to_le_bytes());
        }
        (c, h, f)
    }

    #[test]
    fn layout_is_read_back() {
        let (c, h, f) = tables(&[("eboot.bin", 0), ("voice/ja.pak", 1), ("voice/en.pak", 2)]);
        assert_eq!(chunk_count(&c), Ok(3));
        let mut log = Vec::new();
        let l = parse_layout(&c, &h, &f, 3, &mut log).expect("đúng dạng").expect("có bố cục");
        assert_eq!(l.files.get(&l.hash("VOICE/JA.PAK")), Some(&1));
        assert_eq!(l.chunks[1], SourceChunk { label: "Japan".into(), languages: vec!["ja-JP"] });
        assert_eq!((l.chunks[2].label.as_str(), l.chunks[0].languages.len()), ("Chunk #2", LANGUAGES.len()));
        assert_eq!(l.scenarios, Some(vec![SourceScenario { label: "Main".into(), initial: 2, chunks: vec![2, 0, 1] }]));
        assert_eq!(log, Vec::<String>::new());
    }

    #[test]
    fn everything_in_chunk_zero_is_no_layout() {
        let (c, h, f) = tables(&[("eboot.bin", 0), ("a", 0)]);
        assert!(parse_layout(&c, &h, &f, 3, &mut Vec::new()).expect("đúng dạng").is_none());
    }

    #[test]
    fn damaged_tables_are_refused_without_panicking() {
        let (c, h, f) = tables(&[("eboot.bin", 0), ("a", 1)]);
        for cut in [0, 0x10, 0x37, h.len() - 1] {
            assert!(parse_layout(&c, &h[..cut], &f, 3, &mut Vec::new()).is_err());
        }
        assert!(parse_layout(&c, &h, &f[..f.len() - 1], 3, &mut Vec::new()).is_err());
        assert!(parse_layout(&c, &h, &f, 1, &mut Vec::new()).is_err());
        for i in 0..c.len() {
            let mut bad = c.clone();
            bad[i] ^= 0xFF;
            if let Ok(n) = chunk_count(&bad) {
                let _ = parse_layout(&bad, &h, &f, n, &mut Vec::new());
            }
        }
    }
}
