//! Nguồn byte của ảnh: tệp trên ổ, hoặc một tệp nằm trong ảnh khác. Nhiều luồng đọc cùng lúc được.

use std::{
    fs::File,
    io::{self, Read, Seek, SeekFrom},
    path::{Path, PathBuf},
    sync::Arc,
};

use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{open_read, read_exact_at},
};

pub(super) trait Source: Send + Sync {
    fn len(&self) -> u64;
    /// Đọc đủ `out`; thiếu là lỗi.
    fn read_at(&self, at: u64, out: &mut [u8]) -> Result<()>;
}

pub(super) struct Disk {
    file: File,
    path: PathBuf,
    len: u64,
}

impl Disk {
    pub(super) fn open(path: &Path) -> Result<Self> {
        let file = open_read(path)?;
        let len = file.metadata().at(path)?.len();
        Ok(Self { file, path: path.to_owned(), len })
    }
}

impl Source for Disk {
    fn len(&self) -> u64 {
        self.len
    }

    fn read_at(&self, at: u64, out: &mut [u8]) -> Result<()> {
        read_exact_at(&self.file, out, at).at(&self.path)
    }
}

/// Đọc nếu nằm trọn trong nguồn.
pub(super) fn try_read<const N: usize>(source: &dyn Source, at: u64) -> Result<Option<[u8; N]>> {
    if at.checked_add(N as u64).is_none_or(|end| end > source.len()) {
        return Ok(None);
    }
    let mut out = [0; N];
    source.read_at(at, &mut out)?;
    Ok(Some(out))
}

/// Đọc `len` byte vào bộ nhớ. Kiểm cỡ trước khi cấp phát: con số trong ảnh hỏng không được ăn hết RAM.
pub(super) fn read_vec(source: &dyn Source, at: u64, len: u64) -> Result<Vec<u8>> {
    if at.checked_add(len).is_none_or(|end| end > source.len()) {
        return Err(Error::corrupt("ảnh bị cụt"));
    }
    let mut out = vec![0; usize::try_from(len).map_err(|_| Error::corrupt("ảnh có bảng quá lớn"))?];
    source.read_at(at, &mut out)?;
    Ok(out)
}

#[derive(Debug, Clone, Copy)]
struct Run {
    /// Vị trí trong tệp.
    start: u64,
    /// Vị trí trong nguồn; [`HOLE`] = đọc ra số 0.
    at: u64,
}

const HOLE: u64 = u64::MAX;

/// Chỗ nằm của một tệp trong nguồn.
#[derive(Debug, Clone)]
pub(super) struct Extents {
    runs: Box<[Run]>,
    len: u64,
}

impl Extents {
    /// `pieces`: các đoạn theo thứ tự (`None` = lỗ), được phép dài hơn tệp. Byte từ `valid` trở đi là số 0.
    pub(super) fn new(pieces: impl IntoIterator<Item = (Option<u64>, u64)>, len: u64, valid: u64, source: u64) -> Result<Self> {
        let valid = valid.min(len);
        let mut runs: Vec<Run> = Vec::new();
        let mut done = 0;
        for (at, size) in pieces {
            if done >= valid {
                break;
            }
            let used = size.min(valid - done);
            let at = match at {
                None => HOLE,
                Some(at) if at.checked_add(used).is_some_and(|end| end <= source) => at,
                Some(_) => return Err(Error::corrupt("dữ liệu nằm ngoài ảnh, ảnh bị cụt")),
            };
            let joins = runs.last().is_some_and(|r| if r.at == HOLE { at == HOLE } else { at != HOLE && r.at + (done - r.start) == at });
            if !joins {
                runs.push(Run { start: done, at });
            }
            done += used;
        }
        if done < valid {
            return Err(Error::corrupt("bảng khối ngắn hơn tệp"));
        }
        if valid < len {
            runs.push(Run { start: valid, at: HOLE });
        }
        Ok(Self { runs: runs.into(), len })
    }

    pub(super) fn len(&self) -> u64 {
        self.len
    }

    /// Vị trí đầu tiên trong nguồn, để đọc theo thứ tự trên ổ.
    pub(super) fn first(&self) -> u64 {
        self.runs.first().map_or(0, |r| r.at)
    }

    pub(super) fn runs(&self) -> usize {
        self.runs.len()
    }

    pub(super) fn read_at(&self, source: &dyn Source, mut at: u64, mut out: &mut [u8]) -> Result<()> {
        if at.checked_add(out.len() as u64).is_none_or(|end| end > self.len) {
            return Err(Error::corrupt("đọc quá cuối tệp trong ảnh"));
        }
        let mut i = self.runs.partition_point(|r| r.start <= at);
        while !out.is_empty() {
            let end = self.runs.get(i).map_or(self.len, |r| r.start);
            // `partition_point` ≥ 1: đoạn đầu luôn bắt đầu từ 0.
            let run = self.runs[i - 1];
            let n = usize::try_from(end - at).unwrap_or(usize::MAX).min(out.len());
            let (part, rest) = out.split_at_mut(n);
            if run.at == HOLE {
                part.fill(0);
            } else {
                source.read_at(run.at + (at - run.start), part)?;
            }
            out = rest;
            at += n as u64;
            i += 1;
        }
        Ok(())
    }
}

/// Một tệp trong nguồn, dùng tiếp như một nguồn.
pub(super) struct Slice {
    pub source: Arc<dyn Source>,
    pub extents: Extents,
}

impl Source for Slice {
    fn len(&self) -> u64 {
        self.extents.len()
    }

    fn read_at(&self, at: u64, out: &mut [u8]) -> Result<()> {
        self.extents.read_at(&*self.source, at, out)
    }
}

/// `Read + Seek` cho bộ đọc UFS2. Giữ sẵn một cửa sổ vì bảng inode được đọc từng mẩu 256 byte.
pub(super) struct Cursor {
    source: Arc<dyn Source>,
    at: u64,
    window: Vec<u8>,
    window_at: u64,
}

const WINDOW: u64 = 256 << 10;

impl Cursor {
    pub(super) fn new(source: Arc<dyn Source>) -> Self {
        Self { source, at: 0, window: Vec::new(), window_at: 0 }
    }
}

impl Read for Cursor {
    fn read(&mut self, out: &mut [u8]) -> io::Result<usize> {
        let left = self.source.len().saturating_sub(self.at);
        let n = usize::try_from(left).unwrap_or(usize::MAX).min(out.len());
        if n == 0 {
            return Ok(0);
        }
        let cached = |c: &Self| usize::try_from(c.at.checked_sub(c.window_at)?).ok().filter(|skip| *skip < c.window.len());
        if cached(self).is_none() {
            if n as u64 >= WINDOW {
                self.source.read_at(self.at, &mut out[..n]).map_err(io::Error::other)?;
                self.at += n as u64;
                return Ok(n);
            }
            let start = self.at - self.at % WINDOW;
            self.window.clear();
            self.window = read_vec(&*self.source, start, WINDOW.min(self.source.len() - start)).map_err(io::Error::other)?;
            self.window_at = start;
        }
        let skip = cached(self).ok_or(io::ErrorKind::UnexpectedEof)?;
        let n = n.min(self.window.len() - skip);
        out[..n].copy_from_slice(&self.window[skip..skip + n]);
        self.at += n as u64;
        Ok(n)
    }
}

impl Seek for Cursor {
    fn seek(&mut self, to: SeekFrom) -> io::Result<u64> {
        self.at = match to {
            SeekFrom::Start(at) => Some(at),
            SeekFrom::Current(by) => self.at.checked_add_signed(by),
            SeekFrom::End(by) => self.source.len().checked_add_signed(by),
        }
        .ok_or(io::ErrorKind::InvalidInput)?;
        Ok(self.at)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Bytes(Vec<u8>);

    impl Source for Bytes {
        fn len(&self) -> u64 {
            self.0.len() as u64
        }
        fn read_at(&self, at: u64, out: &mut [u8]) -> Result<()> {
            let at = usize::try_from(at).expect("nhỏ");
            out.copy_from_slice(self.0.get(at..at + out.len()).ok_or_else(|| Error::corrupt("cụt"))?);
            Ok(())
        }
    }

    #[test]
    fn extents_join_split_and_zero_fill() {
        let source = Bytes((0..100).collect());
        // Hai đoạn liền nhau gộp làm một, rồi một lỗ, một đoạn rời, và đuôi chưa ghi.
        let e = Extents::new([(Some(10), 5), (Some(15), 5), (None, 5), (Some(50), 100)], 25, 20, 100).expect("dựng");
        assert_eq!(e.runs(), 4);
        let mut out = [9; 25];
        e.read_at(&source, 0, &mut out).expect("đọc");
        assert_eq!(out[..12], [10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 0, 0]);
        assert_eq!(out[15..], [50, 51, 52, 53, 54, 0, 0, 0, 0, 0]);
        let mut middle = [9; 9];
        e.read_at(&source, 13, &mut middle).expect("đọc giữa");
        assert_eq!(middle, out[13..22]);
        assert!(e.read_at(&source, 20, &mut [0; 6]).is_err());
    }

    #[test]
    fn extents_outside_or_too_short_are_refused() {
        assert!(Extents::new([(Some(90), 20)], 20, 20, 100).is_err());
        assert!(Extents::new([(Some(u64::MAX - 1), 20)], 20, 20, 100).is_err());
        assert!(Extents::new([(Some(0), 10)], 20, 20, 100).is_err());
        // Cụm cuối được phép thò ra ngoài khi phần đó không thuộc tệp.
        assert!(Extents::new([(Some(90), 20)], 10, 10, 100).is_ok());
    }

    #[test]
    fn cursor_reads_across_windows() {
        let data: Vec<u8> = (0..700_000u32).map(|i| (i % 251).to_le_bytes()[0]).collect();
        let mut c = Cursor::new(Arc::new(Bytes(data.clone())));
        for (at, len) in [(0, 10), (262_140, 10), (690_000, 10_000), (5, 600_000)] {
            c.seek(SeekFrom::Start(at)).expect("seek");
            let mut out = vec![0; len];
            c.read_exact(&mut out).expect("đọc");
            let at = usize::try_from(at).expect("nhỏ");
            assert!(out == data[at..at + len], "{at}");
        }
        c.seek(SeekFrom::Start(699_999)).expect("seek");
        assert!(c.read_exact(&mut [0; 2]).is_err());
    }
}
