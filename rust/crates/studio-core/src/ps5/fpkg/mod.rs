//! Đóng gói FPKG PS5 bằng Sony Publishing Tools (bộ `sony-sdk` đi kèm). Đây là cách đóng duy nhất: không có đường
//! lùi sang engine khác, SDK không nhận thì dừng và nói vì sao.

mod casefold;
mod covers;
mod json;
mod leftovers;
mod param;
mod playgo;
mod playgo_source;
mod project;
mod restore;
pub(crate) mod rules;
mod selfs;
mod tool;
mod tree;
mod ucp;

use std::{
    collections::HashSet,
    fs::{self, File},
    io,
    path::{Path, PathBuf},
    sync::{Arc, atomic::AtomicUsize},
    time::Instant,
};

pub(crate) use self::rules::is_generated;
use self::{json::Json, project::brief};
pub use self::{
    leftovers::{DlcEntry, parse_dlc_ini, read_dlc_ini},
    param::{ContentVersion, ParamEdit, is_content_id, parse_sdk},
    playgo::LANGUAGES,
    project::Kind,
    tool::Toolkit,
};
pub use crate::package::work::Built;
use crate::{
    Error, Result,
    bytes::{u16_at, u64_at},
    error::IoContext as _,
    fsutil::{free_space, full_path, is_inside, read_exact_at},
    job::JobCtx,
    package::{
        alias::Aliases,
        work::{Partial, WorkDir, warm_up},
    },
    ps5::image::{self, Prepared, Strategy},
    text::{fold_case, format_size},
};

pub const DEFAULT_LEVEL: i8 = 4;
pub const LEVELS: std::ops::RangeInclusive<i8> = -4..=9;
/// Khoá param.json mà SDK 2.79 chưa biết: bỏ tối đa chừng này rồi thôi.
const FIRST_VERSION: ContentVersion = ContentVersion { major: 1, minor: 0, patch: 0 };
const MAX_DROPPED_KEYS: usize = 8;

#[derive(Debug, Clone)]
#[expect(clippy::struct_excessive_bools, reason = "mỗi cờ là một công tắc độc lập trên giao diện")]
pub struct BuildOptions {
    pub kind: Kind,
    /// Thư mục game, ảnh `.exfat` / `.ffpfsc` / `.ffpkg`, hoặc dự án `.gp5`.
    pub source: PathBuf,
    /// Cách đọc khi nguồn là ảnh.
    pub image: Strategy,
    pub output: PathBuf,
    /// Mặc định: ngay trong thư mục xuất, để tệp tạm nằm cùng ổ với gói.
    pub temp: Option<PathBuf>,
    pub passcode: String,
    /// Khoá quyền của DLC (32 ký tự hex). Trống: lấy từ `sce_sys/license.info` của nguồn, không có thì toàn số 0.
    pub entitlement_key: Option<String>,
    /// Mức nén của SDK, -4 (nhanh nhất) đến 9 (nhỏ nhất).
    pub level: i8,
    /// Số nhân CPU cho SDK, 0 là tất cả. Đổi được cả khi đang đóng.
    pub cores: Arc<AtomicUsize>,
    /// Số chunk PlayGo khi nguồn không còn bảng gốc.
    pub chunks: usize,
    /// Chia chunk PlayGo theo các ngôn ngữ này thay cho bảng gốc; rỗng là giữ bảng gốc.
    pub languages: Vec<String>,
    pub edit: ParamEdit,
    /// DLC không có param.json: mã và tên để tự tạo tệp này trong gói.
    pub dlc: Option<DlcId>,
    pub keep_dlc_emulator: bool,
    pub drop_leftovers: bool,
    /// Bỏ chỉ mục và module của bộ giả lập AMPR.
    pub drop_ampr: bool,
    /// Giữ thư mục rỗng của nguồn. Chỗ gắn DLC của `dlc_emu.ini` luôn được giữ.
    pub keep_empty_dirs: bool,
    /// Nguồn không còn bảng PlayGo thì chia `chunks` chunk; tắt: một chunk.
    pub playgo_fallback: bool,
    /// Chunk không có tệp nào nhận một tệp giữ chỗ, để máy không coi là chưa cài.
    pub fill_chunks: bool,
    /// Mở trước tệp nguồn song song cho trình diệt virus quét một lượt.
    pub prescan: bool,
    /// Lấy lại `sce_sys` bị mất hoặc hỏng từ máy chủ của Sony. Chuỗi rỗng: theo `versionFileUri` của game; khác rỗng: địa chỉ
    /// XML phiên bản, manifest hoặc `*_sc.pkg` của đúng phiên bản.
    pub restore: Option<String>,
    /// Giữ dự án GP5 và tệp trung gian để xem lại.
    pub keep_work: bool,
    pub overwrite: bool,
}

impl BuildOptions {
    #[must_use]
    pub fn new(kind: Kind, source: PathBuf, output: PathBuf) -> Self {
        Self {
            kind,
            source,
            image: Strategy::Auto,
            output,
            temp: None,
            passcode: "0".repeat(32),
            entitlement_key: None,
            level: DEFAULT_LEVEL,
            cores: Arc::default(),
            chunks: playgo::DEFAULT_CHUNKS,
            languages: Vec::new(),
            edit: ParamEdit::default(),
            dlc: None,
            keep_dlc_emulator: true,
            drop_leftovers: true,
            drop_ampr: true,
            keep_empty_dirs: true,
            playgo_fallback: true,
            fill_chunks: true,
            prescan: true,
            restore: None,
            keep_work: false,
            overwrite: false,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DlcId {
    pub content_id: String,
    pub title: String,
}

/// Mã gói và phiên bản đọc từ param.json, để hiện trước khi đóng.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AppInfo {
    pub content_id: String,
    pub version: ContentVersion,
    pub title: String,
    pub sdk: Option<String>,
    pub firmware: Option<String>,
}

/// # Errors
/// Thiếu hoặc hỏng `sce_sys/param.json`.
pub fn app_info(source: &Path) -> Result<AppInfo> {
    let path = source.join("sce_sys").join("param.json");
    read_app_info(&fs::read(&path).at(&path)?)
}

/// Như [`app_info`], từ nội dung của `param.json`.
///
/// # Errors
/// JSON hỏng hoặc thiếu Content ID.
pub fn read_app_info(raw: &[u8]) -> Result<AppInfo> {
    let param = param::parse(raw, Path::new("param.json"))?;
    let language = param::default_language(&param);
    Ok(AppInfo {
        content_id: param::content_id(&param)?,
        version: param.str_at("contentVersion").and_then(ContentVersion::parse).unwrap_or(FIRST_VERSION),
        sdk: param::version_at(&param, param::SDK_VERSION),
        firmware: param::version_at(&param, param::REQUIRED_FW),
        title: param.get("localizedParameters").and_then(|l| l.get(language)).and_then(|l| l.str_at("titleName")).unwrap_or_default().to_owned(),
    })
}

/// Mọi khoá của `param.json`, khoá lồng nhau nối bằng dấu chấm, để hiện thành bảng.
///
/// # Errors
/// JSON hỏng.
pub fn param_rows(raw: &[u8]) -> Result<Vec<(String, String)>> {
    fn add(rows: &mut Vec<(String, String)>, name: String, value: &Json) {
        let items: Vec<(String, &Json)> = match value {
            Json::Obj(items) if !items.is_empty() => items.iter().map(|(k, v)| (if name.is_empty() { k.clone() } else { format!("{name}.{k}") }, v)).collect(),
            Json::Arr(items) if items.iter().any(|v| matches!(v, Json::Obj(_) | Json::Arr(_))) => items.iter().enumerate().map(|(i, v)| (format!("{name}[{i}]"), v)).collect(),
            Json::Arr(items) => return rows.push((name, items.iter().map(scalar).filter(|v| !v.is_empty()).collect::<Vec<_>>().join(", "))),
            _ => return rows.push((name, scalar(value))),
        };
        items.into_iter().for_each(|(name, value)| add(rows, name, value));
    }
    fn scalar(value: &Json) -> String {
        value.as_str().map_or_else(|| value.to_python(), str::to_owned)
    }
    let mut rows = Vec::new();
    add(&mut rows, String::new(), &param::parse(raw, Path::new("param.json"))?);
    Ok(rows)
}

/// Tệp và thư mục rác của hệ điều hành trong nguồn (Thumbs.db, .DS_Store…). Chúng không bao giờ vào gói.
#[must_use]
pub fn junk(source: &Path) -> Vec<PathBuf> {
    let mut found = Vec::new();
    let mut stack = vec![source.to_owned()];
    while let Some(dir) = stack.pop() {
        for entry in fs::read_dir(&dir).into_iter().flatten().flatten() {
            let (name, path) = (entry.file_name(), entry.path());
            let Ok(kind) = entry.file_type() else { continue };
            let name = name.to_string_lossy();
            if if kind.is_dir() { rules::is_junk_dir(&name) } else { kind.is_file() && rules::is_junk_file(&name) } {
                found.push(path);
            } else if kind.is_dir() {
                stack.push(path);
            }
        }
    }
    found.sort();
    found
}

/// Số chunk trong bảng PlayGo gốc (`playgo-chunk.dat`); `None` khi bảng không dùng được.
#[must_use]
pub fn source_chunks(table: &[u8]) -> Option<usize> {
    playgo_source::chunk_count(table).ok()
}

/// Đóng một thư mục game hoặc DLC thành một tệp `.pkg`. Thư mục nguồn chỉ được đọc.
///
/// # Errors
/// Nguồn không hợp lệ, SDK từ chối, hết chỗ, hoặc người dùng huỷ.
pub fn build(kit: &Toolkit, options: &BuildOptions, ctx: JobCtx) -> Result<Built> {
    let Some((ready, project)) = open_source(options, ctx)? else { return build_folder(kit, options, ctx) };
    let mut options = BuildOptions { source: ready.folder().to_owned(), ..options.clone() };
    if let Some(project) = project {
        // Những gì dự án ghi rõ thì theo dự án, trừ khi người dùng đã đặt khác mặc định.
        if project.is_dlc() {
            options.kind = Kind::Dlc;
        }
        if let Some(passcode) = project.passcode.filter(|_| options.passcode.bytes().all(|b| b == b'0')) {
            options.passcode = passcode;
        }
        options.entitlement_key = options.entitlement_key.or(project.entitlement_key);
    }
    build_folder(kit, &options, ctx)
}

/// Khoá quyền trong `sce_sys/license.info` của một DLC đã xả, nếu đúng là của gói này.
fn source_entitlement(source: &Path, content_id: &str) -> Option<String> {
    let raw = fs::read(source.join("sce_sys/license.info")).ok()?;
    let key = raw.get(48..64).filter(|k| raw.starts_with(content_id.as_bytes()) && k.iter().any(|b| *b != 0))?;
    Some(crate::text::hex_lower(key))
}

/// Nguồn là ảnh hay dự án thì biến thành thư mục thật; phải giữ kết quả tới khi đóng xong.
fn open_source(options: &BuildOptions, ctx: JobCtx) -> Result<Option<(Prepared, Option<image::Project>)>> {
    let Some(opened) = image::Opened::open(&options.source, ctx.cancel)? else { return Ok(None) };
    let temp = options.temp.as_ref().unwrap_or(&options.output);
    fs::create_dir_all(temp).at(temp)?;
    ctx.log(format!("Nguồn {}…", options.source.display()));
    let project = if let image::Opened::Project(project) = &opened { Some(project.clone()) } else { None };
    Ok(Some((opened.prepare(options.image, temp, ctx)?, project)))
}

fn build_folder(kit: &Toolkit, options: &BuildOptions, ctx: JobCtx) -> Result<Built> {
    let started = Instant::now();
    if !LEVELS.contains(&options.level) {
        return Err(Error::invalid("Mức nén của SDK phải từ -4 đến 9."));
    }
    let (source, output) = (full_path(&options.source)?, full_path(&options.output)?);
    if !source.is_dir() {
        return Err(Error::invalid(format!("Không thấy thư mục nguồn {}.", source.display())));
    }
    let temp = options.temp.as_deref().map_or_else(|| Ok(output.clone()), full_path)?;
    if is_inside(&output, &source) || is_inside(&temp, &source) {
        return Err(Error::invalid("Thư mục xuất và thư mục tạm không được nằm trong thư mục game."));
    }
    let generated = if options.kind == Kind::Dlc && !source.join("sce_sys/param.json").is_file() { options.dlc.as_ref() } else { None };
    let mut info = generated
        .map_or_else(|| app_info(&source), |id| Ok(AppInfo { content_id: id.content_id.clone(), version: FIRST_VERSION, title: id.title.clone(), sdk: None, firmware: None }))?;
    if let Some(id) = options.edit.content_id.as_deref().filter(|_| generated.is_none()) {
        if !is_content_id(id) {
            return Err(Error::invalid(format!("Content ID sai dạng: {id}. Đúng là UP0000-PPSA00000_00-XXXXXXXXXXXXXXXX.")));
        }
        id.clone_into(&mut info.content_id);
    }
    let version = options.edit.content_version.as_deref().map_or(Some(info.version), ContentVersion::parse).ok_or_else(|| Error::invalid("Phiên bản phải có dạng 01.000.000."))?;
    let stem = format!("{}-A{1}-V{1}", info.content_id, version.name_part());
    let package = output.join(format!("{stem}.pkg"));
    if package.exists() && !options.overwrite {
        return Err(Error::invalid(format!("Đã có {}. Chọn ghi đè hoặc đổi thư mục xuất.", package.display())));
    }
    fs::create_dir_all(&output).at(&output)?;
    let work = WorkDir::create(temp.join(format!("{stem}.dang-dong")), options.keep_work)?;
    let sdk_temp = work.path.join("sdk");
    fs::create_dir_all(&sdk_temp).at(&sdk_temp)?;

    let param = generated.map(|id| write_dlc_param(&work.path, id)).transpose()?;

    let mut aliases = Aliases::new([std::env::temp_dir(), temp, PathBuf::from(r"C:\ProgramData"), output.ancestors().last().unwrap_or(&output).to_owned()]);
    for (dir, name) in [(&source, "src"), (&output, "out"), (&work.path, "work")] {
        aliases.add(dir, name)?;
    }
    let tool_path = |p: &Path| aliases.map(p).to_string_lossy().into_owned();

    let restored = options.restore.as_deref().map_or(Ok(None), |url| restore::restore(&source, &work.path.join("metadata"), url, ctx))?;
    ctx.log(format!("Đọc thư mục {}…", source.display()));
    let (skip, keep_dirs) = plan_folders(&source, options, ctx)?;
    let gp5 = work.path.join("project.gp5");
    let entitlement_key = match &options.entitlement_key {
        Some(key) => key.clone(),
        None => source_entitlement(&source, &info.content_id).unwrap_or_else(|| "0".repeat(32)),
    };
    let request = project::Request {
        kind: options.kind,
        source: &source,
        restored: restored.as_ref(),
        param: param.as_deref(),
        skip,
        keep_dirs,
        passcode: &options.passcode,
        entitlement_key: &entitlement_key,
        chunks: if options.playgo_fallback { options.chunks } else { 1 },
        fill_chunks: options.fill_chunks,
        keep_empty_dirs: options.keep_empty_dirs,
        keep_ampr: !options.drop_ampr,
        languages: &options.languages,
        edit: &options.edit,
        gp5: &gp5,
        assets: &work.path.join("assets"),
        convert: &|dds, png, alpha| kit.dds_to_png(&aliases.map(dds), &aliases.map(png), alpha),
        tool_path: &tool_path,
    };
    let project = project::create(&request, ctx)?;
    project.log.iter().for_each(|line| ctx.log(line));
    if let Some(size) = &project.size {
        ctx.log(format!("Ước tính khi cài {}: attributePub {}, mức mount DLC {}.", format_size(size.estimated), size.attribute_pub, size.mount_level));
    }
    ctx.log(format!("Dự án GP5: {} tệp, {}.", project.mapped, format_size(project.bytes)));
    let free = free_space(&output)?;
    if free < project.bytes {
        ctx.log(format!("! Ổ xuất còn {}, game chưa nén {}: có thể thiếu chỗ.", format_size(free), format_size(project.bytes)));
    }
    if options.prescan {
        warm_up(&project.files.iter().map(|f| f.path.as_path()).collect::<Vec<_>>(), ctx.cancel)?;
    }

    let reused = covers::reuse(&project.covers, &sdk_temp, ctx.cancel)?;
    if !project.covers.is_empty() {
        ctx.log(format!(
            "Ảnh bìa: dùng lại {reused}/{} DDS có sẵn{}.",
            project.covers.len(),
            if reused < project.covers.len() { ", ảnh đã sửa thì SDK đổi lại từ PNG" } else { "" }
        ));
    }

    let raw = Partial::new(output.join(format!("{stem}.partial.pkg")));
    let image = tool::Image { project: tool_path(&gp5), output: tool_path(&raw.0), raw: &raw.0, level: options.level, temp: &aliases.map(&sdk_temp), cores: &options.cores };
    create_image(kit, &image, &project.param, ctx)?;
    check_package(&raw.0)?;
    fs::rename(&raw.0, &package).at(&package)?;
    let size = fs::metadata(&package).at(&package)?.len();
    Ok(Built { package, size, content_id: info.content_id, version: version.to_string(), elapsed: started.elapsed() })
}

/// `param.json` tối thiểu cho một DLC, đặt trong thư mục tạm rồi thêm vào danh sách tệp của gói.
fn write_dlc_param(dir: &Path, id: &DlcId) -> Result<PathBuf> {
    if !is_content_id(&id.content_id) {
        return Err(Error::invalid(format!("Content ID của DLC sai dạng: {}", id.content_id)));
    }
    let title = if id.title.trim().is_empty() { &id.content_id[20..] } else { id.title.trim() };
    let object = |fields: Vec<(&str, Json)>| Json::Obj(fields.into_iter().map(|(k, v)| (k.to_owned(), v)).collect());
    let json = object(vec![
        ("contentId", id.content_id.as_str().into()),
        ("contentVersion", FIRST_VERSION.to_string().as_str().into()),
        ("localizedParameters", object(vec![("defaultLanguage", "en-US".into()), ("en-US", object(vec![("titleName", title.into())]))])),
        ("masterVersion", "01.00".into()),
        ("titleId", id.content_id[7..16].into()),
    ]);
    let path = dir.join("param.json");
    save_param(&path, &json)?;
    Ok(path)
}

/// Đóng mỗi DLC trong `dlc_emu.ini` của game thành một gói, để cài thật thay cho bộ giả lập. DLC có thư mục dữ liệu trong
/// game thì đóng kèm, còn lại là gói chỉ mở quyền. Một DLC lỗi không làm dừng các DLC khác.
///
/// # Errors
/// Game không có DLC nào đóng được, hoặc người dùng huỷ.
pub fn build_dlcs(kit: &Toolkit, options: &BuildOptions, ctx: JobCtx) -> Result<Vec<(String, Result<Built>)>> {
    let ready = open_source(options, ctx)?;
    let game = ready.as_ref().map_or_else(|| full_path(&options.source), |r| Ok(r.0.folder().to_owned()))?;
    let output = full_path(&options.output)?;
    let (entries, skipped): (Vec<_>, Vec<_>) = read_dlc_ini(&game).into_iter().partition(DlcEntry::is_addcont);
    if !skipped.is_empty() {
        ctx.log(format!("Bỏ qua {} mục chỉ là quyền (PSAL…), không có gói riêng: {}.", skipped.len(), brief(&skipped.iter().map(|e| e.content_id.as_str()).collect::<Vec<_>>())));
    }
    if entries.is_empty() {
        return Err(Error::invalid(format!("{} không có mục DLC nào (PSAC) để đóng gói.", game.join("dlc_emu.ini").display())));
    }
    let title = app_info(&game).map(|i| i.title).unwrap_or_default();
    let temp = options.temp.clone().unwrap_or_else(|| output.clone());
    let empty = WorkDir::create(temp.join(format!("dlc-rong-{:x}", std::process::id())), false)?;
    let mut results = Vec::new();
    for entry in entries {
        ctx.cancel.check()?;
        let label = entry.content_id.get(20..).unwrap_or_default();
        let data = entry.mount_rel().map(|rel| game.join(rel)).filter(|dir| has_files(dir));
        if data.is_none() && !entry.status.eq_ignore_ascii_case("NO_EXTRA_DATA") {
            ctx.log(format!("! {label}: không thấy thư mục dữ liệu, gói này chỉ mở quyền."));
        }
        let one = BuildOptions {
            kind: Kind::Dlc,
            source: data.unwrap_or_else(|| empty.path.clone()),
            dlc: Some(DlcId { content_id: entry.content_id.clone(), title: if title.is_empty() { label.to_owned() } else { format!("{title} - {label}") } }),
            edit: ParamEdit::default(),
            restore: None,
            ..options.clone()
        };
        match build(kit, &one, ctx) {
            Err(Error::Cancelled) => return Err(Error::Cancelled),
            result => results.push((entry.content_id, result)),
        }
    }
    Ok(results)
}

fn has_files(dir: &Path) -> bool {
    fs::read_dir(dir).is_ok_and(|entries| entries.flatten().any(|e| e.file_type().is_ok_and(|t| t.is_file() || t.is_dir() && has_files(&e.path()))))
}

/// Thư mục bỏ đi (đã `fold_case`) và thư mục phải giữ dù rỗng.
fn plan_folders(source: &Path, options: &BuildOptions, ctx: JobCtx) -> Result<(HashSet<String>, Vec<String>)> {
    let mut skip = Vec::new();
    let mut keep = Vec::new();
    if options.kind == Kind::Dlc {
        return Ok((HashSet::new(), keep));
    }
    if options.drop_leftovers {
        let found = leftovers::find(source);
        if !found.is_empty() {
            ctx.log(format!("Bỏ thư mục thừa khỏi gói: {}.", brief(&found)));
        }
        skip.extend(found);
    }
    let emulator = leftovers::dlc_emulator(source);
    if !options.keep_dlc_emulator {
        skip.extend(emulator);
    } else if !emulator.is_empty() {
        let (existing, missing) = leftovers::dlc_mounts(&[source]);
        ctx.log(format!("Giữ bộ giả lập DLC: {}.", brief(&emulator)));
        if !missing.is_empty() {
            ctx.log(format!("! dlc_emu.ini trỏ tới thư mục không có: {}.", brief(&missing)));
        }
        keep = existing;
    }
    if leftovers::uses_ampr(source)? {
        ctx.log("! Game dùng AMPR của PS5: bản cài từ gói có thể treo ở màn hình đầu. Nếu gặp thì chạy dạng thư mục.");
    }
    Ok((skip.iter().map(|s| fold_case(s)).collect(), keep))
}

/// SDK 2.79 không biết vài khoá param.json của SDK mới hơn: bỏ khoá đó trong bản của gói rồi chạy lại.
fn create_image(kit: &Toolkit, image: &tool::Image, param: &Path, ctx: JobCtx) -> Result<()> {
    for _ in 0..=MAX_DROPPED_KEYS {
        let errors = match kit.create_image(image, ctx)? {
            Ok(_) => return Ok(()),
            Err(errors) => errors,
        };
        let key = errors.iter().find_map(|e| e.split_once("param.json: Param ")?.1.split_once(": Unexpected parameter").map(|(key, _)| key));
        let mut json = param::parse(&fs::read(param).at(param)?, param)?;
        if !key.is_some_and(|k| json.remove(k)) {
            return Err(Error::invalid(format!("SDK Sony không đóng được gói: {}", brief(&errors))));
        }
        ctx.log(format!("! SDK chưa biết khoá {} trong param.json: bỏ khoá này trong gói rồi chạy lại.", key.unwrap_or_default()));
        save_param(param, &json)?;
        match fs::remove_file(image.raw) {
            Err(e) if e.kind() != io::ErrorKind::NotFound => return Err(e).at(image.raw),
            _ => {}
        }
    }
    Err(Error::invalid("param.json có quá nhiều khoá mà SDK Sony không biết."))
}

fn save_param(path: &Path, json: &Json) -> Result<()> {
    project::write_text(path, &(json.to_python() + "\n"))
}

/// Dấu "không mã hoá, không kiểm chữ ký" mà bộ công cụ đã vá ghi vào lớp ngoài; thiếu dấu này máy không cài.
fn check_package(path: &Path) -> Result<()> {
    const MARKER: &[u8] = b"PPRPLAIN-NOAUTH!";
    let bad = |why: &str| Error::corrupt(format!("SDK ghi ra gói không dùng được ({why})."));
    let file = File::open(path).at(path)?;
    let mut head = [0u8; 0x30];
    read_exact_at(&file, &mut head, 0).map_err(|_| bad("tệp quá ngắn"))?;
    if !head.starts_with(b"\x7FFIH") {
        return Err(bad("không có header FIH"));
    }
    if head[5] != 0 {
        return Err(bad("gói bị đánh dấu là gói bán lẻ"));
    }
    let mut block = [0u8; 0x380];
    read_exact_at(&file, &mut block, u64_at(&head, 0x20)).map_err(|_| bad("thiếu khối PFS"))?;
    if u16_at(&block, 0x1C) != 0x0D || &block[0x370..] != MARKER {
        return Err(bad("lớp ngoài không phải dạng không mã hoá"));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn param_becomes_flat_rows() {
        let rows = param_rows(br#"{"a":{"b":1,"c":["x","y"]},"d":[{"e":true}],"f":{}}"#).expect("đọc");
        let rows: Vec<_> = rows.iter().map(|(k, v)| (k.as_str(), v.as_str())).collect();
        assert_eq!(rows, [("a.b", "1"), ("a.c", "x, y"), ("d[0].e", "true"), ("f", "{}")]);
    }

    #[test]
    fn package_header_is_checked() {
        let t = tempfile::tempdir().expect("tạm");
        let p = t.path().join("a.pkg");
        let mut d = vec![0u8; 0x1000];
        d[..4].copy_from_slice(b"\x7FFIH");
        d[0x20..0x28].copy_from_slice(&0x400u64.to_le_bytes());
        d[0x41C] = 0x0D;
        d[0x770..0x780].copy_from_slice(b"PPRPLAIN-NOAUTH!");
        let check = |d: &[u8]| {
            fs::write(&p, d).expect("ghi");
            check_package(&p)
        };
        assert!(check(&d).is_ok());
        for at in [0, 5, 0x21 + 6, 0x41C, 0x775] {
            let mut bad = d.clone();
            bad[at] ^= 0x7F;
            assert!(check(&bad).is_err(), "{at:#x}");
        }
        assert!(check(&d[..0x20]).is_err());
    }
}
