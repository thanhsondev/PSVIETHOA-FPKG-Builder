//! Gói đã cài trên PS5: danh sách, và xem bên trong để lấy vài tệp ra.

use eframe::egui::{Align, Context, Label, Layout, RichText, Sense, Ui};
use egui_extras::{Column, TableBuilder};
use studio_core::{
    Result,
    job::CancelToken,
    ps5::installed::{self, Game},
    text::format_size,
};

use super::{Page, pack::Origin, view::View};
use crate::{
    cx::Shared,
    kit::{self, Tone, glyph},
    pending::Pending,
    theme,
};

const WORKERS: usize = 4;

#[derive(Default)]
pub struct Games {
    scan: Pending<Result<Vec<Game>>>,
    games: Option<std::result::Result<Vec<Game>, String>>,
    filter: String,
    view: View,
}

impl Games {
    fn scan(&mut self, ctx: &Context, s: &Shared) {
        let server = s.server();
        self.scan.start(ctx, move || installed::scan(&server, WORKERS, &CancelToken::new(), &|_| {}));
    }

    fn table(&mut self, ui: &mut Ui, s: &Shared) {
        let Some(Ok(games)) = &self.games else { return };
        let needle = self.filter.trim().to_lowercase();
        let shown: Vec<&Game> = games.iter().filter(|g| needle.is_empty() || format!("{} {}", g.title_id, g.display_title()).to_lowercase().contains(&needle)).collect();
        let mut open = None;
        let ctx = ui.ctx().clone();
        TableBuilder::new(ui)
            .id_salt("games")
            .striped(true)
            .sense(Sense::hover())
            .cell_layout(Layout::left_to_right(Align::Center))
            .column(Column::remainder().clip(true))
            .column(Column::exact(100.0))
            .column(Column::exact(90.0))
            .column(Column::exact(100.0))
            .column(Column::exact(100.0))
            .column(Column::exact(130.0))
            .auto_shrink(false)
            .header(28.0, |mut row| {
                for name in ["Tên", "Mã", "Phiên bản", "Dung lượng", "Nơi cài", ""] {
                    row.col(|ui| {
                        ui.label(RichText::new(name.to_uppercase()).font(theme::semi(11.0)).color(theme::MUTED));
                    });
                }
            })
            .body(|body| {
                body.rows(38.0, shown.len(), |mut row| {
                    let g = shown[row.index()];
                    row.col(|ui| {
                        ui.add(Label::new(RichText::new(g.display_title()).font(theme::semi(13.0))).truncate());
                    });
                    for text in [g.title_id.clone(), g.version.clone(), format_size(g.package_size), g.location.clone()] {
                        row.col(|ui| {
                            ui.label(RichText::new(text).color(theme::MUTED));
                        });
                    }
                    row.col(|ui| {
                        if g.is_fake {
                            if kit::button(ui, Tone::Normal, glyph::OPEN, "Xem tệp").clicked() {
                                open = Some(g.package.clone());
                            }
                        } else {
                            kit::badge(ui, "Gói bán lẻ", theme::MUTED);
                        }
                    });
                });
            });
        if let Some(package) = open {
            self.view.open(&ctx, Origin::Console(s.server(), package));
        }
    }
}

impl Page for Games {
    fn ui(&mut self, ui: &mut Ui, s: &mut Shared) {
        if let Some(games) = self.scan.take() {
            self.games = Some(games.map_err(|e| e.to_string()));
        }
        if self.view.is_open() {
            let mut back = false;
            self.view.ui(ui, s, |ui, _| back = kit::button(ui, Tone::Normal, glyph::UP, "Về danh sách gói").clicked());
            if back {
                self.view.close();
            }
            return;
        }
        kit::card(ui, |ui| {
            ui.horizontal(|ui| {
                ui.label("IP của PS5");
                kit::bare_field(ui, "IP của PS5", "192.168.1.2", &mut s.settings.host, 150.0);
                if kit::button_if(ui, !self.scan.busy(), Tone::Outline, glyph::REFRESH, "Quét gói đã cài").clicked() {
                    self.scan(ui.ctx(), s);
                }
                if self.scan.busy() {
                    ui.spinner();
                    ui.label("Đang đọc danh sách trên máy…");
                } else if let Some(Ok(games)) = &self.games {
                    kit::bare_field(ui, "Lọc game", "Lọc theo tên hoặc mã", &mut self.filter, 220.0);
                    ui.label(RichText::new(format!("{} gói", games.len())).color(theme::MUTED));
                }
            });
        });
        ui.add_space(4.0);
        match &self.games {
            Some(Err(e)) => kit::note(ui, glyph::WARN, theme::DANGER, e),
            Some(Ok(games)) if games.is_empty() => kit::empty(ui, glyph::GAME, "Không thấy gói nào", "Máy chưa cài FPKG nào, hoặc FTP không đọc được thư mục /user/app."),
            Some(Ok(_)) => self.table(ui, s),
            None => kit::empty(ui, glyph::GAME, "Chưa quét", "Bật FTP trên PS5 rồi bấm Quét gói đã cài. Chương trình chỉ đọc, không sửa gì trên máy."),
        }
    }

    fn fills(&self) -> bool {
        true
    }
}
