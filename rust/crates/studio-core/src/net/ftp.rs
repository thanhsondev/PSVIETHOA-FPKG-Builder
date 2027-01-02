//! Trình FTP cho ftpsrv của PS5 (mặc định cổng 2121).
//!
//! Một [`Client`] giữ một kết nối điều khiển và chỉ dùng trên một luồng. Truyền nhiều file cùng lúc thì mở nhiều `Client`.

use std::{
    collections::VecDeque,
    io::{Read, Seek, SeekFrom, Write},
    net::Ipv4Addr,
    sync::Arc,
    thread,
    time::Duration,
};

use crossbeam_channel::bounded;
use jiff::{Timestamp, civil::DateTime, tz::TimeZone};

use super::{Link, RateLimiter};
use crate::{Error, Result, error::net, job::CancelToken};

pub const DEFAULT_PORT: u16 = 2121;
/// Bộ đệm nhân của Windows cho kênh dữ liệu, để cửa sổ TCP mở đủ cho mạng 1 Gbps.
const SOCKET_BUFFER: usize = 4 << 20;
const BLOCK: usize = 1 << 20;
/// Byte cuối đi rồi PS5 còn phải xả file xuống ổ (USB exFAT mất hàng chục giây với gói 50 GB).
const CLOSE_TIMEOUT: Duration = Duration::from_secs(180);
const MAX_LINE: usize = 64 << 10;
const RANGE_BLOCK: usize = 256 << 10;
const RANGE_CLOSE: Duration = Duration::from_secs(3);
/// Đang giới hạn tốc độ thì gửi từng miếng nhỏ, để mạng chạy đều thay vì giật từng MB.
const PACED_BLOCK: usize = 64 << 10;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Reply {
    pub code: u16,
    /// Nguyên văn, nhiều dòng ngăn bằng `\n`, gồm cả mã ở đầu.
    pub text: String,
}

impl Reply {
    #[must_use]
    pub fn ok(&self) -> bool {
        (200..300).contains(&self.code)
    }

    fn check(self) -> Result<Self> {
        if self.code >= 400 { Err(self.into_error("")) } else { Ok(self) }
    }

    fn into_error(self, prefix: &str) -> Error {
        Error::Ftp { code: self.code, message: format!("{prefix}{}", self.text.trim()) }
    }

    /// Phần sau mã, ví dụ con số trong `213 1024`.
    fn value(&self) -> &str {
        self.text.get(3..).unwrap_or_default().trim()
    }

    fn between(&self, open: char, close: char) -> Option<&str> {
        self.text.split_once(open)?.1.split_once(close).map(|(inside, _)| inside)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum EntryKind {
    File,
    Directory,
    Link,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Entry {
    pub name: String,
    pub path: String,
    pub kind: EntryKind,
    pub size: u64,
    pub modified: Option<Timestamp>,
    /// Kiểu `drwxr-xr-x`, hoặc số bát phân từ MLSD.
    pub permissions: String,
    pub link_target: Option<String>,
}

#[derive(Debug, Clone)]
pub struct Server {
    pub host: String,
    pub port: u16,
    pub user: String,
    pub password: String,
    pub timeout: Duration,
}

impl Server {
    /// ftpsrv trên PS5 không cần tài khoản.
    #[must_use]
    pub fn anonymous(host: impl Into<String>, port: u16) -> Self {
        Self { host: host.into(), port, user: "anonymous".to_owned(), password: String::new(), timeout: Duration::from_secs(20) }
    }
}

/// Giới hạn tốc độ hai chiều; chia chung cho nhiều [`Client`].
#[derive(Debug, Clone, Default)]
pub struct Limits {
    pub download: Arc<RateLimiter>,
    pub upload: Arc<RateLimiter>,
}

/// Nhận từng dòng giao thức: `true` = gửi đi. Mật khẩu đã được che.
pub type LineLog = Box<dyn Fn(bool, &str) + Send>;

pub struct Client {
    server: Server,
    control: Link,
    cancel: CancelToken,
    unread: VecDeque<u8>,
    features: Vec<String>,
    log: Option<LineLog>,
    limits: Limits,
}

impl Client {
    pub fn connect(server: Server, cancel: &CancelToken, log: Option<LineLog>) -> Result<Self> {
        let control = Link::connect(&server.host, server.port, server.timeout, cancel)?;
        let mut client = Self { server, control, cancel: cancel.clone(), unread: VecDeque::new(), features: Vec::new(), log, limits: Limits::default() };
        let hello = client.reply(client.server.timeout)?;
        if hello.code != 220 {
            return Err(hello.into_error("Máy chủ không chào đúng: "));
        }
        let user = client.raw(&format!("USER {}", client.server.user))?;
        let login = if user.code == 331 {
            let password = if client.server.password.is_empty() { "anonymous@".to_owned() } else { client.server.password.clone() };
            client.command(&format!("PASS {password}"), "PASS ********")?
        } else {
            user
        };
        if !login.ok() {
            return Err(login.into_error("Đăng nhập bị từ chối: "));
        }
        client.load_features(hello.text.to_ascii_lowercase().contains("ftpsrv"))?;
        client.raw("TYPE I")?;
        Ok(client)
    }

    fn load_features(&mut self, is_ftpsrv: bool) -> Result<()> {
        let reply = self.raw("FEAT")?;
        if reply.code == 211 {
            self.features = reply.text.lines().skip(1).map(str::trim).filter(|l| !l.is_empty() && !l.starts_with("211")).map(str::to_ascii_uppercase).collect();
        }
        if self.has("UTF8") {
            self.raw("OPTS UTF8 ON")?;
        }
        // ftpsrv có SIZE và REST nhưng không phải bản nào cũng khai ra.
        if self.features.is_empty() || is_ftpsrv {
            for known in ["SIZE", "REST STREAM"] {
                if !self.has(known) {
                    self.features.push(known.to_owned());
                }
            }
        }
        Ok(())
    }

    pub fn set_limits(&mut self, limits: Limits) {
        self.limits = limits;
    }

    #[must_use]
    pub fn has(&self, feature: &str) -> bool {
        self.features.iter().any(|f| f.starts_with(feature))
    }

    // ── lệnh ──

    fn command(&mut self, command: &str, shown: &str) -> Result<Reply> {
        // Tên file có xuống dòng sẽ thành lệnh thứ hai trên máy chủ.
        if command.contains(['\r', '\n']) {
            return Err(Error::invalid(format!("Tên có ký tự xuống dòng, FTP không gửi được: {command:?}")));
        }
        if let Some(log) = &self.log {
            log(true, shown);
        }
        self.control.write_all(format!("{command}\r\n").as_bytes(), self.server.timeout)?;
        self.reply(self.server.timeout)
    }

    /// Gửi lệnh, trả lời sao cũng nhận.
    pub fn raw(&mut self, command: &str) -> Result<Reply> {
        self.command(command, command)
    }

    /// Gửi lệnh, 4xx / 5xx là lỗi.
    pub fn send(&mut self, command: &str) -> Result<Reply> {
        self.raw(command)?.check()
    }

    fn line(&mut self, timeout: Duration) -> Result<String> {
        loop {
            if let Some(end) = self.unread.iter().position(|b| *b == b'\n') {
                let raw: Vec<u8> = self.unread.drain(..=end).collect();
                let line = String::from_utf8_lossy(&raw).trim_end().to_owned();
                if let Some(log) = &self.log {
                    log(false, &line);
                }
                return Ok(line);
            }
            let mut buf = [0; 4096];
            let n = self.control.read(&mut buf, timeout, || ())?;
            if n == 0 || self.unread.len() > MAX_LINE {
                return Err(Error::Ftp { code: 0, message: "Máy chủ FTP đóng kết nối.".to_owned() });
            }
            self.unread.extend(&buf[..n]);
        }
    }

    fn reply(&mut self, timeout: Duration) -> Result<Reply> {
        let mut text = self.line(timeout)?;
        let code = text.get(..3).and_then(|c| c.parse().ok()).unwrap_or(0);
        if text.as_bytes().get(3) == Some(&b'-') {
            let last = format!("{code:03} ");
            loop {
                let line = self.line(timeout)?;
                text.push('\n');
                text.push_str(&line);
                if line.starts_with(&last) {
                    break;
                }
            }
        }
        Ok(Reply { code, text })
    }

    // ── file và thư mục ──

    pub fn working_dir(&mut self) -> Result<String> {
        let reply = self.send("PWD")?;
        Ok(reply.text.split('"').nth(1).unwrap_or("/").to_owned())
    }

    /// Cỡ file; `None` nếu không có (hoặc không phải file).
    pub fn size(&mut self, path: &str) -> Result<Option<u64>> {
        let reply = self.raw(&format!("SIZE {path}"))?;
        Ok((reply.code == 213).then(|| reply.value().parse().ok()).flatten())
    }

    pub fn modified(&mut self, path: &str) -> Result<Option<Timestamp>> {
        let reply = self.raw(&format!("MDTM {path}"))?;
        Ok((reply.code == 213).then(|| parse_stamp(reply.value())).flatten())
    }

    /// Thử đi vào thư mục. Đổi luôn thư mục hiện hành: mọi lệnh ở đây đều dùng đường dẫn đầy đủ nên không ảnh hưởng.
    pub fn dir_exists(&mut self, path: &str) -> Result<bool> {
        Ok(self.raw(&format!("CWD {path}"))?.ok())
    }

    pub fn make_dir(&mut self, path: &str) -> Result<()> {
        self.send(&format!("MKD {path}")).map(drop)
    }

    pub fn remove_dir(&mut self, path: &str) -> Result<()> {
        self.send(&format!("RMD {path}")).map(drop)
    }

    pub fn delete(&mut self, path: &str) -> Result<()> {
        self.send(&format!("DELE {path}")).map(drop)
    }

    pub fn rename(&mut self, from: &str, to: &str) -> Result<()> {
        self.send(&format!("RNFR {from}"))?;
        self.send(&format!("RNTO {to}")).map(drop)
    }

    /// `mode` là số bát phân (0o777). `false` nếu bản ftpsrv này không hỗ trợ.
    pub fn chmod(&mut self, path: &str, mode: u32) -> Result<bool> {
        Ok(self.raw(&format!("SITE CHMOD {mode:03o} {path}"))?.ok())
    }

    /// Đặt giờ sửa; `false` nếu máy chủ không hỗ trợ.
    pub fn set_modified(&mut self, path: &str, when: Timestamp) -> Result<bool> {
        let stamp = when.to_zoned(TimeZone::UTC).strftime("%Y%m%d%H%M%S").to_string();
        Ok(self.raw(&format!("MFMT {stamp} {path}"))?.ok())
    }

    /// Chỗ trống ở ổ chứa `path` (lệnh riêng của ftpsrv).
    pub fn free_space(&mut self, path: &str) -> Result<Option<u64>> {
        if !self.has("AVBL") {
            return Ok(None);
        }
        let reply = self.raw(&format!("AVBL {path}"))?;
        Ok((reply.code == 213).then(|| reply.value().parse().ok()).flatten())
    }

    pub fn list(&mut self, path: &str) -> Result<Vec<Entry>> {
        let dir = normalize_dir(path);
        // Vào thư mục rồi liệt kê không đối số: ftpsrv v0.21–v0.22 bỏ qua đối số của MLSD và luôn liệt kê thư mục hiện hành.
        self.send(&format!("CWD {dir}"))?;
        let mlsd = self.has("MLSD");
        let mut data = self.open_data()?;
        self.send(if mlsd { "MLSD" } else { "LIST" })?;
        let (mut text, mut buf) = (Vec::new(), vec![0; 64 << 10]);
        loop {
            match data.read(&mut buf, self.server.timeout, || ())? {
                0 => break,
                n => text.extend_from_slice(&buf[..n]),
            }
        }
        drop(data);
        self.reply(self.server.timeout)?.check()?;
        let now = jiff::Zoned::now().datetime();
        let rows = String::from_utf8_lossy(&text);
        let entries = rows.lines().filter_map(|l| if mlsd { parse_mlsd(l, &dir) } else { parse_unix(l, &dir, now) });
        Ok(entries.filter(|e| e.name != "." && e.name != "..").collect())
    }

    /// Loại, cỡ và giờ sửa của một đường dẫn; `None` nếu không có.
    pub fn stat(&mut self, path: &str) -> Result<Option<Entry>> {
        let path = normalize_dir(path);
        if path == "/" {
            let root = Entry { name: "ps5".to_owned(), path, kind: EntryKind::Directory, size: 0, modified: None, permissions: String::new(), link_target: None };
            return Ok(Some(root));
        }
        Ok(self.list(parent(&path))?.into_iter().find(|e| e.path == path))
    }

    // ── kênh dữ liệu ──

    fn open_data(&mut self) -> Result<Link> {
        if self.has("EPSV") {
            let reply = self.raw("EPSV")?;
            let port = reply.between('(', ')').and_then(|p| p.split('|').nth(3)).and_then(|p| p.parse().ok());
            if let (229, Some(port)) = (reply.code, port) {
                return self.connect_data(&self.server.host.clone(), port);
            }
        }
        let reply = self.send("PASV")?;
        let numbers: Vec<u8> = reply.between('(', ')').map(|p| p.split(',').filter_map(|n| n.trim().parse().ok()).collect()).unwrap_or_default();
        let &[a, b, c, d, high, low] = numbers.as_slice() else {
            return Err(reply.into_error("Không đọc được phản hồi PASV: "));
        };
        let address = Ipv4Addr::new(a, b, c, d);
        // Địa chỉ vô nghĩa thì dùng lại địa chỉ của kênh điều khiển, vốn chắc chắn tới được.
        let host = if address.is_loopback() || address.is_unspecified() { self.server.host.clone() } else { address.to_string() };
        self.connect_data(&host, u16::from_be_bytes([high, low]))
    }

    fn connect_data(&self, host: &str, port: u16) -> Result<Link> {
        let link = Link::connect(host, port, self.server.timeout, &self.cancel)?;
        let socket = socket2::SockRef::from(link.stream());
        // Chỉ để nhanh hơn; hệ điều hành từ chối thì vẫn truyền được.
        let _ = socket.set_recv_buffer_size(SOCKET_BUFFER);
        let _ = socket.set_send_buffer_size(SOCKET_BUFFER);
        Ok(link)
    }

    /// Tải `remote` vào `target`, tiếp từ `resume_from`. `progress` nhận tổng byte đã có.
    pub fn download<W: Write + Seek>(&mut self, remote: &str, target: &mut W, resume_from: u64, mut progress: impl FnMut(u64)) -> Result<u64> {
        let mut data = self.open_data()?;
        let mut start = resume_from;
        if start > 0 && self.raw(&format!("REST {start}"))?.code != 350 {
            start = 0; // máy chủ sẽ gửi lại cả file
        }
        self.send(&format!("RETR {remote}"))?;
        let local = || format!("Ghi dữ liệu tải về từ {remote}");
        target.seek(SeekFrom::Start(start)).map_err(net(local()))?;
        let (timeout, limit, cancel) = (self.server.timeout, &self.limits.download, &self.cancel);
        let mut total = start;
        // Mạng đọc ở luồng này, ổ đĩa ghi ở luồng kia: hai bên không phải chờ nhau.
        pump(
            |buf| {
                let n = data.read(buf, timeout, || ())?;
                limit.wait(n, cancel)?;
                Ok(n)
            },
            |block| {
                target.write_all(block).map_err(net(local()))?;
                total += block.len() as u64;
                progress(total);
                Ok(())
            },
        )?;
        drop(data);
        self.reply(CLOSE_TIMEOUT)?.check()?;
        Ok(total)
    }

    /// Tải đúng `length` byte từ `offset` rồi cắt kênh dữ liệu.
    ///
    /// `false`: đã đủ dữ liệu nhưng máy chủ không báo kết thúc, kết nối này không dùng tiếp được nữa.
    pub fn download_range(&mut self, remote: &str, offset: u64, length: u64, mut sink: impl FnMut(&[u8]) -> Result<()>) -> Result<bool> {
        let mut data = self.open_data()?;
        if offset > 0 {
            let rest = self.raw(&format!("REST {offset}"))?;
            if rest.code != 350 {
                return Err(rest.into_error("Máy chủ không tải được từ giữa file: "));
            }
        }
        self.send(&format!("RETR {remote}"))?;
        let mut left = length;
        let mut buf = vec![0; usize::try_from(length).unwrap_or(BLOCK).clamp(1, RANGE_BLOCK)];
        while left > 0 {
            let want = usize::try_from(left).unwrap_or(usize::MAX).min(buf.len());
            let n = data.read(&mut buf[..want], self.server.timeout, || ())?;
            if n == 0 {
                return Err(Error::Ftp { code: 0, message: format!("Kênh dữ liệu đóng sớm, thiếu {left} byte của {remote}.") });
            }
            self.limits.download.wait(n, &self.cancel)?;
            sink(&buf[..n])?;
            left -= n as u64;
        }
        drop(data);
        // Máy chủ còn đang gửi thì báo 426, gửi xong rồi thì 226. Mã nào cũng được, miễn là đã nhận.
        match self.reply(RANGE_CLOSE) {
            Err(Error::Cancelled) => Err(Error::Cancelled),
            other => Ok(other.is_ok()),
        }
    }

    /// Đẩy `source` lên `remote`, tiếp từ `resume_from`. `progress` nhận tổng byte đã gửi, tính cả phần có sẵn.
    pub fn upload<R: Read + Seek + Send>(&mut self, source: &mut R, remote: &str, resume_from: u64, mut progress: impl FnMut(u64)) -> Result<u64> {
        let mut data = self.open_data()?;
        let mut command = format!("STOR {remote}");
        if resume_from > 0 && self.raw(&format!("REST {resume_from}"))?.code != 350 {
            command = format!("APPE {remote}"); // không có REST thì ghi nối vào cuối
        }
        let local = || format!("Đọc file để gửi lên {remote}");
        source.seek(SeekFrom::Start(resume_from)).map_err(net(local()))?;
        self.send(&command)?;
        let (timeout, limit, cancel) = (self.server.timeout, &self.limits.upload, &self.cancel);
        let mut total = resume_from;
        pump(
            |buf| source.read(buf).map_err(net(local())),
            |block| {
                for part in block.chunks(if limit.get() > 0 { PACED_BLOCK } else { BLOCK }) {
                    limit.wait(part.len(), cancel)?;
                    data.write_all(part, timeout)?;
                    total += part.len() as u64;
                    progress(total);
                }
                Ok(())
            },
        )?;
        data.finish_sending()?;
        self.reply(CLOSE_TIMEOUT)?.check()?;
        // Máy chủ đã nhận đủ: bỏ hẳn kết nối, khỏi giữ cổng 2 phút (gửi hàng vạn file nhỏ sẽ cạn cổng).
        let _ = socket2::SockRef::from(data.stream()).set_linger(Some(Duration::ZERO));
        Ok(total)
    }
}

impl Drop for Client {
    fn drop(&mut self) {
        let _ = self.control.write_all(b"QUIT\r\n", Duration::from_secs(1));
    }
}

/// Đọc khối kế tiếp trong lúc khối trước đang được ghi. `read` trả 0 là hết.
fn pump(mut read: impl FnMut(&mut [u8]) -> Result<usize> + Send, mut write: impl FnMut(&[u8]) -> Result<()>) -> Result<()> {
    let mut first = vec![0; BLOCK];
    let mut filled = 0;
    // Phần lớn file nhỏ nằm gọn trong một khối: khỏi mở luồng.
    while filled < BLOCK {
        match read(&mut first[filled..])? {
            0 => return if filled == 0 { Ok(()) } else { write(&first[..filled]) },
            n => filled += n,
        }
    }
    thread::scope(|scope| {
        let (full_tx, full_rx) = bounded::<Result<(Vec<u8>, usize)>>(1);
        let (empty_tx, empty_rx) = bounded::<Vec<u8>>(2);
        scope.spawn(move || {
            let mut spare = Some(vec![0; BLOCK]);
            while let Some(mut buf) = spare.take().or_else(|| empty_rx.recv().ok()) {
                let result = read(&mut buf).map(|n| (buf, n));
                let last = !matches!(result, Ok((_, 1..)));
                if full_tx.send(result).is_err() || last {
                    break;
                }
            }
        });
        write(&first)?;
        let _ = empty_tx.send(first);
        while let Ok(block) = full_rx.recv() {
            let (buf, n) = block?;
            if n == 0 {
                break;
            }
            write(&buf[..n])?;
            let _ = empty_tx.send(buf);
        }
        Ok(())
    })
}

// ── đường dẫn và bảng liệt kê ──

/// Luôn bắt đầu bằng `/`, không có `/` ở cuối (trừ gốc).
#[must_use]
pub fn normalize_dir(path: &str) -> String {
    let p = path.trim().replace('\\', "/");
    format!("/{}", p.trim_matches('/'))
}

#[must_use]
pub fn parent(path: &str) -> &str {
    match path.trim_end_matches('/').rsplit_once('/') {
        Some((dir, _)) if !dir.is_empty() => dir,
        _ => "/",
    }
}

#[must_use]
pub fn file_name(path: &str) -> &str {
    path.trim_end_matches('/').rsplit('/').next().unwrap_or_default()
}

#[must_use]
pub fn join(dir: &str, name: &str) -> String {
    let dir = normalize_dir(dir);
    let name = name.trim_start_matches('/');
    if dir == "/" { format!("/{name}") } else { format!("{dir}/{name}") }
}

/// `drwxr-xr-x` → 0o755.
#[must_use]
pub fn permissions_to_mode(permissions: &str) -> Option<u32> {
    let bits = permissions.as_bytes().get(1..10)?;
    Some(bits.iter().zip(b"rwx".iter().cycle()).fold(0, |mode, (have, want)| mode << 1 | u32::from(have == want || (*want == b'x' && matches!(have, b's' | b't')))))
}

fn parse_stamp(text: &str) -> Option<Timestamp> {
    DateTime::strptime("%Y%m%d%H%M%S", text.get(..14)?).ok()?.to_zoned(TimeZone::UTC).ok().map(|z| z.timestamp())
}

fn parse_mlsd(line: &str, dir: &str) -> Option<Entry> {
    let (facts, name) = line.split_once(' ')?;
    let name = name.trim_end_matches(['\r', '\n']);
    if name.is_empty() {
        return None;
    }
    let mut entry = Entry { name: name.to_owned(), path: join(dir, name), kind: EntryKind::File, size: 0, modified: None, permissions: String::new(), link_target: None };
    for (key, value) in facts.split(';').filter_map(|f| f.split_once('=')) {
        match key.to_ascii_lowercase().as_str() {
            "type" => {
                let value = value.to_ascii_lowercase();
                entry.kind = match value.as_str() {
                    "dir" | "cdir" | "pdir" => EntryKind::Directory,
                    v if v.starts_with("os.unix=slink") => EntryKind::Link,
                    _ => EntryKind::File,
                };
            }
            "size" => entry.size = value.parse().unwrap_or(0),
            "modify" => entry.modified = parse_stamp(value),
            "unix.mode" => value.clone_into(&mut entry.permissions),
            _ => {}
        }
    }
    Some(entry)
}

/// Một dòng `ls -l`: `drwxr-xr-x 1 root root 4096 Dec 31 09:30 tên file`.
fn parse_unix(line: &str, dir: &str, now: DateTime) -> Option<Entry> {
    let mut rest = line.trim_end();
    let mut fields = [""; 8];
    for field in &mut fields {
        rest = rest.trim_start();
        let end = rest.find(' ')?;
        (*field, rest) = rest.split_at(end);
    }
    let [permissions, _, _, _, size, month, day, time] = fields;
    if permissions.len() < 10 {
        return None;
    }
    let kind = match permissions.as_bytes()[0] {
        b'd' => EntryKind::Directory,
        b'l' => EntryKind::Link,
        _ => EntryKind::File,
    };
    let (mut name, mut link_target) = (rest.trim_start(), None);
    if kind == EntryKind::Link
        && let Some((link, target)) = name.split_once(" -> ")
    {
        (name, link_target) = (link, Some(target.to_owned()));
    }
    if name.is_empty() {
        return None;
    }
    Some(Entry {
        name: name.to_owned(),
        path: join(dir, name),
        kind,
        size: size.parse().unwrap_or(0),
        modified: parse_unix_time(month, day, time, now),
        permissions: permissions.to_owned(),
        link_target,
    })
}

/// `Dec 31 09:30` (trong một năm qua) hoặc `Dec 31 2024`, theo giờ máy này.
fn parse_unix_time(month: &str, day: &str, time: &str, now: DateTime) -> Option<Timestamp> {
    let read = |year: &str, clock: &str| DateTime::strptime("%Y %b %d %H:%M", format!("{year} {month} {day} {clock}")).ok();
    let when = if time.contains(':') {
        // 29/2 không tồn tại ở năm nay thì vẫn có thể đúng ở năm trước.
        let tomorrow = now.checked_add(jiff::Span::new().days(1)).ok()?;
        read(&now.year().to_string(), time).filter(|t| *t <= tomorrow).or_else(|| read(&(now.year() - 1).to_string(), time))?
    } else {
        read(time, "00:00")?
    };
    when.to_zoned(TimeZone::system()).ok().map(|z| z.timestamp())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn at(s: &str) -> DateTime {
        s.parse().expect("giờ")
    }

    fn local(s: &str) -> Option<Timestamp> {
        at(s).to_zoned(TimeZone::system()).ok().map(|z| z.timestamp())
    }

    #[test]
    fn unix_listing_keeps_spaces_in_names() {
        let e = parse_unix("-rw-r--r--   1 root  wheel   123456789012 Dec  3 09:30 Tên  có cách.pkg", "/data", at("2026-12-31T10:00")).expect("đọc");
        assert_eq!((e.name.as_str(), e.path.as_str(), e.size, e.kind), ("Tên  có cách.pkg", "/data/Tên  có cách.pkg", 123_456_789_012, EntryKind::File));
        assert_eq!(e.modified, local("2026-12-03T09:30"));
    }

    #[test]
    fn unix_dates_without_a_year_are_never_in_the_future() {
        let now = at("2026-01-02T10:00");
        assert_eq!(parse_unix_time("Dec", "31", "23:00", now), local("2025-12-31T23:00"));
        assert_eq!(parse_unix_time("Jan", "2", "23:00", now), local("2026-01-02T23:00"));
        assert_eq!(parse_unix_time("Feb", "29", "2024", now), local("2024-02-29T00:00"));
    }

    #[test]
    fn links_and_broken_rows() {
        let now = at("2026-12-31T10:00");
        let e = parse_unix("lrwxrwxrwx 1 0 0 11 Dec 31 09:30 app0 -> /mnt/sandbox", "/", now).expect("đọc");
        assert_eq!((e.kind, e.name.as_str(), e.link_target.as_deref()), (EntryKind::Link, "app0", Some("/mnt/sandbox")));
        assert!(parse_unix("total 12", "/", now).is_none());
        assert!(parse_unix("", "/", now).is_none());
    }

    #[test]
    fn mlsd_facts_are_read() {
        let e = parse_mlsd("type=dir;modify=20261231093000;UNIX.mode=0777; Thư mục", "/user").expect("đọc");
        assert_eq!((e.kind, e.path.as_str(), e.permissions.as_str()), (EntryKind::Directory, "/user/Thư mục", "0777"));
        assert_eq!(e.modified.expect("giờ").to_string(), "2026-12-31T09:30:00Z");
    }

    #[test]
    fn mode_strings_become_octal() {
        assert_eq!(permissions_to_mode("drwxr-xr-x"), Some(0o755));
        assert_eq!(permissions_to_mode("-rwsrwxrwt"), Some(0o777));
        assert_eq!(permissions_to_mode("0777"), None);
    }

    #[test]
    fn pump_moves_every_byte_for_any_size() {
        for size in [0, 1, BLOCK - 1, BLOCK, BLOCK + 1, 5 * BLOCK + 123] {
            let input: Vec<u8> = (0..size).map(|i| u8::try_from(i % 251).expect("nhỏ")).collect();
            let (mut left, mut out) = (input.as_slice(), Vec::new());
            pump(
                |buf| left.read(buf).map_err(net("đọc")),
                |b| {
                    out.extend_from_slice(b);
                    Ok(())
                },
            )
            .expect("chép");
            assert!(out == input, "{size}");
        }
    }

    #[test]
    fn pump_stops_when_either_side_fails() {
        let endless = |buf: &mut [u8]| Ok(buf.len());
        let mut blocks = 0;
        let full_disk = |_: &[u8]| {
            blocks += 1;
            if blocks > 3 { Err(Error::invalid("đầy ổ")) } else { Ok(()) }
        };
        assert!(pump(endless, full_disk).is_err());
        let mut reads = 0;
        let cut = |buf: &mut [u8]| {
            reads += 1;
            if reads > 3 { Err(Error::invalid("đứt mạng")) } else { Ok(buf.len()) }
        };
        assert!(pump(cut, |_| Ok(())).is_err());
    }
}
