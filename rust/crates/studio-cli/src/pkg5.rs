//! Các lệnh `ps5-*` về gói: đóng thư mục game thành FPKG bằng SDK Sony. Chỗ nào nhận gói cũng nhận `ps5:/user/app/…/app.pkg`
//! để đọc thẳng trên máy.

use std::{
    path::{Path, PathBuf},
    sync::atomic::Ordering,
};

use clap::{Args, Subcommand};
use studio_core::{
    Error, Result,
    job::CancelToken,
    ps5::{
        fpkg::{self, BuildOptions, DlcId, Kind, ParamEdit, Toolkit},
        image::Strategy,
        pkg::Package,
    },
    text::format_size,
};

use crate::{
    console::{self, Extract, List, Verify},
    ftp::Link,
};

#[derive(Subcommand)]
pub enum Command {
    /// Đóng thư mục game PS5 thành FPKG bằng SDK Sony
    #[command(name = "ps5-build")]
    Build(Box<Build>),
    /// Đóng từng DLC trong dlc_emu.ini của game thành một gói
    #[command(name = "ps5-dlc-build")]
    Dlcs(Dlcs),
    /// Xem gói FPKG: mã, phiên bản, danh sách tệp
    #[command(name = "ps5-pkg-list")]
    List(Reach<List>),
    /// Xả tệp trong gói FPKG ra thư mục
    #[command(name = "ps5-pkg-extract")]
    Extract(Reach<Extract>),
    /// Kiểm tra gói FPKG
    #[command(name = "ps5-pkg-verify")]
    Verify(Reach<Verify>),
}

/// Một lệnh đọc gói, kèm chỗ tìm PS5 khi gói nằm trên máy.
#[derive(Args)]
pub struct Reach<T: Args> {
    #[command(flatten)]
    what: T,
    #[command(flatten)]
    link: Link,
}

impl<T: Args> Reach<T> {
    fn open(&self, package: &Path, passcode: &str, cancel: &CancelToken) -> Result<Package> {
        match package.to_str().and_then(|p| p.strip_prefix("ps5:")) {
            Some(path) => Package::open_remote(self.link.server(), path, passcode, cancel),
            None => Package::open_with(package, passcode),
        }
    }
}

fn toolkit(given: Option<&Path>) -> Result<Toolkit> {
    given.map_or_else(studio_tools::sony_sdk, Toolkit::open)
}

#[derive(Args)]
pub struct Dlcs {
    /// Thư mục game có dlc_emu.ini
    game: PathBuf,
    #[arg(short, long)]
    output: PathBuf,
    #[arg(long, env = "PSVIETHOA_SONY_SDK")]
    sdk: Option<PathBuf>,
    #[arg(long)]
    overwrite: bool,
}

#[derive(Args)]
#[expect(clippy::struct_excessive_bools, reason = "cờ dòng lệnh")]
pub struct Build {
    /// Thư mục game, ảnh .exfat / .ffpfsc / .ffpkg, hoặc dự án .gp5
    source: PathBuf,
    /// Cách đọc khi nguồn là ảnh: auto, mount (ổ ảo Dokan) hoặc extract (giải ra thư mục tạm)
    #[arg(long, default_value = "auto", value_parser = ["auto", "mount", "extract"])]
    image: String,
    #[arg(short, long)]
    output: PathBuf,
    /// Thư mục tạm; mặc định nằm trong thư mục xuất
    #[arg(long)]
    temp: Option<PathBuf>,
    /// Thư mục sony-sdk (có toolchain\prospero-pub-cmd.exe); mặc định dùng bản có sẵn trong chương trình
    #[arg(long, env = "PSVIETHOA_SONY_SDK")]
    sdk: Option<PathBuf>,
    /// Nguồn là một DLC có dữ liệu
    #[arg(long)]
    dlc: bool,
    /// Content ID của DLC khi nguồn không có param.json
    #[arg(long, requires = "dlc")]
    content_id: Option<String>,
    /// Mức nén -4 đến 9
    #[arg(short, long, default_value_t = fpkg::DEFAULT_LEVEL, allow_negative_numbers = true)]
    level: i8,
    /// Số nhân CPU, 0 là tất cả
    #[arg(short = 'j', long, default_value_t = 0)]
    cores: usize,
    #[arg(long, default_value_t = 100)]
    chunks: usize,
    /// Chia chunk PlayGo theo các ngôn ngữ này thay cho bảng gốc, ví dụ en-US,vi-VN
    #[arg(long, value_delimiter = ',', value_parser = clap::builder::PossibleValuesParser::new(fpkg::LANGUAGES))]
    languages: Vec<String>,
    /// Ép phiên bản SDK, ví dụ 9.00; phải khớp eboot.bin
    #[arg(long, value_parser = |s: &str| fpkg::parse_sdk(s).ok_or("ghi dạng 9.00"))]
    sdk_version: Option<u64>,
    #[arg(long)]
    passcode: Option<String>,
    /// Đổi tên game trong gói
    #[arg(long)]
    title: Option<String>,
    /// Đổi phiên bản, ví dụ 01.050.000
    #[arg(long)]
    version: Option<String>,
    /// Không hạ firmware tối thiểu
    #[arg(long)]
    keep_fw: bool,
    /// Không đóng bộ giả lập DLC vào gói
    #[arg(long)]
    no_dlc_emu: bool,
    /// Đóng cả thư mục thừa của máy dump
    #[arg(long)]
    keep_leftovers: bool,
    /// Giữ chỉ mục và module của bộ giả lập AMPR
    #[arg(long)]
    keep_ampr: bool,
    /// Không đưa thư mục rỗng của nguồn vào gói
    #[arg(long)]
    drop_empty_dirs: bool,
    /// Game không còn bảng PlayGo: chỉ một chunk
    #[arg(long)]
    no_playgo_fallback: bool,
    /// Không thêm tệp giữ chỗ vào chunk rỗng
    #[arg(long)]
    no_chunk_fill: bool,
    /// Không mở trước tệp nguồn cho trình diệt virus
    #[arg(long)]
    no_prescan: bool,
    /// Giữ versionFileUri của param.json
    #[arg(long)]
    keep_version_uri: bool,
    /// Đặt attribute3 về 0: mất cờ PS5 Pro, 120 Hz, VRR
    #[arg(long)]
    clear_attribute3: bool,
    /// Đổi Content ID của game
    #[arg(long, conflicts_with = "dlc")]
    new_content_id: Option<String>,
    /// Khôi phục sce_sys bị mất hoặc hỏng từ máy chủ của Sony, theo versionFileUri của game
    #[arg(long)]
    restore_metadata: bool,
    /// Như trên, nhưng lấy từ địa chỉ này: XML phiên bản, manifest hoặc *_sc.pkg của đúng phiên bản
    #[arg(long, value_name = "URL")]
    metadata_url: Option<String>,
    /// Giữ dự án GP5 và tệp trung gian
    #[arg(long)]
    keep_work: bool,
    #[arg(long)]
    overwrite: bool,
}

pub fn run(command: Command, cancel: &CancelToken) -> Result<()> {
    match command {
        Command::Build(b) => build(*b, cancel),
        Command::Dlcs(d) => dlcs(d, cancel),
        Command::List(r) => {
            let p = r.open(&r.what.package, &r.what.passcode, cancel)?;
            println!("{}  {} tệp, {} trong gói {}", p.content_id(), p.files.len(), format_size(p.unpacked_size()), format_size(p.size()));
            console::files(&p.files);
            Ok(())
        }
        Command::Extract(r) => {
            let e = &r.what;
            let p = r.open(&e.package, &e.passcode, cancel)?;
            console::extracted(console::with(cancel, |ctx| p.extract(&e.output, e.threads, |path| e.wants(path), ctx))?);
            Ok(())
        }
        Command::Verify(r) => {
            let v = &r.what;
            let p = r.open(&v.package, &v.passcode, cancel)?;
            console::report(&console::with(cancel, |ctx| p.verify(v.full, v.threads, ctx))?)
        }
    }
}

fn build(b: Build, cancel: &CancelToken) -> Result<()> {
    let kit = toolkit(b.sdk.as_deref())?;
    let mut options = BuildOptions::new(if b.dlc { Kind::Dlc } else { Kind::Game }, b.source, b.output);
    options.temp = b.temp;
    options.image = match b.image.as_str() {
        "mount" => Strategy::Mount,
        "extract" => Strategy::Extract,
        _ => Strategy::Auto,
    };
    options.level = b.level;
    options.cores.store(b.cores, Ordering::Relaxed);
    options.chunks = b.chunks;
    options.languages = b.languages;
    options.dlc = b.content_id.map(|content_id| DlcId { content_id, title: b.title.clone().unwrap_or_default() });
    options.edit = ParamEdit {
        content_id: b.new_content_id,
        keep_version_uri: b.keep_version_uri,
        clear_attribute3: b.clear_attribute3,
        keep_required_fw: b.keep_fw,
        content_version: b.version,
        title: b.title,
        sdk_version: b.sdk_version,
    };
    options.keep_dlc_emulator = !b.no_dlc_emu;
    options.drop_leftovers = !b.keep_leftovers;
    options.drop_ampr = !b.keep_ampr;
    options.keep_empty_dirs = !b.drop_empty_dirs;
    options.playgo_fallback = !b.no_playgo_fallback;
    options.fill_chunks = !b.no_chunk_fill;
    options.prescan = !b.no_prescan;
    options.restore = b.metadata_url.or_else(|| b.restore_metadata.then(String::new));
    options.keep_work = b.keep_work;
    options.overwrite = b.overwrite;
    if let Some(passcode) = b.passcode {
        options.passcode = passcode;
    }
    console::built(&console::with(cancel, |ctx| fpkg::build(&kit, &options, ctx))?);
    Ok(())
}

fn dlcs(d: Dlcs, cancel: &CancelToken) -> Result<()> {
    let kit = toolkit(d.sdk.as_deref())?;
    let mut options = BuildOptions::new(Kind::Dlc, d.game, d.output);
    options.overwrite = d.overwrite;
    let results = console::with(cancel, |ctx| fpkg::build_dlcs(&kit, &options, ctx))?;
    let mut failed = 0;
    for (id, result) in &results {
        match result {
            Ok(built) => println!("{id}: {} ({})", built.package.display(), format_size(built.size)),
            Err(e) => {
                failed += 1;
                println!("{id}: LỖI {e}");
            }
        }
    }
    if failed == 0 { Ok(()) } else { Err(Error::invalid(format!("{failed} / {} DLC không đóng được.", results.len()))) }
}
