//! Xả và kiểm tra gói: phần giống nhau của PS4 và PS5.

use std::{
    fs::{self, File},
    path::{Path, PathBuf},
    sync::{
        Mutex, PoisonError,
        atomic::{AtomicUsize, Ordering},
    },
};

use super::{ReadAt, bad, pfsc};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{create_parent, full_path, require_space, safe_join, windows_name, write_all_at},
    job::{CancelToken, JobCtx, Meter},
    pipeline::{for_each, ordered, thread_count},
};

/// Mỗi lượt đọc và giải nén chừng này dữ liệu gốc.
const PIECE: u64 = 4 << 20;

/// Một tệp trong gói, dùng đúng đường dẫn của thư mục game.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PackageFile {
    pub path: String,
    pub size: u64,
    pub(crate) place: Place,
}

impl PackageFile {
    /// Nằm ở lớp ngoài của gói (ảnh bìa, param, trophy…), không ở trong ảnh game.
    #[must_use]
    pub fn is_metadata(&self) -> bool {
        matches!(self.place, Place::Entry(_))
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Place {
    /// Vị trí trong ảnh trong.
    Image(u64),
    /// Tệp nén PFSC trong ảnh trong: vị trí và cỡ đã nén.
    Packed(u64, u64),
    /// Mã mục CNT: param.json, ảnh, trophy… SDK tách khỏi ảnh.
    Entry(u32),
}

/// Gói đã mở, nhiều luồng đọc cùng lúc.
pub(crate) trait Contents: Sync {
    type Image<'a>: ReadAt
    where
        Self: 'a;

    /// Bộ đọc ảnh trong của một luồng.
    fn image(&self) -> Self::Image<'_>;
    fn entry(&self, id: u32) -> Result<Vec<u8>>;
    /// Ranh khối nén gần nhất không quá `at`: cắt ở đó thì không khối nào phải giải hai lần.
    fn boundary(&self, at: u64) -> u64;
}

struct Piece {
    file: usize,
    at: u64,
    len: u64,
}

fn pieces(from: &impl Contents, files: &[&PackageFile]) -> Vec<Piece> {
    let mut pieces = Vec::new();
    for (i, file) in files.iter().enumerate() {
        let mut at = 0;
        if !file.is_metadata() {
            while file.size - at > PIECE {
                // Khối PFSC là ước của PIECE nên cắt đều là vừa.
                let cut = if let Place::Image(start) = file.place { from.boundary(start + at + PIECE).saturating_sub(start) } else { 0 };
                let len = if cut > at { cut - at } else { PIECE };
                pieces.push(Piece { file: i, at, len });
                at += len;
            }
        }
        pieces.push(Piece { file: i, at, len: file.size - at });
    }
    pieces
}

/// Đọc trọn một tệp nhỏ vào bộ nhớ.
pub(crate) fn read(from: &impl Contents, file: &PackageFile) -> Result<Vec<u8>> {
    match file.place {
        Place::Entry(id) => from.entry(id),
        Place::Image(start) => {
            let mut out = vec![0u8; usize::try_from(file.size).map_err(|_| bad("tệp quá lớn"))?];
            from.image().read_at(start, &mut out)?;
            Ok(out)
        }
        Place::Packed(start, packed) => {
            let mut out = vec![0u8; usize::try_from(file.size).ok().filter(|_| file.size / 2048 <= packed).ok_or_else(|| bad("tệp quá lớn"))?];
            pfsc::read(&mut from.image(), start, packed, 0, &mut out)?;
            Ok(out)
        }
    }
}

/// Nhiều nhất `limit` byte đầu của tệp, để xem trước.
pub(crate) fn read_start(from: &impl Contents, file: &PackageFile, limit: usize) -> Result<Vec<u8>> {
    let mut data = match file.place {
        Place::Entry(id) => from.entry(id)?,
        Place::Image(start) => {
            let mut out = vec![0u8; usize::try_from(file.size).unwrap_or(usize::MAX).min(limit)];
            from.image().read_at(start, &mut out)?;
            out
        }
        Place::Packed(start, packed) => {
            let mut out = vec![0u8; usize::try_from(file.size).unwrap_or(usize::MAX).min(limit)];
            pfsc::read(&mut from.image(), start, packed, 0, &mut out)?;
            out
        }
    };
    data.truncate(limit);
    Ok(data)
}

/// Xả các tệp mà `wanted` chọn vào `out`, giữ cấu trúc thư mục. Trả về số tệp và số byte.
pub(crate) fn extract(
    from: &impl Contents,
    files: &[PackageFile],
    dirs: &[String],
    out: &Path,
    threads: usize,
    wanted: impl Fn(&str) -> bool,
    ctx: JobCtx,
) -> Result<(usize, u64)> {
    let out = full_path(out)?;
    fs::create_dir_all(&out).at(&out)?;
    let mut files: Vec<_> = files.iter().filter(|f| wanted(&f.path)).collect();
    // Theo vị trí trong gói: ổ cơ và ổ USB đọc một mạch.
    files.sort_by_key(|f| if let Place::Image(at) | Place::Packed(at, _) = f.place { at + 1 } else { 0 });
    let total: u64 = files.iter().map(|f| f.size).sum();
    require_space(&out, total)?;
    for dir in dirs.iter().filter(|d| wanted(d)) {
        let dir = target(&out, dir)?;
        fs::create_dir_all(&dir).at(&dir)?;
    }
    let pieces = pieces(from, &files);
    let meter = Meter::new(ctx, total);
    let mut open: Option<Unfinished> = None;
    let mut done = 0;
    ordered(
        pieces.len(),
        thread_count(threads),
        ctx.cancel,
        || Ok(from.image()),
        Vec::new,
        |image, i, buf: &mut Vec<u8>| {
            let piece = &pieces[i];
            match files[piece.file].place {
                Place::Entry(id) => *buf = from.entry(id)?,
                Place::Image(start) => {
                    buf.resize(usize::try_from(piece.len).unwrap_or(0), 0);
                    image.read_at(start + piece.at, buf)?;
                }
                Place::Packed(start, packed) => {
                    buf.resize(usize::try_from(piece.len).unwrap_or(0), 0);
                    pfsc::read(image, start, packed, piece.at, buf)?;
                }
            }
            Ok(())
        },
        |i, buf| {
            let piece = &pieces[i];
            let file = files[piece.file];
            if piece.at == 0 {
                open = Some(Unfinished::create(&target(&out, &file.path)?)?);
            }
            let Some(current) = &open else { return Err(Error::Internal("mảnh tệp ra sai thứ tự")) };
            write_all_at(&current.file, buf, piece.at).at(&current.path)?;
            if piece.at + piece.len == file.size {
                done += 1;
                if let Some(finished) = open.take() {
                    finished.keep();
                }
            }
            meter.add(buf.len() as u64, || format!("{done} / {} tệp: {}", files.len(), file.path));
            Ok(())
        },
    )?;
    meter.finish();
    Ok((files.len(), total))
}

fn target(out: &Path, path: &str) -> Result<PathBuf> {
    safe_join(out, &path.split('/').map(windows_name).collect::<Vec<_>>().join("/"))
}

/// Tệp đang ghi: bỏ dở giữa chừng thì xoá, không để lại tệp cụt trông như đã xong.
struct Unfinished {
    file: File,
    path: PathBuf,
    keep: bool,
}

impl Unfinished {
    fn create(path: &Path) -> Result<Self> {
        create_parent(path)?;
        Ok(Self { file: File::create(path).at(path)?, path: path.to_owned(), keep: false })
    }

    fn keep(mut self) {
        self.keep = true;
    }
}

impl Drop for Unfinished {
    fn drop(&mut self) {
        if !self.keep {
            let _ = fs::remove_file(&self.path);
        }
    }
}

#[derive(Debug, Default)]
pub struct Report {
    pub passed: Vec<String>,
    pub failed: Vec<String>,
}

impl Report {
    #[must_use]
    pub fn ok(&self) -> bool {
        self.failed.is_empty()
    }

    pub(crate) fn add(&mut self, good: String, wrong: &[impl AsRef<str>]) {
        if wrong.is_empty() {
            self.passed.push(good);
        } else {
            self.failed.extend(wrong.iter().map(|w| w.as_ref().to_owned()));
        }
    }
}

/// Lỗi gặp trong lúc kiểm: giữ vài dòng đầu và đếm phần còn lại.
#[derive(Default)]
pub(crate) struct Problems {
    count: AtomicUsize,
    first: Mutex<Vec<String>>,
}

impl Problems {
    const SHOWN: usize = 10;

    pub(crate) fn note(&self, text: impl FnOnce() -> String) {
        if self.count.fetch_add(1, Ordering::Relaxed) < Self::SHOWN {
            self.first.lock().unwrap_or_else(PoisonError::into_inner).push(text());
        }
    }

    pub(crate) fn take(&self) -> Vec<String> {
        let mut out = std::mem::take(&mut *self.first.lock().unwrap_or_else(PoisonError::into_inner));
        let count = self.count.swap(0, Ordering::Relaxed);
        if count > out.len() {
            out.push(format!("… và {} lỗi nữa.", count - out.len()));
        }
        out
    }
}

/// Chia `total` byte thành đoạn 4 MiB rồi làm song song.
pub(crate) fn each_piece<S>(total: u64, threads: usize, cancel: &CancelToken, state: impl Fn() -> S + Sync, work: impl Fn(&mut S, u64, u64) -> Result<()> + Sync) -> Result<()> {
    let starts: Vec<u64> = (0..total.div_ceil(PIECE)).map(|i| i * PIECE).collect();
    for_each(&starts, threads, cancel, || Ok(state()), |s, at| work(s, *at, PIECE.min(total - at)))
}
