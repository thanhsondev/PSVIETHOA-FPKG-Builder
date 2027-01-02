//! Đóng gói PS4 không cần `orbis-pub-cmd`: dựng ảnh PFS nén, metadata, mã băm và chữ ký gói giả theo đúng những gì đo được từ chương trình của Sony bản
//! 3.87, giống từng byte khi cùng hạt giống. Một lượt đọc nguồn, dùng mọi nhân, không có tệp tạm.
//!
//! Chép từ lõi PS4 tự viết của nhóm PSVIETHOA (PS-Viethoa-FPKG-Studio, C#, GPL-3.0-or-later). Phần suy khoá theo LibOrbisPkg (LGPL-3.0).

mod body;
mod dds;
mod deflate;
mod delta;
mod discmap;
mod dxt1;
mod inner;
mod outer;
mod params;
pub(super) mod playgo;
mod seal;
mod selfs;
mod writer;

#[cfg(test)]
mod golden;

use std::{
    collections::{BTreeMap, HashMap, HashSet},
    fs::{self, File},
    path::{Path, PathBuf},
    sync::{LazyLock, OnceLock},
};

use sha2::{Digest as _, Sha256};

use self::{
    body::{Body, Entry, HeaderInfo},
    inner::{BLOCK, BLOCK64, Content, ImageFile, InnerImage},
    outer::OuterKeys,
    params::{DDS_VERSION, NEW_KEYS_VERSION, PATCH_VERSION, PATCHGO_VERSION, PLAYGO_SDK_VERSION, Parameters},
    playgo::{Extent, PlayGo},
    writer::{ImageWriter, Layout, Reserved, Written},
};
use super::pkg::{Package, entry_name};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{create_new, read_exact_at, write_all_at},
    job::{JobCtx, Meter},
    package::crypto::Hash,
    pipeline::{for_each, thread_count},
    text::{fold_case, format_size},
};

/// Tệp mà gói base phải có thì mới làm tham chiếu cho bản update được.
pub(super) const REFERENCE_FILES: [&str; 2] = ["sce_sys/playgo-chunk.dat", discmap::BASE];
/// Giữ tối đa bấy nhiêu byte đã nén trong bộ nhớ để chờ biết vị trí trong gói; quá thì ghi trước, dời sau.
pub(super) const PENDING_LIMIT: u64 = 512 << 20;

/// Tệp hệ thống mà chương trình của Sony đặt trong mọi game và bản update.
static RIGHT_MODULE: &[u8; 15860] = include_bytes!("../../../assets/ps4_right.sprx");
const RIGHT_PATH: &str = "sce_sys/about/right.sprx";
const SYSTEM_FOLDER: &str = "sce_sys/";
const MAX_DEPTH: usize = 7;

const NP_TITLE: u32 = 0x402;
const NP_BIND: u32 = 0x403;
const DELTA_INFO: u32 = 0x408;
const RESERVED: u32 = 0x409;
const PARAM_SFO: u32 = 0x1000;
const PLAYGO_DAT: u32 = 0x1001;
const PLAYGO_SHA: u32 = 0x1002;

/// Thứ tự các mục trong thân gói: (id đầu, id cuối).
const BODY_ORDER: [(u32, u32); 23] = [
    (0x1001, 0x1003),
    (0x1008, 0x100A),
    (0x400, 0x401),
    (0x408, 0x408),
    (0x407, 0x407),
    (0x1000, 0x1000),
    (0x1200, 0x121F),
    (0x1220, 0x1220),
    (0x1006, 0x1006),
    (0x1241, 0x125F),
    (0x1280, 0x129F),
    (0x12A0, 0x12A0),
    (0x12C0, 0x12DF),
    (0x1240, 0x1240),
    (0x100D, 0x100D),
    (0x1004, 0x1005),
    (0x1260, 0x127F),
    (0x1400, 0x14FF),
    (0x100B, 0x100C),
    (0x100E, 0x100E),
    (0x1600, 0x17FF),
    (0x402, 0x403),
    (0x409, 0x409),
];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Kind {
    Application,
    Patch,
    AddContent,
    /// DLC chỉ mở quyền, không có dữ liệu.
    AddContentNoData,
}

pub(super) struct SourceFile {
    /// Đường dẫn trong gói, dấu `/`.
    pub target: String,
    pub path: PathBuf,
    pub chunks: Vec<u16>,
    pub compress: bool,
}

/// Một gói sắp đóng.
pub(super) struct Project<'a> {
    pub kind: Kind,
    pub content_id: &'a str,
    pub passcode: &'a str,
    /// Giờ Unix ghi cho mọi tệp trong gói.
    pub unix_time: i64,
    /// Ngày tạo ghi trong PUBTOOLINFO, dạng `c_date=20270102`.
    pub created: String,
    pub storage_type: &'a str,
    /// APP_TYPE của param.sfo; `None` thì giữ giá trị của nguồn.
    pub app_type: Option<u32>,
    pub entitlement_key: Option<[u8; 16]>,
    /// Gói base mà bản update dựa vào.
    pub base: Option<&'a Path>,
    pub playgo: PlayGo,
    pub files: Vec<SourceFile>,
    /// Mọi thư mục phải có trong gói, kể cả thư mục rỗng.
    pub directories: Vec<String>,
    /// Tính mã băm toàn ảnh. Tắt thì gói mang cờ "bỏ mã băm" như `--skip_digest`.
    pub full_digest: bool,
    /// Chỉ để so với gói của chương trình gốc: dùng đúng hạt giống của gói kia thì mọi byte mã hoá so được.
    pub seed: Option<[u8; 16]>,
    /// Chỉ để kiểm thử đường đi của gói lớn hơn bộ nhớ.
    pub pending_limit: u64,
}

fn invalid_path(path: &str) -> Error {
    Error::invalid(format!("Gói PS4 không nhận tên này: {path}"))
}

/// Ký tự, tên trùng (không phân biệt hoa thường), độ dài tên và độ sâu thư mục: máy và chương trình của Sony đều từ chối nếu sai.
fn check_paths(project: &Project) -> Result<()> {
    let allowed = |c: char| matches!(c, ' '..='~') && !"\"*:;<>?\\|".contains(c);
    let mut seen = HashSet::new();
    for path in project.files.iter().map(|f| &f.target).chain(&project.directories) {
        if path.is_empty() || !path.chars().all(allowed) || path.split('/').any(|p| p.is_empty() || p.len() > 255) {
            return Err(invalid_path(path));
        }
    }
    for f in &project.files {
        if !seen.insert(fold_case(&f.target)) {
            return Err(Error::invalid(format!("Hai tệp trùng tên trong gói: {}.", f.target)));
        }
        if f.target.split('/').count() > MAX_DEPTH + 1 {
            return Err(Error::invalid(format!("Thư mục lồng quá {MAX_DEPTH} cấp: {}.", f.target)));
        }
    }
    match project.directories.iter().find(|d| d.split('/').count() > MAX_DEPTH) {
        Some(deep) => Err(Error::invalid(format!("Thư mục lồng quá {MAX_DEPTH} cấp: {deep}."))),
        None => Ok(()),
    }
}

fn check_parameters(parameters: &Parameters, project: &Project) -> Result<()> {
    let sfo = &parameters.sfo;
    let wrong = |key: &str, why: &str| Err(Error::invalid(format!("param.sfo có {key} = {:?}: {why}.", sfo.text(key))));
    let version = |key: &str| {
        let text = sfo.text(key);
        text.len() == 5 && text.bytes().enumerate().all(|(i, b)| if i == 2 { b == b'.' } else { b.is_ascii_digit() })
    };
    if sfo.text("CONTENT_ID") != project.content_id {
        return wrong("CONTENT_ID", "khác mã của gói");
    }
    if sfo.text("TITLE_ID") != project.content_id[7..16] {
        return wrong("TITLE_ID", "không khớp CONTENT_ID");
    }
    if sfo.text("FORMAT") != "obs" {
        return wrong("FORMAT", "phải là obs");
    }
    match project.kind {
        Kind::Application if sfo.text("APP_VER") != "01.00" => return wrong("APP_VER", "gói game phải là 01.00, bản mới hơn thì đóng thành update"),
        Kind::Patch if !version("APP_VER") || sfo.text("APP_VER").as_str() <= "01.00" => return wrong("APP_VER", "update phải cao hơn 01.00"),
        _ => {}
    }
    if version("VERSION") { Ok(()) } else { wrong("VERSION", "phải có dạng 01.00") }
}

/// Số mục của từng tệp `sce_sys` mà máy đọc ngoài PFS.
static ENTRY_IDS: LazyLock<HashMap<String, u32>> = LazyLock::new(|| (0x400..0x1800).map(|id| (entry_name(id), id)).filter(|(name, _)| !name.starts_with("_unknown/")).collect());

/// Những gì bản update lấy từ gói base. Gói base chỉ được đọc.
struct Base {
    package: Package,
    digests: (Hash, Hash),
    playgo: Vec<u8>,
    discmap: Vec<u8>,
    system: u32,
    sdk: u32,
}

impl Base {
    fn open(path: &Path, passcode: &str) -> Result<Self> {
        let package = Package::open_with(path, passcode)?;
        let read = |name: &str| package.find_file(name).ok_or_else(|| Error::invalid(format!("Gói base thiếu {name}."))).and_then(|f| package.read(f));
        let (playgo, discmap) = (read(REFERENCE_FILES[0])?, read(REFERENCE_FILES[1])?);
        let (system, sdk) = (package.sfo.integer("SYSTEM_VER"), Parameters::recorded_sdk(&package.sfo));
        Ok(Self { digests: package.origin_digests()?, playgo, discmap, system, sdk, package })
    }
}

/// Mở một tệp nguồn: SELF và ELF để nguyên không nén, ELF trần được gói thành SELF giả. DLC (`application` tắt) không được có tệp chạy.
fn load(file: &SourceFile, application: bool, ctx: JobCtx) -> Result<(ImageFile, u32)> {
    let length = fs::metadata(&file.path).at(&file.path)?.len();
    let mut head = [0u8; 4];
    if length >= 4 {
        read_exact_at(&File::open(&file.path).at(&file.path)?, &mut head, 0).at(&file.path)?;
    }
    let kind = selfs::identify(&head);
    let (mut content, mut sdk) = (Content::File { path: file.path.clone(), length }, 0);
    if kind != selfs::Kind::Other {
        if !application {
            return Err(Error::invalid(format!("{} là tệp chạy (ELF/SELF), gói DLC PS4 không được chứa.", file.target)));
        }
        let data = fs::read(&file.path).at(&file.path)?;
        sdk = selfs::sdk_version(&data);
        if kind == selfs::Kind::Elf {
            let made = selfs::make_fake_self(&data).ok_or_else(|| Error::invalid(format!("{} là ELF nhưng không phải của PS4, máy không chạy được.", file.target)))?;
            ctx.log(format!("Đổi ELF thành SELF giả: {}.", file.target));
            content = Content::Memory(made);
        }
    }
    let compress = file.compress && kind == selfs::Kind::Other && length > 0;
    Ok((ImageFile::new(file.target.clone(), content, compress, file.chunks.clone()), sdk))
}

/// Mở mọi tệp của ảnh trên nhiều luồng (trình diệt virus quét mỗi tệp ở lần mở đầu), giữ nguyên thứ tự. Kèm SDK cao nhất trong các tệp chạy.
fn load_all(files: &[SourceFile], application: bool, ctx: JobCtx) -> Result<(Vec<ImageFile>, u32)> {
    let slots: Vec<(&SourceFile, OnceLock<(ImageFile, u32)>)> = files.iter().map(|f| (f, OnceLock::new())).collect();
    for_each(
        &slots,
        thread_count(0),
        ctx.cancel,
        || Ok(()),
        |(), (file, slot)| {
            let _ = slot.set(load(file, application, ctx)?);
            Ok(())
        },
    )?;
    let loaded: Vec<_> = slots.into_iter().filter_map(|(_, slot)| slot.into_inner()).collect();
    let sdk = loaded.iter().map(|(_, sdk)| *sdk).max().unwrap_or(0);
    Ok((loaded.into_iter().map(|(file, _)| file).collect(), sdk))
}

/// Đóng gói vào `target` (tệp mới, hỏng giữa chừng thì người gọi xoá).
pub(super) fn build(mut project: Project, target: &Path, threads: usize, ctx: JobCtx) -> Result<()> {
    check_paths(&project)?;
    let threads = thread_count(threads);
    let (patch, application) = (project.kind == Kind::Patch, matches!(project.kind, Kind::Application | Kind::Patch));
    let base = match (patch, project.base) {
        (true, Some(path)) => Some(Base::open(path, project.passcode)?),
        (true, None) => return Err(Error::Internal("update thiếu gói base")),
        _ => None,
    };
    if let Some(base) = &base
        && let Some((old, new)) = project.playgo.check_against(&base.playgo)?
    {
        ctx.log(format!("! Update có {new} chunk PlayGo, base có {old}."));
    }
    let mut system = BTreeMap::new();
    let mut inner = Vec::new();
    for file in std::mem::take(&mut project.files) {
        let name = file.target.strip_prefix(SYSTEM_FOLDER).map(str::to_ascii_lowercase);
        match name.and_then(|n| ENTRY_IDS.get(&n).map(|id| (*id, n))) {
            Some((id, name)) => {
                system.insert(id, (name, file.path));
            }
            None => inner.push(file),
        }
    }
    let (mut image_files, sdk) = load_all(&inner, application, ctx)?;
    let (_, sfo) = system.get(&PARAM_SFO).ok_or_else(|| Error::invalid("Thiếu sce_sys\\param.sfo."))?;
    let mut parameters = Parameters::parse(&fs::read(sfo).at(sfo)?)?;
    check_parameters(&parameters, &project)?;

    // Tệp công cụ tự thêm vào ảnh, đứng trước tệp của game; discmap được tạo sau, khi đã biết phiên bản hệ thống.
    let mut generated = Vec::new();
    if application {
        if image_files.iter().all(|f| f.path != RIGHT_PATH) {
            generated.push(ImageFile::new(RIGHT_PATH.into(), Content::Memory(RIGHT_MODULE.to_vec()), false, vec![0]));
        }
        if let Some(base) = &base {
            generated.push(ImageFile::new(discmap::BASE.into(), Content::Memory(base.discmap.clone()), true, vec![0]));
        }
        let records = discmap::record_bytes(generated.iter().chain(&image_files));
        let required = [
            parameters.required_version(system.keys().copied()),
            project.playgo.required_version,
            discmap::required_version(records),
            if patch { PATCH_VERSION } else { 0 },
            base.as_ref().map_or(0, |b| b.system),
        ];
        parameters.apply_application(sdk, base.as_ref().map_or(sdk, |b| b.sdk), required.into_iter().max().unwrap_or(0), project.app_type);
        if parameters.sdk != 0 {
            ctx.log(format!("SDK của game: {:x}.{:02x}.", parameters.sdk >> 24, parameters.sdk >> 16 & 0xFF));
        }
    }
    parameters.set_tool_info(&project.created, project.storage_type, None);

    let content_type = match project.kind {
        Kind::Application | Kind::Patch => seal::GAME,
        Kind::AddContent => seal::DLC,
        Kind::AddContentNoData => seal::DLC_NO_DATA,
    };
    let mut entries = metadata(&project, &system, &parameters, application, ctx)?;
    if patch && project.full_digest {
        entries.push(Entry::new(DELTA_INFO, "", Vec::new()));
    }
    if !patch {
        let key = project.entitlement_key.as_ref();
        entries.push(Entry::new(0x400, "", seal::license(project.content_id, content_type, key)).flags(0x8000_0000, 0x3000));
        entries.push(Entry::new(0x401, "", seal::license_info(project.content_id, content_type, key)).flags(0x8000_0000, 0x2000));
    }

    // Ảnh bên trong.
    let mut map_bytes = 0;
    if application {
        let records = discmap::record_bytes(generated.iter().chain(&image_files));
        let name = if patch { discmap::PATCH } else { discmap::BASE };
        let map = ImageFile::new(name.into(), Content::Zero(discmap::file_size(parameters.system, records)), false, vec![0]);
        map_bytes = records + discmap::record_bytes(std::iter::once(&map)) - discmap::HEADER; // tệp này có bản ghi của chính nó
        generated.push(map);
    }
    let map_file = generated.len().checked_sub(1);
    generated.append(&mut image_files);
    // Bản update theo SDK cao hơn trong hai SDK của nó và của base.
    let newest = parameters.sdk.max(base.as_ref().map_or(0, |b| b.sdk));
    let data_sdk = if newest >= PLAYGO_SDK_VERSION { newest } else { 0 };
    let image = InnerImage::build(generated, &project.directories, project.unix_time, data_sdk != 0)?;
    let patchgo = patch && parameters.system >= PATCHGO_VERSION;
    let extents = if application { extents(&image) } else { Vec::new() };
    if application {
        entries.push(Entry::new(PLAYGO_DAT, "playgo-chunk.dat", project.playgo.chunk_dat(project.content_id, &extents, data_sdk, patchgo)));
        entries.push(Entry::new(PLAYGO_SHA, "playgo-chunk.sha", Vec::new()));
        entries.push(Entry::new(0x1003, "playgo-manifest.xml", project.playgo.manifest()));
        if let Some(base) = &base {
            entries.push(Entry::new(0x1008, "app/playgo-chunk.dat", base.playgo.clone()));
        }
    }
    entries.sort_by_key(|e| rank(e.id));

    let new_keys = parameters.system >= NEW_KEYS_VERSION;
    let seed = project.seed.unwrap_or_else(|| default_seed(&project, &parameters));
    let body = Body::new(project.content_id, project.passcode, entries, patch, new_keys.then_some(seed));
    let keys = OuterKeys::new(&body.ekpfs, seed, new_keys);
    let layout_for = |length: u64| {
        let blocks = length.div_ceil(BLOCK64);
        let mut layout = Layout { pfs: 0, indirect: writer::indirect_blocks(blocks) };
        loop {
            let outer = layout.data_block() + blocks;
            let reserve = if patch && !project.full_digest { delta::reserved(outer) } else { 0 };
            let next = body.offset_with(reserve, |id| match id {
                PLAYGO_SHA => Some(4 * (layout.pfs / BLOCK64 + outer)),
                DELTA_INFO => Some(delta::file_size(outer)),
                _ => None,
            });
            if next == layout.pfs {
                return layout;
            }
            layout.pfs = next;
        }
    };

    let output = create_new(target)?;
    let mut written = None;
    if project.kind != Kind::AddContentNoData {
        let total: u64 = image.files.iter().map(|f| f.content.len()).sum();
        let (meter, last) = (Meter::new(ctx, total), std::cell::Cell::new((0, 0)));
        let progress = |read: u64, packed: u64| {
            let (old_read, old_packed) = last.replace((read, packed));
            meter.add_packed(read - old_read, packed - old_packed);
            meter.add(read - old_read, || format!("Đọc và nén {}", format_size(total)));
        };
        let (moving, moved) = (std::cell::OnceCell::new(), std::cell::Cell::new(0));
        let move_progress = |done: u64, total: u64| moving.get_or_init(|| Meter::new(ctx, total)).add(done - moved.replace(done), || "Dời dữ liệu về đúng chỗ".to_owned());
        let fill = |offsets: &[u64], layout: Layout, outer: u64| {
            let start = layout.pfs + layout.data_block() * BLOCK64;
            discmap::build(&image.files, offsets, start, layout.pfs / BLOCK64 + outer, parameters.system)
        };
        let writer = ImageWriter {
            image: &image,
            output: &output,
            output_path: target,
            keys: &keys,
            layout_for: &layout_for,
            unix_time: project.unix_time,
            threads,
            pending_limit: project.pending_limit,
            want_hashes: patch && project.full_digest,
            cancel: ctx.cancel,
            progress: &progress,
            move_progress: &move_progress,
        };
        written = Some(writer.run(map_file.map(|file| Reserved { file, bytes: map_bytes, fill: &fill }).as_ref())?);
        meter.finish();
    }
    ctx.cancel.check()?;
    let finish = Finish { project: &project, parameters, base: base.as_ref(), body, extents: &extents, data_sdk, patchgo, seed, content_type, output: &output, target, threads };
    finish.run(written.as_ref(), ctx)
}

/// Tệp `sce_sys` nằm ngoài PFS, kèm ảnh DDS tạo từ PNG.
fn metadata(project: &Project, system: &BTreeMap<u32, (String, PathBuf)>, parameters: &Parameters, application: bool, ctx: JobCtx) -> Result<Vec<Entry>> {
    let mut entries = Vec::new();
    for (&id, (name, path)) in system {
        ctx.cancel.check()?;
        let data = if id == PARAM_SFO { parameters.sfo.to_bytes() } else { fs::read(path).at(path)? };
        if id == NP_TITLE {
            let own = data.starts_with(b"NPTD") && data.len() >= 160 && data[0x10..0x1C] == project.content_id.as_bytes()[7..19];
            own.then_some(()).ok_or_else(|| Error::invalid("nptitle.dat không phải của game này."))?;
        }
        if id == 0x1240 && !data.starts_with(b"RIFF") {
            return Err(Error::invalid("snd0.at9 không phải nhạc AT9."));
        }
        if let Some(made) = dds::target_id(id) {
            dds::check(id, name, &data)?;
            if application && parameters.system >= DDS_VERSION {
                entries.push(Entry::new(made, &name.replace(".png", ".dds"), dds::encode(name, &data)?));
            }
        }
        let hidden = matches!(id, NP_TITLE | NP_BIND);
        let entry = Entry::new(id, if hidden { "" } else { name }, data);
        entries.push(if hidden { entry.flags(0x8000_0000, 0x3000) } else { entry });
    }
    entries.push(Entry::new(RESERVED, "", vec![0; 0x2000]));
    Ok(entries)
}

/// Hạt giống cố định theo nội dung: đóng lại cùng một nguồn cho ra cùng một gói.
fn default_seed(project: &Project, parameters: &Parameters) -> [u8; 16] {
    let text = format!("PSVIETHOA|{}|{:?}|{}|{}", project.content_id, project.kind, parameters.sfo.text("APP_VER"), parameters.sfo.text("VERSION"));
    Sha256::digest(text).first_chunk().copied().unwrap_or_default()
}

fn rank(id: u32) -> (usize, u32) {
    (BODY_ORDER.iter().position(|(first, last)| (*first..=*last).contains(&id)).unwrap_or(BODY_ORDER.len()), id)
}

/// Các đoạn PlayGo: dãy tệp liền nhau có cùng tập chunk; metadata của ảnh và tệp hệ thống thuộc chunk 0.
fn extents(image: &InnerImage) -> Vec<Extent> {
    let mut last = Extent { chunks: vec![0], package: (0, 0), image: (0, image.metadata_blocks) };
    let mut extents = Vec::new();
    for file in &image.files {
        if last.chunks == file.chunks {
            last.image.1 += file.blocks();
        } else {
            let next = Extent { chunks: file.chunks.clone(), package: (0, 0), image: (file.start, file.blocks()) };
            extents.push(std::mem::replace(&mut last, next));
        }
    }
    extents.push(last);
    extents
}

/// Phần chỉ biết sau khi ảnh đã ghi xong: kích thước trong param.sfo, PlayGo, mã băm, header.
struct Finish<'a> {
    project: &'a Project<'a>,
    parameters: Parameters,
    base: Option<&'a Base>,
    body: Body,
    extents: &'a [Extent],
    data_sdk: u32,
    patchgo: bool,
    seed: [u8; 16],
    content_type: u32,
    output: &'a File,
    target: &'a Path,
    threads: usize,
}

impl Finish<'_> {
    fn run(mut self, image: Option<&Written>, ctx: JobCtx) -> Result<()> {
        let project = self.project;
        let pfs_offset = image.map_or_else(|| self.body.bare_size(), |i| i.layout.pfs);
        let mut info = HeaderInfo {
            content_type: self.content_type,
            content_flags: match project.kind {
                Kind::Patch if self.patchgo => 0x6230_0000,
                Kind::Patch => 0x6210_0000,
                Kind::AddContentNoData => 0x0800_0000,
                Kind::Application | Kind::AddContent => 0x0A00_0000,
            },
            full_digest: project.full_digest || image.is_none(),
            origin: self.base.map(|b| b.digests),
            referable_blocks: 0,
            pfs_offset,
            signed_digest: [0; 32],
            image_digest: [0; 32],
        };
        if let Some(image) = image {
            self.parameters.set_tool_info(&project.created, project.storage_type, Some((image.package_size(), pfs_offset, image.cache_size)));
            self.body.set(PARAM_SFO, self.parameters.sfo.to_bytes());
            if !self.extents.is_empty() {
                self.body.set(PLAYGO_SHA, image.chunk_hashes.concat());
                let extents = package_extents(self.extents, image);
                self.body.set(PLAYGO_DAT, project.playgo.chunk_dat(project.content_id, &extents, self.data_sdk, self.patchgo));
            }
            let mut first = vec![0u8; BLOCK];
            read_exact_at(self.output, &mut first, pfs_offset).at(self.target)?;
            info.signed_digest = seal::sha256(&first);
            if project.full_digest {
                info.image_digest = image_digest(self.output, self.target, pfs_offset, image.pfs_size(), ctx)?;
            }
            if let Some(base) = self.base.filter(|_| project.full_digest) {
                let own = body::content_digest(project.content_id, self.content_type, &info.image_digest, &self.parameters.major_digest());
                let (data, blocks) = delta::build(&base.package.origin()?, image, &self.parameters.sfo.text("APP_VER"), [&own, &base.digests.0], &self.seed, self.threads, ctx)?;
                info.referable_blocks = blocks;
                if blocks > 0 {
                    self.body.set(DELTA_INFO, data);
                } else {
                    self.body.remove(DELTA_INFO); // không có khối nào dùng lại được: gói không mang bảng này
                }
                ctx.log(format!("Giống base: {} trên {}.", format_size(u64::from(blocks) * BLOCK64), format_size(image.package_size())));
            }
        }
        write_all_at(self.output, &self.body.build(&info, &self.parameters, image), 0).at(self.target)
    }
}

fn package_extents(extents: &[Extent], image: &Written) -> Vec<Extent> {
    let start = image.layout.pfs + image.layout.data_block() * BLOCK64;
    let offset = |block: u64| start + usize::try_from(block).ok().and_then(|b| image.offsets.get(b)).copied().unwrap_or(0);
    let last = extents.len() - 1;
    let place = |(i, e): (usize, &Extent)| {
        let (first, count) = e.image;
        let from = if i == 0 { 0 } else { offset(first) >> 16 };
        let to = if i == last { image.package_size() >> 16 } else { ((offset(first + count) - 1) >> 16) + 1 };
        Extent { package: (from, to - from), ..e.clone() }
    };
    extents.iter().enumerate().map(place).collect()
}

/// SHA-256 của cả ảnh PFS; một luồng đọc trước, một luồng băm.
fn image_digest(file: &File, path: &Path, offset: u64, length: u64, ctx: JobCtx) -> Result<Hash> {
    const PIECE: u64 = 8 << 20;
    let meter = Meter::new(ctx, length);
    std::thread::scope(|scope| {
        let (send, receive) = crossbeam_channel::bounded::<Result<Vec<u8>>>(3);
        scope.spawn(move || {
            for at in (0..length).step_by(1 << 23) {
                let mut data = vec![0u8; usize::try_from(PIECE.min(length - at)).unwrap_or(0)];
                let read = read_exact_at(file, &mut data, offset + at).at(path).map(|()| data);
                if send.send(read).is_err() {
                    break;
                }
            }
        });
        let mut hash = Sha256::new();
        for data in receive {
            ctx.cancel.check()?;
            let data = data?;
            hash.update(&data);
            meter.add(data.len() as u64, || "Tính mã băm toàn gói".to_owned());
        }
        Ok(hash.finalize().into())
    })
}
