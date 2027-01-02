//! Dựng một ảnh exFAT nhỏ: cụm 4 KB, tệp liền mạch hoặc phân mảnh, thư mục lồng nhau.
#![allow(dead_code, clippy::unwrap_used, clippy::cast_possible_truncation, reason = "mã kiểm thử")]

use std::collections::BTreeMap;

pub const CLUSTER: usize = 4096;
const FAT_AT: usize = 128 * 512;
const COUNT: usize = 2000;
const HEAP_AT: usize = 256 * 512;

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum How {
    /// Liền mạch, không ghi vào FAT.
    Contiguous,
    /// Rải ngược từng cụm, chỉ FAT biết thứ tự.
    Scattered,
    /// Chỉ nửa đầu đã ghi thật (ValidDataLength), phần sau trên ổ là rác.
    HalfWritten,
}

#[derive(Default)]
struct Dir {
    dirs: BTreeMap<String, Dir>,
    files: Vec<(String, Vec<u8>, How)>,
}

pub struct Builder {
    disk: Vec<u8>,
    next: usize,
    root: Dir,
}

impl Builder {
    pub fn new() -> Self {
        let mut disk = vec![0; HEAP_AT + COUNT * CLUSTER];
        disk[3..11].copy_from_slice(b"EXFAT   ");
        for (at, v) in [(80, FAT_AT / 512), (84, 16), (88, HEAP_AT / 512), (92, COUNT), (96, 2)] {
            disk[at..at + 4].copy_from_slice(&(v as u32).to_le_bytes());
        }
        let sectors = (disk.len() / 512) as u64;
        disk[72..80].copy_from_slice(&sectors.to_le_bytes());
        (disk[108], disk[109], disk[110]) = (9, 3, 1);
        disk[510..512].copy_from_slice(&[0x55, 0xAA]);
        Self { disk, next: 3, root: Dir::default() }
    }

    pub fn dir(&mut self, path: &str) -> &mut Self {
        path.split('/').fold(&mut self.root, |d, part| d.dirs.entry(part.to_owned()).or_default());
        self
    }

    pub fn file(&mut self, path: &str, data: &[u8], how: How) -> &mut Self {
        let (dir, name) = path.rsplit_once('/').unwrap_or(("", path));
        let dir = dir.split('/').filter(|p| !p.is_empty()).fold(&mut self.root, |d, part| d.dirs.entry(part.to_owned()).or_default());
        dir.files.push((name.to_owned(), data.to_vec(), how));
        self
    }

    pub fn build(mut self) -> Vec<u8> {
        let root = std::mem::take(&mut self.root);
        let mut label = vec![0u8; 32];
        label[0] = 0x83;
        let text: Vec<u8> = "GAME Việt".encode_utf16().flat_map(u16::to_le_bytes).collect();
        label[1] = (text.len() / 2) as u8;
        label[2..2 + text.len()].copy_from_slice(&text);
        let table = self.table(root, label);
        self.write_chain(2, &table);
        self.disk
    }

    fn table(&mut self, dir: Dir, mut out: Vec<u8>) -> Vec<u8> {
        for (name, child) in dir.dirs {
            let table = self.table(child, Vec::new());
            // Thư mục luôn đi theo FAT và rải rác khi dài hơn một cụm.
            let first = self.next;
            self.next += 1;
            self.write_chain(first, &table);
            out.extend(entry(&name, 0x10, first, table.len().next_multiple_of(CLUSTER), None, false));
        }
        for (name, data, how) in dir.files {
            let count = data.len().div_ceil(CLUSTER);
            let first = self.next;
            if count == 0 {
                out.extend(entry(&name, 0x20, 0, 0, None, false));
                continue;
            }
            match how {
                How::Contiguous | How::HalfWritten => {
                    self.next += count;
                    let at = HEAP_AT + (first - 2) * CLUSTER;
                    self.disk[at..at + data.len()].copy_from_slice(&data);
                    let valid = (how == How::HalfWritten).then_some(data.len() / 2);
                    out.extend(entry(&name, 0x20, first, data.len(), valid, true));
                }
                How::Scattered => {
                    self.next += count * 2;
                    let clusters: Vec<_> = (0..count).map(|i| first + (count - 1 - i) * 2).collect();
                    self.place(&clusters, &data);
                    out.extend(entry(&name, 0x20, clusters[0], data.len(), None, false));
                }
            }
        }
        out
    }

    fn write_chain(&mut self, first: usize, data: &[u8]) {
        let mut clusters = vec![first];
        while clusters.len() * CLUSTER < data.len() {
            self.next += 1; // để hở một cụm
            clusters.push(self.next);
            self.next += 1;
        }
        self.place(&clusters, data);
    }

    fn place(&mut self, clusters: &[usize], data: &[u8]) {
        for (i, c) in clusters.iter().enumerate() {
            let part = &data[i * CLUSTER..data.len().min((i + 1) * CLUSTER)];
            let at = HEAP_AT + (c - 2) * CLUSTER;
            self.disk[at..at + part.len()].copy_from_slice(part);
            let next = clusters.get(i + 1).map_or(u32::MAX, |n| *n as u32);
            self.disk[FAT_AT + c * 4..][..4].copy_from_slice(&next.to_le_bytes());
        }
    }
}

fn entry(name: &str, attributes: u16, first: usize, size: usize, valid: Option<usize>, contiguous: bool) -> Vec<u8> {
    let units: Vec<u16> = name.encode_utf16().collect();
    let names = units.len().div_ceil(15);
    let mut out = vec![0u8; 32 * (2 + names)];
    (out[0], out[1]) = (0x85, (1 + names) as u8);
    out[4..6].copy_from_slice(&attributes.to_le_bytes());
    // 2025-06-15 10:20:30 giờ UTC+7
    let stamp: u32 = (45 << 25) | (6 << 21) | (15 << 16) | (10 << 11) | (20 << 5) | 15;
    out[12..16].copy_from_slice(&stamp.to_le_bytes());
    out[23] = 0x80 | 28;
    let s = &mut out[32..64];
    (s[0], s[1], s[3]) = (0xC0, if contiguous { 3 } else { 1 }, units.len() as u8);
    s[8..16].copy_from_slice(&(valid.unwrap_or(size) as u64).to_le_bytes());
    s[20..24].copy_from_slice(&(first as u32).to_le_bytes());
    s[24..32].copy_from_slice(&(size as u64).to_le_bytes());
    for (i, part) in units.chunks(15).enumerate() {
        let e = &mut out[64 + i * 32..][..32];
        e[0] = 0xC1;
        for (j, u) in part.iter().enumerate() {
            e[2 + j * 2..4 + j * 2].copy_from_slice(&u.to_le_bytes());
        }
    }
    out
}

/// Đặt volume vào một đĩa có bảng phân vùng MBR hoặc GPT.
pub fn partitioned(volume: &[u8], gpt: bool) -> Vec<u8> {
    const FIRST: usize = 100;
    let mut disk = vec![0; FIRST * 512];
    disk[510..512].copy_from_slice(&[0x55, 0xAA]);
    disk[446 + 4] = if gpt { 0xEE } else { 7 };
    disk[446 + 8..446 + 12].copy_from_slice(&(if gpt { 1u32 } else { FIRST as u32 }).to_le_bytes());
    if gpt {
        disk[512..520].copy_from_slice(b"EFI PART");
        disk[512 + 72] = 2;
        disk[512 + 80] = 128;
        disk[512 + 84] = 128;
        // Mục đầu trống, mục thứ hai mới là volume.
        let e = &mut disk[1024 + 128..][..128];
        e[..16].fill(7);
        e[32] = FIRST as u8;
    }
    disk.extend_from_slice(volume);
    disk
}
