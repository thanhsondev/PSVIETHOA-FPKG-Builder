//! Ghi và đọc `ampr_zstd-NNN.pak`, và đọc khối từ file nguồn.

use std::{
    collections::HashMap,
    fs::File,
    io::{BufWriter, Write as _},
    path::{Path, PathBuf},
    sync::{Arc, Mutex, PoisonError},
};

use zstd::bulk::Decompressor;

use super::{CHUNK_SHIFT, CHUNK_SIZE, Chunk, FileRec, Index, MAX_VOLUMES, VOLUME_HEADER, VOLUME_LIMIT, bad, chunk_count, chunk_len, frame, volume_name};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{create_new, open_read, read_exact_at, write_all_at},
};

const WRITE_BUFFER: usize = 4 << 20;

/// Một khối trong một danh sách file: file thứ `file`, khối thứ `k`.
#[derive(Debug, Clone, Copy)]
pub(super) struct Part {
    pub file: usize,
    pub k: u64,
}

impl Part {
    /// Mọi khối của các file dài `sizes`, theo thứ tự.
    pub(super) fn all(sizes: impl IntoIterator<Item = u64>) -> Vec<Self> {
        sizes.into_iter().enumerate().flat_map(|(file, size)| (0..chunk_count(size)).map(move |k| Self { file, k })).collect()
    }
}

/// Ghi khối nối đuôi nhau, volume đầy thì mở volume kế. Header để trống, điền sau bằng [`write_headers`].
pub(super) struct VolumeWriter {
    dir: PathBuf,
    suffix: &'static str,
    /// Cỡ các volume đã đóng, gồm cả volume giữ nguyên phía trước.
    sizes: Vec<u64>,
    current: Option<(BufWriter<File>, PathBuf, u64)>,
    pub created: Vec<PathBuf>,
}

impl VolumeWriter {
    /// `kept`: cỡ những volume đứng trước được giữ nguyên; volume mới đánh số tiếp theo.
    pub(super) fn new(dir: &Path, suffix: &'static str, kept: &[u64]) -> Self {
        Self { dir: dir.to_path_buf(), suffix, sizes: kept.to_vec(), current: None, created: Vec::new() }
    }

    fn writer(&mut self, room: usize) -> Result<&mut (BufWriter<File>, PathBuf, u64)> {
        if self.current.as_ref().is_some_and(|(_, _, cursor)| cursor + room as u64 > VOLUME_LIMIT) {
            self.close()?;
        }
        if self.current.is_none() {
            let id = self.sizes.len();
            if id >= MAX_VOLUMES {
                return Err(Error::invalid("Game quá lớn cho gói ZSTD (tối đa 4.096 volume)."));
            }
            let path = self.dir.join(volume_name(id) + self.suffix);
            let file = create_new(&path)?;
            self.created.push(path.clone());
            let mut out = BufWriter::with_capacity(WRITE_BUFFER, file);
            out.write_all(&[0; VOLUME_HEADER]).at(&path)?;
            self.current = Some((out, path, VOLUME_HEADER as u64));
        }
        self.current.as_mut().ok_or(Error::Internal("volume chưa mở"))
    }

    pub(super) fn put(&mut self, stored: &[u8], zstd: bool) -> Result<Chunk> {
        let too_big = |_| Error::Internal("vị trí khối vượt 32 bit");
        let (out, path, cursor) = self.writer(stored.len())?;
        out.write_all(stored).at(path)?;
        let offset = u32::try_from(*cursor).map_err(too_big)?;
        *cursor += stored.len() as u64;
        Ok(Chunk { offset, volume: u16::try_from(self.sizes.len()).map_err(too_big)?, stored: u32::try_from(stored.len()).map_err(too_big)?, zstd })
    }

    fn close(&mut self) -> Result<()> {
        if let Some((mut out, path, cursor)) = self.current.take() {
            out.flush().at(&path)?;
            self.sizes.push(cursor);
        }
        Ok(())
    }

    pub(super) fn finish(&mut self) -> Result<Vec<u64>> {
        self.close()?;
        Ok(self.sizes.clone())
    }
}

/// Ghi header cho mọi volume; số volume nằm trong header nên chỉ biết sau khi ghi xong.
pub(super) fn write_headers(dir: &Path, index: &Index) -> Result<()> {
    for id in 0..index.volume_sizes.len() {
        let path = dir.join(volume_name(id));
        let file = File::options().write(true).open(&path).at(&path)?;
        write_all_at(&file, &index.volume_header(id)?, 0).at(&path)?;
    }
    Ok(())
}

/// Các volume của một gói, mở sẵn để nhiều luồng đọc.
pub(super) struct Volumes(Vec<(File, PathBuf)>);

impl Volumes {
    pub(super) fn open(dir: &Path, index: &Index) -> Result<Self> {
        (0..index.volume_sizes.len())
            .map(|id| {
                let path = dir.join(volume_name(id));
                Ok((File::open(&path).at(&path)?, path))
            })
            .collect::<Result<_>>()
            .map(Self)
    }

    pub(super) fn read_at(&self, volume: usize, offset: u64, buf: &mut [u8]) -> Result<()> {
        let (file, path) = self.0.get(volume).ok_or_else(|| bad("số volume"))?;
        read_exact_at(file, buf, offset).at(path)
    }

    pub(super) fn read_chunk(&self, chunk: Chunk, buf: &mut [u8]) -> Result<()> {
        self.read_at(usize::from(chunk.volume), u64::from(chunk.offset), buf)
    }
}

/// Bộ giải của một luồng.
pub(super) struct ChunkDecoder {
    zstd: Decompressor<'static>,
    stored: Vec<u8>,
}

impl ChunkDecoder {
    pub(super) fn new() -> Result<Self> {
        let zstd = Decompressor::new().map_err(|e| Error::corrupt(format!("ZSTD: {e}")))?;
        Ok(Self { zstd, stored: vec![0; CHUNK_SIZE] })
    }

    /// Giải khối thứ `k` của `file` vào đầu `out`, trả số byte.
    pub(super) fn decode(&mut self, volumes: &Volumes, index: &Index, file: &FileRec, k: u64, out: &mut [u8]) -> Result<usize> {
        let at = usize::try_from(k).ok().and_then(|k| file.chunk_range().nth(k));
        let chunk = *at.and_then(|at| index.chunks.get(at)).ok_or_else(|| bad("số thứ tự khối"))?;
        let len = chunk_len(file.size, k);
        let stored = &mut self.stored[..chunk.stored as usize];
        volumes.read_chunk(chunk, stored)?;
        frame::decode(&mut self.zstd, stored, chunk.zstd, &mut out[..len])?;
        Ok(len)
    }
}

#[derive(Debug, Clone)]
pub(super) struct Source {
    /// Tên trong game, để báo lỗi và tiến độ.
    pub name: String,
    pub path: PathBuf,
    pub size: u64,
}

/// File nguồn dùng chung giữa các luồng: file nhiều khối chỉ mở một lần và đóng ngay khi đọc xong khối cuối.
pub(super) struct Sources<'a> {
    files: &'a [Source],
    open: Mutex<HashMap<usize, (Arc<File>, u64)>>,
}

impl<'a> Sources<'a> {
    pub(super) fn new(files: &'a [Source]) -> Self {
        Self { files, open: Mutex::new(HashMap::new()) }
    }

    /// Đọc một khối vào đầu `buf`, trả số byte. Mỗi khối chỉ được đọc một lần.
    pub(super) fn read(&self, part: Part, buf: &mut [u8]) -> Result<usize> {
        let source = &self.files[part.file];
        let len = chunk_len(source.size, part.k);
        let chunks = chunk_count(source.size);
        if chunks <= 1 {
            read_exact_at(&open_checked(source)?, &mut buf[..len], 0).at(&source.path)?;
            return Ok(len);
        }
        let file = {
            let mut open = self.open.lock().unwrap_or_else(PoisonError::into_inner);
            match open.get(&part.file) {
                Some((file, _)) => Arc::clone(file),
                None => {
                    let file = Arc::new(open_checked(source)?);
                    open.insert(part.file, (Arc::clone(&file), chunks));
                    file
                }
            }
        };
        read_exact_at(&file, &mut buf[..len], part.k << CHUNK_SHIFT).at(&source.path)?;
        let mut open = self.open.lock().unwrap_or_else(PoisonError::into_inner);
        if let Some((_, left)) = open.get_mut(&part.file) {
            *left -= 1;
            if *left == 0 {
                open.remove(&part.file);
            }
        }
        Ok(len)
    }
}

/// Mở và chắc chắn cỡ file vẫn như lúc liệt kê. File bị khoá ghi trong lúc mở nên không thể đổi sau đó.
fn open_checked(source: &Source) -> Result<File> {
    let file = open_read(&source.path)?;
    if file.metadata().at(&source.path)?.len() == source.size { Ok(file) } else { Err(Error::invalid(format!("{} đổi dung lượng trong lúc đang xử lý.", source.name))) }
}
