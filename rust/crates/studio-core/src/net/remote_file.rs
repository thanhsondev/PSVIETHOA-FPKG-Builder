//! Đọc một file trên PS5 như file trên máy: tua được, chỉ tải những khối cần tới. Không ghi gì lên PS5.

use std::{
    collections::HashMap,
    io::{self, Read, Seek, SeekFrom},
    time::Duration,
};

use super::ftp::{Client, Server};
use crate::{Error, Result, job::CancelToken};

const BLOCK: u64 = 1 << 20;
const CACHED_BLOCKS: usize = 64;
const ATTEMPTS: u32 = 3;

/// Một kết nối riêng cho mỗi `RemoteFile`; muốn đọc song song thì mở nhiều cái.
pub struct RemoteFile {
    server: Server,
    path: String,
    length: u64,
    cancel: CancelToken,
    client: Option<Client>,
    position: u64,
    /// Khối → (lần dùng cuối, dữ liệu).
    cache: HashMap<u64, (u64, Vec<u8>)>,
    uses: u64,
    downloaded: u64,
}

impl RemoteFile {
    pub fn open(server: Server, path: &str, cancel: &CancelToken) -> Result<Self> {
        let mut client = Client::connect(server.clone(), cancel, None)?;
        let length = client.size(path)?.ok_or_else(|| Error::invalid(format!("Trên PS5 không có file {path}")))?;
        Ok(Self { server, path: path.to_owned(), length, cancel: cancel.clone(), client: Some(client), position: 0, cache: HashMap::new(), uses: 0, downloaded: 0 })
    }

    #[must_use]
    pub fn length(&self) -> u64 {
        self.length
    }

    /// Số byte thật sự đã kéo qua mạng.
    #[must_use]
    pub fn downloaded(&self) -> u64 {
        self.downloaded
    }

    fn fetch(&mut self, offset: u64, length: u64) -> Result<Vec<u8>> {
        let mut attempt = 1;
        loop {
            match self.try_fetch(offset, length) {
                Err(e @ (Error::Io { .. } | Error::Ftp { code: 0..500, .. })) if attempt < ATTEMPTS => {
                    self.client = None;
                    self.cancel.sleep(Duration::from_millis(300) * attempt)?;
                    attempt += 1;
                    drop(e);
                }
                other => return other,
            }
        }
    }

    fn try_fetch(&mut self, offset: u64, length: u64) -> Result<Vec<u8>> {
        let mut client = match self.client.take() {
            Some(c) => c,
            None => Client::connect(self.server.clone(), &self.cancel, None)?,
        };
        let mut data = Vec::with_capacity(usize::try_from(length).unwrap_or(0));
        let reusable = client.download_range(&self.path, offset, length, |part| {
            data.extend_from_slice(part);
            Ok(())
        })?;
        self.downloaded += data.len() as u64;
        self.client = reusable.then_some(client);
        Ok(data)
    }

    fn block(&mut self, index: u64) -> Result<&[u8]> {
        self.uses += 1;
        if !self.cache.contains_key(&index) {
            let start = index * BLOCK;
            let data = self.fetch(start, BLOCK.min(self.length - start))?;
            if self.cache.len() >= CACHED_BLOCKS
                && let Some(oldest) = self.cache.iter().min_by_key(|(_, (used, _))| *used).map(|(i, _)| *i)
            {
                self.cache.remove(&oldest);
            }
            self.cache.insert(index, (self.uses, data));
        }
        let (used, data) = self.cache.get_mut(&index).ok_or(Error::Internal("khối vừa tải biến mất"))?;
        *used = self.uses;
        Ok(data)
    }
}

impl Read for RemoteFile {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        if self.position >= self.length || buf.is_empty() {
            return Ok(0);
        }
        let (index, inside) = (self.position / BLOCK, usize::try_from(self.position % BLOCK).map_err(io::Error::other)?);
        let block = self.block(index).map_err(io::Error::other)?;
        let n = buf.len().min(block.len() - inside);
        buf[..n].copy_from_slice(&block[inside..inside + n]);
        self.position += n as u64;
        Ok(n)
    }
}

impl Seek for RemoteFile {
    fn seek(&mut self, to: SeekFrom) -> io::Result<u64> {
        let target = match to {
            SeekFrom::Start(n) => Some(n),
            SeekFrom::Current(n) => self.position.checked_add_signed(n),
            SeekFrom::End(n) => self.length.checked_add_signed(n),
        };
        self.position = target.ok_or_else(|| io::Error::new(io::ErrorKind::InvalidInput, "tua ra trước đầu file"))?;
        Ok(self.position)
    }
}
