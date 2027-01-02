//! Đóng FPKG PS4: game, update, gộp base với update, DLC. Thư mục và gói nguồn chỉ được đọc.

use std::{
    collections::HashMap,
    fs,
    path::{Path, PathBuf},
    time::Instant,
};

pub use super::engine::Engine;
use super::{
    engine::Job,
    gp4::{Playgo, Project},
    native::{self, Kind as NativeKind, SourceFile, playgo::PlayGo},
    pkg::{self, Package},
    sfo::Sfo,
    source::{Files, Folder, KEYSTONE, PARAM_SFO},
};
pub use crate::package::work::Built;
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{free_space, full_path, is_inside},
    job::JobCtx,
    package::{
        alias::Aliases,
        work::{WorkDir, warm_up},
    },
    text::{fold_case, format_size},
};

const CREDIT_NAME: &str = "PSVIETHOA.COM.txt";
const CREDIT: &str = "Bản quyền Việt hóa: Ngô Phi Phương x PSVIETHOA.COM\r\nhttps://psviethoa.com/\r\n";
const FIRST_VERSION: &str = "01.00";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Kind {
    Game,
    /// Update cài đè lên một base.
    Update,
    /// Gộp base và update thành một gói game đầy đủ.
    Merge,
    Dlc,
}

#[derive(Debug, Clone)]
pub struct BuildOptions {
    pub kind: Kind,
    /// Thư mục game, update hoặc DLC. Khi gộp thì đây là update, nhận cả `.pkg`.
    pub source: PathBuf,
    /// Base cho [`Kind::Update`] và [`Kind::Merge`]: thư mục hoặc `.pkg`.
    pub base: Option<PathBuf>,
    pub output: PathBuf,
    /// Mặc định: ngay trong thư mục xuất.
    pub temp: Option<PathBuf>,
    pub passcode: String,
    /// Passcode của các gói nguồn; gói fake không cần đúng cũng mở được.
    pub source_passcode: String,
    /// Mặc định lấy trong param.sfo.
    pub version: Option<String>,
    /// param.sfo thay cho bản của nguồn.
    pub sfo: Option<PathBuf>,
    /// Khoá quyền của DLC, 32 ký tự hex; bỏ trống thì tự tìm cạnh nguồn.
    pub entitlement_key: Option<String>,
    /// Tính đủ mã băm: chậm hơn, chỉ cần khi muốn `img_verify` đạt.
    pub full_digest: bool,
    pub keep_work: bool,
    pub overwrite: bool,
}

impl BuildOptions {
    #[must_use]
    pub fn new(kind: Kind, source: PathBuf, output: PathBuf) -> Self {
        Self {
            kind,
            source,
            base: None,
            output,
            temp: None,
            passcode: pkg::DEFAULT_PASSCODE.to_owned(),
            source_passcode: pkg::DEFAULT_PASSCODE.to_owned(),
            version: None,
            sfo: None,
            entitlement_key: None,
            full_digest: false,
            keep_work: false,
            overwrite: false,
        }
    }
}

/// "1.3" sai, "1.03" và "01.03" đúng.
#[must_use]
pub fn normal_version(text: &str) -> Option<String> {
    let (major, minor) = text.trim().split_once('.')?;
    let digits = |s: &str| s.bytes().all(|b| b.is_ascii_digit());
    ((1..=2).contains(&major.len()) && minor.len() == 2 && digits(major) && digits(minor)).then(|| format!("{major:0>2}.{minor}"))
}

fn version_of(sfo: &Sfo, key: &str) -> Result<String> {
    normal_version(&sfo.text(key)).ok_or_else(|| Error::invalid(format!("param.sfo có {key} không hợp lệ: {:?}.", sfo.text(key))))
}

/// Dạng `UP0002-CUSA05969_00-CODWWIITHEGAME01`.
fn is_content_id(id: &str) -> bool {
    id.len() == 36
        && id.bytes().enumerate().all(|(i, c)| match i {
            6 | 19 => c == b'-',
            16 => c == b'_',
            0 | 1 => c.is_ascii_uppercase(),
            2..=5 | 17 | 18 => c.is_ascii_digit(),
            _ => c.is_ascii_uppercase() || c.is_ascii_digit() || (c == b'_' && i > 19),
        })
}

enum Input {
    Folder(Folder),
    Package(Box<Package>, PathBuf),
}

impl Input {
    fn open(path: &Path, passcode: &str) -> Result<Self> {
        if path.is_file() { Ok(Self::Package(Box::new(Package::open_with(path, passcode)?), path.to_owned())) } else { Folder::open(path).map(Self::Folder) }
    }

    fn sfo(&self, update: bool) -> Result<Sfo> {
        match self {
            Self::Folder(f) => f.sfo(update),
            Self::Package(p, _) => Ok(p.sfo.clone()),
        }
    }

    fn root(&self) -> &Path {
        match self {
            Self::Folder(f) => &f.image,
            Self::Package(_, p) => p,
        }
    }

    /// Gói thì xả những tệp cần vào `dir`, thư mục thì dùng tại chỗ.
    fn into_folder(self, dir: &Path, wanted: impl Fn(&str) -> bool, ctx: JobCtx) -> Result<Folder> {
        match self {
            Self::Folder(f) => Ok(f),
            Self::Package(p, path) => {
                ctx.log(format!("Xả {}…", path.display()));
                p.extract(dir, 0, wanted, ctx)?;
                Ok(Folder::extracted(dir))
            }
        }
    }
}

/// Một gói sắp đóng, mọi thứ đã chốt.
struct Plan {
    volume_type: &'static str,
    sfo: Sfo,
    files: Files,
    playgo: Option<Playgo>,
    /// Gói tham chiếu của update.
    base: Option<PathBuf>,
    entitlement_key: Option<String>,
    full_digest: bool,
}

/// Những gì cần cho người dùng thấy trước khi đóng.
#[derive(Debug, Clone)]
pub struct Preview {
    pub sfo: Sfo,
    /// `icon0.png`, nếu có.
    pub icon: Option<Vec<u8>>,
}

/// Xem nhanh nguồn: thư mục hoặc `.pkg`. Đọc param.sfo đúng như lúc đóng.
///
/// # Errors
/// Không phải nguồn PS4, hoặc param.sfo hỏng.
pub fn preview(kind: Kind, source: &Path, passcode: &str) -> Result<Preview> {
    let input = Input::open(&full_path(source)?, passcode)?;
    let icon = match &input {
        Input::Folder(f) => f.metadata("icon0.png").and_then(|p| fs::read(p).ok()),
        Input::Package(p, _) => p.find_file("sce_sys/icon0.png").and_then(|f| p.read(f).ok()),
    };
    Ok(Preview { sfo: input.sfo(matches!(kind, Kind::Update | Kind::Merge))?, icon })
}

/// `sony`: đóng bằng `orbis-pub-cmd` thay cho lõi tự viết. Hai bên cho ra cùng một gói, lõi tự viết nhanh hơn.
///
/// # Errors
/// Nguồn không hợp lệ hoặc không khớp nhau, chương trình đóng gói từ chối, hết chỗ, hoặc người dùng huỷ.
pub fn build(sony: Option<&Engine>, options: &BuildOptions, ctx: JobCtx) -> Result<Built> {
    let started = Instant::now();
    if options.passcode.len() != 32 || !options.passcode.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_')) {
        return Err(Error::invalid("Passcode phải đúng 32 ký tự: chữ, số, dấu - hoặc _."));
    }
    let output = full_path(&options.output)?;
    let temp = options.temp.as_deref().map_or_else(|| Ok(output.clone()), full_path)?;
    let source = Input::open(&full_path(&options.source)?, &options.source_passcode)?;
    let base = match (&options.base, options.kind) {
        (Some(path), Kind::Update | Kind::Merge) => Some(Input::open(&full_path(path)?, &options.source_passcode)?),
        (None, Kind::Update | Kind::Merge) => return Err(Error::invalid("Chọn base (thư mục hoặc .pkg).")),
        _ => None,
    };
    for root in [Some(&source), base.as_ref()].into_iter().flatten().map(Input::root) {
        if is_inside(&output, root) || is_inside(&temp, root) {
            return Err(Error::invalid("Thư mục xuất và thư mục tạm không được nằm trong thư mục game."));
        }
    }
    let sfo = final_sfo(options, &source, base.as_ref(), ctx)?;
    let content_id = sfo.text("CONTENT_ID");
    let name = package_name(&sfo);
    let package = output.join(format!("{name}.pkg"));
    if package.exists() && !options.overwrite {
        return Err(Error::invalid(format!("Đã có {}. Chọn ghi đè hoặc đổi thư mục xuất.", package.display())));
    }
    fs::create_dir_all(&output).at(&output)?;
    let work = WorkDir::create(temp.join(format!("{name}.dang-dong")), options.keep_work)?;

    let plan = match options.kind {
        Kind::Game => game(source, sfo, options, ctx)?,
        Kind::Dlc => dlc(source, sfo, options)?,
        Kind::Merge => merge(source, base.ok_or(Error::Internal("thiếu base"))?, sfo, &work.path, ctx)?,
        Kind::Update => update(sony, source, base.ok_or(Error::Internal("thiếu base"))?, sfo, options, &work.path, ctx)?,
    };
    let made = pack(sony, plan, &work.path.join("goi"), &options.passcode, ctx)?;
    let version = Package::open_with(&made, &options.passcode)
        .and_then(|p| if p.content_id() == content_id { version_of(&p.sfo, version_key(&p.sfo)) } else { Err(Error::corrupt("Gói vừa đóng mang mã khác với dự án.")) })?;
    move_file(&made, &package, ctx)?;
    let size = fs::metadata(&package).at(&package)?.len();
    Ok(Built { package, size, content_id, version, elapsed: started.elapsed() })
}

/// Thư mục tạm khác ổ thì không đổi tên được, phải chép.
fn move_file(from: &Path, to: &Path, ctx: JobCtx) -> Result<()> {
    if from.ancestors().last() == to.ancestors().last() {
        return fs::rename(from, to).at(to);
    }
    let partial = crate::package::work::Partial::new(to.with_extension("partial.pkg"));
    crate::fsutil::copy_file(from, &partial.0, &mut vec![0; 4 << 20], ctx.cancel, |_| {})?;
    fs::rename(&partial.0, to).at(to)
}

fn version_key(sfo: &Sfo) -> &'static str {
    if sfo.text("CATEGORY") == "ac" { "VERSION" } else { "APP_VER" }
}

/// Đặt tên như chương trình của Sony.
fn package_name(sfo: &Sfo) -> String {
    let digits = |key: &str| normal_version(&sfo.text(key)).unwrap_or_else(|| "00.00".into()).replace('.', "");
    format!("{}-A{}-V{}", sfo.text("CONTENT_ID"), digits("APP_VER"), digits("VERSION"))
}

/// param.sfo của gói sẽ đóng, kèm mọi kiểm tra chéo giữa nguồn và base.
fn final_sfo(options: &BuildOptions, source: &Input, base: Option<&Input>, ctx: JobCtx) -> Result<Sfo> {
    let update = matches!(options.kind, Kind::Update | Kind::Merge);
    let own = source.sfo(update)?;
    let mut sfo = own.clone();
    if let Some(path) = &options.sfo {
        sfo = Sfo::parse(&fs::read(path).at(path)?)?;
        if sfo.text("CONTENT_ID") != own.text("CONTENT_ID") {
            return Err(Error::invalid(format!("param.sfo đã chọn là của {}, còn nguồn là {}.", sfo.text("CONTENT_ID"), own.text("CONTENT_ID"))));
        }
    }
    let wanted = options.version.as_deref().map(|v| normal_version(v).ok_or_else(|| Error::invalid("Phiên bản phải có dạng 01.03."))).transpose()?;
    let version = |key: &str| wanted.clone().map_or_else(|| version_of(&own, key), Ok);
    if !is_content_id(&sfo.text("CONTENT_ID")) {
        return Err(Error::invalid(format!("CONTENT_ID trong param.sfo không hợp lệ: {:?}.", sfo.text("CONTENT_ID"))));
    }
    let base = base.map(|b| b.sfo(false)).transpose()?;
    if let Some(base) = &base
        && !matches!(base.text("CATEGORY").as_str(), "gd" | "gda")
    {
        return Err(Error::invalid("Base đã chọn không phải game gốc (CATEGORY gd)."));
    }
    match (options.kind, base) {
        (Kind::Game, _) => {
            sfo.set("CATEGORY", "gd")?;
            sfo.set("APP_VER", &version("APP_VER")?)?;
        }
        (Kind::Dlc, _) => {
            if own.text("CATEGORY") != "ac" {
                return Err(Error::invalid("Nguồn không phải DLC (CATEGORY ac)."));
            }
            sfo.set("VERSION", &version("VERSION")?)?;
        }
        (Kind::Merge, Some(base)) => {
            if own.text("CATEGORY") != "gp" {
                return Err(Error::invalid("Nguồn update không phải update (CATEGORY gp)."));
            }
            if own.text("CONTENT_ID") != base.text("CONTENT_ID") || own.text("TITLE_ID") != base.text("TITLE_ID") {
                return Err(Error::invalid(format!("Không cùng game: base {}, update {}.", base.text("CONTENT_ID"), own.text("CONTENT_ID"))));
            }
            if version_of(&own, "APP_VER")? < version_of(&base, "APP_VER")? {
                return Err(Error::invalid(format!("Update {} thấp hơn base {}.", own.text("APP_VER"), base.text("APP_VER"))));
            }
            sfo.set("CATEGORY", "gd")?;
            sfo.set("APP_VER", FIRST_VERSION)?;
            sfo.set("VERSION", &version("APP_VER")?)?;
        }
        (Kind::Update, Some(base)) => {
            sfo.set("CATEGORY", "gp")?;
            sfo.set("APP_VER", &version("APP_VER")?)?;
            if base.text("CONTENT_ID") != own.text("CONTENT_ID") {
                ctx.log(format!("! Base là {}, update là {}: đổi update sang mã của base để cài đè được.", base.text("CONTENT_ID"), own.text("CONTENT_ID")));
                sfo.set("CONTENT_ID", &base.text("CONTENT_ID"))?;
                sfo.set("TITLE_ID", &base.text("TITLE_ID"))?;
            }
            if sfo.text("APP_VER") <= version_of(&base, "APP_VER")? {
                ctx.log(format!("! Update {} không cao hơn base {}: máy chỉ cài đè khi phiên bản cao hơn bản đang có.", sfo.text("APP_VER"), base.text("APP_VER")));
            }
        }
        (_, None) => return Err(Error::Internal("thiếu base")),
    }
    Ok(sfo)
}

fn folder(input: Input) -> Result<Folder> {
    match input {
        Input::Folder(f) => Ok(f),
        Input::Package(..) => Err(Error::invalid("Nguồn phải là thư mục, không phải tệp .pkg: hãy xả gói trước.")),
    }
}

fn game(source: Input, sfo: Sfo, options: &BuildOptions, ctx: JobCtx) -> Result<Plan> {
    let source = folder(source)?;
    let files = source.files(false)?;
    if !files.has(KEYSTONE) {
        return Err(Error::invalid("Thiếu sce_sys\\keystone: không có tệp này game không đọc được save. Lấy lại từ bản xả gốc."));
    }
    require(&files, &["eboot.bin", "sce_sys/icon0.png", "sce_sys/nptitle.dat", "sce_sys/npbind.dat"])?;
    let playgo = Playgo::read(&source, &sfo.text("CONTENT_ID"), true, ctx)?;
    Ok(Plan { volume_type: "pkg_ps4_app", sfo, files, playgo: Some(playgo), base: None, entitlement_key: None, full_digest: options.full_digest })
}

fn require(files: &Files, names: &[&str]) -> Result<()> {
    match names.iter().find(|n| !files.has(n)) {
        Some(missing) => Err(Error::invalid(format!("Thiếu {}.", missing.replace('/', "\\")))),
        None => Ok(()),
    }
}

fn dlc(source: Input, sfo: Sfo, options: &BuildOptions) -> Result<Plan> {
    let source = folder(source)?;
    let files = source.files(false)?;
    require(&files, &["sce_sys/icon0.png"])?;
    let key = entitlement_key(&source, &sfo.text("CONTENT_ID"), options.entitlement_key.as_deref())?;
    // DLC nhỏ nên luôn tính đủ mã băm.
    Ok(Plan { volume_type: "pkg_ps4_ac_data", sfo, files, playgo: None, base: None, entitlement_key: Some(key), full_digest: true })
}

/// Tìm khoá quyền: người dùng nhập, `dlc_rebuild.json` do lệnh xả ghi lại, dự án GP4 cũ, rồi tới license debug.
fn entitlement_key(folder: &Folder, content_id: &str, given: Option<&str>) -> Result<String> {
    let valid = |key: &str| (key.len() == 32 && key.bytes().all(|b| b.is_ascii_hexdigit())).then(|| key.to_ascii_lowercase());
    if let Some(key) = given {
        return valid(key.trim()).ok_or_else(|| Error::invalid("Khoá quyền DLC phải có đúng 32 ký tự hex."));
    }
    let dirs = [Some(folder.image.as_path()), folder.image.parent()];
    for dir in dirs.into_iter().flatten() {
        let note = fs::read(dir.join(REBUILD_NOTE)).ok().and_then(|raw| serde_json::from_slice::<RebuildNote>(&raw).ok());
        if let Some(key) = note.filter(|n| n.content_id == content_id).and_then(|n| valid(&n.entitlement_key)) {
            return Ok(key);
        }
        for path in fs::read_dir(dir).at(dir)?.flatten().map(|e| e.path()).filter(|p| p.extension().is_some_and(|e| e.eq_ignore_ascii_case("gp4"))) {
            let text = fs::read_to_string(&path).unwrap_or_default();
            let doc = roxmltree::Document::parse(text.trim_start_matches('\u{feff}'));
            let key = doc.ok().and_then(|d| {
                let package = d.descendants().find(|n| n.has_tag_name("package") && n.attribute("content_id") == Some(content_id))?;
                valid(package.attribute("entitlement_key")?)
            });
            if let Some(key) = key {
                return Ok(key);
            }
        }
    }
    let license = folder.metadata("license.dat").and_then(|p| fs::read(p).ok());
    license.and_then(|raw| pkg::license_key(&raw, content_id)).ok_or_else(|| Error::invalid("Không có khoá quyền của DLC: xả DLC bằng Studio, hoặc nhập khoá 32 ký tự hex."))
}

/// Ghi cạnh DLC đã xả để sau này đóng lại được. Tên trường giữ như bản Studio C#.
const REBUILD_NOTE: &str = "dlc_rebuild.json";

#[derive(serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "PascalCase")]
struct RebuildNote {
    content_id: String,
    title_id: String,
    entitlement_key: String,
    source_package: String,
}

/// Xả gói theo bố cục quen thuộc của PS4: `image0`, `Sc0`, và khoá quyền nếu là DLC.
///
/// # Errors
/// Như [`Package::extract`].
pub fn unpack(package: &Package, from: &Path, out: &Path, threads: usize, wanted: impl Fn(&str) -> bool, ctx: JobCtx) -> Result<(usize, u64)> {
    let done = package.extract(&out.join("image0"), threads, wanted, ctx)?;
    let sc0 = out.join("Sc0");
    for file in package.files.iter().filter(|f| f.is_metadata()) {
        let to = crate::fsutil::safe_join(&sc0, file.path.trim_start_matches("sce_sys/"))?;
        crate::fsutil::create_parent(&to)?;
        fs::write(&to, package.read(file)?).at(&to)?;
    }
    if let (pkg::Content::Dlc, Some(entitlement_key)) = (package.content(), package.entitlement_key()) {
        let note = RebuildNote { content_id: package.content_id().to_owned(), title_id: package.sfo.text("TITLE_ID"), entitlement_key, source_package: from.display().to_string() };
        let path = out.join(REBUILD_NOTE);
        fs::write(&path, serde_json::to_vec_pretty(&note).map_err(|_| Error::Internal("không ghi được JSON"))?).at(&path)?;
        ctx.log("Đã lưu khoá quyền của DLC để đóng lại sau này.");
    }
    Ok(done)
}

fn merge(source: Input, base: Input, sfo: Sfo, work: &Path, ctx: JobCtx) -> Result<Plan> {
    let update = source.into_folder(&work.join("update"), |_| true, ctx)?;
    let over = update.files(true)?;
    // Tệp base đã có bản mới thì khỏi xả.
    let base = base.into_folder(&work.join("base"), |path| !over.has(path), ctx)?;
    let mut files = base.files(false)?;
    let (kept, replaced) = (files.len(), over.len());
    files.overlay(over);
    if !files.has(KEYSTONE) {
        return Err(Error::invalid("Base thiếu sce_sys\\keystone, gộp ra game không đọc được save."));
    }
    require(&files, &["eboot.bin", "sce_sys/icon0.png", "sce_sys/nptitle.dat", "sce_sys/npbind.dat"])?;
    ctx.log(format!("Gộp {kept} tệp base với {replaced} tệp update thành {} tệp.", files.len()));
    let playgo = Playgo::read(&update, &sfo.text("CONTENT_ID"), false, ctx)?;
    Ok(Plan { volume_type: "pkg_ps4_app", sfo, files, playgo: Some(playgo), base: None, entitlement_key: None, full_digest: false })
}

fn update(sony: Option<&Engine>, source: Input, base: Input, sfo: Sfo, options: &BuildOptions, work: &Path, ctx: JobCtx) -> Result<Plan> {
    let own_id = source.sfo(true)?.text("CONTENT_ID");
    let source = folder(source)?;
    let mut files = source.files(true)?;
    if !files.has("eboot.bin") {
        ctx.log("Update không có eboot.bin: máy dùng eboot của base.");
    }
    let moved = own_id != sfo.text("CONTENT_ID");
    let small = |path: &str| path.eq_ignore_ascii_case("eboot.bin") || path.to_ascii_lowercase().starts_with("sce_sys/");
    // Base là thư mục, hoặc gói không đọc làm tham chiếu được, thì dựng một base nhỏ. Chương trình của Sony chỉ mở được base cùng passcode, lõi tự viết
    // thì cần bảng vị trí tệp mà vài công cụ cũ không ghi.
    let usable = |p: &Package| match sony {
        Some(_) => p.passcode_matches() && options.source_passcode == options.passcode,
        None => native::REFERENCE_FILES.iter().all(|name| p.find_file(name).is_some()),
    };
    let ready = match &base {
        Input::Package(p, path) if usable(p) => Some(path.clone()),
        _ => None,
    };
    let base_sfo = base.sfo(false)?;
    let missing: Vec<_> = ["nptitle.dat", "npbind.dat"].into_iter().map(|n| format!("sce_sys/{n}")).filter(|n| moved || !files.has(n)).collect();
    let base = if ready.is_none() || !missing.is_empty() { Some(base.into_folder(&work.join("base"), small, ctx)?) } else { None };
    if let Some(base) = &base {
        // Mã NP của update phải trùng base, không thì bị từ chối.
        for name in &missing {
            match base.metadata(&name["sce_sys/".len()..]) {
                Some(path) => files.put(name, &path)?,
                None => ctx.log(format!("! Base không có {name}.")),
            }
        }
    }
    let reference = match (ready, base) {
        (Some(path), _) => path,
        (None, Some(base)) => {
            ctx.log("Dựng base nhỏ (metadata, eboot, keystone) để tham chiếu; base trên máy giữ nguyên.");
            let mut files = base.files(false)?;
            files.retain(small);
            let playgo = Playgo::read(&base, &base_sfo.text("CONTENT_ID"), true, ctx)?;
            let plan = Plan { volume_type: "pkg_ps4_app", sfo: base_sfo, files, playgo: Some(playgo), base: None, entitlement_key: None, full_digest: false };
            pack(sony, plan, &work.join("base-nho"), &options.passcode, ctx)?
        }
        (None, None) => return Err(Error::Internal("thiếu base")),
    };
    let playgo = Playgo::read(&source, &own_id, true, ctx)?;
    Ok(Plan { volume_type: "pkg_ps4_patch", sfo, files, playgo: Some(playgo), base: Some(reference), entitlement_key: None, full_digest: options.full_digest })
}

/// Đóng gói trong thư mục riêng `dir`, trả về tệp gói.
fn pack(sony: Option<&Engine>, mut plan: Plan, dir: &Path, passcode: &str, ctx: JobCtx) -> Result<PathBuf> {
    fs::create_dir_all(dir).at(dir)?;
    let odd: Vec<_> = plan.files.iter().map(|f| f.target.as_str()).filter(|t| !t.is_ascii()).collect();
    if let Some(first) = odd.first() {
        return Err(Error::invalid(format!("Gói PS4 không nhận tên tệp có dấu: {first} ({} tệp như vậy). Đổi tên rồi đóng lại.", odd.len())));
    }
    let (sfo, credit) = (dir.join("param.sfo"), dir.join(CREDIT_NAME));
    fs::write(&sfo, plan.sfo.to_bytes()).at(&sfo)?;
    fs::write(&credit, CREDIT).at(&credit)?;
    plan.files.put(PARAM_SFO, &sfo)?;
    plan.files.put(CREDIT_NAME, &credit)?;
    let bytes = plan.files.bytes();
    ctx.log(format!("{} tệp, {}.", plan.files.len(), format_size(bytes)));
    let free = free_space(dir)?;
    if free < bytes {
        ctx.log(format!("! Ổ xuất còn {}, game chưa nén {}: có thể thiếu chỗ.", format_size(free), format_size(bytes)));
    }
    match sony {
        Some(engine) => pack_sony(engine, &plan, dir, passcode, ctx),
        None => pack_native(&plan, dir, passcode, ctx),
    }
}

fn pack_native(plan: &Plan, dir: &Path, passcode: &str, ctx: JobCtx) -> Result<PathBuf> {
    let playgo = plan.playgo.as_ref().map_or_else(|| Ok(PlayGo::default()), Playgo::native)?;
    // Nguồn gộp từ nhiều chỗ có thể viết hoa thường khác nhau cho cùng một thư mục; trong gói phải là một.
    let mut names: HashMap<String, String> = HashMap::new();
    let mut files = Vec::with_capacity(plan.files.len());
    for f in plan.files.iter() {
        let mut target = String::new();
        let mut parts = f.target.split('/').peekable();
        while let Some(part) = parts.next() {
            target.push_str(part);
            if parts.peek().is_some() {
                target = names.entry(fold_case(&target)).or_insert(target).clone();
                target.push('/');
            }
        }
        let kept = plan.playgo.as_ref().and_then(|p| p.kept(&f.target));
        let chunks = playgo.file_chunks(kept.and_then(|k| k.chunks.as_deref()))?;
        files.push(SourceFile { target, path: f.path.clone(), chunks, compress: kept.and_then(|k| k.compress).unwrap_or(true) });
    }
    let (kind, storage_type) = match (&plan.entitlement_key, &plan.base) {
        (Some(_), _) => (NativeKind::AddContent, ""),
        (None, None) => (NativeKind::Application, "digital50"),
        (None, Some(_)) => (NativeKind::Patch, "digital25"),
    };
    let now = jiff::Zoned::now();
    let project = native::Project {
        kind,
        content_id: &plan.sfo.text("CONTENT_ID"),
        passcode,
        unix_time: now.timestamp().as_second(),
        created: format!("c_date={}", now.strftime("%Y%m%d")),
        storage_type,
        app_type: (kind != NativeKind::AddContent).then_some(1),
        entitlement_key: plan.entitlement_key.as_deref().and_then(|key| u128::from_str_radix(key, 16).ok()).map(u128::to_be_bytes),
        base: plan.base.as_deref(),
        playgo,
        files,
        directories: names.into_values().collect(),
        full_digest: plan.full_digest,
        seed: None,
        pending_limit: native::PENDING_LIMIT,
    };
    let target = dir.join("goi.pkg");
    native::build(project, &target, 0, ctx)?;
    Ok(target)
}

/// Chạy `orbis-pub-cmd` với một dự án GP4.
fn pack_sony(engine: &Engine, plan: &Plan, dir: &Path, passcode: &str, ctx: JobCtx) -> Result<PathBuf> {
    let (out, temp) = (dir.join("ra"), dir.join("tam"));
    for d in [&out, &temp] {
        fs::create_dir_all(d).at(d)?;
    }
    let mut aliases = Aliases::new([std::env::temp_dir(), dir.to_owned(), PathBuf::from(r"C:\ProgramData"), dir.ancestors().last().unwrap_or(dir).to_owned()]);
    aliases.add(dir, "work")?;
    if let Some(parent) = plan.base.as_deref().and_then(Path::parent) {
        aliases.add(parent, "base")?;
    }
    // Mỗi thư mục nguồn có dấu tiếng Việt được nối tạm vào một chỗ tên ASCII.
    let mut roots: Vec<&Path> = Vec::new();
    for f in plan.files.iter().filter(|f| !f.path.to_string_lossy().is_ascii()) {
        let depth = f.target.split('/').count();
        let root = f.path.ancestors().nth(depth).unwrap_or(&f.path);
        if !roots.contains(&root) {
            roots.push(root);
        }
    }
    for (i, root) in roots.iter().enumerate() {
        aliases.add(root, &format!("src{i}"))?;
    }
    let tool_path = |p: &Path| aliases.map(p).to_string_lossy().into_owned();

    let (id, base) = (plan.sfo.text("CONTENT_ID"), plan.base.as_deref().map(&tool_path));
    let mut package = vec![("content_id", id.as_str()), ("passcode", passcode)];
    match (&plan.entitlement_key, &base) {
        (Some(key), _) => package.push(("entitlement_key", key)),
        (None, None) => package.extend([("storage_type", "digital50"), ("app_type", "full")]),
        (None, Some(base)) => package.extend([("storage_type", "digital25"), ("app_type", "full"), ("app_path", base)]),
    }
    let xml = Project { volume_type: plan.volume_type, package: &package, playgo: plan.playgo.as_ref(), files: &plan.files, tool_path: &tool_path }.to_xml();
    let project = dir.join("project.gp4");
    fs::write(&project, xml).at(&project)?;
    warm_up(&plan.files.iter().map(|f| f.path.as_path()).collect::<Vec<_>>(), ctx.cancel)?;
    let job = Job {
        project: &aliases.map(&project),
        output: &aliases.map(&out),
        real_output: &out,
        temp: &aliases.map(&temp),
        bytes: plan.files.bytes(),
        full_digest: plan.full_digest,
        passcode,
    };
    engine.create(&job, ctx)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn versions_and_ids_are_checked() {
        assert_eq!(normal_version(" 1.03 ").as_deref(), Some("01.03"));
        for bad in ["1.3", "001.03", "a.03", "1,03", "", "-1.03"] {
            assert_eq!(normal_version(bad), None, "{bad}");
        }
        assert!(is_content_id("UP0002-CUSA05969_00-CODWWIITHEGAME01"));
        for bad in ["UP0002-CUSA05969_00-CODWWIITHEGAME0", "up0002-CUSA05969_00-CODWWIITHEGAME01", "UP0002_CUSA05969_00-CODWWIITHEGAME01", "UP0002-CUSA05969-00-CODWWIITHEGAME01"] {
            assert!(!is_content_id(bad), "{bad}");
        }
    }
}
