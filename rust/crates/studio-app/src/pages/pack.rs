//! Một gói PS4 hoặc PS5, trên máy này hay trên PS5: mở, tóm tắt, và các việc chạy với nó.

use std::{
    collections::HashSet,
    fs::File,
    io::Read as _,
    path::{Path, PathBuf},
    process::Command,
    sync::Arc,
    time::Instant,
};

use studio_core::{
    Error, Result,
    fsutil::safe_join,
    job::{CancelToken, JobCtx},
    net::ftp::{self, Server},
    ps4,
    ps5::{
        self,
        pkg::{Areas, Content, PackageFile, Report},
    },
    text::{format_size, group_digits},
};

use super::summary::{Summary, decode_png};
use crate::{
    cx::Shared,
    jobs::{Done, Job, Lane},
    kit,
    place::game_folder,
    settings,
};

#[derive(Clone)]
pub enum Origin {
    Local(PathBuf),
    Console(Server, String),
}

impl Origin {
    pub fn name(&self) -> String {
        match self {
            Self::Local(path) => kit::file_name(path),
            Self::Console(_, path) => ftp::file_name(path).to_owned(),
        }
    }

    fn lane(&self) -> Lane {
        if matches!(self, Self::Local(_)) { Lane::Disk } else { Lane::Console }
    }

    /// Tên thư mục khi gói không ghi tên game.
    fn fallback(&self) -> String {
        let name = self.name();
        match self {
            // Trên máy gói nào cũng tên app.pkg: lấy tên thư mục chứa nó.
            Self::Console(_, path) => ftp::file_name(ftp::parent(path)).to_owned(),
            Self::Local(_) => name.strip_suffix(".pkg").unwrap_or(&name).to_owned(),
        }
    }
}

pub enum Package {
    Ps4(Box<ps4::pkg::Package>, PathBuf),
    Ps5(Box<ps5::pkg::Package>),
}

/// Dấu CNT ở đầu tệp và loại nội dung của PS4. Mảnh metadata của PS5 cũng bắt đầu bằng CNT.
fn is_ps4(path: &Path) -> Result<bool> {
    let io = |source| Error::Io { what: path.display().to_string(), source };
    let mut head = [0; 0x78];
    File::open(path).map_err(io)?.read_exact(&mut head).map_err(|_| Error::invalid("Đây không phải gói .pkg (tệp quá ngắn)."))?;
    Ok(head[..4] == *b"\x7FCNT" && head[0x74..0x78] < [0, 0, 0, 0x20][..])
}

/// Những phần sẽ xả. `tree`: `None` là không xả cây game, `Some(None)` là mọi tệp.
#[derive(Clone, Default)]
pub struct Plan {
    pub tree: Option<Option<Arc<HashSet<String>>>>,
    pub outer: bool,
    pub metadata: bool,
    pub supplement: bool,
}

impl Package {
    pub fn open(origin: &Origin, passcode: &str, cancel: &CancelToken) -> Result<Self> {
        match origin {
            Origin::Local(path) if is_ps4(path)? => Ok(Self::Ps4(Box::new(ps4::pkg::Package::open_with(path, passcode)?), path.clone())),
            Origin::Local(path) => Ok(Self::Ps5(Box::new(ps5::pkg::Package::open_with(path, passcode)?))),
            Origin::Console(server, path) => Ok(Self::Ps5(Box::new(ps5::pkg::Package::open_remote(server.clone(), path, passcode, cancel)?))),
        }
    }

    pub fn files(&self) -> &[PackageFile] {
        match self {
            Self::Ps4(p, _) => &p.files,
            Self::Ps5(p) => &p.files,
        }
    }

    pub fn dirs(&self) -> &[String] {
        match self {
            Self::Ps4(p, _) => &p.dirs,
            Self::Ps5(p) => &p.dirs,
        }
    }

    fn params(&self) -> Vec<(String, String)> {
        match self {
            Self::Ps4(p, _) => p.sfo.entries.iter().map(|e| (e.key.clone(), p.sfo.text(&e.key))).collect(),
            Self::Ps5(p) => p.param().and_then(|raw| ps5::fpkg::param_rows(&raw)).unwrap_or_default(),
        }
    }

    fn read(&self, path: &str) -> Option<Vec<u8>> {
        self.read_start(path, usize::MAX).ok()
    }

    pub fn read_start(&self, path: &str, limit: usize) -> Result<Vec<u8>> {
        let file = self.files().iter().find(|f| f.path == path).ok_or_else(|| Error::invalid("Tệp này không còn trong gói."))?;
        match self {
            Self::Ps4(p, _) => p.read_start(file, limit),
            Self::Ps5(p) => p.read_start(file, limit),
        }
    }

    fn extract(&self, out: &Path, wanted: impl Fn(&str) -> bool, ctx: JobCtx) -> Result<(usize, u64)> {
        match self {
            Self::Ps4(p, from) => ps4::build::unpack(p, from, out, 0, wanted, ctx),
            Self::Ps5(p) => p.extract(out, 0, wanted, ctx),
        }
    }

    fn verify(&self, full: bool, ctx: JobCtx) -> Result<Report> {
        match self {
            Self::Ps4(p, _) => p.verify(full, 0, ctx),
            Self::Ps5(p) => p.verify(full, 0, ctx),
        }
    }

    fn run(&self, plan: &Plan, out: &Path, ctx: JobCtx) -> Result<Vec<String>> {
        let mut done = Vec::new();
        if let Some(picked) = &plan.tree {
            ctx.log("Bắt đầu: cây thư mục game");
            let (files, bytes) = self.extract(out, |path| picked.as_ref().is_none_or(|w| w.contains(path)), ctx)?;
            done.push(format!("{} tệp ({})", group_digits(files as u64), format_size(bytes)));
        }
        let Self::Ps5(package) = self else { return Ok(done) };
        if plan.outer {
            ctx.log("Bắt đầu: lớp ngoài (outer PFS)");
            done.push(format!("{} tệp lớp ngoài", package.export_outer(&out.join("outer"), ctx)?));
        }
        if plan.metadata {
            ctx.log("Bắt đầu: mục CNT");
            done.push(format!("{} mục CNT", package.export_metadata(&out.join("cnt"), ctx)?));
        }
        if plan.supplement {
            ctx.log("Bắt đầu: gói SI");
            done.push(format!("{} mục SI", package.export_supplement(&out.join("si"), ctx)?));
        }
        Ok(done)
    }
}

/// Mọi điều trang cần về gói đang mở, đọc một lần ngoài luồng vẽ.
pub struct Opened {
    pub origin: Origin,
    pub passcode: String,
    pub ps5: bool,
    pub dlc: bool,
    pub blocked: Option<&'static str>,
    pub areas: Option<Areas>,
    /// Các dòng mô tả gói.
    pub general: Vec<(&'static str, String)>,
    /// Các khoá của param.json hoặc param.sfo.
    pub params: Vec<(String, String)>,
    /// "Tên game PPSA00000".
    pub folder: String,
    pub bytes: u64,
    /// Gói trên máy này giữ mở để xem trước cho nhanh; trên PS5 thì mở lại mỗi lần, không chiếm kết nối.
    pub held: Option<Arc<Package>>,
}

impl Opened {
    pub fn read(origin: Origin, passcode: String) -> Result<(Summary, Self, Arc<Package>)> {
        let package = Arc::new(Package::open(&origin, &passcode, &CancelToken::new())?);
        let mut facts = Vec::new();
        let mut chip = |name, value: String| facts.push((name, value));
        let (title, title_id, general, dlc);
        match package.as_ref() {
            Package::Ps4(p, _) => {
                let kind = match p.sfo.text("CATEGORY").as_str() {
                    "gd" | "gda" => "Game PS4",
                    "gp" => "Update PS4",
                    "ac" => "DLC PS4",
                    _ => "Gói PS4",
                };
                chip("Content ID", p.content_id().to_owned());
                chip("", kind.to_owned());
                chip("Phiên bản", p.sfo.get("APP_VER").unwrap_or_else(|| p.sfo.text("VERSION")));
                (title, title_id, dlc) = (p.sfo.text("TITLE"), p.sfo.text("TITLE_ID"), false);
                general = vec![("Loại gói", kind.to_owned()), ("Dung lượng", format!("{} ({} byte)", format_size(p.size()), group_digits(p.size())))];
            }
            Package::Ps5(p) => {
                let areas = p.areas();
                chip("Content ID", p.content_id().to_owned());
                chip("", if areas.outer == 0 { "Chỉ metadata" } else { "FIH debug" }.to_owned());
                if areas.outer > 0 {
                    chip("", if p.encrypted() { "AES-XTS" } else { "PLAINTEXT_NOAUTH" }.to_owned());
                }
                let info = p.param().ok().and_then(|raw| ps5::fpkg::read_app_info(&raw).ok());
                if let Some(info) = &info {
                    chip("Phiên bản", info.version.to_string());
                    if let Some(sdk) = &info.sdk {
                        chip("SDK", format!("{sdk} · cần firmware {}", info.firmware.as_deref().unwrap_or("?")));
                    }
                }
                dlc = p.content() == Content::Dlc;
                chip("", if dlc { "DLC có dữ liệu" } else { "Trò chơi / ứng dụng" }.to_owned());
                title = info.map(|i| i.title).unwrap_or_default();
                title_id = p.content_id().get(7..16).unwrap_or_default().to_owned();
                general = p.describe()?;
            }
        }
        let bytes = package.files().iter().map(|f| f.size).sum();
        chip("Bên trong", format!("{} tệp · {}", group_digits(package.files().len() as u64), format_size(bytes)));
        let icon = package.read("sce_sys/icon0.png").and_then(|raw| decode_png(&raw));
        let folder = Some(game_folder(&title, &title_id)).filter(|f| !f.is_empty()).unwrap_or_else(|| origin.fallback());
        let title = if title.is_empty() { origin.fallback() } else { title };
        let (blocked, areas) = match package.as_ref() {
            Package::Ps4(..) => (None, None),
            Package::Ps5(p) => (p.blocked(), Some(p.areas())),
        };
        let held = matches!(origin, Origin::Local(_)).then(|| Arc::clone(&package));
        let opened = Self { ps5: areas.is_some(), params: package.params(), origin, passcode, dlc, blocked, areas, general, folder, bytes, held };
        Ok((Summary { title, icon, facts, warnings: Vec::new() }, opened, package))
    }

    /// Mở lại gói cho một việc: huỷ và lỗi mạng gắn đúng với việc đó.
    fn opener(&self) -> impl Fn(&CancelToken) -> Result<Arc<Package>> + Send + Sync + 'static {
        let (origin, passcode, held) = (self.origin.clone(), self.passcode.clone(), self.held.clone());
        move |cancel| held.clone().map_or_else(|| Ok(Arc::new(Package::open(&origin, &passcode, cancel)?)), Ok)
    }

    /// Phần đầu của một tệp, đọc ở luồng khác.
    pub fn reader(&self, path: String, limit: usize) -> impl FnOnce() -> Result<Vec<u8>> + Send + 'static {
        let open = self.opener();
        move || open(&CancelToken::new())?.read_start(&path, limit)
    }

    pub fn extract(&self, s: &mut Shared, plan: Plan, out: PathBuf) -> Arc<Job> {
        let open = self.opener();
        s.start("Giải nén gói", self.folder.clone(), self.origin.lane(), move |ctx| unpack(&*open(ctx.cancel)?, &plan, &out, ctx))
    }

    /// Như [`Self::extract`] nhưng để dành, chạy khi người dùng đồng ý ghi đè.
    pub fn deferred(&self, plan: Plan, out: PathBuf) -> impl FnOnce(&mut Shared) + 'static {
        let open = self.opener();
        let (folder, lane) = (self.folder.clone(), self.origin.lane());
        move |s| {
            s.start("Giải nén gói", folder, lane, move |ctx| unpack(&*open(ctx.cancel)?, &plan, &out, ctx));
        }
    }

    /// Xả một tệp ra chỗ tạm rồi mở bằng chương trình mặc định của máy.
    pub fn peek(&self, s: &mut Shared, path: String) {
        if !viewable(&path) {
            return s.fail("Không mở thẳng loại tệp này. Tích chọn rồi bấm Trích xuất.");
        }
        let open = self.opener();
        s.start("Mở thử tệp", path.clone(), self.origin.lane(), move |ctx| {
            let out = settings::folder().join("xem-thu");
            open(ctx.cancel)?.extract(&out, |p| p == path, ctx)?;
            let file = safe_join(&out, &path)?;
            Command::new("explorer.exe").arg(&file).spawn().map_err(|source| Error::Io { what: file.display().to_string(), source })?;
            Ok(Done::at("Đã mở tệp", file))
        });
    }

    pub fn verify(&self, s: &mut Shared, full: bool) -> Arc<Job> {
        let open = self.opener();
        s.start(if full { "Kiểm tra đầy đủ" } else { "Kiểm tra nhanh" }, self.origin.name(), self.origin.lane(), move |ctx| {
            let report = open(ctx.cancel)?.verify(full, ctx)?;
            for line in &report.passed {
                ctx.log(format!("Đạt: {line}"));
            }
            for line in &report.failed {
                ctx.log(format!("[!] {line}"));
            }
            if report.ok() {
                Ok(Done::new(if full {
                    "Gói nguyên vẹn, mọi khối khớp mã băm."
                } else {
                    "Phần đầu và bảng mục đều đúng. Muốn chắc từng khối thì chọn Kiểm tra đầy đủ."
                }))
            } else {
                Err(Error::corrupt(format!("Gói có {} chỗ sai, xem nhật ký. Chỗ đầu: {}", report.failed.len(), report.failed[0])))
            }
        })
    }

    /// Mẫu DLC vào thư mục trống cạnh gói.
    pub fn dlc_template(&self, s: &mut Shared) {
        let Origin::Local(path) = &self.origin else { return };
        let base = format!("{}-dlc-template", path.with_extension("").display());
        let taken = |p: &Path| std::fs::read_dir(p).is_ok_and(|mut d| d.next().is_some());
        let out = (1..).map(|i| PathBuf::from(if i == 1 { base.clone() } else { format!("{base} ({i})") })).find(|p| !taken(p)).unwrap_or_default();
        let open = self.opener();
        s.start("Xuất mẫu DLC", self.folder.clone(), Lane::Disk, move |ctx| {
            let Package::Ps5(package) = &*open(ctx.cancel)? else { return Err(Error::invalid("Chỉ xuất được mẫu từ gói DLC PS5.")) };
            let project = package.export_dlc_template(&out)?;
            Ok(Done::at(format!("Đã xuất mẫu DLC, dự án {}", kit::file_name(&project)), &out))
        });
    }
}

/// Chỉ ảnh, chữ và âm thanh: không mở thứ chạy được lấy từ trong gói.
fn viewable(path: &str) -> bool {
    const KINDS: [&str; 14] = ["png", "jpg", "jpeg", "dds", "bmp", "json", "xml", "txt", "ini", "cfg", "csv", "log", "wav", "mp4"];
    Path::new(path).extension().is_some_and(|e| KINDS.iter().any(|k| e.eq_ignore_ascii_case(k)))
}

fn unpack(package: &Package, plan: &Plan, out: &Path, ctx: JobCtx) -> Result<Done> {
    let begun = Instant::now();
    ctx.log(format!("Trích vào {}", out.display()));
    let parts = package.run(plan, out, ctx)?;
    Ok(Done::at(format!("Đã trích {} sau {}", parts.join(" + "), kit::duration(begun.elapsed())), out))
}
