//! Thẻ "Thành phần": từng bộ công cụ có dùng được trên máy này không, kiểm tra thật chứ không đoán.

use std::path::{Path, PathBuf};

use eframe::egui::{Align, Color32, Label, Layout, RichText, Ui, Vec2};
use studio_core::{
    Error, Result,
    ps5::image::{Driver, driver},
};

use studio_tools as tools;

use crate::{
    badge,
    kit::{self, Tone, glyph},
    pending::Pending,
    theme,
};

#[derive(Clone, Copy, PartialEq, Eq)]
enum Level {
    Ready,
    Partly,
    Missing,
}

struct Row {
    name: &'static str,
    level: Level,
    detail: String,
}

#[derive(Default)]
pub struct Components {
    rows: Vec<Row>,
    pending: Pending<Vec<Row>>,
}

fn tool(name: &'static str, found: Result<String>) -> Row {
    match found {
        Ok(detail) => Row { name, level: Level::Ready, detail },
        Err(e) => Row { name, level: Level::Missing, detail: format!("Chưa dùng được: {e}") },
    }
}

/// Bộ chạy Visual C++ x64 mà chương trình của Sony cần: đi kèm SDK, hoặc đã cài trong Windows.
fn visual_cpp(sdk: &Path) -> bool {
    let has = |dir: PathBuf| ["vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll"].iter().all(|f| dir.join(f).is_file());
    has(sdk.join("toolchain")) || std::env::var_os("WINDIR").is_some_and(|w| has(Path::new(&w).join("System32")))
}

fn probe() -> Vec<Row> {
    let kit = tools::sony_sdk();
    let runtime = kit.as_ref().is_ok_and(|k| visual_cpp(k.root()));
    let mut sdk = tool("SDK Sony (Publishing Tools 2.79)", kit.map(|k| format!("{} · chạy trực tiếp.", k.root().display())));
    if sdk.level == Level::Ready && !runtime {
        sdk.level = Level::Partly;
        sdk.detail.push_str(" Thiếu Visual C++ 2015-2022 x64: cài bộ này nếu tạo gói báo lỗi 0xC0000135.");
    }
    let dokan = driver();
    let level = if matches!(dokan, Driver::Ready(_)) { Level::Ready } else { Level::Partly };
    let effect =
        if level == Level::Ready { "ảnh nguồn được gắn thành ổ ảo, không phải sao chép" } else { "ảnh nguồn sẽ được giải nén ra thư mục tạm" };
    vec![
        sdk,
        Row { name: "Lõi đóng gói PS4", level: Level::Ready, detail: "Có sẵn trong chương trình, gói ra giống từng byte orbis-pub-cmd 3.87.".to_owned() },
        tool("orbis-pub-cmd 3.87 (dự phòng cho gói PS4)", tools::ps4_engine().map(|k| format!("{} · đúng bản gốc, chỉ chạy khi bật trong tuỳ chọn.", k.root().display()))),
        Row { name: "Khoá debug PS5 và PS4", level: Level::Ready, detail: "Có sẵn trong chương trình: mở, xem và xả được gói FPKG.".to_owned() },
        Row { name: "Bộ giải nén Kraken", level: Level::Ready, detail: "Có sẵn trong chương trình, không cần DLL ngoài.".to_owned() },
        tool(
            "Đổi chủ save trên máy (garlic)",
            tools::garlic().and_then(|elf| if elf.starts_with(b"\x7FELF") { Ok("Sẵn sàng nạp lên PS5.".to_owned()) } else { Err(Error::invalid("tệp garlic hỏng")) }),
        ),
        Row { name: "Gắn ảnh nguồn (Dokan)", level, detail: format!("{dokan} · {effect}.") },
        Row { name: "Chống máy ngủ khi tạo gói", level: Level::Ready, detail: "SetThreadExecutionState (Windows) · sẵn sàng.".to_owned() },
    ]
}

impl Row {
    fn color(&self) -> Color32 {
        match self.level {
            Level::Ready => theme::ACCENT,
            Level::Partly => theme::WARN,
            Level::Missing => theme::DANGER,
        }
    }
}

impl Components {
    pub fn ui(&mut self, ui: &mut Ui) {
        if let Some(rows) = self.pending.take() {
            self.rows = rows;
        }
        if self.rows.is_empty() && !self.pending.busy() {
            self.pending.start(ui.ctx(), probe);
        }
        kit::inset(ui, |ui| {
            ui.horizontal(|ui| {
                ui.vertical(|ui| {
                    ui.spacing_mut().item_spacing.y = 2.0;
                    ui.label(RichText::new("Thành phần").font(theme::semi(12.5)));
                    let ready = self.rows.iter().filter(|r| r.level == Level::Ready).count();
                    let text =
                        if self.pending.busy() { "Đang kiểm tra…".to_owned() } else { format!("{ready}/{} thành phần sẵn sàng (kiểm tra thật)", self.rows.len()) };
                    ui.label(RichText::new(text).font(theme::text(12.0)).color(theme::MUTED));
                });
                ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                    if kit::button_if(ui, !self.pending.busy(), Tone::Normal, glyph::REFRESH, "Kiểm tra lại").clicked() {
                        self.pending.start(ui.ctx(), probe);
                    }
                    if kit::button_if(ui, !self.rows.is_empty(), Tone::Normal, glyph::COPY, "Chép báo cáo").clicked() {
                        let rows = self.rows.iter().map(|r| format!("[{}] {}: {}", ["OK", "!!", "--"][r.level as usize], r.name, r.detail));
                        let head = std::iter::once(format!("PSVIETHOA STUDIO {}", env!("CARGO_PKG_VERSION")));
                        ui.ctx().copy_text(head.chain(rows).collect::<Vec<_>>().join("\n"));
                    }
                });
            });
            for row in &self.rows {
                ui.add_space(2.0);
                ui.horizontal_top(|ui| {
                    let (rect, _) = ui.allocate_exact_size(Vec2::new(12.0, 18.0), eframe::egui::Sense::hover());
                    badge::dot(ui.painter(), rect.center(), row.color());
                    ui.vertical(|ui| {
                        ui.spacing_mut().item_spacing.y = 1.0;
                        ui.label(RichText::new(row.name).font(theme::semi(12.5)));
                        ui.add(Label::new(RichText::new(&row.detail).font(theme::text(11.5)).color(theme::MUTED)).wrap());
                    });
                });
            }
        });
    }
}
