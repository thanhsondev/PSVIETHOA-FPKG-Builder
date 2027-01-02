//! Cài FPKG từ PC lên PS5 qua mạng, không cần chép gói lên máy rồi cài tay.
//!
//! PS5 chạy daemon cài gói của ps5upload (GPL-3.0, nhúng sẵn, nạp qua elfldr :9021), nói JSON từng dòng ở :9115.
//! Mặc định PC mở HTTP và PS5 tự kéo gói (nhanh nhất). Chế độ FTP đẩy gói vào [`INBOX`] rồi mới cài.
//! Cài đè: Sony tự gỡ bản cũ rồi cài bản mới, save giữ nguyên.

mod console;
mod daemon;
mod package;
mod server;

use std::{
    fs::File,
    io,
    net::UdpSocket,
    path::Path,
    time::{Duration, Instant},
};

use serde_json::{Value, json};

pub use daemon::{DAEMON_VERSION, Hello, hint};
pub use package::PackageInfo;

use self::{console::Snapshot, daemon::Daemon, server::PackageServer};
use crate::{
    Error, Result,
    error::{IoContext as _, net},
    job::CancelToken,
    net::ftp,
};

pub const DEFAULT_HTTP_PORT: u16 = 9095;
pub const INBOX: &str = "/data/pkg_inbox";
/// Sony nhận URL dài tối đa chừng này.
const MAX_URL: usize = 127;
const MAX_CARD_NAME: usize = 120;
const MAX_HINT_NAME: usize = 100;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum Mode {
    /// PS5 tự kéo gói từ PC.
    #[default]
    Http,
    /// PC đẩy gói lên ổ PS5 rồi cài từ đó.
    Ftp,
}

/// Nhịp hỏi và hạn chờ. Kiểm thử rút ngắn lại, còn lại dùng mặc định.
#[derive(Debug, Clone)]
pub struct Timing {
    pub tick: Duration,
    pub verify_every: Duration,
    pub verify_limit: Duration,
    pub stall_limit: Duration,
    pub boot_limit: Duration,
}

impl Default for Timing {
    fn default() -> Self {
        Self {
            tick: Duration::from_secs(1),
            verify_every: Duration::from_secs(3),
            verify_limit: Duration::from_mins(10),
            stall_limit: Duration::from_mins(5),
            // Daemon tự chờ 25 giây nếu máy mới bật chưa tới 2 phút.
            boot_limit: Duration::from_secs(45),
        }
    }
}

#[derive(Debug, Clone)]
pub struct Options {
    pub host: String,
    pub mode: Mode,
    pub ftp_port: u16,
    pub http_port: u16,
    pub daemon_port: u16,
    pub loader_port: u16,
    /// IP của PC mà PS5 nhìn thấy; `None` = tự tìm.
    pub pc_ip: Option<String>,
    /// Tên hiện trên thông báo của PS5; `None` = tên file.
    pub name: Option<String>,
    /// Cài cả khi game đang được mount từ image.
    pub force: bool,
    pub reload_daemon: bool,
    pub timing: Timing,
}

impl Options {
    #[must_use]
    pub fn new(host: impl Into<String>) -> Self {
        Self {
            host: host.into(),
            mode: Mode::default(),
            ftp_port: ftp::DEFAULT_PORT,
            http_port: DEFAULT_HTTP_PORT,
            daemon_port: daemon::PORT,
            loader_port: daemon::LOADER_PORT,
            pc_ip: None,
            name: None,
            force: false,
            reload_daemon: false,
            timing: Timing::default(),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Phase {
    Upload,
    Download,
    Verify,
    Done,
}

#[derive(Debug, Clone)]
pub struct Progress {
    pub phase: Phase,
    /// Byte PS5 đã đọc, không tính lượt đọc lại; hoặc byte đã đẩy lên.
    pub done: u64,
    pub total: u64,
    pub bytes_per_second: f64,
    pub detail: String,
}

impl Progress {
    #[must_use]
    #[expect(clippy::cast_precision_loss, reason = "chỉ để hiện phần trăm")]
    pub fn percent(&self) -> f64 {
        if self.total == 0 { 0.0 } else { (self.done as f64 * 100.0 / self.total as f64).min(100.0) }
    }
}

#[derive(Clone, Copy)]
pub struct Ctx<'a> {
    pub cancel: &'a CancelToken,
    pub on_progress: &'a dyn Fn(Progress),
    pub on_log: &'a dyn Fn(&str),
}

impl Ctx<'_> {
    fn log(&self, message: impl AsRef<str>) {
        (self.on_log)(message.as_ref());
    }
}

#[derive(Debug, Clone)]
pub struct Outcome {
    pub package: Option<PackageInfo>,
    /// Chỗ bản cài nằm trên máy; `None` = PS5 đã nhận gói nhưng chưa xác nhận được.
    pub installed_path: Option<String>,
    pub note: String,
    pub elapsed: Duration,
}

/// Lệnh mở cổng HTTP trong tường lửa Windows (chạy bằng PowerShell quyền quản trị).
#[must_use]
pub fn firewall_command(port: u16) -> String {
    format!("New-NetFirewallRule -DisplayName \"PSVIETHOA STUDIO ps5install\" -Direction Inbound -Protocol TCP -LocalPort {port} -Action Allow -Profile Private")
}

pub fn hello(options: &Options, cancel: &CancelToken) -> Result<Option<Hello>> {
    Daemon::new(options, cancel).hello()
}

pub fn stop_daemon(options: &Options, cancel: &CancelToken) -> Result<Value> {
    Daemon::new(options, cancel).talk(&json!({"op": "stop", "force": true}), Duration::from_secs(10), || ())
}

pub fn load_daemon(options: &Options, ctx: Ctx<'_>) -> Result<Hello> {
    Daemon::new(options, ctx.cancel).ensure(options.reload_daemon, ctx)
}

/// Cài một file .pkg nằm trên PC.
pub fn install(path: &Path, options: &Options, ctx: Ctx<'_>) -> Result<Outcome> {
    let job = Job::prepare(PackageInfo::read(path)?, options, ctx)?;
    match options.mode {
        Mode::Http => job.serve(path),
        Mode::Ftp => job.push(path),
    }
}

/// Cài gói đã nằm sẵn trên PS5, ví dụ `/data/pkg_inbox/x.pkg`.
pub fn install_remote(ps5_path: &str, options: &Options, ctx: Ctx<'_>) -> Result<Outcome> {
    let package = PackageInfo::read_remote(ftp::Server::anonymous(&options.host, options.ftp_port), ps5_path, ctx.cancel)?;
    Job::prepare(package, options, ctx)?.install_from(ps5_path)
}

struct Job<'a> {
    options: &'a Options,
    ctx: Ctx<'a>,
    daemon: Daemon<'a>,
    package: PackageInfo,
    /// Bản đang cài trước khi bắt đầu; `None` = không vào được FTP.
    before: Option<Snapshot>,
    started: Instant,
}

impl<'a> Job<'a> {
    /// Xem trên máy đang có gì, rồi bảo đảm daemon đã chạy.
    fn prepare(package: PackageInfo, options: &'a Options, ctx: Ctx<'a>) -> Result<Self> {
        ctx.log(format!(
            "Gói: {} | Content ID {} | Title {} | {} | {}",
            package.path.file_name().unwrap_or_default().to_string_lossy(),
            package.content_id,
            package.title_id,
            package.kind,
            human(package.size)
        ));
        let before = console::preflight(options, &package, ctx)?;
        for (path, stamp) in before.iter().flatten() {
            ctx.log(format!("Đã cài sẵn: {path} ({}) → CÀI ĐÈ (Sony gỡ bản cũ rồi cài bản mới; save giữ nguyên).", human(stamp.size)));
        }
        let daemon = Daemon::new(options, ctx.cancel);
        daemon.ensure(options.reload_daemon, ctx)?;
        Ok(Self { options, ctx, daemon, package, before, started: Instant::now() })
    }

    fn request(&self, path: &Path, source: (&str, &str)) -> Value {
        let file_name = path.file_stem().unwrap_or_default().to_string_lossy();
        let name = self.options.name.as_deref().unwrap_or(&file_name);
        let hint_name = if self.package.title_id.is_empty() { cut(name, MAX_HINT_NAME).to_owned() } else { format!("{} (Base)", self.package.title_id) };
        let mut request = json!({"op": "install", "name_hint": hint_name, "card_name": cut(name, MAX_CARD_NAME), "wait_s": wait_seconds(self.package.size)});
        request[source.0] = source.1.into();
        request
    }

    fn report(&self, phase: Phase, done: u64, resumed_from: u64, detail: String) {
        report(self.ctx, self.started, phase, done, self.package.size, resumed_from, detail);
    }

    /// PC phục vụ gói qua HTTP, PS5 tự kéo.
    fn serve(self, path: &Path) -> Result<Outcome> {
        let port = self.options.http_port;
        let pc_ip = match &self.options.pc_ip {
            Some(ip) => ip.clone(),
            None => local_ip_towards(&self.options.host)?,
        };
        // Đường dẫn ngẫu nhiên: máy khác trong mạng không đoán được để tải gói.
        let mut token = [0; 8];
        getrandom::fill(&mut token).map_err(|_| Error::Internal("không lấy được số ngẫu nhiên"))?;
        let id = if self.package.content_id.is_empty() { "package" } else { &self.package.content_id };
        let url_path = format!("/{:016x}/{id}.pkg", u64::from_be_bytes(token));
        let url = format!("http://{pc_ip}:{port}{url_path}");
        if url.len() > MAX_URL {
            return Err(Error::invalid(format!("URL dài quá {MAX_URL} ký tự: {url}")));
        }
        let server = PackageServer::start(path, url_path, &pc_ip, port)?;
        self.ctx.log(format!("PC phục vụ gói tại {url}"));
        let tick = || {
            let got = server.covered();
            self.report(Phase::Download, got, 0, format!("PS5 đang kéo gói {}/{}", human(got), human(self.package.size)));
        };
        let reply = self.daemon.install(&self.request(path, ("url", &url)), tick).map_err(|e| explain_refusal(e, &server, port))?;
        self.ctx.log(format!("PS5 đã nhận lệnh (job {}), đang kéo gói...", daemon::text(&reply["job"])));
        while server.covered() < self.package.size {
            self.ctx.cancel.sleep(self.options.timing.tick)?;
            tick();
            if server.idle() > self.options.timing.stall_limit {
                return Err(Error::invalid("5 phút PS5 không đọc thêm byte nào. Xem mục Tải xuống trên PS5 (có thể đã bị tạm dừng / huỷ)."));
            }
        }
        tick();
        self.ctx.cancel.sleep(self.options.timing.tick * 2)?; // PS5 còn có thể đọc lại vài đoạn
        self.confirm()
    }

    /// Đẩy gói lên ổ PS5 bằng FTP rồi cài từ đó.
    fn push(self, path: &Path) -> Result<Outcome> {
        let file_name = path.file_name().unwrap_or_default().to_string_lossy();
        let safe: String = file_name.chars().map(|c| if c.is_ascii_alphanumeric() || "-_.".contains(c) { c } else { '_' }).collect();
        let remote = format!("{INBOX}/{safe}");
        self.upload(path, &remote)?;
        let ctx = self.ctx;
        let outcome = self.install_from(&remote)?;
        ctx.log(format!("File gói vẫn nằm trên máy: {remote} (xoá qua FTP khi không cần)."));
        Ok(outcome)
    }

    /// Cài từ một file đã nằm trên ổ của PS5.
    fn install_from(self, remote: &str) -> Result<Outcome> {
        let reply = self.daemon.install(&self.request(&self.package.path, ("path", remote)), || ())?;
        self.ctx.log(format!("PS5 đã nhận lệnh (job {}, qua {}).", daemon::text(&reply["job"]), daemon::text(&reply["via"])));
        follow(&self.daemon, &reply["job"], self.options, self.ctx, self.started)?;
        self.confirm()
    }

    fn upload(&self, path: &Path, remote: &str) -> Result<()> {
        let size = self.package.size;
        let mut client = console::connect(self.options, self.ctx.cancel)?;
        client.raw(&format!("MKD {INBOX}"))?; // đã có sẵn thì thôi
        let have = client.size(remote)?.unwrap_or(0);
        if have == size {
            self.ctx.log(format!("File đã có trên máy, đủ kích thước: {remote}"));
            return Ok(());
        }
        if have > size {
            return Err(Error::invalid(format!("{remote} trên máy lớn hơn file PC ({have} > {size}). Xoá file đó rồi thử lại.")));
        }
        if have > 0 {
            self.ctx.log(format!("Tiếp tục từ {} (REST).", human(have)));
        }
        let mut file = File::open(path).at(path)?;
        let mut last = Instant::now();
        client.upload(&mut file, remote, have, |done| {
            if done == size || last.elapsed() >= Duration::from_millis(500) {
                last = Instant::now();
                self.report(Phase::Upload, done, have, format!("FTP {}/{}", human(done), human(size)));
            }
        })?;
        match client.size(remote)? {
            Some(got) if got == size => Ok(()),
            got => Err(Error::corrupt(format!("FTP xong nhưng cỡ trên máy {} ≠ {size}.", got.unwrap_or(0)))),
        }
    }

    /// PS5 đã đọc hết gói: đợi bản cài hiện ra trên ổ của máy.
    fn confirm(self) -> Result<Outcome> {
        self.ctx.log(format!("PS5 đã đọc hết gói ({}, {} s). Xác nhận trên máy...", human(self.package.size), self.started.elapsed().as_secs()));
        let done = |installed_path: Option<String>, note: String| Outcome { package: Some(self.package.clone()), installed_path, note, elapsed: self.started.elapsed() };
        let Some(before) = &self.before else {
            return Ok(done(None, "Không có FTP để xác nhận — xem thanh thông báo trên PS5.".to_owned()));
        };
        let size = self.package.size;
        let waiting = |detail: String| self.report(Phase::Verify, size, size, detail);
        let found = console::wait_until_installed(self.options, &self.package, before, self.ctx.cancel, waiting)?;
        self.report(Phase::Done, size, size, if found.is_some() { "Đã cài xong" } else { "Chưa xác nhận được" }.to_owned());
        let note = match &found {
            Some(path) => format!("Đã cài {} → {path}", self.package.content_id),
            None => "PS5 đã đọc hết gói nhưng quá hạn chờ mà chưa thấy bản cài khớp trên máy. Xem mục Tải xuống / thông báo trên PS5.".to_owned(),
        };
        Ok(done(found, note))
    }
}

#[expect(clippy::cast_precision_loss, reason = "chỉ để hiện tốc độ")]
fn report(ctx: Ctx<'_>, started: Instant, phase: Phase, done: u64, total: u64, resumed_from: u64, detail: String) {
    let bytes_per_second = done.saturating_sub(resumed_from) as f64 / started.elapsed().as_secs_f64().max(0.001);
    (ctx.on_progress)(Progress { phase, done, total, bytes_per_second, detail });
}

/// Hỏi daemon đến khi PS5 đọc hết gói nằm trên ổ của máy.
fn follow(daemon: &Daemon<'_>, job: &Value, options: &Options, ctx: Ctx<'_>, started: Instant) -> Result<()> {
    let mut last = (None, Instant::now());
    loop {
        ctx.cancel.sleep(options.timing.tick)?;
        let state = match daemon.job(job) {
            Ok(state) => state,
            // Rớt một nhịp hỏi không sao, việc cài vẫn chạy trên máy; rớt mãi thì báo.
            Err(Error::Io { .. } | Error::Corrupt(_)) if last.1.elapsed() <= options.timing.stall_limit => continue,
            Err(e) => return Err(e),
        };
        if last.0 != Some(state.served) {
            last = (Some(state.served), Instant::now());
        }
        report(ctx, started, Phase::Download, state.served, state.total, 0, format!("PS5 đọc gói từ máy {}/{} ({})", human(state.served), human(state.total), state.phase));
        if state.finished() {
            return Ok(());
        }
        if last.1.elapsed() > options.timing.stall_limit {
            return Err(Error::invalid("5 phút PS5 không đọc thêm byte nào."));
        }
    }
}

/// PS5 từ chối: kèm những gì PS5 đã hỏi PC, vì hay gặp nhất là tường lửa chặn nên PS5 không hỏi được gì.
fn explain_refusal(error: Error, server: &PackageServer, port: u16) -> Error {
    if error.is_cancelled() {
        return error;
    }
    let requests = server.recent_requests();
    let extra = if requests.is_empty() {
        format!("PS5 không gửi yêu cầu nào tới PC. Mở cổng {port} trong Windows Firewall (PowerShell Admin):\n  {}", firewall_command(port))
    } else {
        format!("Yêu cầu PS5 đã gửi tới PC:\n  {}", requests.join("\n  "))
    };
    Error::invalid(format!("{error}\n{extra}"))
}

/// IP của card mạng đi tới PS5. UDP `connect` chỉ chọn đường, không gửi gì.
fn local_ip_towards(host: &str) -> Result<String> {
    let find = || -> io::Result<String> {
        let socket = UdpSocket::bind(("0.0.0.0", 0))?;
        socket.connect((host, 9))?;
        Ok(socket.local_addr()?.ip().to_string())
    };
    find().map_err(net(format!("Không tìm được IP của PC để PS5 {host} gọi tới")))
}

/// Hạn chờ Sony trả lời, theo cỡ gói (như ps5upload).
fn wait_seconds(size: u64) -> u64 {
    (900 + 20 * size.div_ceil(1_000_000_000)).min(4 * 3600 - 60)
}

/// Cắt còn tối đa `max` byte mà không xẻ đôi ký tự.
fn cut(text: &str, max: usize) -> &str {
    &text[..text.floor_char_boundary(max)]
}

fn human(bytes: u64) -> String {
    crate::text::format_size(bytes)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_are_cut_between_characters() {
        assert_eq!(cut("Việt", 3), "Vi");
        assert_eq!(cut("Việt", 5), "Việ");
        assert_eq!(cut("abc", 100), "abc");
    }

    #[test]
    fn wait_grows_with_size_and_is_capped() {
        assert_eq!(wait_seconds(1), 920);
        assert_eq!(wait_seconds(100_000_000_000), 2900);
        assert_eq!(wait_seconds(u64::MAX / 100), 14_340);
    }
}
