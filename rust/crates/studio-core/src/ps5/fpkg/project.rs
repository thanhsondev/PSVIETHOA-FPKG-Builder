//! Dự án GP5 cho Publishing Tools: liệt kê từng tệp của game, kèm các bản đã sửa đặt trong thư mục tạm.
//! Nội dung giống từng byte với `create-gp5-from-folder.py` của bộ công cụ SDK (cộng thư mục rỗng và chunk giữ chỗ).

use std::{
    collections::{BTreeMap, HashSet},
    fmt::Write as _,
    fs::{self, File},
    io::Read as _,
    path::{Path, PathBuf},
    sync::Mutex,
};

use super::{
    casefold::fold,
    covers::Cover,
    json::Json,
    param::{self, ParamEdit, SizeClass},
    playgo::{self, Payload, PlayGo},
    restore::Restored,
    rules, selfs,
    tree::{Input, Tree, Walk},
    ucp,
};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{create_new, create_parent},
    job::JobCtx,
    pipeline,
    text::fold_case,
};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Kind {
    Game,
    Dlc,
}

pub(super) struct Request<'a> {
    pub kind: Kind,
    pub source: &'a Path,
    /// `sce_sys` khôi phục từ máy chủ của Sony, thay cho của nguồn.
    pub restored: Option<&'a Restored>,
    /// `param.json` tự tạo, khi nguồn (dữ liệu DLC) không có.
    pub param: Option<&'a Path>,
    pub skip: HashSet<String>,
    /// Thư mục phải có trong gói dù rỗng (chỗ gắn DLC của bộ giả lập DLC).
    pub keep_dirs: Vec<String>,
    pub passcode: &'a str,
    /// 32 ký tự hex; chỉ DLC dùng.
    pub entitlement_key: &'a str,
    pub chunks: usize,
    pub fill_chunks: bool,
    pub keep_empty_dirs: bool,
    pub keep_ampr: bool,
    pub languages: &'a [String],
    pub edit: &'a ParamEdit,
    pub gp5: &'a Path,
    /// `.gp5-assets/<tên gói>`.
    pub assets: &'a Path,
    /// Chuyển DDS sang PNG; tham số cuối: giữ kênh alpha.
    pub convert: &'a (dyn Fn(&Path, &Path, bool) -> Result<()> + Sync),
    /// Đường dẫn đưa cho SDK (qua bí danh ASCII khi cần).
    pub tool_path: &'a dyn Fn(&Path) -> String,
}

impl Request<'_> {
    /// `sce_sys` để đọc ảnh và bảng PlayGo.
    fn sce_sys(&self) -> PathBuf {
        self.restored.map_or_else(|| self.source.join("sce_sys"), |r| r.sce_sys.clone())
    }
}

#[derive(Debug)]
pub(super) struct Project {
    pub param: PathBuf,
    pub files: Vec<Input>,
    pub covers: Vec<Cover>,
    pub mapped: usize,
    pub bytes: u64,
    pub size: Option<SizeClass>,
    pub log: Vec<String>,
}

pub(super) fn default_scenario_path(gp5: &Path) -> PathBuf {
    gp5.with_extension("playgo-scenario.json")
}

/// Script ghi văn bản kiểu Windows: xuống dòng CRLF.
pub(super) fn write_text(path: &Path, text: &str) -> Result<()> {
    fs::write(path, text.replace('\n', "\r\n")).at(path)
}

pub(super) fn create(request: &Request, ctx: JobCtx) -> Result<Project> {
    if request.passcode.len() != 32 || !request.passcode.bytes().all(|b| matches!(b, b'!'..=b'~')) {
        return Err(Error::invalid("Passcode phải đúng 32 ký tự ASCII."));
    }
    let is_dlc = request.kind == Kind::Dlc;
    let sce_sys = request.assets.join("sce_sys");
    fs::create_dir_all(&sce_sys).at(&sce_sys)?;
    let mut log = Vec::new();
    let mut tree = Walk { root: request.source, skip: &request.skip, keep_keystone: !is_dlc, keep_ampr: request.keep_ampr, cancel: ctx.cancel }.run()?;
    if !is_dlc {
        check_keystone(&tree.files)?;
    }
    if let Some(param) = request.param {
        tree.add("sce_sys/param.json", param)?;
    }
    if let Some(restored) = request.restored {
        use_restored(&mut tree, &restored.files, !is_dlc)?;
    }
    let param_file = tree.files.iter().find(|f| f.rel.eq_ignore_ascii_case("sce_sys/param.json"));
    let param_source = param_file.map(|f| f.path.clone()).ok_or_else(|| Error::invalid("Thiếu sce_sys/param.json."))?;
    let mut param = param::parse(&fs::read(&param_source).at(&param_source)?, &param_source)?;
    if let Some(id) = request.edit.content_id.as_deref().filter(|id| request.param.is_none() && param.str_at("contentId") != Some(*id)) {
        log.push(format!("Content ID → {id}."));
        param.set("contentId", id.into());
        param.set("titleId", id[7..16].into());
    }
    let content_id = param::content_id(&param)?;
    if let Some(old) = param.str_at("contentId").filter(|old| *old != content_id).map(str::to_owned) {
        log.push(format!("! contentId không khớp titleId, sửa trong gói: {old} → {content_id}."));
        param.set("contentId", content_id.as_str().into());
    }
    let language = param::default_language(&param).to_owned();

    let mut extra = recover_images(request, &mut tree, &sce_sys, ctx, &mut log)?;
    let playgo = if is_dlc { None } else { Some(PlayGo::plan(&request.sce_sys(), &language, request.chunks, request.languages, &mut log)?) };
    let scenario = default_scenario_path(request.gp5);
    write_text(&scenario, &playgo.as_ref().map_or_else(|| playgo::default_scenario_json(&language).to_python() + "\n", |p| p.scenario_json.clone()))?;

    repair_selfs(&mut tree.files, &request.assets.join("normalized-self"), ctx, &mut log)?;
    extra.extend(repair_ucps(&mut tree.files, &sce_sys, &request.assets.join("repaired-ucp"), &mut log)?);
    let payloads = playgo.as_ref().map_or_else(Vec::new, |p| if request.fill_chunks { with_fillers(p, &tree.files) } else { p.payloads.clone() });
    for p in &payloads {
        let path = payload_path(request.assets, p);
        create_parent(&path)?;
        create_new(&path)?.set_len(playgo::PAYLOAD_SIZE).at(&path)?;
    }

    let unsupported: Vec<_> = tree.files.iter().map(|f| f.rel.as_str()).filter(|r| !rules::is_package_path(r)).collect();
    if !unsupported.is_empty() {
        return Err(Error::invalid(format!(
            "SDK Sony không nhận tên có dấu, ký tự đặc biệt (% ;) hoặc kết thúc bằng dấu chấm. {} tệp cần đổi tên: {}",
            unsupported.len(),
            brief(&unsupported)
        )));
    }

    let size = if request.kind == Kind::Game { Some(pick_size(&param, &tree.files, &param_source, &extra, payloads.len(), &scenario, &mut log)?) } else { None };
    let changes = if is_dlc {
        param::normalize_dlc(&mut param, request.edit)
    } else {
        let eboot = tree.files.iter().find(|f| f.rel.eq_ignore_ascii_case("eboot.bin"));
        let sdk = eboot.map(|f| selfs::sdk_version(&f.path)).transpose()?.flatten();
        param::normalize_app(&mut param, request.edit, size, sdk)?
    };
    let param_path = sce_sys.join("param.json");
    write_text(&param_path, &(param.to_python() + "\n"))?;
    log.push(format!("param.json: {}", if changes.is_empty() { "giữ nguyên".to_owned() } else { changes.join(" · ") }));

    if !tree.excluded.is_empty() {
        log.push(format!("Không đóng vào gói {} mục: {}", tree.excluded.len(), brief(&tree.excluded)));
    }
    let empty_dirs = empty_dirs(request, &tree);
    if !empty_dirs.is_empty() {
        log.push(format!("Giữ {} thư mục rỗng: {}", empty_dirs.len(), brief(&empty_dirs)));
    }
    if let Some(file) = tree.files.iter_mut().find(|f| f.path == param_source) {
        file.path.clone_from(&param_path);
    }
    let xml = render(request, &content_id, playgo.as_ref(), &scenario, &extra, &payloads, &tree.files, &empty_dirs);
    write_text(request.gp5, &xml)?;
    if let Some(p) = &playgo {
        report_layout(p, &tree.files, &mut log);
    }
    let covers = covers(&request.sce_sys(), &tree.files, &extra);
    Ok(Project {
        param: param_path,
        covers,
        mapped: tree.files.len() + extra.len() + payloads.len() + 1,
        bytes: tree.files.iter().map(|f| f.size).sum(),
        files: tree.files,
        size,
        log,
    })
}

/// Vài mục đầu, đủ để người dùng nhận ra.
pub(super) fn brief<S: AsRef<str>>(items: &[S]) -> String {
    const SHOW: usize = 12;
    let head: Vec<_> = items.iter().take(SHOW).map(AsRef::as_ref).collect();
    head.join(", ") + if items.len() > SHOW { ", …" } else { "" }
}

/// Tệp đã khôi phục thay tệp của nguồn, hoặc thêm vào khi nguồn không có. Tệp SDK tự tạo thì vẫn không đóng.
fn use_restored(tree: &mut Tree, files: &[(String, PathBuf)], keep_keystone: bool) -> Result<()> {
    for (rel, path) in files {
        if let Some(file) = tree.files.iter_mut().find(|f| f.rel.eq_ignore_ascii_case(rel)) {
            file.path.clone_from(path);
            file.size = fs::metadata(path).at(path)?.len();
        } else if rules::skip_reason(rel, keep_keystone).is_none() {
            tree.add(rel, path)?;
        }
    }
    Ok(())
}

fn check_keystone(files: &[Input]) -> Result<()> {
    match files.iter().find(|f| f.rel.eq_ignore_ascii_case(rules::KEYSTONE)) {
        Some(f) if f.size == 96 => Ok(()),
        Some(f) => Err(Error::invalid(format!("sce_sys/keystone dài {} byte, phải đúng 96 byte. Lấy lại tệp này từ bản dump gốc.", f.size))),
        None => Err(Error::invalid("Thiếu sce_sys/keystone (96 byte). Tệp này cần để game đọc được save; lấy từ bản dump gốc.")),
    }
}

fn stem(name: &str) -> &str {
    name.rsplit_once('.').map_or(name, |(s, ext)| if s.is_empty() || ext.is_empty() { name } else { s })
}

/// Kiểu màu PNG mà SDK đòi: 2 = RGB, 6 = RGBA.
fn required_color(png: &str) -> Option<u8> {
    let name = fold(stem(png));
    let base = match name.rsplit_once('_') {
        Some((base, n)) if n.len() == 2 && n.bytes().all(|b| b.is_ascii_digit()) => base,
        _ => name.as_str(),
    };
    match base {
        "icon0" | "pic0" | "pic1" => Some(2),
        "pic2" => Some(6),
        _ => None,
    }
}

fn png_color(path: &Path) -> Option<u8> {
    let mut head = [0u8; 26];
    File::open(path).and_then(|mut f| f.read_exact(&mut head)).ok()?;
    (head.starts_with(b"\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR") && head[24] == 8).then_some(head[25])
}

/// Ảnh PNG trong sce_sys thiếu hoặc sai kiểu màu: dựng lại từ DDS cùng tên. Tệp tạo thêm trả về theo (đích, đường dẫn).
fn recover_images(request: &Request, tree: &mut Tree, out: &Path, ctx: JobCtx, log: &mut Vec<String>) -> Result<Vec<(String, PathBuf)>> {
    struct Job {
        dds: PathBuf,
        name: String,
        alpha: bool,
    }
    let mut dds: Vec<(String, PathBuf)> = Vec::new();
    let dir = request.sce_sys();
    if dir.is_dir() {
        for entry in fs::read_dir(&dir).at(&dir)? {
            let entry = entry.at(&dir)?;
            let name = entry.file_name().to_string_lossy().into_owned();
            if rules::has_ext(&name, ".dds") && stem(&name) != name && !rules::is_junk_file(&name) {
                dds.push((name, entry.path()));
            }
        }
    }
    dds.sort_by_cached_key(|(name, _)| fold(name));
    let mut jobs = Vec::new();
    for (name, path) in dds {
        let png = format!("{}.png", stem(&name));
        let required = required_color(&png);
        let target = fold(&format!("sce_sys/{png}"));
        if let Some(i) = tree.files.iter().position(|f| fold(&f.rel) == target) {
            if required.is_none_or(|r| png_color(&tree.files[i].path) == Some(r)) {
                continue;
            }
            let bad = tree.files.remove(i);
            log.push(format!("! {} sai kiểu màu, dựng lại từ {name}.", bad.rel));
        }
        jobs.push(Job { dds: path, name: png, alpha: required != Some(2) });
    }
    for f in tree.files.iter().filter(|f| rules::has_ext(&f.rel, ".png") && f.rel.matches('/').count() == 1 && fold(&f.rel).starts_with("sce_sys/")) {
        if let Some(required) = required_color(&f.rel["sce_sys/".len()..]).filter(|r| png_color(&f.path) != Some(*r)) {
            let mode = if required == 2 { "RGB" } else { "RGBA" };
            return Err(Error::invalid(format!("{} phải là PNG {mode} 8 bit, và không có DDS cùng tên để dựng lại.", f.rel)));
        }
    }
    let threads = pipeline::thread_count(0).div_ceil(2).clamp(2, 8);
    pipeline::for_each(
        &jobs,
        threads,
        ctx.cancel,
        || Ok(()),
        |(), job| {
            let target = out.join(&job.name);
            (request.convert)(&job.dds, &target, job.alpha)?;
            if png_color(&target) == Some(if job.alpha { 6 } else { 2 }) {
                Ok(())
            } else {
                Err(Error::corrupt(format!("Không dựng được {} từ {}.", job.name, job.dds.display())))
            }
        },
    )?;
    if !jobs.is_empty() {
        log.push(format!("Dựng {} ảnh PNG từ DDS: {}", jobs.len(), brief(&jobs.iter().map(|j| j.name.as_str()).collect::<Vec<_>>())));
    }
    Ok(jobs.into_iter().map(|j| (format!("sce_sys/{}", j.name), out.join(j.name))).collect())
}

/// Ảnh PNG nằm ngay trong sce_sys mà ở đó có DDS cùng tên.
fn covers(sce_sys: &Path, files: &[Input], extra: &[(String, PathBuf)]) -> Vec<Cover> {
    let all = files.iter().map(|f| (&f.rel, &f.path)).chain(extra.iter().map(|(rel, path)| (rel, path)));
    all.filter_map(|(rel, png)| {
        let (dir, name) = rel.split_once('/')?;
        let direct = dir.eq_ignore_ascii_case("sce_sys") && !name.contains('/') && rules::has_ext(name, ".png");
        let dds = sce_sys.join(format!("{}.dds", stem(name)));
        (direct && dds.is_file()).then(|| Cover { png: png.clone(), dds })
    })
    .collect()
}

fn repair_selfs(files: &mut [Input], out: &Path, ctx: JobCtx, log: &mut Vec<String>) -> Result<()> {
    let found = Mutex::new(Vec::new());
    let indexed: Vec<_> = files.iter().enumerate().filter(|(_, f)| f.size >= 0x20).collect();
    pipeline::for_each(
        &indexed,
        pipeline::thread_count(0).min(8),
        ctx.cancel,
        || Ok(()),
        |(), (i, f)| {
            if let Some(repair) = selfs::plan(&f.path)? {
                found.lock().map_err(|_| Error::Internal("khoá bị hỏng"))?.push((*i, repair));
            }
            Ok(())
        },
    )?;
    let mut found = found.into_inner().map_err(|_| Error::Internal("khoá bị hỏng"))?;
    found.sort_unstable_by_key(|(i, _)| *i);
    for (i, repair) in found {
        let file = &mut files[i];
        let target = out.join(file.rel.replace('/', "\\"));
        selfs::write(&file.path, &target, repair, ctx.cancel)?;
        log.push(format!("Sửa header {}: {}.", file.rel, repair.describe()));
        file.size = fs::metadata(&target).at(&target)?.len();
        file.path = target;
    }
    Ok(())
}

/// Trả về các UCP phải thêm vì nguồn không có.
fn repair_ucps(files: &mut [Input], generated: &Path, out: &Path, log: &mut Vec<String>) -> Result<Vec<(String, PathBuf)>> {
    let view: Vec<_> = files.iter().map(|f| (f.rel.as_str(), f.path.as_path())).collect();
    let fixes = ucp::prepare_uds(&view, generated, log)?;
    let handled: HashSet<_> = fixes.iter().filter_map(|f| f.index).collect();
    let mut added = Vec::new();
    for fix in fixes {
        match fix.index {
            Some(i) => {
                files[i].size = fs::metadata(&fix.path).at(&fix.path)?.len();
                files[i].path = fix.path;
            }
            None => added.push((fix.rel, fix.path)),
        }
    }
    let mut broken = Vec::new();
    for (i, file) in files.iter_mut().enumerate() {
        if handled.contains(&i) || !ucp::is_candidate(&file.rel) || file.size > ucp::MAX_SIZE {
            continue;
        }
        match ucp::inspect(fs::read(&file.path).at(&file.path)?) {
            ucp::State::Good => {}
            ucp::State::Fixed(data) => {
                let target = out.join(file.rel.replace('/', "\\"));
                create_parent(&target)?;
                fs::write(&target, data).at(&target)?;
                log.push(format!("Sửa mã băm của {}, giữ nguyên nội dung.", file.rel));
                file.path = target;
            }
            ucp::State::Broken(why) => broken.push(format!("{} ({why})", file.rel)),
        }
    }
    if broken.is_empty() {
        Ok(added)
    } else {
        Err(Error::invalid(format!("Tệp cúp bị hỏng, SDK Sony sẽ từ chối cả gói: {}. Lấy lại từ bản dump gốc hoặc xoá các tệp này rồi đóng lại.", brief(&broken))))
    }
}

/// Tệp giữ chỗ cho ngôn ngữ, cộng một tệp cho mỗi chunk trống: PS5 coi chunk trống là chưa cài và treo ở "Đang cài đặt 0 GB".
fn with_fillers(playgo: &PlayGo, files: &[Input]) -> Vec<Payload> {
    let mut payloads = playgo.payloads.clone();
    let mut occupied = vec![false; playgo.chunks.len()];
    occupied[0] = true;
    let in_files = files.iter().filter(|f| f.size > 0).filter_map(|f| playgo.source_chunk(&f.rel).map(|(chunk, _)| chunk));
    for chunk in payloads.iter().map(|p| p.chunk).chain(in_files) {
        occupied[chunk] = true;
    }
    let mut taken: HashSet<_> = files.iter().map(|f| fold_case(&f.rel)).chain(payloads.iter().map(|p| fold_case(&p.rel))).collect();
    for (id, _) in playgo.chunks.iter().enumerate().filter(|(id, c)| c.declared && !occupied[*id]) {
        let mut rel = format!("playgo-chunks/{id:03}.bin");
        let mut n = 2;
        while !taken.insert(rel.clone()) {
            rel = format!("playgo-chunks/{id:03}-{n}.bin");
            n += 1;
        }
        payloads.push(Payload { rel, chunk: id });
    }
    payloads
}

fn payload_path(assets: &Path, payload: &Payload) -> PathBuf {
    assets.join(payload.rel.replace('/', "\\"))
}

fn pick_size(param: &Json, files: &[Input], param_source: &Path, extra: &[(String, PathBuf)], payloads: usize, scenario: &Path, log: &mut Vec<String>) -> Result<SizeClass> {
    let mut bytes: u64 = files.iter().filter(|f| f.path != param_source).map(|f| f.size).sum();
    for path in extra.iter().map(|(_, p)| p.as_path()).chain([scenario]) {
        bytes += fs::metadata(path).at(path)?.len();
    }
    bytes += payloads as u64 * playgo::PAYLOAD_SIZE;
    // Tệp game trừ param.json, cộng tệp tạo thêm, tệp giữ chỗ, kịch bản, rồi tính cả param.json.
    let count = files.len() + extra.len() + payloads + 1;
    let mount = param::mount_level(param)?;
    let size = param::choose_size(bytes, count, mount)?;
    if size.mount_level != mount {
        log.push(format!("! Hạ kernel.addcontMountLevel {mount} → {} trong gói để vừa cỡ.", size.mount_level));
    }
    if size.estimated > param::LV2_LIMIT {
        log.push("! Game chưa nén vượt mức lớn nhất của SDK 2.79; SDK sẽ quyết định theo cỡ sau khi nén.".to_owned());
    }
    Ok(size)
}

fn empty_dirs(request: &Request, tree: &Tree) -> Vec<String> {
    let mut occupied = HashSet::new();
    for file in &tree.files {
        let mut dir = file.rel.as_str();
        while let Some((parent, _)) = dir.rsplit_once('/') {
            if !occupied.insert(fold_case(parent)) {
                break;
            }
            dir = parent;
        }
    }
    let mut out: Vec<String> = Vec::new();
    for dir in request.keep_dirs.iter().chain(tree.empty_dirs.iter().filter(|_| request.keep_empty_dirs)).map(|d| d.trim_matches('/')) {
        let root = dir.split('/').next().unwrap_or_default();
        let dropped = dir.is_empty()
            || !rules::is_package_path(dir)
            || dir.split('/').any(rules::is_junk_dir)
            || fold(root) == "sce_sys"
            || rules::skip_root_dir(root).is_some()
            || dir.match_indices('/').map(|(i, _)| &dir[..i]).chain([dir]).any(|d| request.skip.contains(&fold_case(d)));
        // `insert` vừa kiểm tra thư mục đã có tệp, vừa chặn mục trùng.
        if !dropped && occupied.insert(fold_case(dir)) {
            out.push(dir.to_owned());
        }
    }
    out
}

fn escape(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    for c in value.chars() {
        match c {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\r' => out.push_str("&#13;"),
            '\n' => out.push_str("&#10;"),
            '\t' => out.push_str("&#09;"),
            c => out.push(c),
        }
    }
    out
}

/// Ghi XML theo đúng cách ElementTree của Python: thụt 2 dấu cách, thuộc tính theo thứ tự chèn, không xuống dòng cuối.
struct Xml(String);

impl Xml {
    fn open(&mut self, level: usize, name: &str, attributes: &[(&str, &str)]) {
        // Ghi vào String không bao giờ lỗi.
        let _ = write!(self.0, "{:1$}<{name}", "", level * 2);
        for (key, value) in attributes {
            let _ = write!(self.0, " {key}=\"{}\"", escape(value));
        }
    }

    fn empty(&mut self, level: usize, name: &str, attributes: &[(&str, &str)]) {
        self.open(level, name, attributes);
        self.0.push_str(" />\n");
    }

    fn text(&mut self, level: usize, name: &str, attributes: &[(&str, &str)], text: &str) {
        self.open(level, name, attributes);
        let _ = writeln!(self.0, ">{text}</{name}>");
    }

    fn start(&mut self, level: usize, name: &str, attributes: &[(&str, &str)]) {
        self.open(level, name, attributes);
        self.0.push_str(">\n");
    }

    fn end(&mut self, level: usize, name: &str) {
        let _ = writeln!(self.0, "{:1$}</{name}>", "", level * 2);
    }

    fn file(&mut self, rel: &str, source: &str, chunk: usize, stored: bool) {
        let chunk = chunk.to_string();
        let attributes = [("dst_path", rel), ("src_path", source), ("chunk", chunk.as_str()), ("pfs_compression", "disable")];
        self.empty(2, "file", if stored { &attributes } else { &attributes[..3] });
    }
}

#[expect(clippy::too_many_arguments, reason = "chỉ gọi một chỗ, gom thành struct không rõ hơn")]
fn render(
    request: &Request,
    content_id: &str,
    playgo: Option<&PlayGo>,
    scenario: &Path,
    extra: &[(String, PathBuf)],
    payloads: &[Payload],
    files: &[Input],
    empty_dirs: &[String],
) -> String {
    let mut xml = Xml(String::with_capacity(4096 + files.len() * 200));
    xml.0.push_str("<?xml version='1.0' encoding='utf-8'?>\n");
    xml.start(0, "psproject", &[("fmt", "gp5")]);
    xml.start(1, "volume", &[]);
    xml.text(2, "volume_type", &[], if playgo.is_some() { "prospero_app" } else { "prospero_ac" });
    let package = [("passcode", request.passcode), ("content_id", content_id), ("entitlement_key", request.entitlement_key)];
    xml.empty(2, "package", if playgo.is_some() { &package[..2] } else { &package });
    if let Some(p) = playgo {
        render_chunks(&mut xml, p);
    }
    xml.end(1, "volume");
    xml.start(1, "files", &[]);
    let chunk = |rel: &str| playgo.and_then(|p| p.source_chunk(rel)).map_or(0, |(chunk, _)| chunk);
    let tool = request.tool_path;
    xml.file("sce_sys/playgo-scenario.json", &tool(scenario), chunk("sce_sys/playgo-scenario.json"), false);
    for (rel, path) in extra {
        xml.file(rel, &tool(path), chunk(rel), false);
    }
    for p in payloads {
        xml.file(&p.rel, &tool(&payload_path(request.assets, p)), p.chunk, true);
    }
    for f in files {
        xml.file(&f.rel, &tool(&f.path), chunk(&f.rel), false);
    }
    for dir in empty_dirs {
        xml.empty(2, "empty_dir", &[("dst_path", dir)]);
    }
    xml.end(1, "files");
    xml.0.push_str("</psproject>");
    xml.0
}

fn render_chunks(xml: &mut Xml, p: &PlayGo) {
    xml.start(2, "chunk_info", &[("chunk_count", &p.chunks.len().to_string()), ("scenario_count", &p.scenarios.len().to_string())]);
    xml.start(3, "chunks", &[("supported_languages", &p.languages), ("default_language", &p.default_language)]);
    for (id, c) in p.chunks.iter().enumerate().filter(|(_, c)| c.declared) {
        xml.empty(4, "chunk", &[("id", &id.to_string()), ("label", &c.label), ("layer_no", "0"), ("languages", &c.languages)]);
    }
    xml.end(3, "chunks");
    xml.start(3, "scenarios", &[("default_id", &p.default_scenario.to_string())]);
    for s in &p.scenarios {
        let attributes = [("id", &*s.id.to_string()), ("type", &s.kind), ("initial_chunk_count", &s.initial.to_string()), ("label", &s.label)];
        xml.text(4, "scenario", &attributes, &playgo::ranges(&s.chunks));
    }
    xml.end(3, "scenarios");
    xml.end(2, "chunk_info");
}

/// Nói rõ khi bản dump thiếu tệp so với bảng PlayGo của gói gốc.
fn report_layout(p: &PlayGo, files: &[Input], log: &mut Vec<String>) {
    let Some(source) = &p.source else {
        log.push(format!("PlayGo: {} chunk dự phòng, ngôn ngữ {}.", p.chunks.len(), p.languages));
        return;
    };
    let placed: HashSet<_> = files.iter().filter_map(|f| p.source_chunk(&f.rel)).map(|(_, hash)| hash).collect();
    log.push(format!("PlayGo: giữ bố cục gốc {} chunk, {} / {} tệp có trong bảng.", p.chunks.len(), placed.len(), files.len()));
    let generated: HashSet<_> = rules::playgo_generated_paths().map(|path| source.hash(&path)).collect();
    let mut missing = BTreeMap::<usize, usize>::new();
    for (hash, chunk) in &source.files {
        if !placed.contains(hash) && !generated.contains(hash) {
            *missing.entry(*chunk).or_default() += 1;
        }
    }
    if !missing.is_empty() {
        let list: Vec<_> = missing.iter().map(|(chunk, n)| format!("chunk {chunk}: {n} tệp")).collect();
        log.push(format!("! Bản dump thiếu tệp so với gói gốc ({}).", brief(&list)));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::job::{CancelToken, Progress};

    const PARAM: &str = r#"{"applicationCategoryType":0,"contentId":"EP0001-PPSA00001_00-TESTGAME00000001","contentVersion":"01.000.000",
        "localizedParameters":{"defaultLanguage":"en-US","en-US":{"titleName":"Game"}},"sdkVersion":"0x0900000000000000","requiredSystemSoftwareVersion":"0x0900000000000000"}"#;

    struct Fixture(tempfile::TempDir);

    impl Fixture {
        fn new(files: &[(&str, &[u8])]) -> Self {
            let f = Self(tempfile::tempdir().expect("tạm"));
            for (rel, data) in files {
                let p = f.0.path().join("game").join(rel);
                fs::create_dir_all(p.parent().expect("có cha")).expect("mkdir");
                fs::write(p, data).expect("ghi");
            }
            fs::create_dir_all(f.0.path().join("out")).expect("mkdir");
            f
        }

        fn build(&self, kind: Kind, chunks: usize) -> Result<(Project, String)> {
            self.build_with(kind, chunks, None)
        }

        fn build_with(&self, kind: Kind, chunks: usize, restored: Option<&Restored>) -> Result<(Project, String)> {
            let root = self.0.path();
            let (cancel, gp5) = (CancelToken::new(), root.join("out/g.gp5"));
            let ctx = JobCtx { cancel: &cancel, on_progress: &|_: Progress| {}, on_log: &|_| {} };
            let request = Request {
                kind,
                source: &root.join("game"),
                restored,
                param: None,
                skip: HashSet::new(),
                keep_dirs: vec!["addcont0".into()],
                passcode: &"0".repeat(32),
                entitlement_key: &"0".repeat(32),
                chunks,
                languages: &[],
                fill_chunks: true,
                keep_empty_dirs: true,
                keep_ampr: false,
                edit: &ParamEdit::default(),
                gp5: &gp5,
                assets: &root.join("out/.gp5-assets/g"),
                convert: &|_, to, alpha| fs::write(to, png(if alpha { 6 } else { 2 })).at(to),
                tool_path: &|p| p.strip_prefix(root).expect("trong tạm").to_string_lossy().replace('\\', "/"),
            };
            let project = create(&request, ctx)?;
            Ok((project, fs::read_to_string(&gp5).at(&gp5)?))
        }
    }

    fn png(color: u8) -> Vec<u8> {
        let mut p = b"\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR\0\0\x02\0\0\0\x02\0\x08".to_vec();
        p.push(color);
        p
    }

    #[test]
    fn game_project_lists_every_input_in_script_order() {
        let f = Fixture::new(&[
            ("eboot.bin", b"x"),
            ("Data/a&b.pak", b"1234"),
            ("addcont0/._x", b"r"),
            ("sce_sys/param.json", PARAM.as_bytes()),
            ("sce_sys/keystone", &[1; 96]),
            ("sce_sys/icon0.png", &png(6)),
            ("sce_sys/icon0.dds", b"dds"),
        ]);
        let (project, xml) = f.build(Kind::Game, 3).expect("dựng");
        let want = "<?xml version='1.0' encoding='utf-8'?>
<psproject fmt=\"gp5\">
  <volume>
    <volume_type>prospero_app</volume_type>
    <package passcode=\"00000000000000000000000000000000\" content_id=\"EP0001-PPSA00001_00-TESTGAME00000001\" />
    <chunk_info chunk_count=\"3\" scenario_count=\"1\">
      <chunks supported_languages=\"en-US\" default_language=\"en-US\">
        <chunk id=\"0\" label=\"Chunk #0\" layer_no=\"0\" languages=\"en-US\" />
        <chunk id=\"1\" label=\"Chunk #1\" layer_no=\"0\" languages=\"en-US\" />
        <chunk id=\"2\" label=\"Chunk #2\" layer_no=\"0\" languages=\"en-US\" />
      </chunks>
      <scenarios default_id=\"0\">
        <scenario id=\"0\" type=\"playmode\" initial_chunk_count=\"3\" label=\"Scenario #0\">0-2</scenario>
      </scenarios>
    </chunk_info>
  </volume>
  <files>
    <file dst_path=\"sce_sys/playgo-scenario.json\" src_path=\"out/g.playgo-scenario.json\" chunk=\"0\" />
    <file dst_path=\"sce_sys/icon0.png\" src_path=\"out/.gp5-assets/g/sce_sys/icon0.png\" chunk=\"0\" />
    <file dst_path=\"playgo-languages/01-en-US.bin\" src_path=\"out/.gp5-assets/g/playgo-languages/01-en-US.bin\" chunk=\"1\" pfs_compression=\"disable\" />
    <file dst_path=\"playgo-chunks/002.bin\" src_path=\"out/.gp5-assets/g/playgo-chunks/002.bin\" chunk=\"2\" pfs_compression=\"disable\" />
    <file dst_path=\"Data/a&amp;b.pak\" src_path=\"game/Data/a&amp;b.pak\" chunk=\"0\" />
    <file dst_path=\"eboot.bin\" src_path=\"game/eboot.bin\" chunk=\"0\" />
    <file dst_path=\"sce_sys/keystone\" src_path=\"game/sce_sys/keystone\" chunk=\"0\" />
    <file dst_path=\"sce_sys/param.json\" src_path=\"out/.gp5-assets/g/sce_sys/param.json\" chunk=\"0\" />
    <empty_dir dst_path=\"addcont0\" />
  </files>
</psproject>";
        assert_eq!(xml.replace("\r\n", "\n"), want);
        assert_eq!((project.mapped, project.size.map(|s| s.attribute_pub)), (8, Some(0)));
    }

    #[test]
    fn restored_metadata_takes_the_place_of_the_dump() {
        let f = Fixture::new(&[("eboot.bin", b"1"), ("sce_sys/param.json", PARAM.as_bytes()), ("sce_sys/keystone", &[1; 96]), ("sce_sys/icon0.png", b"hong")]);
        let sys = f.0.path().join("moi/sce_sys");
        fs::create_dir_all(sys.join("changeinfo")).expect("mkdir");
        let param = PARAM.replace("\"Game\"", "\"Tên mới\"");
        let new: [(&str, &[u8]); 4] = [("param.json", param.as_bytes()), ("icon0.png", &png(2)), ("changeinfo/changeinfo.xml", b"<x/>"), ("playgo-hash-table.dat", b"x")];
        let files = new.map(|(name, data)| {
            fs::write(sys.join(name), data).expect("ghi");
            (format!("sce_sys/{name}"), sys.join(name))
        });
        let (project, xml) = f.build_with(Kind::Game, 1, Some(&Restored { sce_sys: sys, files: files.to_vec() })).expect("dự án");
        for (at, from) in [
            ("sce_sys/icon0.png", "moi/sce_sys/icon0.png"),
            ("sce_sys/changeinfo/changeinfo.xml", "moi/sce_sys/changeinfo/changeinfo.xml"),
            ("sce_sys/keystone", "game/sce_sys/keystone"),
        ] {
            assert!(xml.contains(&format!("dst_path=\"{at}\" src_path=\"{from}\"")), "{at}\n{xml}");
        }
        assert!(!xml.contains("playgo-hash-table"), "SDK tự tạo tệp này");
        assert!(fs::read_to_string(&project.param).expect("param").contains("Tên mới"));
    }

    #[test]
    fn dlc_project_has_no_chunks_and_needs_no_keystone() {
        let f = Fixture::new(&[("data/x.bin", b"1"), ("sce_sys/param.json", PARAM.as_bytes())]);
        let (project, xml) = f.build(Kind::Dlc, 100).expect("dựng");
        assert!(xml.contains("<volume_type>prospero_ac</volume_type>") && xml.contains("entitlement_key=\"0000") && !xml.contains("chunk_info"));
        let param = fs::read_to_string(project.param).expect("đọc");
        assert!(!param.contains("applicationCategoryType") && !param.contains("applicationDrmType"));
    }

    #[test]
    fn unusable_sources_are_refused_with_a_reason() {
        let base: [(&str, &[u8]); 2] = [("sce_sys/param.json", PARAM.as_bytes()), ("sce_sys/keystone", &[1; 96])];
        let refuse = |extra: &[(&str, &[u8])], drop: usize| {
            let files: Vec<_> = base.iter().skip(drop).chain(extra).copied().collect();
            Fixture::new(&files).build(Kind::Game, 2).expect_err("phải từ chối").to_string()
        };
        assert!(refuse(&[], 1).contains("param.json"));
        assert!(refuse(&[("tệp.bin", b"1")], 0).contains("tệp.bin"));
        assert!(refuse(&[("sce_sys/trophy2/t.ucp", b"hong")], 0).contains("t.ucp"));
        assert!(refuse(&[("sce_sys/pic0.png", &png(6))], 0).contains("RGB"));
        let short: [(&str, &[u8]); 2] = [("sce_sys/param.json", PARAM.as_bytes()), ("sce_sys/keystone", b"1")];
        assert!(Fixture::new(&short).build(Kind::Game, 2).expect_err("ngắn").to_string().contains("96"));
    }
}
