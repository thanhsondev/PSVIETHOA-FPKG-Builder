//! Xem và giải nén một gói: nguồn, nơi xuất và nội dung cần trích ở cột trái; tiến độ, danh sách tệp, xem trước và nhật ký
//! ở cột phải. Gói ở máy này hoặc trên PS5.

use std::{
    path::{Path, PathBuf},
    sync::Arc,
};

use eframe::egui::{Align, Context, Frame, Id, Label, Layout, Margin, RichText, ScrollArea, Stroke, Ui, Vec2};
use studio_core::{fsutil::sha256_file, ps4::pkg::DEFAULT_PASSCODE, text::format_size};

use super::{
    pack::{Opened, Origin, Plan},
    preview::{Click, Preview, WELL},
    summary::Source,
    table::{FileRow, FileTable},
};
use crate::{
    cx::{Pick, Shared},
    jobs::{Done, Job, Lane},
    kit::{self, Tone, glyph},
    options,
    place::{Folder, Place, downloads},
    theme, work,
};

#[derive(Clone, Copy, PartialEq, Eq, Default)]
enum Tab {
    #[default]
    Files,
    Log,
}

/// Nội dung cần trích ở bước 2.
struct Wanted {
    tree: bool,
    outer: bool,
    metadata: bool,
    supplement: bool,
}

impl Default for Wanted {
    fn default() -> Self {
        Self { tree: true, outer: false, metadata: false, supplement: false }
    }
}

pub struct View {
    source: Source<(Opened, Vec<FileRow>)>,
    origin: Option<Origin>,
    passcode: String,
    /// Passcode của lần mở gần nhất.
    used: String,
    table: FileTable,
    wanted: Wanted,
    tab: Tab,
    preview: Preview,
    /// Việc gần nhất của trang, để hiện tiến độ và nhật ký.
    last: Option<Arc<Job>>,
}

impl Default for View {
    fn default() -> Self {
        Self {
            source: Source::default(),
            origin: None,
            passcode: DEFAULT_PASSCODE.to_owned(),
            used: String::new(),
            table: FileTable::for_preview(),
            wanted: Wanted::default(),
            tab: Tab::Files,
            preview: Preview::default(),
            last: None,
        }
    }
}

impl View {
    pub fn open(&mut self, ctx: &Context, origin: Origin) {
        self.table = FileTable::for_preview();
        self.preview = Preview::default();
        self.passcode.trim().clone_into(&mut self.used);
        self.origin = Some(origin.clone());
        let passcode = self.used.clone();
        self.source.load(ctx, move || {
            let (summary, opened, package) = Opened::read(origin, passcode)?;
            let files = package.files().iter().map(|f| FileRow { path: f.path.clone(), size: f.size, dir: false, detail: if f.is_metadata() { "CNT" } else { "" } });
            let dirs = package.dirs().iter().map(|d| FileRow { path: d.clone(), size: 0, dir: true, detail: "" });
            let mut rows: Vec<FileRow> = files.chain(dirs).collect();
            rows.sort_by(|a, b| a.path.cmp(&b.path));
            Ok((summary, (opened, rows)))
        });
    }

    fn reload(&mut self, ctx: &Context) {
        if let Some(origin) = self.origin.clone() {
            self.open(ctx, origin);
        }
    }

    pub fn close(&mut self) {
        self.source.clear();
        self.origin = None;
    }

    pub fn is_open(&self) -> bool {
        self.origin.is_some()
    }

    fn place(&self) -> Place<'static> {
        let opened = self.source.get().map(|l| &l.data.0);
        let console = matches!(self.origin, Some(Origin::Console(..)));
        let beside = match &self.origin {
            Some(Origin::Local(path)) => path.parent().map(Path::to_owned),
            Some(Origin::Console(..)) => downloads(),
            None => None,
        };
        let outer = opened.and_then(|o| o.areas).filter(|_| self.wanted.outer).map_or(0, |a| a.outer);
        let tree = if !self.wanted.tree { 0 } else { Some(self.table.picked_bytes()).filter(|b| *b > 0).or_else(|| opened.map(|o| o.bytes)).unwrap_or(0) };
        Place {
            page: if console { "package-console" } else { "package" },
            name: "Thư mục xuất",
            near: if console { "Thư mục Downloads" } else { "Cạnh tệp gói" },
            beside,
            folder: Some(Folder {
                label: "Tự tạo thư mục Tên game + ID",
                hint: "Bật: chọn ổ hoặc thư mục bất kỳ, chương trình tự tạo thư mục con \"<Tên game> <PPSAxxxxx>\" trong đó.\nTắt: xả thẳng vào đúng thư mục bạn chọn, ví dụ để xả đè lên thư mục game có sẵn.",
                name: opened.map(|o| o.folder.clone()),
            }),
            need: tree + outer,
        }
    }

    fn plan(&self) -> Plan {
        let picked = self.table.picked();
        let readable = self.source.get().is_some_and(|l| !l.data.1.is_empty() || !self.table.is_empty());
        Plan {
            tree: (self.wanted.tree && readable).then(|| (!picked.is_empty()).then(|| Arc::new(picked.into_keys().map(str::to_owned).collect()))),
            outer: self.wanted.outer,
            metadata: self.wanted.metadata,
            supplement: self.wanted.supplement,
        }
    }

    fn problem(&self, output: &str) -> Option<&'static str> {
        let w = &self.wanted;
        if self.origin.is_none() {
            Some("Chọn tệp .pkg ở bước 1, hoặc kéo thả vào cửa sổ.")
        } else if self.source.busy() {
            Some("Đang mở gói…")
        } else if self.source.get().is_none() {
            Some("Không đọc được gói, xem lý do ở bước 1.")
        } else if output.trim().is_empty() {
            Some("Hãy chọn thư mục xuất ở bước 1.")
        } else if !(w.tree || w.outer || w.metadata || w.supplement) {
            Some("Hãy bật ít nhất một mục ở bước 2.")
        } else {
            None
        }
    }

    /// `head`: ô chọn gói của trang, vẽ ở đầu bước 1.
    pub fn ui(&mut self, ui: &mut Ui, s: &mut Shared, head: impl FnOnce(&mut Ui, &mut Shared)) {
        if self.source.poll(ui.ctx()) {
            let rows = self.source.get_mut().map(|l| std::mem::take(&mut l.data.1)).unwrap_or_default();
            self.table.set(rows);
            let opened = self.source.get().map(|l| &l.data.0);
            // Mục mà gói này không có thì tắt, khỏi báo lỗi lúc chạy.
            if opened.is_none_or(|o| !o.ps5 || o.blocked.is_some()) {
                self.wanted.outer = false;
            }
            if opened.is_none_or(|o| !o.ps5) {
                self.wanted.metadata = false;
            }
            if opened.and_then(|o| o.areas).is_none_or(|a| a.supplement == 0) {
                self.wanted.supplement = false;
            }
        }
        let (mut left, mut right) = kit::workbench(ui);
        ScrollArea::vertical().id_salt("package").auto_shrink(false).show(&mut left, |ui| {
            kit::card(ui, |ui| self.source_step(ui, s, head));
            kit::gap(ui);
            kit::card(ui, |ui| self.content_step(ui));
            if self.source.get().is_some() {
                kit::gap(ui);
                kit::card(ui, |ui| self.about(ui, s));
            }
        });
        self.status(&mut right, s);
        kit::gap(&mut right);
        self.tabs(&mut right, s);
        kit::join(ui, &left, &right);
    }

    fn source_step(&mut self, ui: &mut Ui, s: &mut Shared, head: impl FnOnce(&mut Ui, &mut Shared)) {
        kit::step(ui, 1, "Tệp gói nguồn & thư mục xuất");
        head(ui, s);
        self.source.strip(ui, "Chọn tệp .pkg để xem thông tin chung, param.json và danh sách tệp bên trong.");
        let mut again = false;
        ui.horizontal(|ui| {
            if let Some(areas) = self.source.get().and_then(|l| l.data.0.areas) {
                let size = |bytes| if bytes > 0 { format_size(bytes) } else { "—".to_owned() };
                kit::hint(ui, &format!("PFS ngoài: {} · CNT: {} · SI: {}", size(areas.outer), size(areas.metadata), size(areas.supplement)));
            }
            if self.origin.is_some() {
                ui.with_layout(Layout::right_to_left(Align::Center), |ui| again = kit::link(ui, glyph::REFRESH, "Đọc lại gói", theme::INFO).clicked());
            }
        });
        if again {
            self.reload(ui.ctx());
        }
        self.place().ui(ui, s);
    }

    fn content_step(&mut self, ui: &mut Ui) {
        kit::step(ui, 2, "Nội dung cần trích");
        let opened = self.source.get().map(|l| &l.data.0);
        let ps5 = opened.is_none_or(|o| o.ps5);
        let whole = opened.is_none_or(|o| o.blocked.is_none());
        let supplement = opened.and_then(|o| o.areas).is_none_or(|a| a.supplement > 0);
        let w = &mut self.wanted;
        ui.add_space(2.0);
        kit::check(ui, &mut w.tree, "Trích cây thư mục game theo bố cục Sony (sce_sys/param.json, eboot.bin, dữ liệu game…)");
        kit::hint(
            ui,
            "Danh sách tệp bên phải áp dụng cho mục này: chỉ tệp đã tích được trích; không tích tệp nào = cả gói. param.json, icon0.png và các tệp playgo trong CNT được ghép vào sce_sys nên thư mục kết quả dùng lại được làm nguồn tạo gói.",
        );
        if ps5 {
            ui.add_enabled_ui(whole, |ui| kit::check(ui, &mut w.outer, "Trích lớp ngoài vào outer/ (outer PFS: pfs_image.dat, naps layout…)"));
            kit::check(ui, &mut w.metadata, "Xuất thêm các mục CNT thô vào cnt/ (param.json, license, playgo, bảng nội bộ…)");
            ui.add_enabled_ui(supplement, |ui| kit::check(ui, &mut w.supplement, "Trích gói SI vào si/ (pfsimage.xml, playgo-chunk.crc…)"));
            if !supplement {
                kit::hint(ui, "Gói này không có phần SI.");
            }
        }
        let mut done = false;
        kit::inset(ui, |ui| {
            done = options::secret(ui, "Passcode của gói (32 ký tự ASCII)", &mut self.passcode).lost_focus();
            kit::hint(ui, "Mặc định 32 số 0. Gói đặt passcode riêng thì nhập đúng passcode đó rồi rời ô để đọc lại.");
        });
        if done && self.passcode.trim() != self.used && !self.used.is_empty() {
            self.reload(ui.ctx());
        }
    }

    fn about(&mut self, ui: &mut Ui, s: &mut Shared) {
        let Some(loaded) = self.source.get() else { return };
        let opened = &loaded.data.0;
        ui.horizontal(|ui| {
            ui.label(RichText::new(glyph::INFO).font(theme::icons(14.0)).color(theme::SOFT_INK));
            ui.label(RichText::new("Thông tin gói").font(theme::semi(15.0)));
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                if kit::link(ui, glyph::COPY, "Sao chép thông tin", theme::INFO).clicked() {
                    let facts = loaded.summary.facts.iter().chain(&opened.general).map(|(k, v)| format!("{k}: {v}"));
                    let params = opened.params.iter().map(|(k, v)| format!("{k} = {v}"));
                    ui.ctx().copy_text([format!("Tên: {}", loaded.summary.title)].into_iter().chain(facts).chain([String::new()]).chain(params).collect::<Vec<_>>().join("\n"));
                    s.say("Đã sao chép thông tin gói.");
                }
                if let Origin::Local(path) = &opened.origin
                    && kit::link(ui, glyph::KEY, "Tính SHA-256", theme::INFO).clicked()
                {
                    let path = path.clone();
                    self.last = Some(s.start("Tính SHA-256", kit::file_name(&path), Lane::Disk, move |ctx| Ok(Done::new(format!("SHA-256: {}", sha256_file(&path, ctx)?)))));
                }
            });
        });
        ui.horizontal_wrapped(|ui| {
            if opened.blocked.is_none() {
                let quick = "Đọc metadata gói: dải phân đoạn, chữ ký CNT, superblock PFS ngoài, NAPS, inode PFS trong và vùng SI. Mất vài giây, không ghi gì ra đĩa.";
                if kit::button(ui, Tone::Normal, glyph::CHECK, "Kiểm tra nhanh").on_hover_text(quick).clicked() {
                    self.last = Some(opened.verify(s, false));
                }
                let full = "Kiểm tra nhanh, cộng thêm đối chiếu từng khối với bảng băm và giải nén thử mọi khối trong bộ nhớ. Lâu ngang một lượt đọc hết gói, không ghi gì ra đĩa.";
                if kit::button(ui, Tone::Normal, glyph::CHECK, "Kiểm tra đầy đủ").on_hover_text(full).clicked() {
                    self.last = Some(opened.verify(s, true));
                }
            }
            let template =
                "Xuất các tệp sce_sys cần để đóng gói lại DLC này và tệp dự án <Content ID>.gp5 ra thư mục \"<gói>-dlc-template\" cạnh tệp .pkg. Dữ liệu bên trong không bị chép.";
            if opened.dlc && matches!(opened.origin, Origin::Local(_)) && kit::button(ui, Tone::Normal, glyph::GIFT, "Xuất mẫu DLC").on_hover_text(template).clicked() {
                opened.dlc_template(s);
            }
        });
        kit::label(ui, "Thông tin chung");
        for (key, value) in &opened.general {
            row(ui, key, value, 150.0, false);
        }
        if !opened.params.is_empty() {
            kit::label(ui, if opened.ps5 { "param.json: mọi trường" } else { "param.sfo: mọi trường" });
            kit::inset(ui, |ui| {
                ui.spacing_mut().item_spacing.y = 4.0;
                // Khoá thường dùng ở ngoài cùng, nhóm con xuống dưới.
                let (nested, plain): (Vec<_>, Vec<_>) = opened.params.iter().partition(|(key, _)| key.contains(['.', '[']));
                for (key, value) in plain.into_iter().chain(nested) {
                    row(ui, key, value, 190.0, true);
                }
            });
        }
    }

    fn status(&mut self, ui: &mut Ui, s: &mut Shared) {
        let output = self.place().output(s);
        let problem = self.problem(&output);
        let headline = match self.source.get() {
            _ if self.source.busy() => "Đang mở gói…",
            Some(l) if l.data.0.blocked.is_some() => "Chỉ xem được thông tin và sce_sys",
            Some(_) => "Đã mở PKG: chọn tệp để xem hoặc trích",
            None => "Chưa mở gói nào",
        };
        let job = self.last.clone();
        let mut run = false;
        work::status_card(ui, s, job.as_ref(), headline, |ui, _| {
            if let Some(why) = self.source.get().and_then(|l| l.data.0.blocked) {
                kit::note(ui, glyph::WARN, theme::WARN, why);
            }
            run = kit::run_row(ui, "Trích xuất", problem, &output);
        });
        if run {
            self.start(s, PathBuf::from(output));
        }
    }

    /// Thư mục đích đã có đồ thì hỏi trước khi ghi đè.
    fn start(&mut self, s: &mut Shared, out: PathBuf) {
        let Some(loaded) = self.source.get() else { return };
        let plan = self.plan();
        if std::fs::read_dir(&out).is_ok_and(|mut d| d.next().is_some()) {
            // Việc bắt đầu từ hộp hỏi, nên trang nhận nó qua `current` ở khung hình sau.
            let again = loaded.data.0.deferred(plan, out.clone());
            s.ask(
                "Thư mục đích không trống",
                format!("{}\n\nTệp trùng tên sẽ bị ghi đè. Vẫn giải nén vào đây?", out.display()),
                "Ghi đè & giải nén",
                false,
                move |s| {
                    again(s);
                },
            );
        } else {
            self.last = Some(loaded.data.0.extract(s, plan, out));
        }
    }

    fn tabs(&mut self, ui: &mut Ui, s: &mut Shared) {
        // Việc chạy từ hộp hỏi ghi đè, hay mẫu DLC: lấy việc mới nhất đang chạy.
        if let Some(now) = s.jobs.current().filter(|j| self.last.as_ref().is_none_or(|l| l.id < j.id)) {
            self.last = Some(Arc::clone(now));
        }
        if self.source.get().is_none() && self.last.is_none() {
            kit::card(ui, |ui| {
                ui.set_min_height(ui.available_height());
                kit::empty(
                    ui,
                    glyph::DOWNLOAD,
                    "Chọn tệp .pkg để xem nội dung",
                    "Kéo thả tệp .pkg vào cửa sổ, hoặc bấm Tệp… ở bước 1. Gói FIH debug: xem và trích; gói retail: chỉ xem thông tin.",
                );
            });
            return;
        }
        kit::card(ui, |ui| {
            ui.set_min_height(ui.available_height());
            kit::choice(ui, &mut self.tab, &[(Tab::Files, "Tệp trong gói & xem trước"), (Tab::Log, "Nhật ký")]);
            let height = ui.available_height();
            match self.tab {
                Tab::Log => work::log_card(ui, s, self.last.as_ref(), height),
                Tab::Files => self.files(ui, s, height),
            }
        });
    }

    fn files(&mut self, ui: &mut Ui, s: &mut Shared, height: f32) {
        self.table.toolbar(ui);
        kit::hint(ui, &self.table.summary());
        // Chưa xem tệp nào thì nhường chỗ cho danh sách.
        let below = if self.table.focus().is_some() { (height * 0.42).clamp(130.0, 460.0) } else { 62.0 };
        let mut opened = None;
        let room = ui.available_height() - below - 10.0;
        Frame::new().fill(WELL).stroke(Stroke::new(1.0, theme::LINE_SOFT)).corner_radius(6).inner_margin(Margin::symmetric(6, 2)).show(ui, |ui| {
            ui.set_height(room - 6.0);
            opened = self.table.ui(ui, room - 34.0);
        });
        let Some(loaded) = self.source.get() else { return };
        let package = &loaded.data.0;
        if let Some((path, size)) = self.table.focus() {
            self.preview.show(ui.ctx(), package, path, size);
        }
        let room = ui.available_height();
        let click = self.preview.ui(ui, room);
        let id = Id::unique("extract_one");
        match (click, self.table.focus()) {
            (Some(Click::Extract), Some(_)) => s.picks.open(ui.ctx(), id, "Chọn thư mục giải nén", Pick::Folder, &self.place().output(s)),
            (Some(Click::Open), Some((path, _))) => opened = Some(path.to_owned()),
            _ => {}
        }
        if let (Some(folder), Some((path, _))) = (s.picks.take(id), self.table.focus()) {
            let one = Plan { tree: Some(Some(Arc::new([path.to_owned()].into()))), ..Plan::default() };
            self.last = Some(package.extract(s, one, folder));
        }
        if let Some(path) = opened {
            package.peek(s, path);
        }
    }
}

/// Một dòng tên và giá trị, chọn chép được.
fn row(ui: &mut Ui, key: &str, value: &str, width: f32, code: bool) {
    ui.horizontal_top(|ui| {
        ui.spacing_mut().interact_size.y = 16.0;
        ui.allocate_ui(Vec2::new(width, 16.0), |ui| {
            ui.set_min_width(width);
            let (font, color) = if code { (theme::mono(11.5), theme::INFO) } else { (theme::text(11.5), theme::MUTED) };
            ui.add(Label::new(RichText::new(key).font(font).color(color)).wrap());
        });
        ui.add(Label::new(RichText::new(value).font(theme::mono(11.5))).wrap());
    });
}
