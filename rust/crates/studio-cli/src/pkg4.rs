//! Các lệnh `ps4-*` về gói.

use std::path::PathBuf;

use clap::{Args, Subcommand, ValueEnum};
use studio_core::{
    Result,
    job::CancelToken,
    ps4::{
        build::{self, BuildOptions, Engine, Kind},
        pkg::{DEFAULT_PASSCODE, Package},
    },
    text::format_size,
};

use crate::console::{self, Extract, List, Verify};

#[derive(Subcommand)]
pub enum Command {
    /// Đóng FPKG PS4: game, update, DLC, hoặc gộp base với update
    #[command(name = "ps4-build")]
    Build(Build),
    /// Xem gói PS4: mã, phiên bản, danh sách tệp
    #[command(name = "ps4-pkg-list")]
    List(List),
    /// Xả tệp trong gói PS4 ra thư mục
    #[command(name = "ps4-pkg-extract")]
    Extract(Extract),
    /// Kiểm tra gói PS4
    #[command(name = "ps4-pkg-verify")]
    Verify(Verify),
}

#[derive(Clone, Copy, ValueEnum)]
enum Mode {
    Game,
    Update,
    Merge,
    Dlc,
}

#[derive(Args)]
pub struct Build {
    /// Thư mục game, update hoặc DLC; khi gộp thì là update (thư mục hoặc .pkg)
    source: PathBuf,
    #[arg(short, long)]
    output: PathBuf,
    #[arg(short, long, value_enum, default_value = "game")]
    kind: Mode,
    /// Base cho update và gộp: thư mục hoặc .pkg
    #[arg(short, long)]
    base: Option<PathBuf>,
    /// Đóng bằng orbis-pub-cmd gốc của Sony thay cho lõi tự viết (chậm hơn, gói như nhau)
    #[arg(long)]
    sony: bool,
    /// Như --sony, nhưng dùng orbis-pub-cmd.exe trong thư mục này
    #[arg(long)]
    engine: Option<PathBuf>,
    /// Thư mục tạm; mặc định nằm trong thư mục xuất
    #[arg(long)]
    temp: Option<PathBuf>,
    #[arg(long, default_value = DEFAULT_PASSCODE)]
    passcode: String,
    /// Passcode của gói nguồn
    #[arg(long, default_value = DEFAULT_PASSCODE)]
    source_passcode: String,
    /// Phiên bản, ví dụ 01.05
    #[arg(long)]
    version: Option<String>,
    /// param.sfo dùng thay bản của nguồn
    #[arg(long)]
    sfo: Option<PathBuf>,
    /// Khoá quyền của DLC, 32 ký tự hex
    #[arg(long)]
    entitlement_key: Option<String>,
    /// Tính đủ mã băm (chậm hơn)
    #[arg(long)]
    full_digest: bool,
    /// Giữ tệp trung gian
    #[arg(long)]
    keep_work: bool,
    #[arg(long)]
    overwrite: bool,
}

fn build(b: Build, cancel: &CancelToken) -> Result<()> {
    let kind = match b.kind {
        Mode::Game => Kind::Game,
        Mode::Update => Kind::Update,
        Mode::Merge => Kind::Merge,
        Mode::Dlc => Kind::Dlc,
    };
    let options = BuildOptions {
        base: b.base,
        temp: b.temp,
        passcode: b.passcode,
        source_passcode: b.source_passcode,
        version: b.version,
        sfo: b.sfo,
        entitlement_key: b.entitlement_key,
        full_digest: b.full_digest,
        keep_work: b.keep_work,
        overwrite: b.overwrite,
        ..BuildOptions::new(kind, b.source, b.output)
    };
    let sony = match b.engine {
        Some(dir) => Some(Engine::open(&dir)?),
        None => b.sony.then(studio_tools::ps4_engine).transpose()?,
    };
    console::built(&console::with(cancel, |ctx| build::build(sony.as_ref(), &options, ctx))?);
    Ok(())
}

pub fn run(command: Command, cancel: &CancelToken) -> Result<()> {
    match command {
        Command::Build(b) => build(b, cancel),
        Command::List(l) => {
            let p = Package::open_with(&l.package, &l.passcode)?;
            println!(
                "{}  {} {} {}  {} tệp, {} trong gói {}",
                p.content_id(),
                p.sfo.text("TITLE"),
                p.sfo.text("CATEGORY"),
                p.sfo.get("APP_VER").unwrap_or_else(|| p.sfo.text("VERSION")),
                p.files.len(),
                format_size(p.unpacked_size()),
                format_size(p.size())
            );
            console::files(&p.files);
            Ok(())
        }
        Command::Extract(e) => {
            let p = Package::open_with(&e.package, &e.passcode)?;
            console::extracted(console::with(cancel, |ctx| build::unpack(&p, &e.package, &e.output, e.threads, |path| e.wants(path), ctx))?);
            Ok(())
        }
        Command::Verify(v) => {
            let p = Package::open_with(&v.package, &v.passcode)?;
            console::report(&console::with(cancel, |ctx| p.verify(v.full, v.threads, ctx))?)
        }
    }
}
