//! Đóng và giải ZSTD cho thư mục game PS5. Luôn ra thư mục mới, nguồn giữ nguyên.

use std::{
    collections::HashSet,
    path::{Path, PathBuf},
};

use eframe::egui::{Context, ScrollArea, Ui};
use studio_core::{
    Result,
    fsutil::dir_has_entries,
    job::JobCtx,
    ps5::ampr::{self, Index, Info, PackOptions, UnpackOptions},
    text::{format_size, group_digits},
};

use super::{
    Page, ps5,
    summary::{Source, Summary, decode_png},
    table::{FileRow, FileTable},
};
use crate::{
    cx::{Pick, Shared, Watch},
    jobs::{Done, Group, Lane},
    kit::{self, Tone, glyph},
    nav::Route,
    options,
    place::Place,
    settings::ZstdTuning,
    work,
};

pub const PACK: &str = "Đóng ZSTD";
pub const UNPACK: &str = "Giải ZSTD";

pub struct Zstd {
    pack: bool,
    source: String,
    name: String,
    info: Source<Info>,
    watch: Watch,
    table: FileTable,
}

pub fn summarize(source: &Path) -> Result<(Summary, Info)> {
    let info = Info::read(source)?;
    let mut facts = vec![("Title ID", info.title_id.clone()), ("Phiên bản", info.content_version.clone())];
    match &info.index {
        Some(index) => {
            facts.push(("Trạng thái", format!("Đã đóng ZSTD mức {}", index.level)));
            facts.push(("Trong gói", format!("{} tệp", group_digits(index.files.len() as u64))));
            facts.push(("Đã nén", format!("{} còn {}", format_size(index.logical()), format_size(index.stored()))));
        }
        None => facts.push(("Trạng thái", "Chưa đóng ZSTD".to_owned())),
    }
    facts.push(("Trên ổ", format_size(info.disk_bytes())));
    facts.push(("Runtime", info.runtime_note.clone()));
    let mut warnings: Vec<_> = info.problem.clone().into_iter().collect();
    if !info.emu.issues.is_empty() {
        warnings.push(info.emu.summary.clone());
    }
    let icon = std::fs::read(source.join(r"sce_sys\icon0.png")).ok().and_then(|raw| decode_png(&raw));
    Ok((Summary { title: info.title.clone(), icon, facts, warnings }, info))
}

/// Tên thư mục mới mặc định, đặt theo thư mục nguồn.
pub fn new_name(source: &Path, pack: bool) -> String {
    let name = kit::file_name(source);
    if pack { format!("{name}-zstd") } else { format!("{}-goc", name.strip_suffix("-zstd").unwrap_or(&name)) }
}

/// `only`: chỉ giải các tệp này; `None` = tất cả.
pub fn run(pack: bool, game: &Path, out: &Path, t: &ZstdTuning, only: Option<&HashSet<String>>, ctx: JobCtx) -> Result<Done> {
    if pack {
        let options = PackOptions { level: t.level, threads: t.threads, verify: t.verify, ..PackOptions::default() };
        let r = ampr::pack(game, out, &options, ctx)?;
        Ok(Done::at(format!("{} còn {} · {}", format_size(r.logical), format_size(r.stored), kit::duration(r.elapsed)), r.folder))
    } else {
        let options = UnpackOptions { keep_runtime: t.keep_runtime, threads: t.threads, only: only.cloned(), mtime: None };
        let r = ampr::unpack(&Info::read(game)?, out, &options, ctx)?;
        Ok(Done::at(format!("{} tệp, {} · {}", group_digits(r.files as u64), format_size(r.bytes), kit::duration(r.elapsed)), r.folder))
    }
}

/// Thiết lập dùng chung với trang Hàng chờ. `pack` / `unpack`: phần nào cần hiện.
pub fn tuning(ui: &mut Ui, t: &mut ZstdTuning, pack: bool, unpack: bool) {
    if pack {
        options::presets(
            ui,
            &mut t.level,
            &[
                (1, glyph::BOLT, "Nhanh", "Mức 1 · nhanh nhất, tốn chỗ hơn"),
                (5, glyph::TUNE, "Cân bằng", "Mức 5 · mặc định"),
                (12, glyph::COMPRESS, "Nhỏ", "Mức 12 · gọn hơn, chậm hơn"),
                (19, glyph::STAR, "Nhỏ nhất", "Mức 19 · gọn nhất, rất chậm"),
            ],
        );
        ui.add_space(4.0);
        options::option(ui, &mut t.verify, "Giải thử sau khi đóng", "Giải lại toàn bộ và so với tệp gốc. Lâu hơn, nhưng chắc chắn trước khi xoá bản gốc.");
    }
    if unpack {
        options::option(ui, &mut t.keep_runtime, "Giữ ampr-emu-ng", "Tắt: trả lại ampr_emu gốc của game sau khi giải.");
    }
    kit::label(ui, "Số luồng CPU");
    ps5::cores_field(ui, &mut t.threads);
    kit::hint(ui, "Mặc định dùng mọi nhân. Giảm xuống để máy rảnh cho việc khác.");
}

impl Zstd {
    pub fn new(pack: bool) -> Self {
        Self { pack, source: String::new(), name: String::new(), info: Source::default(), watch: Watch::default(), table: FileTable::default() }
    }

    fn page(&self) -> &'static str {
        if self.pack { "zstd-pack" } else { "zstd-unpack" }
    }

    fn place(&self) -> Place<'static> {
        let bytes = self.info.get().map_or(0, |i| i.data.index.as_ref().filter(|_| !self.pack).map_or_else(|| i.data.disk_bytes(), Index::logical));
        Place {
            page: self.page(),
            name: "Lưu vào",
            near: "Cạnh thư mục game",
            beside: Path::new(&self.source).parent().filter(|_| !self.source.is_empty()).map(Path::to_owned),
            folder: None,
            need: bytes,
        }
    }

    fn load(&mut self, ctx: &Context) {
        if self.source.is_empty() {
            return self.info.clear();
        }
        let source = PathBuf::from(&self.source);
        self.name = new_name(&source, self.pack);
        self.info.load(ctx, move || summarize(&source));
    }

    fn problem(&self, output: &str) -> Option<String> {
        if self.source.is_empty() {
            return Some("Chọn thư mục game trước.".into());
        }
        if self.info.busy() {
            return Some("Đang đọc nguồn…".into());
        }
        let Some(info) = self.info.get() else { return Some("Nguồn chưa dùng được, xem lý do ở thẻ thông tin.".into()) };
        if self.pack && info.data.packed() {
            return Some("Game này đã đóng ZSTD rồi.".into());
        }
        if !self.pack && !info.data.packed() {
            return Some("Game này chưa đóng ZSTD, không có gì để giải.".into());
        }
        if output.trim().is_empty() {
            return Some("Chọn nơi lưu.".into());
        }
        if self.name.trim().is_empty() || self.name.contains(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) {
            return Some("Đặt tên thư mục mới, không dùng \\ / : * ? \" < > |".into());
        }
        let folder = Path::new(output.trim()).join(self.name.trim());
        dir_has_entries(&folder).is_ok_and(|has| has).then(|| "Thư mục mới này đã có dữ liệu: đổi tên khác.".into())
    }

    fn start(&self, s: &mut Shared, output: &str, group: Group, only: Option<HashSet<String>>) {
        let (game, out, tuning, pack) = (PathBuf::from(&self.source), Path::new(output.trim()).join(self.name.trim()), s.settings.zstd.clone(), self.pack);
        let name = self.info.get().map(|i| i.summary.title.clone()).unwrap_or_default();
        let title = if pack { PACK } else { UNPACK };
        let work = move |ctx: JobCtx| run(pack, &game, &out, &tuning, only.as_ref(), ctx);
        if group == Group::Direct {
            s.start(title, name, Lane::Disk, work);
        } else {
            s.say(format!("Đã thêm {name} vào Hàng chờ ZSTD."));
            s.jobs.push(group, title, name, Lane::Disk, work);
        }
    }
}

impl Zstd {
    fn form(&mut self, ui: &mut Ui, s: &mut Shared) {
        kit::card(ui, |ui| {
            kit::step(ui, 1, "Thư mục nguồn và nơi lưu");
            if kit::path_field(ui, s, "Thư mục game (app0)", "Có eboot.bin và sce_sys\\param.json", &mut self.source, &[Pick::Folder]) {
                self.load(ui.ctx());
            }
            self.info.strip(ui, "Bấm Thư mục…, hoặc thả thư mục game vào cửa sổ.");
            self.repair(ui, s);
            self.place().ui(ui, s);
            kit::field(ui, "Tên thư mục mới, tạo trong nơi trên", "", &mut self.name);
        });
        kit::gap(ui);
        kit::card(ui, |ui| {
            kit::step(ui, 2, if self.pack { "Mức nén" } else { "Tuỳ chọn" });
            tuning(ui, &mut s.settings.zstd, self.pack, !self.pack);
        });
        if !self.pack && self.info.get().is_some_and(|i| i.data.packed()) {
            kit::gap(ui);
            kit::card(ui, |ui| {
                kit::step(ui, 3, "Chỉ giải vài tệp");
                self.table.toolbar(ui);
                kit::hint(ui, &self.table.summary());
                self.table.ui(ui, 260.0);
                let output = self.place().output(s);
                if let Some(some) = self.table.picked_text()
                    && kit::button_if(ui, self.problem(&output).is_none(), Tone::Outline, glyph::EXPAND, &format!("Giải {some}")).clicked()
                {
                    self.start(s, &output, Group::Direct, Some(self.table.picked().into_keys().map(str::to_owned).collect()));
                }
            });
        }
    }

    /// Index của bộ giả lập không khớp với tệp trong game thì mời ghi lại.
    fn repair(&mut self, ui: &mut Ui, s: &mut Shared) {
        let stale = self.info.get().is_some_and(|i| !i.data.emu.issues.is_empty());
        if stale && !self.watch.busy() && kit::button(ui, Tone::Outline, glyph::REFRESH, "Ghi lại ampr_emu.index").clicked() {
            let game = PathBuf::from(&self.source);
            // Việc này sửa thẳng trong thư mục nguồn, khác với mọi việc còn lại ở đây.
            let job = s.start("Ghi lại ampr_emu.index", kit::file_name(&game), Lane::Disk, move |ctx| {
                let backup = ampr::repair_emu_index(&game, ctx.on_log)?;
                Ok(Done::at(backup.map_or_else(|| "Index đã khớp với tệp trong game".to_owned(), |b| format!("Index đã khớp. Bản cũ: {}", kit::file_name(&b))), &game))
            });
            self.watch.on(job);
        }
    }
}

impl Page for Zstd {
    fn ui(&mut self, ui: &mut Ui, s: &mut Shared) {
        if self.info.poll(ui.ctx()) && !self.pack {
            let packed = self.info.get().map(|i| i.data.entries()).unwrap_or_default();
            self.table.set(packed.into_iter().map(|e| FileRow { path: e.path, size: e.size, dir: false, detail: "" }).collect());
        }
        if self.watch.finished() {
            self.load(ui.ctx());
        }
        let (mut left, mut right) = kit::workbench(ui);
        ScrollArea::vertical().id_salt("form").auto_shrink(false).show(&mut left, |ui| self.form(ui, s));
        let output = self.place().output(s);

        let job = s.shown(false);
        let problem = self.problem(&output);
        let idle = if self.pack { "Sẵn sàng đóng ZSTD" } else { "Sẵn sàng giải ZSTD" };
        work::status_card(&mut right, s, job.as_ref(), idle, |ui, s| {
            if kit::run_row(ui, if self.pack { "Đóng ZSTD" } else { "Giải ZSTD" }, problem.as_deref(), &output) {
                self.start(s, &output, Group::Direct, None);
            }
            if kit::button_if(ui, problem.is_none(), Tone::Outline, glyph::LIST, "Thêm vào hàng chờ").clicked() {
                self.start(s, &output, Group::Zstd, None);
            }
        });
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
            s.batch = paths;
            s.goto = Some(Route::ZstdQueue);
        } else if let Some(path) = paths.into_iter().next() {
            self.source = path.display().to_string();
            self.load(ctx);
        }
    }
}
