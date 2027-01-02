//! Đọc tuần tự một tệp trên PS5 cho nơi khác lấy dần (Explorer khi kéo tệp ra ngoài): tải trước vài MB, đứt thì nối lại tại chỗ.

use std::{thread, time::Duration};

use crossbeam_channel::{Receiver, bounded};
use jiff::Timestamp;

use super::ftp::{Client, Entry, EntryKind, Limits, Server};
use crate::{Error, Result, fsutil::windows_name, job::CancelToken};

/// Số khối tải trước, mỗi khối tối đa 256 KB.
const AHEAD: usize = 32;
const ATTEMPTS: u32 = 3;

/// Một tệp hoặc thư mục trong cây đang kéo ra.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Node {
    /// Đường dẫn kiểu Windows tính từ nơi thả.
    pub name: String,
    pub remote: String,
    pub is_dir: bool,
    pub size: u64,
    pub modified: Option<Timestamp>,
}

/// Mọi tệp và thư mục dưới các mục `paths`, thư mục luôn đứng trước những gì nằm trong nó.
pub fn tree(client: &mut Client, paths: &[String], cancel: &CancelToken) -> Result<Vec<Node>> {
    let node = |e: Entry, name: String| Node { name, is_dir: e.kind == EntryKind::Directory, remote: e.path, size: e.size, modified: e.modified };
    let mut nodes = Vec::new();
    for path in paths {
        let entry = client.stat(path)?.ok_or_else(|| Error::invalid(format!("Trên PS5 không còn {path}")))?;
        let name = windows_name(&entry.name);
        let mut at = nodes.len();
        nodes.push(node(entry, name));
        while at < nodes.len() {
            cancel.check()?;
            if nodes[at].is_dir {
                let (dir, name) = (nodes[at].remote.clone(), nodes[at].name.clone());
                nodes.extend(client.list(&dir)?.into_iter().map(|e| {
                    let name = format!(r"{name}\{}", windows_name(&e.name));
                    node(e, name)
                }));
            }
            at += 1;
        }
    }
    Ok(nodes)
}

pub struct Pull {
    server: Server,
    limits: Limits,
    remote: String,
    size: u64,
    position: u64,
    /// Chưa đọc lần nào thì chưa mở kết nối: Explorer mở sẵn nhiều tệp rồi mới đọc từng cái.
    blocks: Option<(Receiver<Result<Vec<u8>>>, CancelToken)>,
    block: Vec<u8>,
    used: usize,
}

impl Drop for Pull {
    fn drop(&mut self) {
        self.stop();
    }
}

impl Pull {
    #[must_use]
    pub fn new(server: Server, limits: Limits, remote: String, size: u64) -> Self {
        Self { server, limits, remote, size, position: 0, blocks: None, block: Vec::new(), used: 0 }
    }

    #[must_use]
    pub fn position(&self) -> u64 {
        self.position
    }

    fn stop(&mut self) {
        if let Some((_, cancel)) = self.blocks.take() {
            cancel.cancel();
        }
        self.block.clear();
        self.used = 0;
    }

    /// Đọc tiếp từ `position`; đổi chỗ thì phải mở lại kết nối.
    pub fn seek(&mut self, position: u64) {
        if position != self.position {
            self.stop();
            self.position = position;
        }
    }

    fn start(&self) -> (Receiver<Result<Vec<u8>>>, CancelToken) {
        let (send, receive) = bounded(AHEAD);
        let cancel = CancelToken::new();
        let (server, limits, remote, size, mut at) = (self.server.clone(), self.limits.clone(), self.remote.clone(), self.size, self.position);
        let stop = cancel.clone();
        thread::spawn(move || {
            let mut attempt = 1;
            while at < size {
                let before = at;
                let result = Client::connect(server.clone(), &stop, None).and_then(|mut client| {
                    client.set_limits(limits.clone());
                    client.download_range(&remote, at, size - at, |block| {
                        // Bên đọc đã bỏ đi.
                        send.send(Ok(block.to_vec())).map_err(|_| Error::Cancelled)?;
                        at += block.len() as u64;
                        Ok(())
                    })
                });
                if at > before {
                    attempt = 1;
                }
                match result {
                    Ok(_) => return,
                    Err(e) if e.is_cancelled() => return,
                    Err(e @ (Error::Io { .. } | Error::Ftp { code: 0..500, .. })) if attempt < ATTEMPTS => {
                        drop(e);
                        attempt += 1;
                        if stop.sleep(Duration::from_millis(500)).is_err() {
                            return;
                        }
                    }
                    Err(e) => {
                        let _ = send.send(Err(e));
                        return;
                    }
                }
            }
        });
        (receive, cancel)
    }

    /// Đọc đầy `buf`, chỉ thiếu khi hết tệp.
    pub fn read(&mut self, buf: &mut [u8]) -> Result<usize> {
        let mut filled = 0;
        while filled < buf.len() && self.position < self.size {
            if self.used == self.block.len() {
                if self.blocks.is_none() {
                    self.blocks = Some(self.start());
                }
                let Some((blocks, _)) = &self.blocks else { break };
                self.block = blocks.recv().map_err(|_| Error::Internal("luồng đọc PS5 dừng giữa chừng"))??;
                self.used = 0;
            }
            let n = (self.block.len() - self.used).min(buf.len() - filled);
            buf[filled..filled + n].copy_from_slice(&self.block[self.used..self.used + n]);
            (self.used, filled) = (self.used + n, filled + n);
            self.position += n as u64;
        }
        Ok(filled)
    }
}
