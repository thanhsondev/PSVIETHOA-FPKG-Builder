//! Các lệnh `ps5-install*`.

use std::{
    cell::RefCell,
    path::{Path, PathBuf},
};

use clap::{Args, Subcommand};
use studio_core::{
    Error, Result,
    job::CancelToken,
    net::ftp,
    ps5::install::{self, Ctx, DEFAULT_HTTP_PORT, Mode, Options, Phase, Progress},
};

#[derive(Subcommand)]
pub enum Command {
    /// Cài FPKG từ PC lên PS5 qua mạng
    #[command(name = "ps5-install")]
    Install(Install),
    /// Hỏi daemon cài gói trên PS5 có đang chạy không
    #[command(name = "ps5-install-hello")]
    Hello(Target),
    /// Nạp daemon cài gói lên PS5
    #[command(name = "ps5-install-load")]
    Load {
        #[command(flatten)]
        target: Target,
        /// Tắt bản đang chạy rồi nạp lại
        #[arg(long)]
        reload: bool,
    },
    /// Tắt daemon cài gói trên PS5
    #[command(name = "ps5-install-stop")]
    Stop(Target),
}

#[derive(Args)]
pub struct Target {
    /// IP của PS5 (hoặc biến môi trường `PS5_HOST`)
    #[arg(long, default_value_t = default_host())]
    pub host: String,
}

#[derive(Args)]
pub struct Install {
    /// File .pkg trên PC, cài lần lượt từng file
    #[arg(required_unless_present = "path")]
    packages: Vec<PathBuf>,
    #[command(flatten)]
    target: Target,
    /// Đẩy gói lên ổ PS5 bằng FTP rồi mới cài, thay vì để PS5 tự kéo
    #[arg(long)]
    ftp: bool,
    /// Cài gói đã nằm sẵn trên PS5
    #[arg(long, conflicts_with = "packages")]
    path: Option<String>,
    /// IP của PC mà PS5 nhìn thấy; bỏ trống = tự tìm
    #[arg(long)]
    pc_ip: Option<String>,
    /// Cổng HTTP trên PC (phải mở trong Windows Firewall)
    #[arg(long, default_value_t = DEFAULT_HTTP_PORT)]
    port: u16,
    #[arg(long, default_value_t = ftp::DEFAULT_PORT)]
    ftp_port: u16,
    /// Tên hiện trên PS5
    #[arg(long)]
    name: Option<String>,
    /// Cài cả khi game đang được mount từ image
    #[arg(long)]
    force: bool,
    /// Nạp lại daemon trước khi cài
    #[arg(long)]
    reload: bool,
}

fn default_host() -> String {
    std::env::var("PS5_HOST").ok().filter(|h| !h.is_empty()).unwrap_or_else(|| "192.168.1.2".to_owned())
}

fn log(message: &str) {
    println!("LOG {message}");
}

fn progress_printer() -> impl Fn(Progress) {
    let last = RefCell::new(None::<(Phase, f64)>);
    move |p| {
        if p.phase == Phase::Verify {
            println!("VERIFY {}", p.detail);
            return;
        }
        let percent = p.percent();
        let due = last.borrow().is_none_or(|(phase, at)| phase != p.phase || percent >= at + 5.0 || (percent >= 100.0 && at < 100.0));
        if due {
            println!("PROGRESS {percent:.1}% | {:.1} MB/s | {:?} | {}", p.bytes_per_second / f64::from(1 << 20), p.phase, p.detail);
            *last.borrow_mut() = Some((p.phase, percent));
        }
    }
}

pub fn run(command: Command, cancel: &CancelToken) -> Result<()> {
    let on_progress = progress_printer();
    let ctx = Ctx { cancel, on_progress: &on_progress, on_log: &log };
    match command {
        Command::Hello(t) => {
            let hello = install::hello(&Options::new(t.host), cancel)?.ok_or_else(|| Error::invalid("daemon chưa chạy (cổng 9115)"))?;
            println!("{}", hello.0);
            Ok(())
        }
        Command::Load { target, reload } => {
            let hello = install::load_daemon(&Options { reload_daemon: reload, ..Options::new(target.host) }, ctx)?;
            println!("{}", hello.0);
            Ok(())
        }
        Command::Stop(t) => {
            println!("{}", install::stop_daemon(&Options::new(t.host), cancel)?);
            Ok(())
        }
        Command::Install(a) => install_all(a, ctx),
    }
}

fn install_all(a: Install, ctx: Ctx<'_>) -> Result<()> {
    let options = Options {
        mode: if a.ftp { Mode::Ftp } else { Mode::Http },
        ftp_port: a.ftp_port,
        http_port: a.port,
        pc_ip: a.pc_ip,
        name: a.name,
        force: a.force,
        reload_daemon: a.reload,
        ..Options::new(a.target.host)
    };
    let mut unconfirmed = 0;
    let runs = a.path.iter().map(|p| (Path::new(p), true)).chain(a.packages.iter().map(|p| (p.as_path(), false)));
    for (package, on_console) in runs {
        let result = if on_console { install::install_remote(&package.to_string_lossy(), &options, ctx) } else { install::install(package, &options, ctx) };
        match result {
            Ok(r) => {
                let ok = r.installed_path.is_some();
                unconfirmed += usize::from(!ok);
                let id = r.package.map(|p| p.content_id).unwrap_or_default();
                println!("RESULT {} | {id} | {} | {}s", if ok { "OK" } else { "?" }, r.note, r.elapsed.as_secs());
            }
            Err(e) if e.is_cancelled() => {
                println!("CANCELLED {} | nếu mục Tải xuống trên PS5 còn gói này, xoá nó trên máy.", package.display());
                return Err(e);
            }
            // Gói này hỏng vẫn cài tiếp các gói sau.
            Err(e) => {
                unconfirmed += 1;
                println!("FAILED {} | {e}", package.display());
            }
        }
    }
    if unconfirmed == 0 { Ok(()) } else { Err(Error::invalid(format!("{unconfirmed}/{} gói chưa cài xong.", a.packages.len()))) }
}
