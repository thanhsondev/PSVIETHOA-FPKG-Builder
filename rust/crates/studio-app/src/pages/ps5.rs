//! Tạo gói PS5 bằng SDK Sony: game, một thư mục DLC, hoặc mọi DLC ghi trong dlc_emu.ini.

use std::{
    fs,
    path::{Path, PathBuf},
    sync::Arc,
};

use eframe::egui::{Align, Context, Id, Layout, RichText, ScrollArea, Ui, Vec2};
use studio_core::{
    Error, Result,
    fsutil::{sha256_file, walk},
    job::{CancelToken, JobCtx},
    ps5::{
        fpkg::{self, BuildOptions, ContentVersion, DlcId, Kind, ParamEdit, is_content_id},
        image::{Opened, Strategy},
        pkg::Package,
    },
    text::{format_size, group_digits},
};

use super::{
    Page,
    summary::{Source, Summary, decode_png},
};
use studio_tools as tools;

use crate::{
    components::Components,
    cx::{Pick, Shared},
    jobs::{Done, Group, Job, Lane, State},
    kit::{self, Tone, glyph},
    nav::Route,
    options,
    place::{Folder, Place},
    settings::Ps5Tuning,
    theme, work,
};

const OUTPUT: &str = "ps5-build";
pub const TITLE: &str = "Tạo gói PS5";

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Mode {
    Game,
    Dlc,
}

pub struct Info {
    dlcs: usize,
    /// Dung lượng chưa nén của nguồn.
    bytes: u64,
    has_param: bool,
    content_id: String,
    title: String,
    version: String,
    /// Tệp rác của hệ điều hành trong nguồn.
    junk: Vec<PathBuf>,
    /// Nguồn là ảnh đĩa, không phải thư mục hay dự án.
    image: bool,
    /// Dự án `.gp5` của một DLC.
    dlc_project: bool,
    /// Passcode ghi trong dự án `.gp5`.
    passcode: Option<String>,
}

/// Nguồn để đọc thông tin: thư mục, hoặc ảnh và dự án đã mở.
struct Reader<'a> {
    folder: &'a Path,
    opened: Option<Opened>,
}

impl Reader<'_> {
    fn read(&self, path: &str) -> Option<Vec<u8>> {
        match &self.opened {
            Some(opened) => opened.read_file(path).ok().flatten(),
            None => fs::read(self.folder.join(path)).ok(),
        }
    }

    fn has(&self, path: &str) -> bool {
        self.opened.as_ref().map_or_else(|| self.folder.join(path).is_file(), |o| o.has_file(path))
    }

    /// Số tệp và số byte.
    fn size(&self) -> Result<(usize, u64)> {
        match &self.opened {
            Some(opened) => Ok((opened.stats().files, opened.stats().bytes)),
            None => walk(self.folder).map(|t| (t.files.len(), t.bytes())),
        }
    }
}

/// Tên nguồn để đặt cho thư mục xuất; ảnh và dự án thì bỏ đuôi.
pub fn source_name(source: &Path) -> String {
    let bare = if source.is_dir() { None } else { source.file_stem() };
    bare.map_or_else(|| kit::file_name(source), |n| n.to_string_lossy().into_owned())
}

pub struct Build {
    mode: Mode,
    /// Nguồn không có `eboot.bin`: có thể là thư mục DLC.
    loose: bool,
    source: String,
    title: String,
    version: String,
    passcode: String,
    content_id: String,
    /// Địa chỉ metadata nhập tay cho game đang mở.
    metadata: String,
    info: Source<Info>,
    /// Việc tạo gói gần nhất của trang, để hiện thẻ kết quả.
    last: Option<Arc<Job>>,
    components: Components,
}

impl Default for Build {
    fn default() -> Self {
        Self {
            mode: Mode::Game,
            loose: false,
            source: String::new(),
            title: String::new(),
            version: String::new(),
            passcode: "0".repeat(32),
            content_id: String::new(),
            metadata: String::new(),
            info: Source::default(),
            last: None,
            components: Components::default(),
        }
    }
}

pub fn summarize(source: &Path, mode: Mode) -> Result<(Summary, Info)> {
    let from = Reader { folder: source, opened: Opened::open(source, &CancelToken::new())? };
    let icon = from.read("sce_sys/icon0.png").and_then(|raw| decode_png(&raw));
    let mut info = Info {
        dlcs: 0,
        bytes: 0,
        has_param: true,
        content_id: String::new(),
        title: String::new(),
        version: String::new(),
        junk: if from.opened.is_none() { fpkg::junk(source) } else { Vec::new() },
        image: matches!(from.opened, Some(Opened::Image(_))),
        dlc_project: false,
        passcode: None,
    };
    if let Some(Opened::Project(project)) = &from.opened {
        info.dlc_project = project.is_dlc();
        info.passcode.clone_from(&project.passcode);
    }
    let Some(raw) = from.read("sce_sys/param.json") else {
        if mode == Mode::Dlc && from.opened.is_none() {
            let warning = "Không có eboot.bin và param.json. Nếu là DLC thì nhập Content ID ở bước 2; nếu là game thì chọn lại đúng thư mục app0.".to_owned();
            (info.bytes, info.has_param) = (from.size()?.1, false);
            return Ok((Summary { title: kit::file_name(source), icon, facts: Vec::new(), warnings: vec![warning] }, info));
        }
        return Err(Error::invalid("Nguồn không có sce_sys/param.json: hãy chọn đúng thư mục app0 của game."));
    };
    let app = fpkg::read_app_info(&raw)?;
    let title_id = app.content_id.get(7..16).unwrap_or_default().to_owned();
    let mut facts = vec![("Content ID", app.content_id.clone()), ("Title ID", title_id), ("Phiên bản", app.version.to_string())];
    let (files, bytes) = from.size()?;
    facts.push(("Dung lượng", format!("{} tệp · {}", group_digits(files as u64), format_size(bytes))));
    if let Some(sdk) = &app.sdk {
        facts.push(("SDK", app.firmware.as_ref().map_or_else(|| sdk.clone(), |fw| format!("{sdk} · cần firmware {fw}"))));
    }
    let game = mode == Mode::Game && !info.dlc_project;
    if game {
        let chunks = from.read("sce_sys/playgo-chunk.dat").and_then(|raw| fpkg::source_chunks(&raw));
        facts.push(("PlayGo", chunks.map_or_else(|| "Không còn bảng gốc, tự chia chunk".to_owned(), |n| format!("Giữ bảng gốc, {n} chunk"))));
        info.dlcs = from.read("dlc_emu.ini").map_or(0, |raw| fpkg::parse_dlc_ini(&String::from_utf8_lossy(&raw)).iter().filter(|d| d.is_addcont()).count());
    }
    if info.dlcs > 0 {
        facts.push(("DLC", format!("{} mục trong dlc_emu.ini", info.dlcs)));
    }
    if let Some(opened) = &from.opened {
        facts.extend(opened.facts());
    }
    let mut warnings = Vec::new();
    if game && !from.has("eboot.bin") {
        warnings.push("Không thấy eboot.bin: hãy chọn đúng thư mục app0 của game.".to_owned());
    }
    (info.bytes, info.content_id, info.version, info.title) = (bytes, app.content_id, app.version.to_string(), app.title.clone());
    Ok((Summary { title: app.title, icon, facts, warnings }, info))
}

/// Ô chỉ có ở trang Tạo gói vì đi theo từng game; Hàng chờ có nhiều game nên không hiện.
pub struct Own<'a> {
    /// Địa chỉ metadata nhập tay.
    pub metadata: &'a mut String,
    pub passcode: &'a mut String,
}

/// Thẻ "Tốc độ & nén" và mọi tuỳ chọn đóng gói.
pub fn tuning(ui: &mut Ui, s: &mut Shared, components: &mut Components, own: Option<Own>) {
    let mut t = s.settings.ps5.clone();
    options::presets(
        ui,
        &mut t.level,
        &[
            (2, glyph::BOLT, "Nhanh", "Mức 2 · nhanh"),
            (4, glyph::TUNE, "Tiêu chuẩn", "Mức 4 · nhanh hơn"),
            (7, glyph::COMPRESS, "Nhỏ nhất", "Mức 7 · mặc định bộ gốc"),
            (9, glyph::STAR, "Tối đa", "Mức 9 · nhỏ nhất (chậm)"),
        ],
    );
    ui.add_space(4.0);
    kit::hint(ui, &format!("SDK Sony: img_create --compression_level {} (tuỳ chọn; bộ gốc dùng 7). Chỉ đổi thời gian tạo và kích thước gói, không đổi nội dung game.", t.level));
    ui.add_space(4.0);
    options::expander(ui, "ps5_more", "Tuỳ chọn nâng cao", "Mức nén, luồng, PlayGo, SDK, passcode, thư mục tạm. Thường không cần đổi.", |ui| {
        sdk_options(ui, &mut t);
        components.ui(ui);
        let (metadata, passcode) = own.map_or((None, None), |o| (Some(o.metadata), Some(o.passcode)));
        package_options(ui, &mut t, metadata);
        machine_options(ui, &mut t);
        languages(ui, &mut t);
        sdk_version(ui, &mut t);
        if let Some(passcode) = passcode {
            options::secret(ui, "Passcode (32 ký tự ASCII)", passcode);
            kit::hint(ui, "Mặc định 32 số 0. Chỉ đổi khi bạn thực sự cần.");
        }
        options::option(ui, &mut t.sha256, "Tính SHA-256 sau khi tạo", "Đọc lại toàn bộ tệp .pkg: tốn thêm thời gian với gói lớn.");
        options::option(
            ui,
            &mut t.verify,
            "Kiểm tra đầy đủ sau khi tạo gói",
            "Giải nén thử mọi tệp trong bộ nhớ, đối chiếu từng khối với bảng băm: lâu ngang một lượt đọc hết gói. Kiểm tra nhanh luôn chạy.",
        );
        options::option(ui, &mut t.keep_awake, "Chống máy ngủ trong lúc tạo gói", "Giữ máy thức cho tới khi tạo xong.");
        temp_folder(ui, s, &mut t.temp);
    });
    s.settings.ps5 = t;
}

fn sdk_options(ui: &mut Ui, t: &mut Ps5Tuning) {
    kit::inset(ui, |ui| {
        options::heading(
            ui,
            "Tuỳ chọn SDK Sony",
            "Dựa trên bộ công cụ gốc sdk-fpkg279-fix15, cộng thêm vài bản sửa bật sẵn. Chỉ đổi khi cần tốc độ hoặc sửa lỗi của một game cụ thể.",
        );
        kit::label(ui, "Mức nén của Publishing Tools");
        let names: Vec<(i8, String)> = fpkg::LEVELS.map(|n| (n, if n == 7 { "Mức 7 (mặc định bộ gốc)".to_owned() } else { format!("Mức {n}") })).collect();
        let list: Vec<(i8, &str)> = names.iter().map(|(n, name)| (*n, name.as_str())).collect();
        let width = ui.available_width();
        kit::drop_down(ui, "Mức nén của Publishing Tools", &mut t.level, &list, width);
        kit::hint(ui, "Mức thấp hơn nén nhanh hơn nhưng gói lớn hơn; mức âm gần như không nén.");
        for (value, name, about) in [
            (
                &mut t.playgo_fallback,
                "PlayGo dự phòng khi nguồn không còn playgo-chunk.dat",
                "Nguồn không còn playgo-chunk.dat: tạo N khối (ô \"Số khối PlayGo\"), mỗi ngôn ngữ của playgo-scenario.json một khối có tệp giữ chỗ. Tắt: chỉ 1 khối. Nguồn còn bảng gốc luôn dùng bảng gốc.",
            ),
            (
                &mut t.keep_empty_dirs,
                "Giữ thư mục rỗng trong gói",
                "Khai báo mọi thư mục rỗng của nguồn để chúng có trong gói. Game mở tới thư mục bị thiếu (thư mục gắn DLC, nội dung tuỳ chọn) sẽ lỗi giữa chừng. Tắt thì thư mục gắn DLC của dlc_emu.ini vẫn được giữ.",
            ),
            (
                &mut t.fill_chunks,
                "Lấp chunk PlayGo rỗng",
                "Mỗi chunk không có tệp nào nhận một tệp giữ chỗ 1 MiB. PS5 coi chunk rỗng là chưa cài: game chờ chunk đó sẽ đứng ở \"Đang cài đặt trò chơi 0GB/0\" (Control kẹt ở thang máy).",
            ),
            (
                &mut t.prescan,
                "Quét trước tệp nguồn song song (Windows Defender)",
                "Windows Defender quét mỗi tệp ở lần mở đầu tiên, còn Publishing Tools mở lần lượt từng tệp: game hàng chục nghìn tệp mất hàng chục phút ở bước này. Mở trước song song (chỉ đọc) rút xuống vài phút; gói không đổi.",
            ),
            (&mut t.keep_work, "Giữ GP5 và tệp trung gian", "Mặc định tắt: dự án .gp5 và tệp trung gian bị xoá sau khi tạo xong. Bật để xem lại các tệp này."),
        ] {
            options::option(ui, value, name, about);
        }
    });
}

fn package_options(ui: &mut Ui, t: &mut Ps5Tuning, metadata: Option<&mut String>) {
    kit::inset(ui, |ui| {
        options::heading(
            ui,
            "PlayGo & param.json",
            "Mọi sửa đổi chỉ nằm trong gói, thư mục game giữ nguyên. Game đứng ở màn hình splash mà KHÔNG báo lỗi là bệnh khác: xem hai mục dọn tàn dư bên dưới.",
        );
        options::option(ui, &mut t.clear_version_uri, "Xoá versionFileUri trong param.json", "Gói tự tạo không hỏi máy chủ Sony xem có bản cập nhật của gói gốc. Mặc định bật.");
        options::option(
            ui,
            &mut t.restore,
            "Khôi phục metadata online (cần mạng)",
            "Trước khi đóng gói, tải đúng mảnh metadata *_sc.pkg của Content ID và phiên bản này từ máy chủ Sony rồi đưa vào gói các tệp sce_sys bản dump làm mất hay hỏng: param.json, icon và ảnh, bảng PlayGo, trophy. Lỗi mạng thì chỉ cảnh báo.",
        );
        if let Some(url) = metadata {
            ui.add_enabled_ui(t.restore, |ui| {
                let width = ui.available_width();
                kit::bare_field(ui, "Địa chỉ metadata", "Tuỳ chọn: XML phiên bản, manifest JSON hoặc *_sc.pkg (trống: theo versionFileUri)", url, width);
            });
        }
        for (value, name, about) in [
            (
                &mut t.clear_attribute3,
                "Xoá cờ attribute3 trong param.json",
                "Mặc định tắt. attribute3 chứa các cờ tính năng của game: 120 Hz, VRR, PS5 Pro Enhanced. Đặt về 0 thì PS5 Pro chạy game không có tính năng Pro và mất 120 Hz / VRR. Chỉ bật khi một game cụ thể cần.",
            ),
            (
                &mut t.keep_dlc_emulator,
                "Giữ bộ giả lập DLC trong gói",
                "Giữ dlc_emu.ini, các module trong fakelib (libSceAppContent, libSceNpEntitlementAccess, libSceGameUpdate) và các thư mục gắn DLC ghi trong dlc_emu.ini, kể cả thư mục rỗng.",
            ),
            (&mut t.drop_ampr, "Dọn tàn dư AMPR emu", "Bỏ ampr_emu.index và fakelib/libSceAmpr.sprx khỏi gói. Thư mục nguồn không bị xoá hay sửa gì."),
            (
                &mut t.drop_leftovers,
                "Dọn tàn dư bản dump (_DUBLEX_, thư mục \"Saved\" của Unreal)",
                "Bỏ khỏi gói thư mục _DUBLEX_, _fw900_backup_*, Engine/Saved và <dự án>/Saved của game Unreal Engine. Sửa lỗi treo cứng ở màn hình splash của Stellar Blade. Thư mục nguồn không bị xoá gì.",
            ),
        ] {
            options::option(ui, value, name, about);
        }
        let mut lower = !t.keep_fw;
        options::option(
            ui,
            &mut lower,
            "Hạ requiredSystemSoftwareVersion về SDK của game",
            "Firmware tối thiểu trong gói được hạ về đúng SDK game dùng khi nó đang cao hơn, nên gói cài được trên máy firmware thấp hơn.",
        );
        t.keep_fw = !lower;
    });
}

/// Số nhân logic của máy.
fn processors() -> usize {
    std::thread::available_parallelism().map_or(1, usize::from)
}

/// Ô số nhân; bằng số nhân của máy thì lưu 0 là "tất cả".
pub fn cores_field(ui: &mut Ui, cores: &mut usize) {
    let all = processors();
    let mut shown = if *cores == 0 { all } else { (*cores).min(all) };
    if options::number(ui, "Nhân CPU", &mut shown, 1..=all) {
        *cores = if shown >= all { 0 } else { shown };
    }
}

fn machine_options(ui: &mut Ui, t: &mut Ps5Tuning) {
    let (cores, chunks) = (&mut t.cores, &mut t.chunks);
    options::pair(
        ui,
        |ui| {
            kit::label(ui, "Số luồng nén");
            cores_field(ui, cores);
            kit::hint(
                ui,
                &format!(
                    "Mặc định: mọi nhân ({} nhân logic, tốc độ tối đa). Hạ xuống bất cứ lúc nào, kể cả khi đang tạo gói, để máy rảnh cho việc khác; xong tăng lại.",
                    processors()
                ),
            );
        },
        |ui| {
            kit::label(ui, "Số khối PlayGo");
            options::number(ui, "Số khối PlayGo", chunks, 1..=800);
            kit::hint(ui, "Số khối dự phòng khi nguồn không còn playgo-chunk.dat (mặc định 100, tối đa 800). Nguồn còn bảng thì dùng số khối của bảng.");
        },
    );
}

fn sdk_version(ui: &mut Ui, t: &mut Ps5Tuning) {
    kit::label(ui, "Phiên bản SDK");
    ui.horizontal(|ui| {
        options::switch(ui, &mut t.override_sdk, "Ghi đè phiên bản SDK");
        ui.label(RichText::new("Ghi đè").font(theme::text(13.0)));
        let names: Vec<(u8, String)> = (1..=11).map(|n| (n, format!("SDK {n}"))).collect();
        let list: Vec<(u8, &str)> = names.iter().map(|(n, name)| (*n, name.as_str())).collect();
        ui.add_enabled_ui(t.override_sdk, |ui| {
            let width = ui.available_width();
            kit::drop_down(ui, "Phiên bản SDK", &mut t.sdk_major, &list, width);
        });
    });
    kit::hint(ui, "Tắt: giữ nguyên SDK của game. Bật: ghi sdkVersion đã chọn vào param.json và nâng firmware tối thiểu khi nó thấp hơn. Phiên bản chọn phải khớp eboot.bin.");
}

fn temp_folder(ui: &mut Ui, s: &mut Shared, temp: &mut String) {
    kit::path_field(ui, s, "Thư mục tạm (ảnh trung gian)", "Tự chọn cùng ổ đĩa với thư mục xuất", temp, &[Pick::Folder]);
    ui.horizontal(|ui| {
        if !temp.is_empty() && kit::link(ui, "", "Gợi ý lại", theme::INFO).clicked() {
            temp.clear();
        }
        kit::hint(ui, "Nên dùng ổ SSD cùng ổ với thư mục xuất. Thư mục tạm không được nằm trong thư mục nguồn.");
    });
}

/// Chọn cách chia chunk PlayGo và các ngôn ngữ.
fn languages(ui: &mut Ui, t: &mut Ps5Tuning) {
    kit::label(ui, "Bố cục PlayGo");
    let width = ui.available_width();
    kit::drop_down(ui, "Bố cục PlayGo", &mut t.by_language, &[(false, "Bố cục của nguồn (tự động)"), (true, "Tạo theo ngôn ngữ")], width);
    kit::hint(
        ui,
        "Bố cục của nguồn giữ đúng khối và ngôn ngữ của bản dump khi sce_sys còn bộ playgo*.dat, không có thì tạo mới. \"Tạo theo ngôn ngữ\" bỏ qua bố cục nguồn và tạo khối cho các ngôn ngữ được tích bên dưới.",
    );
    if !t.by_language {
        return;
    }
    let (chosen, all) = (&mut t.languages, fpkg::LANGUAGES.len());
    let summary = if chosen.is_empty() || chosen.len() == all { "Ngôn ngữ: tất cả".to_owned() } else { format!("Ngôn ngữ: {}/{all}", chosen.len()) };
    ui.collapsing(summary, |ui| {
        if kit::button(ui, Tone::Normal, "", "Tất cả").clicked() {
            chosen.clear();
        }
        ui.horizontal_wrapped(|ui| {
            for language in fpkg::LANGUAGES {
                let mut on = chosen.is_empty() || chosen.iter().any(|c| c == language);
                if kit::check(ui, &mut on, language).changed() {
                    if chosen.is_empty() {
                        *chosen = fpkg::LANGUAGES.map(str::to_owned).to_vec();
                    }
                    chosen.retain(|c| c != language);
                    if on {
                        chosen.push(language.to_owned());
                    }
                }
            }
        });
    });
}

pub fn options(kind: Kind, source: PathBuf, output: PathBuf, s: &Shared) -> BuildOptions {
    let t = &s.settings.ps5;
    let mut options = BuildOptions::new(kind, source, output);
    options.image = match t.image {
        1 => Strategy::Mount,
        2 => Strategy::Extract,
        _ => Strategy::Auto,
    };
    options.temp = Some(t.temp.trim()).filter(|t| !t.is_empty()).map(PathBuf::from);
    options.level = t.level;
    options.cores = Arc::clone(&s.cores);
    options.keep_dlc_emulator = t.keep_dlc_emulator;
    options.drop_leftovers = t.drop_leftovers;
    options.drop_ampr = t.drop_ampr;
    options.keep_empty_dirs = t.keep_empty_dirs;
    options.playgo_fallback = t.playgo_fallback;
    options.fill_chunks = t.fill_chunks;
    options.prescan = t.prescan;
    options.restore = t.restore.then(String::new);
    options.overwrite = t.overwrite;
    options.keep_work = t.keep_work;
    options.chunks = if t.chunks == 0 { 100 } else { t.chunks };
    if t.by_language {
        options.languages = if t.languages.is_empty() { fpkg::LANGUAGES.map(str::to_owned).to_vec() } else { t.languages.clone() };
    }
    options.edit.keep_required_fw = t.keep_fw;
    options.edit.keep_version_uri = !t.clear_version_uri;
    options.edit.clear_attribute3 = t.clear_attribute3;
    options.edit.sdk_version = if t.override_sdk { fpkg::parse_sdk(&t.sdk_major.to_string()) } else { None };
    options
}

/// Việc làm thêm khi gói đã xong.
#[derive(Clone, Copy)]
pub struct After {
    verify: bool,
    sha256: bool,
}

impl After {
    pub fn new(t: &Ps5Tuning) -> Self {
        Self { verify: t.verify, sha256: t.sha256 }
    }
}

pub fn run(options: &BuildOptions, after: After, ctx: JobCtx) -> Result<Done> {
    let built = fpkg::build(&tools::sony_sdk()?, options, ctx)?;
    let mut text = format!("{} · {} · v{} · {}", kit::file_name(&built.package), format_size(built.size), built.version, kit::duration(built.elapsed));
    if after.verify {
        ctx.log("Đọc lại và kiểm tra toàn bộ gói…");
        let report = Package::open_with(&built.package, &options.passcode)?.verify(true, 0, ctx)?;
        report.passed.iter().for_each(|line| ctx.log(format!("Đạt: {line}")));
        report.failed.iter().for_each(|line| ctx.log(format!("[!] {line}")));
        if !report.ok() {
            return Err(Error::corrupt(format!("Gói đã tạo nhưng kiểm tra lại thấy {} chỗ sai, xem nhật ký: {}", report.failed.len(), built.package.display())));
        }
        text.push_str(" · đã kiểm tra");
    }
    let mut facts = vec![
        ("Tệp", kit::file_name(&built.package)),
        ("Dung lượng", format_size(built.size)),
        ("Content ID", built.content_id),
        ("Phiên bản", built.version),
        ("Thời gian", kit::duration(built.elapsed)),
    ];
    if after.sha256 {
        let sha = sha256_file(&built.package, ctx)?;
        ctx.log(format!("SHA-256: {sha}"));
        facts.push(("SHA-256", sha));
    }
    Ok(Done::at(text, built.package).with(facts))
}

fn run_dlcs(options: &BuildOptions, ctx: JobCtx) -> Result<Done> {
    let results = fpkg::build_dlcs(&tools::sony_sdk()?, options, ctx)?;
    let mut failed = 0;
    for (id, result) in &results {
        match result {
            Ok(built) => ctx.log(format!("{id}: {}", format_size(built.size))),
            Err(e) => {
                failed += 1;
                ctx.log(format!("[!] {id}: {e}"));
            }
        }
    }
    if failed == 0 {
        Ok(Done::at(format!("Đã tạo {} gói DLC", results.len()), &options.output))
    } else {
        Err(Error::invalid(format!("{failed} / {} DLC không tạo được, xem nhật ký.", results.len())))
    }
}

/// Cách đọc ảnh đĩa khi đóng gói, kèm tình trạng Dokan của máy.
fn image_options(ui: &mut Ui, choice: &mut u8) {
    kit::label(ui, "Cách đọc ảnh");
    let width = ui.available_width();
    kit::drop_down(
        ui,
        "Cách đọc ảnh",
        choice,
        &[(0, "Tự động: gắn thành ổ ảo khi máy có Dokan, không thì giải nén"), (1, "Gắn ổ ảo bằng Dokan, không sao chép dữ liệu"), (2, "Giải nén ra thư mục tạm rồi tạo gói")],
        width,
    );
    options::info(ui, "Ảnh nguồn chỉ được đọc, không bao giờ bị sửa. Giải nén thì cần thêm chỗ trống bằng dung lượng game ở thư mục tạm; ổ ảo thì không.");
}

/// Có thư mục mà không có `eboot.bin`: không phải game.
fn is_loose(source: &Path) -> bool {
    source.is_dir() && !source.join("eboot.bin").is_file()
}

impl Build {
    fn load(&mut self, ctx: &Context) {
        self.metadata.clear();
        self.passcode = "0".repeat(32);
        if self.source.is_empty() {
            return self.info.clear();
        }
        self.loose = is_loose(Path::new(&self.source));
        self.mode = if self.loose { Mode::Dlc } else { Mode::Game };
        self.read(ctx);
    }

    fn read(&mut self, ctx: &Context) {
        let (source, mode) = (PathBuf::from(&self.source), self.mode);
        self.info.load(ctx, move || summarize(&source, mode));
    }

    /// Điền sẵn mã, tên, phiên bản của nguồn vừa đọc xong.
    fn suggest(&mut self) {
        let Some(info) = self.info.get() else { return };
        (self.content_id, self.title, self.version) = (info.data.content_id.clone(), info.data.title.clone(), info.data.version.clone());
        if let Some(passcode) = &info.data.passcode {
            passcode.clone_into(&mut self.passcode);
        }
        if info.data.dlc_project {
            self.mode = Mode::Dlc;
        }
    }

    fn place(&self) -> Place<'static> {
        let source = Path::new(&self.source);
        let known = !self.source.is_empty();
        Place {
            page: OUTPUT,
            name: "Thư mục xuất gói .pkg",
            near: "Cạnh thư mục game",
            beside: source.parent().filter(|_| known).map(Path::to_owned),
            folder: Some(Folder {
                label: "Tự đặt theo nguồn",
                hint: "Bật: gói nằm trong thư mục \"<nguồn>-pkg\" ở nơi đã chọn.\nTắt: ghi thẳng vào thư mục bạn chọn.",
                name: known.then(|| format!("{}-pkg", source_name(source))),
            }),
            // Gói lớn nhất khi game không nén được, cộng phần dự phòng.
            need: self.info.get().map_or(0, |i| i.data.bytes + i.data.bytes / 10),
        }
    }

    fn problem(&self, output: &str) -> Option<String> {
        if self.source.is_empty() {
            return Some("Chọn thư mục game hoặc ảnh trước.".into());
        }
        if self.info.busy() {
            return Some("Đang đọc nguồn…".into());
        }
        if self.info.get().is_none() {
            return Some("Nguồn chưa dùng được, xem lý do ở thẻ thông tin.".into());
        }
        if !is_content_id(self.content_id.trim()) {
            return Some("Content ID phải có dạng UP0000-PPSA00000_00-XXXXXXXXXXXXXXXX (36 ký tự).".into());
        }
        if !self.version.trim().is_empty() && ContentVersion::parse(self.version.trim()).is_none() {
            return Some("Phiên bản phải có dạng 01.050.000.".into());
        }
        if self.passcode.trim().len() != 32 {
            return Some("Passcode phải đúng 32 ký tự.".into());
        }
        output.trim().is_empty().then(|| "Chọn thư mục xuất.".into())
    }

    fn options(&self, s: &Shared, output: &str) -> BuildOptions {
        let text = |v: &str| Some(v.trim().to_owned()).filter(|v| !v.is_empty());
        let kind = if self.mode == Mode::Game { Kind::Game } else { Kind::Dlc };
        let mut options = options(kind, PathBuf::from(&self.source), PathBuf::from(output.trim()), s);
        self.passcode.trim().clone_into(&mut options.passcode);
        options.restore = options.restore.map(|_| self.metadata.trim().to_owned());
        let info = self.info.get().map(|i| &i.data);
        // Chỉ ghi vào gói những ô đã sửa khác nguồn.
        let changed = |v: &str, old: Option<&String>| text(v).filter(|v| old != Some(v));
        options.edit = ParamEdit {
            content_id: changed(&self.content_id, info.map(|i| &i.content_id)),
            content_version: changed(&self.version, info.map(|i| &i.version)),
            title: changed(&self.title, info.map(|i| &i.title)),
            ..options.edit
        };
        if self.mode == Mode::Dlc && info.is_some_and(|i| !i.has_param) {
            options.dlc = text(&self.content_id).map(|content_id| DlcId { content_id, title: self.title.trim().to_owned() });
        }
        options
    }

    fn start(&mut self, s: &mut Shared, output: &str, group: Group) {
        let (options, after) = (self.options(s, output), After::new(&s.settings.ps5));
        let name = self.info.get().map(|i| i.summary.title.clone()).unwrap_or_default();
        s.settings.remember_source(&self.source);
        let work = move |ctx: JobCtx| run(&options, after, ctx);
        if group == Group::Direct {
            self.last = Some(s.start(TITLE, name, Lane::Disk, work));
        } else {
            s.say(format!("Đã thêm {name} vào Hàng chờ PS5."));
            s.jobs.push(group, TITLE, name, Lane::Disk, work);
        }
    }

    /// Ba bước ở cột trái.
    fn form(&mut self, ui: &mut Ui, s: &mut Shared) {
        kit::card(ui, |ui| self.source_step(ui, s));
        kit::gap(ui);
        kit::card(ui, |ui| {
            kit::step(ui, 2, "Thông tin gói");
            let mut reset = false;
            ui.horizontal(|ui| {
                ui.label(RichText::new("Content ID").font(theme::semi(12.0)).color(theme::SOFT_INK));
                ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                    reset = self.info.get().is_some_and(|i| i.data.has_param)
                        && kit::link(ui, glyph::REFRESH, "Gợi ý", theme::INFO).on_hover_text("Lấy lại mã, tên, phiên bản từ param.json").clicked();
                });
            });
            let width = ui.available_width();
            kit::bare_field(ui, "Content ID", "UP0000-PPSA00000_00-XXXXXXXXXXXXXXXX", &mut self.content_id, width);
            kit::hint(ui, "Định dạng: UP0000-PPSA00000_00-XXXXXXXXXXXXXXXX (36 ký tự), đọc từ param.json nếu có.");
            let (title, version) = (&mut self.title, &mut self.version);
            options::pair(
                ui,
                |ui| {
                    kit::field(ui, "Tên ứng dụng", "Tên hiện trên máy", title);
                },
                |ui| {
                    kit::field(ui, "Phiên bản nội dung", "01.000.000", version);
                },
            );
            if reset {
                self.suggest();
            }
        });
        kit::gap(ui);
        kit::card(ui, |ui| {
            ui.horizontal(|ui| {
                kit::step(ui, 3, "Tốc độ & nén");
                if ![2, 4, 7, 9].contains(&s.settings.ps5.level) {
                    ui.with_layout(Layout::right_to_left(Align::Center), |ui| kit::badge(ui, "Tuỳ chỉnh", theme::WARN));
                }
            });
            tuning(ui, s, &mut self.components, Some(Own { metadata: &mut self.metadata, passcode: &mut self.passcode }));
        });
    }

    fn source_step(&mut self, ui: &mut Ui, s: &mut Shared) {
        kit::step(ui, 1, "Thư mục nguồn & kết quả");
        if kit::path_field(
            ui,
            s,
            "Thư mục ứng dụng PS5 · ảnh .exfat / .ffpfsc / .ffpkg · dự án .gp5",
            "Kéo thả thư mục hay tệp ảnh vào cửa sổ, hoặc bấm Thư mục…",
            &mut self.source,
            &[Pick::Folder],
        ) {
            self.load(ui.ctx());
        }
        self.file_picks(ui, s);
        self.recents(ui, s);
        self.info.strip(ui, "Content ID, tên và phiên bản sẽ được đọc tự động từ sce_sys/param.json");
        if self.loose {
            let mut dlc = self.mode == Mode::Dlc;
            if kit::check(ui, &mut dlc, "Đây là thư mục DLC, đóng thành gói DLC riêng (không có eboot.bin nên tự nhận)").changed() {
                self.mode = if dlc { Mode::Dlc } else { Mode::Game };
                self.read(ui.ctx());
            }
        }
        if self.info.get().is_some_and(|i| i.data.image) {
            image_options(ui, &mut s.settings.ps5.image);
        }
        let output = self.place().output(s);
        self.dlc_offer(ui, s, &output);
        self.junk_offer(ui, s);
        self.place().ui(ui, s);
    }

    /// Tệp rác không bao giờ vào gói; chỉ mời xoá khỏi thư mục nguồn cho sạch.
    fn junk_offer(&self, ui: &mut Ui, s: &mut Shared) {
        const SHOW: usize = 12;
        let Some(info) = self.info.get().filter(|i| !i.data.junk.is_empty()) else { return };
        let junk = &info.data.junk;
        kit::callout(ui, glyph::TRASH, theme::WARN, &format!("Có {} mục rác của hệ điều hành (.DS_Store, Thumbs.db…)", junk.len()), |ui| {
            kit::hint(ui, "Chúng tự bị bỏ khỏi gói. Muốn xoá luôn khỏi thư mục nguồn thì bấm Dọn ngay.");
            if kit::button(ui, Tone::Outline, glyph::TRASH, "Dọn ngay").clicked() {
                let mut list: Vec<String> = junk.iter().take(SHOW).map(|p| p.display().to_string()).collect();
                if junk.len() > SHOW {
                    list.push(format!("… và {} mục khác", junk.len() - SHOW));
                }
                let junk = junk.clone();
                s.ask(
                    "Dọn tệp rác trong thư mục nguồn?",
                    format!("Sẽ xoá vĩnh viễn {} mục:\n\n{}", junk.len(), list.join("\n")),
                    "Xoá tệp rác",
                    true,
                    move |s| {
                        let gone = |p: &&PathBuf| if p.is_dir() { fs::remove_dir_all(p).is_ok() } else { fs::remove_file(p).is_ok() };
                        let done = junk.iter().filter(gone).count();
                        s.say(format!("Dọn tệp rác: đã xoá {done}/{} mục.", junk.len()));
                    },
                );
            }
        });
    }

    /// Game có DLC ghi trong `dlc_emu.ini`: mời đóng riêng.
    fn dlc_offer(&self, ui: &mut Ui, s: &mut Shared, output: &str) {
        let dlcs = self.info.get().map_or(0, |i| i.data.dlcs);
        if self.mode != Mode::Game || dlcs == 0 {
            return;
        }
        kit::callout(ui, glyph::GIFT, theme::WARN, "Game này có DLC", |ui| {
            kit::hint(ui, "Mỗi DLC ghi trong dlc_emu.ini thành một gói riêng, vào cùng thư mục xuất.");
            if kit::button_if(ui, !output.trim().is_empty(), Tone::Outline, glyph::GIFT, &format!("Tạo {dlcs} gói DLC")).clicked() {
                let options = options(Kind::Dlc, PathBuf::from(&self.source), PathBuf::from(output.trim()), s);
                let name = self.info.get().map(|i| i.summary.title.clone()).unwrap_or_default();
                s.start("Tạo gói DLC PS5", name, Lane::Disk, move |ctx| run_dlcs(&options, ctx));
            }
        });
    }

    /// Nguồn không phải thư mục: ảnh đĩa và dự án.
    fn file_picks(&mut self, ui: &mut Ui, s: &mut Shared) {
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing = Vec2::splat(6.0);
            for (name, kinds, about) in [
                ("Ảnh .exfat", &["exfat"][..], "Ảnh đĩa exFAT chứa thư mục game PS5"),
                ("Tệp .ffpfsc", &["ffpfsc", "ffpfs"], "Container PFS chứa bản dump đã nén"),
                ("Tệp .ffpkg", &["ffpkg"], "Ảnh UFS2 (hệ tệp FreeBSD) chứa thư mục game"),
                ("Dự án .gp5", &["gp5"], "Dự án GP5 của Publishing Tools: gói chứa đúng những tệp mà dự án liệt kê"),
            ] {
                let id = Id::unique(("ps5_source", name));
                if kit::mini(ui, name, false).on_hover_text(about).clicked() && !s.picks.busy(id) {
                    s.picks.open(ui.ctx(), id, name, Pick::File(kinds), &self.source);
                }
                if let Some(path) = s.picks.take(id) {
                    self.source = path.display().to_string();
                    self.load(ui.ctx());
                }
            }
        });
    }

    fn recents(&mut self, ui: &mut Ui, s: &mut Shared) {
        if s.settings.recent.is_empty() {
            return;
        }
        let mut chosen = None;
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing.x = 12.0;
            for path in s.settings.recent.iter().take(4) {
                let name = kit::file_name(Path::new(path));
                let short: String = if name.chars().count() > 30 { name.chars().take(29).chain(['…']).collect() } else { name };
                if kit::link(ui, glyph::HISTORY, &short, theme::INFO).on_hover_text(path).clicked() {
                    chosen = Some(path.clone());
                }
            }
            if kit::link(ui, glyph::CROSS, "Xoá lịch sử", theme::MUTED).on_hover_text("Quên danh sách nguồn dùng gần đây (không đụng vào tệp)").clicked() {
                chosen = Some(String::new());
            }
        });
        match chosen {
            Some(path) if path.is_empty() => s.settings.recent.clear(),
            Some(path) => {
                self.source = path;
                self.load(ui.ctx());
            }
            None => {}
        }
    }
}

/// Đưa mọi tuỳ chọn đóng gói về mặc định; đường dẫn và thông tin gói giữ nguyên.
fn reset_link(ui: &mut Ui, s: &mut Shared) {
    if kit::link(ui, glyph::REFRESH, "Khôi phục mặc định", theme::INFO).on_hover_text("Mức nén, PlayGo, SDK, DLC… về mặc định. Giữ nguyên đường dẫn và thông tin gói.").clicked()
    {
        let temp = std::mem::take(&mut s.settings.ps5.temp);
        s.settings.ps5 = Ps5Tuning { temp, ..Ps5Tuning::default() };
        s.say("Đã đưa mọi tuỳ chọn về mặc định.");
    }
}

/// Số nhân, đổi được cả khi đang đóng.
pub fn cores_row(ui: &mut Ui, s: &mut Shared) {
    let all = processors();
    let cores = &mut s.settings.ps5.cores;
    // Mức hay dùng; 0 là tất cả.
    let levels = |ui: &mut Ui, cores: &mut usize| {
        ui.spacing_mut().item_spacing.x = 6.0;
        for (name, count) in [("25%", all / 4), ("50%", all / 2), ("75%", all * 3 / 4), ("Tất cả", 0)] {
            let about = if count == 0 { format!("Cả {all} nhân") } else { format!("{count} nhân") };
            if kit::mini(ui, name, *cores == count).on_hover_text(about).clicked() {
                *cores = count;
            }
        }
    };
    let wide = ui.available_width() > 420.0;
    ui.horizontal(|ui| {
        ui.label(RichText::new("Nhân CPU").font(theme::semi(12.5)));
        cores_field(ui, cores);
        if wide {
            levels(ui, cores);
        }
    });
    if !wide {
        ui.horizontal(|ui| levels(ui, cores));
    }
    let text = match *cores {
        0 => format!("Đang dùng cả {all} nhân, tốc độ tối đa."),
        now => format!("Đang dùng {now} / {all} nhân, máy rảnh hơn cho việc khác. Đổi được cả khi đang tạo gói."),
    };
    kit::hint(ui, &text);
}

impl Page for Build {
    fn ui(&mut self, ui: &mut Ui, s: &mut Shared) {
        if self.info.poll(ui.ctx()) {
            self.suggest();
        }
        let (mut left, mut right) = kit::workbench(ui);
        ScrollArea::vertical().id_salt("form").auto_shrink(false).show(&mut left, |ui| self.form(ui, s));

        let output = self.place().output(s);
        let job = s.shown(false);
        let problem = self.problem(&output);
        work::status_card(&mut right, s, job.as_ref(), "Sẵn sàng tạo gói", |ui, s| {
            ui.horizontal(|ui| {
                let mut overwrite = s.settings.ps5.overwrite;
                ui.allocate_ui(Vec2::new(190.0, 22.0), |ui| kit::check(ui, &mut overwrite, "Ghi đè gói trùng tên"));
                s.settings.ps5.overwrite = overwrite;
                ui.with_layout(Layout::right_to_left(Align::Center), |ui| reset_link(ui, s));
            });
            cores_row(ui, s);
            if kit::run_row(ui, "Tạo gói PKG", problem.as_deref(), &output) {
                self.start(s, &output, Group::Direct);
            }
            if kit::button_if(ui, problem.is_none(), Tone::Outline, glyph::LIST, "Thêm vào hàng chờ").clicked() {
                self.start(s, &output, Group::Ps5);
            }
        });
        if let Some(job) = self.last.as_ref().filter(|j| j.state() == State::Done) {
            kit::gap(&mut right);
            kit::result_card(&mut right, "Gói đã tạo thành công", job);
        }
        kit::gap(&mut right);
        let height = right.available_height();
        work::log_card(&mut right, s, job.as_ref(), height);
        kit::join(ui, &left, &right);
    }

    fn fills(&self) -> bool {
        true
    }

    fn docks(&self) -> bool {
        false
    }

    fn dropped(&mut self, paths: Vec<PathBuf>, ctx: &Context, s: &mut Shared) {
        if paths.len() > 1 {
            // Nhiều game một lúc là việc của hàng chờ.
            s.batch = paths;
            s.goto = Some(Route::Ps5Queue);
        } else if let Some(path) = paths.into_iter().next() {
            self.source = path.display().to_string();
            self.load(ctx);
        }
    }
}
