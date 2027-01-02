//! Đóng gói PS4: game, update, DLC, gộp base với update. Bốn trang dùng chung một mẫu.

use std::path::{Path, PathBuf};

use eframe::egui::{Align, Context, Id, Label, Layout, RichText, ScrollArea, Sense, Ui, UiBuilder, Vec2};
use studio_core::{
    Error, Result,
    ps4::{
        build::{self, BuildOptions, Kind},
        pkg::DEFAULT_PASSCODE,
        sfo::{Format, Sfo},
    },
    text::format_size,
};

use super::{
    Page,
    summary::{Source, Summary, decode_png},
};
use studio_tools as tools;

use crate::{
    cx::{PKG, Pick, Shared},
    jobs::{Done, Lane},
    kit::{self, Tone, glyph},
    options,
    place::Place,
    theme, work,
};

const MANAGED: [&str; 5] = ["CONTENT_ID", "TITLE_ID", "CATEGORY", "APP_VER", "VERSION"];

pub struct Build {
    kind: Kind,
    source: String,
    base: String,
    version: String,
    overwrite: bool,
    passcode: String,
    source_passcode: String,
    entitlement_key: String,
    full_digest: bool,
    /// Đóng bằng `orbis-pub-cmd` thay cho lõi tự viết.
    sony: bool,
    keep_work: bool,
    temp: String,
    info: Source<Sfo>,
    base_info: Source<Sfo>,
    /// Bản param.sfo đang sửa; `None` = dùng y của nguồn.
    edited: Option<Sfo>,
    tab: Tab,
    /// Áp tên mới cho mọi `TITLE_xx`.
    all_languages: bool,
    selected: Option<String>,
    new_key: String,
    new_value: String,
    new_is_number: bool,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Tab {
    Settings,
    Sfo,
}

/// Ô rộng cố định, chữ canh trái.
fn cell(ui: &mut Ui, width: f32) -> Ui {
    let (rect, _) = ui.allocate_exact_size(Vec2::new(width, 32.0), Sense::hover());
    ui.new_child(UiBuilder::new().max_rect(rect).layout(Layout::left_to_right(Align::Center)))
}

fn summarize(kind: Kind, path: &str, passcode: &str) -> Result<(Summary, Sfo)> {
    let preview = build::preview(kind, &PathBuf::from(path), passcode)?;
    let sfo = preview.sfo;
    let word = match sfo.text("CATEGORY").as_str() {
        "gd" | "gda" => "Game gốc",
        "gp" => "Update",
        "ac" => "DLC",
        _ => "Không rõ",
    };
    let mut warnings = Vec::new();
    if kind == Kind::Game && word == "Update" {
        warnings.push("Đây là thư mục update. Chỉ đóng thành base khi thư mục đã có đủ dữ liệu của game.".to_owned());
    }
    let version = sfo.get("APP_VER").filter(|v| !v.is_empty()).unwrap_or_else(|| sfo.text("VERSION"));
    let facts = vec![("", word.to_owned()), ("Content ID", sfo.text("CONTENT_ID")), ("Title ID", sfo.text("TITLE_ID")), ("Phiên bản", version)];
    Ok((Summary { title: sfo.text("TITLE"), icon: preview.icon.as_deref().and_then(decode_png), facts, warnings }, sfo))
}

impl Build {
    pub fn new(kind: Kind) -> Self {
        Self {
            kind,
            source: String::new(),
            base: String::new(),
            version: String::new(),
            overwrite: false,
            passcode: DEFAULT_PASSCODE.to_owned(),
            source_passcode: DEFAULT_PASSCODE.to_owned(),
            entitlement_key: String::new(),
            full_digest: false,
            sony: false,
            keep_work: false,
            temp: String::new(),
            info: Source::default(),
            base_info: Source::default(),
            edited: None,
            tab: Tab::Settings,
            all_languages: true,
            selected: None,
            new_key: String::new(),
            new_value: String::new(),
            new_is_number: false,
        }
    }

    fn page(&self) -> &'static str {
        match self.kind {
            Kind::Game => "ps4-game",
            Kind::Update => "ps4-update",
            Kind::Dlc => "ps4-dlc",
            Kind::Merge => "ps4-merge",
        }
    }

    fn place(&self) -> Place<'static> {
        Place {
            page: self.page(),
            name: "Thư mục xuất gói .pkg",
            near: if self.kind == Kind::Merge { "Cạnh update" } else { "Cạnh thư mục nguồn" },
            beside: Path::new(&self.source).parent().filter(|_| !self.source.is_empty()).map(Path::to_owned),
            folder: None,
            need: 0,
        }
    }

    fn needs_base(&self) -> bool {
        matches!(self.kind, Kind::Update | Kind::Merge)
    }

    fn load_source(&mut self, ctx: &Context) {
        self.edited = None;
        self.selected = None;
        self.version.clear();
        if self.source.is_empty() {
            return self.info.clear();
        }
        let (kind, path, passcode) = (self.kind, self.source.clone(), self.source_passcode.clone());
        self.info.load(ctx, move || summarize(kind, &path, &passcode));
    }

    fn load_base(&mut self, ctx: &Context) {
        if self.base.is_empty() {
            return self.base_info.clear();
        }
        let (path, passcode) = (self.base.clone(), self.source_passcode.clone());
        self.base_info.load(ctx, move || summarize(Kind::Game, &path, &passcode));
    }

    /// Vì sao chưa đóng được. Nói điều đầu tiên người dùng cần làm.
    fn problem(&self, output: &str) -> Option<String> {
        if self.source.is_empty() {
            return Some("Chọn thư mục nguồn trước.".into());
        }
        if self.info.busy() || self.base_info.busy() {
            return Some("Đang đọc nguồn…".into());
        }
        let Some(source) = self.info.get() else { return Some("Nguồn chưa dùng được, xem lý do ở thẻ thông tin.".into()) };
        let category = source.data.text("CATEGORY");
        match self.kind {
            Kind::Dlc if category != "ac" => return Some("Thư mục này không phải DLC (CATEGORY ac).".into()),
            Kind::Game if category == "ac" => return Some("Đây là DLC: dùng trang Đóng DLC.".into()),
            Kind::Merge if category != "gp" => return Some("Nguồn update không phải update (CATEGORY gp).".into()),
            _ => {}
        }
        if self.needs_base() {
            if self.base.is_empty() {
                return Some("Chọn base: thư mục game gốc hoặc gói .pkg của nó.".into());
            }
            let Some(base) = self.base_info.get() else { return Some("Base chưa dùng được, xem lý do ở thẻ thông tin.".into()) };
            let (a, b) = (source.data.text("CONTENT_ID"), base.data.text("CONTENT_ID"));
            if a != b {
                return Some(format!("Base và update không cùng game: {b} và {a}."));
            }
        }
        if !self.version.trim().is_empty() && build::normal_version(&self.version).is_none() {
            return Some("Phiên bản phải có dạng 01.05.".into());
        }
        if self.passcode.trim().len() != 32 {
            return Some("Passcode phải đúng 32 ký tự.".into());
        }
        output.trim().is_empty().then(|| "Chọn thư mục xuất.".into())
    }

    fn start(&self, s: &mut Shared, output: &str) {
        let text = |v: &str| Some(v.trim().to_owned()).filter(|v| !v.is_empty());
        let mut options = BuildOptions::new(self.kind, PathBuf::from(&self.source), PathBuf::from(output.trim()));
        options.base = self.needs_base().then(|| PathBuf::from(&self.base));
        options.temp = text(&self.temp).map(PathBuf::from);
        options.passcode = self.passcode.trim().to_owned();
        options.source_passcode = self.source_passcode.trim().to_owned();
        options.version = text(&self.version);
        options.entitlement_key = text(&self.entitlement_key).filter(|_| self.kind == Kind::Dlc);
        options.full_digest = self.full_digest;
        options.overwrite = self.overwrite;
        options.keep_work = self.keep_work;
        let sony = self.sony;
        let sfo = self.edited.as_ref().map(Sfo::to_bytes);
        let title = match self.kind {
            Kind::Game => "Đóng game PS4",
            Kind::Update => "Đóng Update PS4",
            Kind::Dlc => "Đóng DLC PS4",
            Kind::Merge => "Gộp Base + Update PS4",
        };
        let name = self.info.get().map(|i| i.summary.title.clone()).unwrap_or_default();
        s.start(title, name, Lane::Disk, move |ctx| {
            let sony = sony.then(tools::ps4_engine).transpose()?;
            let mut options = options.clone();
            let io = |source| Error::Io { what: "param.sfo tạm".to_owned(), source };
            // Giữ tới khi đóng xong; tự xoá khi ra khỏi đây.
            let mut keep = None;
            if let Some(sfo) = &sfo {
                let mut file = tempfile::NamedTempFile::new().map_err(io)?;
                std::io::Write::write_all(&mut file, sfo).map_err(io)?;
                options.sfo = Some(file.path().to_owned());
                keep = Some(file);
            }
            let built = build::build(sony.as_ref(), &options, ctx)?;
            drop(keep);
            Ok(Done::at(format!("{} · {} · v{}", kit::file_name(&built.package), format_size(built.size), built.version), built.package))
        });
    }

    fn source_version(&self) -> Option<String> {
        self.info.get().map(|i| i.data.get("APP_VER").filter(|v| !v.is_empty()).unwrap_or_else(|| i.data.text("VERSION")))
    }

    /// Ô phiên bản có nút trừ, cộng 0.01.
    fn version_field(&mut self, ui: &mut Ui) {
        kit::label(ui, "Phiên bản đóng");
        let current = self.source_version();
        ui.horizontal(|ui| {
            let mut step = 0;
            if kit::icon_button(ui, current.is_some(), glyph::MINUS, "Giảm 0.01").clicked() {
                step = -1;
            }
            let hint = current.clone().unwrap_or_else(|| "01.00".to_owned());
            kit::bare_field(ui, "Phiên bản đóng", &hint, &mut self.version, 76.0);
            if kit::icon_button(ui, current.is_some(), glyph::ADD, "Tăng 0.01").clicked() {
                step = 1;
            }
            if kit::button_if(ui, !self.version.is_empty(), Tone::Normal, glyph::REFRESH, "Lấy từ nguồn").clicked() {
                self.version.clear();
            }
            if step != 0
                && let Some(next) = stepped(if self.version.trim().is_empty() { &hint } else { &self.version }, step)
            {
                self.version = next;
            }
        });
    }

    fn sfo_tab(&mut self, ui: &mut Ui, s: &mut Shared) {
        let Some(source) = self.info.get() else {
            return kit::empty(ui, glyph::EDIT, "Chưa có param.sfo", "Chọn nguồn ở tab THIẾT LẬP để đọc và sửa param.sfo.");
        };
        let original = source.data.clone();
        let mut sfo = self.edited.clone().unwrap_or_else(|| original.clone());
        let (open, save) = (Id::unique("sfo_open"), Id::unique("sfo_save"));
        ui.horizontal_wrapped(|ui| {
            if kit::button_if(ui, self.edited.is_some(), Tone::Normal, glyph::REFRESH, "Đọc lại từ nguồn").clicked() {
                sfo = original.clone();
            }
            if kit::button(ui, Tone::Normal, glyph::OPEN, "Mở SFO…").clicked() {
                s.picks.open(ui.ctx(), open, "Chọn param.sfo của cùng game", Pick::File(&["sfo"]), &self.source);
            }
            if kit::button(ui, Tone::Normal, glyph::SAVE, "Lưu ra file…").clicked() {
                s.picks.save(ui.ctx(), save, "Lưu param.sfo", "param.sfo");
            }
            if self.edited.is_some() {
                kit::badge(ui, "SFO đã sửa", theme::WARN);
            }
        });
        let mut fail = None;
        if let Some(path) = s.picks.take(open) {
            match std::fs::read(&path).map_err(|e| e.to_string()).and_then(|raw| Sfo::parse(&raw).map_err(|e| e.to_string())) {
                Ok(other) if other.text("CONTENT_ID") == original.text("CONTENT_ID") => sfo = other,
                Ok(other) => fail = Some(format!("param.sfo này là của {}, không phải game đang mở.", other.text("CONTENT_ID"))),
                Err(e) => fail = Some(e),
            }
        }
        if let Some(path) = s.picks.take(save) {
            match std::fs::write(&path, sfo.to_bytes()) {
                Ok(()) => s.say(format!("Đã lưu {}", path.display())),
                Err(e) => fail = Some(format!("{}: {e}", path.display())),
            }
        }
        let mut title = sfo.text("TITLE");
        if kit::field(ui, "Tên game hiển thị (TITLE)", "", &mut title).changed() {
            let keys: Vec<String> = sfo.entries.iter().map(|e| e.key.clone()).filter(|k| k == "TITLE" || (self.all_languages && is_language_title(k))).collect();
            if let Some(e) = keys.iter().find_map(|key| sfo.set(key, &title).err()) {
                fail = Some(e.to_string());
            }
        }
        kit::check(ui, &mut self.all_languages, "Áp dụng tên này cho mọi ngôn ngữ có trong SFO");
        ui.add_space(4.0);
        if let Some(e) = self.sfo_table(ui, &mut sfo) {
            fail = Some(e);
        }
        ui.horizontal(|ui| {
            kit::bare_field(ui, "Tên khoá mới", "TITLE_15", &mut self.new_key, 130.0);
            kit::bare_field(ui, "Giá trị khoá mới", "Giá trị", &mut self.new_value, 170.0);
            kit::check(ui, &mut self.new_is_number, "Số");
            if kit::button_if(ui, !self.new_key.trim().is_empty(), Tone::Normal, glyph::ADD, "Thêm trường").clicked() {
                match sfo.add(&self.new_key, if self.new_is_number { Format::Integer } else { Format::Text }, &self.new_value) {
                    Ok(()) => (self.new_key, self.new_value) = Default::default(),
                    Err(e) => fail = Some(e.to_string()),
                }
            }
            if kit::button_if(ui, self.selected.is_some(), Tone::Danger, glyph::TRASH, "Xoá trường chọn").clicked()
                && let Some(key) = self.selected.take()
            {
                sfo.remove(&key);
            }
        });
        kit::hint(ui, "Sửa giá trị thẳng trong bảng. CATEGORY, APP_VER, VERSION và CONTENT_ID do chương trình tự đặt khi đóng.");
        let same = sfo == original;
        self.edited = (!same).then_some(sfo);
        if let Some(e) = fail {
            s.fail(e);
        }
    }

    fn sfo_table(&mut self, ui: &mut Ui, sfo: &mut Sfo) -> Option<String> {
        let mut change = None;
        for entry in &sfo.entries {
            let managed = MANAGED.contains(&entry.key.as_str());
            ui.horizontal(|ui| {
                let on = self.selected.as_ref() == Some(&entry.key);
                let key = RichText::new(&entry.key).font(theme::mono(12.0)).color(if managed { theme::MUTED } else { theme::INK });
                let clicked = cell(ui, 190.0).selectable_label(on, key).clicked();
                if clicked {
                    self.selected = (!on && !managed).then(|| entry.key.clone());
                }
                let mut value = entry.text();
                let width = (ui.available_width() - 90.0).max(120.0);
                if managed || entry.format == Format::Binary {
                    cell(ui, width).add(Label::new(RichText::new(&value).font(theme::mono(12.0)).color(theme::MUTED)).truncate());
                } else if kit::bare_field(ui, &entry.key, "", &mut value, width).changed() {
                    change = Some((entry.key.clone(), value));
                }
                let kind = if entry.format == Format::Integer { "số".to_owned() } else { format!("≤ {}", entry.room()) };
                ui.label(RichText::new(kind).font(theme::text(11.5)).color(theme::MUTED));
            });
        }
        let (key, value) = change?;
        // Xoá trắng ô số giữa lúc gõ thì tạm coi là 0.
        let number = sfo.entries.iter().any(|e| e.key == key && e.format == Format::Integer);
        let value = if number && value.trim().is_empty() { "0".to_owned() } else { value };
        sfo.set(&key, &value).err().map(|e| e.to_string())
    }
}

fn is_language_title(key: &str) -> bool {
    key.strip_prefix("TITLE_").is_some_and(|n| n.len() == 2 && n.bytes().all(|b| b.is_ascii_digit()))
}

/// Cộng trừ 0.01, trong khoảng 00.00 đến 99.99.
fn stepped(version: &str, by: i32) -> Option<String> {
    let version = build::normal_version(version)?;
    let (major, minor) = version.split_once('.')?;
    let value = (major.parse::<i32>().ok()? * 100 + minor.parse::<i32>().ok()? + by).clamp(0, 9999);
    Some(format!("{:02}.{:02}", value / 100, value % 100))
}

fn random_passcode() -> Option<String> {
    const SET: &[u8; 32] = b"ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    let mut raw = [0; 32];
    getrandom::fill(&mut raw).ok()?;
    Some(raw.iter().map(|b| char::from(SET[usize::from(b % 32)])).collect())
}

impl Build {
    fn form(&mut self, ui: &mut Ui, s: &mut Shared) {
        kit::card(ui, |ui| self.source_step(ui, s));
        kit::gap(ui);
        kit::card(ui, |ui| {
            kit::step(ui, 2, "Thông tin gói");
            self.version_field(ui);
            if self.needs_base() {
                kit::field(ui, "Passcode của gói nguồn", "Để nguyên nếu không biết", &mut self.source_passcode);
            }
            kit::label(ui, "Passcode của gói mới (32 ký tự)");
            ui.horizontal(|ui| {
                let width = ui.available_width() - 120.0;
                kit::bare_field(ui, "Passcode của gói mới", "", &mut self.passcode, width);
                if kit::button(ui, Tone::Normal, glyph::KEY, "Tạo pass").clicked()
                    && let Some(new) = random_passcode()
                {
                    self.passcode = new;
                }
            });
            kit::hint(ui, "Mặc định 32 số 0. Chỉ đổi khi bạn thực sự cần.");
            if self.kind == Kind::Dlc {
                kit::field(ui, "Entitlement Key của DLC, 32 ký tự hex", "Bỏ trống để tự lấy từ lần xả", &mut self.entitlement_key);
            }
        });
        kit::gap(ui);
        kit::card(ui, |ui| {
            kit::step(ui, 3, "Tuỳ chọn đóng gói");
            options::option(ui, &mut self.full_digest, "Chế độ đầy đủ", "Tính thêm mã băm toàn gói. Chậm hơn một chút; gói thường không cần.");
            options::option(
                ui,
                &mut self.sony,
                "Dùng orbis-pub-cmd gốc của Sony",
                "Mặc định tắt: lõi tự viết cho ra cùng một gói và nhanh hơn. Chỉ bật khi muốn đối chiếu hoặc gặp lỗi.",
            );
            options::option(ui, &mut self.keep_work, "Giữ tệp trung gian", "Mặc định tắt: chúng bị xoá sau khi đóng xong.");
            kit::path_field(ui, s, "Thư mục tạm", "Tự chọn cùng ổ đĩa với thư mục xuất", &mut self.temp, &[Pick::Folder]);
        });
    }

    fn source_step(&mut self, ui: &mut Ui, s: &mut Shared) {
        kit::step(ui, 1, "Nguồn & kết quả");
        let (name, hint, picks): (_, _, &[Pick]) = match self.kind {
            Kind::Game => ("Thư mục game", "Có eboot.bin và sce_sys, hoặc image0 bên trong", &[Pick::Folder]),
            Kind::Update => ("Thư mục update", "Thư mục đã xả từ update, hoặc bản mod của nó", &[Pick::Folder]),
            Kind::Dlc => ("Thư mục DLC", "Có sce_sys\\param.sfo, CATEGORY ac", &[Pick::Folder]),
            Kind::Merge => ("Update", "Thư mục update hoặc gói .pkg", &[Pick::Folder, PKG]),
        };
        if kit::path_field(ui, s, name, hint, &mut self.source, picks) {
            self.load_source(ui.ctx());
        }
        self.info.strip(ui, "Chọn hoặc thả thư mục vào cửa sổ. Tên, mã và phiên bản đọc từ param.sfo.");
        if self.needs_base() {
            if kit::path_field(ui, s, "Base", "Game gốc: thư mục hoặc gói .pkg", &mut self.base, &[Pick::Folder, PKG]) {
                self.load_base(ui.ctx());
            }
            self.base_info.strip(ui, "Game gốc mà bản update này dành cho.");
        }
        self.place().ui(ui, s);
    }
}

impl Page for Build {
    fn ui(&mut self, ui: &mut Ui, s: &mut Shared) {
        self.info.poll(ui.ctx());
        self.base_info.poll(ui.ctx());
        let (mut left, mut right) = kit::workbench(ui);
        kit::choice(&mut left, &mut self.tab, &[(Tab::Settings, "Thiết lập"), (Tab::Sfo, if self.edited.is_some() { "param.sfo (đã sửa)" } else { "param.sfo" })]);
        let tab = self.tab;
        ScrollArea::vertical().id_salt(("form", tab == Tab::Sfo)).auto_shrink(false).show(&mut left, |ui| match tab {
            Tab::Settings => self.form(ui, s),
            Tab::Sfo => kit::card(ui, |ui| self.sfo_tab(ui, s)),
        });

        let output = self.place().output(s);
        let job = s.shown(false);
        let problem = self.problem(&output);
        let run = match self.kind {
            Kind::Game => "Đóng gói base",
            Kind::Update => "Đóng gói update",
            Kind::Dlc => "Đóng gói DLC",
            Kind::Merge => "Gộp base + update",
        };
        work::status_card(&mut right, s, job.as_ref(), "Sẵn sàng đóng gói", |ui, s| {
            kit::check(ui, &mut self.overwrite, "Ghi đè gói trùng tên");
            if kit::run_row(ui, run, problem.as_deref(), &output) {
                self.start(s, &output);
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

    fn dropped(&mut self, paths: Vec<PathBuf>, ctx: &Context, _: &mut Shared) {
        for path in paths {
            let text = path.display().to_string();
            // Đã có nguồn mà còn thiếu base thì mục thả tiếp theo là base.
            if self.needs_base() && !self.source.is_empty() && self.base.is_empty() {
                self.base = text;
                self.load_base(ctx);
            } else {
                self.source = text;
                self.load_source(ctx);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn version_steps_and_stays_in_range() {
        assert_eq!(stepped("1.09", 1).as_deref(), Some("01.10"));
        assert_eq!(stepped("02.00", -1).as_deref(), Some("01.99"));
        assert_eq!(stepped("00.00", -1).as_deref(), Some("00.00"));
        assert_eq!(stepped("abc", 1), None);
    }

    #[test]
    fn passcodes_are_valid_and_differ() {
        let (a, b) = (random_passcode().expect("có"), random_passcode().expect("có"));
        assert_eq!(a.len(), 32);
        assert_ne!(a, b);
    }
}
