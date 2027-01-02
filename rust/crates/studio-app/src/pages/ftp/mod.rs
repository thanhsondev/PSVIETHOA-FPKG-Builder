//! FTP hai khung: máy tính bên trái, PS5 bên phải. Nhiều tab, mỗi tab một kết nối; bên dưới là hàng chờ chép tệp.

mod drag;
mod editor;
mod side;
mod tab;
mod transfer;
mod wire;

use std::{cell::Cell, path::PathBuf, rc::Rc};

use eframe::egui::{Align, Context, Frame, Key, Layout, Margin, Modifiers, Panel, Stroke, Ui, Vec2};

use self::{
    tab::Tab,
    transfer::{Filter, Transfers},
};
use super::Page;
use crate::{
    badge,
    cx::Shared,
    kit::{self, glyph},
    theme, work,
};

/// Dưới mức này thì trang chỉ đủ chỗ cho hai khung hoặc bảng dưới.
const LOW: f32 = 540.0;

/// Phần đang mở dưới hai khung.
#[derive(Clone, Copy, PartialEq, Eq, Default)]
enum Below {
    #[default]
    Closed,
    /// Tệp của hàng chờ; `None` là mọi trạng thái.
    Files(Option<Filter>),
    Log,
    Wire,
}

#[derive(Default)]
pub struct Ftp {
    tabs: Vec<Tab>,
    at: usize,
    last_id: u64,
    transfers: Transfers,
    below: Below,
    /// Người dùng đồng ý đóng tab đang sửa dở.
    close: Rc<Cell<Option<u64>>>,
}

impl Ftp {
    fn add_tab(&mut self, local: String) {
        self.last_id += 1;
        self.tabs.push(Tab::new(self.last_id, local));
        self.at = self.tabs.len() - 1;
    }

    /// Mở chương trình là một tab ở chỗ mặc định; user không muốn nhớ vị trí lần trước.
    fn first_tab(&mut self, s: &Shared) {
        if self.tabs.is_empty() {
            self.add_tab(s.settings.ftp_local.clone());
            self.keep(s);
        }
    }

    /// Ô IP và cổng là của chung các trang; tab đứng trước luôn khớp với hai ô đó.
    fn keep(&mut self, s: &Shared) {
        let tab = &mut self.tabs[self.at];
        if tab.host != s.settings.host || tab.port != s.settings.ftp_port {
            (tab.host, tab.port) = (s.settings.host.clone(), s.settings.ftp_port);
        }
    }

    fn switch(&mut self, to: usize, s: &mut Shared) {
        self.at = to;
        (s.settings.host, s.settings.ftp_port) = (self.tabs[to].host.clone(), self.tabs[to].port);
    }

    /// Tab mới mở cùng máy, cùng thư mục với tab đang xem.
    fn new_tab(&mut self, ctx: &Context) {
        let (local, remote) = self.tabs[self.at].places();
        let server = self.tabs[self.at].server().cloned();
        self.add_tab(local);
        if let Some(server) = server {
            self.tabs[self.at].open(ctx, server, &remote);
        }
    }

    /// Hàng chờ là của máy, không của tab: đóng tab không làm dừng việc chép.
    fn close_tab(&mut self, at: usize, s: &mut Shared) {
        if self.tabs[at].unsaved() {
            let (close, id) = (Rc::clone(&self.close), self.tabs[at].id);
            return s.ask("Đóng tab?", "Tệp đang sửa còn phần chưa lưu lên PS5.", "Bỏ và đóng", true, move |_| close.set(Some(id)));
        }
        self.drop_tab(at, s);
    }

    fn drop_tab(&mut self, at: usize, s: &mut Shared) {
        self.tabs.remove(at);
        if self.tabs.is_empty() {
            self.first_tab(s);
        }
        let now = if at < self.at { self.at - 1 } else { self.at.min(self.tabs.len() - 1) };
        self.switch(now, s);
    }

    fn strip(&mut self, ui: &mut Ui, s: &mut Shared) {
        let (mut open, mut close, mut add) = (None, None, false);
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing = Vec2::splat(5.0);
            ui.spacing_mut().interact_size.y = 24.0;
            for (i, tab) in self.tabs.iter().enumerate() {
                let (fill, edge) = if i == self.at { (theme::PANEL, theme::LINE_BUTTON) } else { (theme::BG, theme::LINE) };
                Frame::new().fill(fill).stroke(Stroke::new(1.0, edge)).corner_radius(7).inner_margin(Margin { left: 9, right: 3, top: 1, bottom: 1 }).show(ui, |ui| {
                    ui.spacing_mut().item_spacing.x = 4.0;
                    ui.horizontal(|ui| {
                        let (rect, _) = ui.allocate_exact_size(Vec2::splat(10.0), eframe::egui::Sense::hover());
                        badge::dot(ui.painter(), rect.center(), if tab.connected() { theme::ACCENT } else { theme::MUTED });
                        let ink = if i == self.at { theme::INK } else { theme::MUTED };
                        let title = eframe::egui::Button::new(eframe::egui::RichText::new(tab.title()).font(theme::semi(12.0)).color(ink)).frame(false);
                        let title = ui.add(title);
                        if title.clicked() {
                            open = Some(i);
                        }
                        if title.middle_clicked() || kit::row_button(ui, true, glyph::CROSS, "Đóng tab (Ctrl+W)").clicked() {
                            close = Some(i);
                        }
                    });
                });
            }
            add = kit::row_button(ui, true, glyph::ADD, "Tab mới (Ctrl+T)").clicked();
        });
        let pressed = |key| ui.input_mut(|i| i.consume_key(Modifiers::COMMAND, key));
        if s.ask.is_none() {
            add |= pressed(Key::T);
            close = close.or_else(|| pressed(Key::W).then_some(self.at));
        }
        if let Some(id) = self.close.take()
            && let Some(at) = self.tabs.iter().position(|t| t.id == id)
        {
            self.drop_tab(at, s);
        } else if let Some(at) = close {
            self.close_tab(at, s);
        } else if let Some(at) = open {
            self.switch(at, s);
        } else if add {
            self.new_tab(ui.ctx());
        }
    }

    /// Tiến độ, số tệp theo trạng thái, và bảng đang mở.
    fn bottom(&mut self, ui: &mut Ui, s: &mut Shared, height: f32) {
        let job = s.shown(false);
        let Self { tabs, at, transfers, below, .. } = self;
        let tab = &mut tabs[*at];
        let mut files = tab.server().and_then(|server| transfers.known(server));
        Frame::new().fill(theme::PANEL).stroke(Stroke::new(1.0, theme::LINE)).corner_radius(theme::CARD_RADIUS).inner_margin(Margin::symmetric(14, 8)).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.spacing_mut().item_spacing.y = 6.0;
            if let Some(job) = &job {
                work::slim(ui, job);
            }
            ui.horizontal(|ui| {
                ui.spacing_mut().interact_size.y = 24.0;
                let mut choose = |ui: &mut Ui, text: &str, value: Below| {
                    if kit::mini(ui, text, *below == value).clicked() {
                        *below = if *below == value { Below::Closed } else { value };
                    }
                };
                let count = |f| files.as_ref().map_or(0, |t| t.count(f));
                let numbers = [Filter::Running, Filter::Waiting, Filter::Failed, Filter::Done].map(count);
                choose(ui, &format!("Tất cả {}", numbers.iter().sum::<usize>()), Below::Files(None));
                for ((name, filter), n) in [("Đang chạy", Filter::Running), ("Chờ", Filter::Waiting), ("Lỗi", Filter::Failed), ("Xong", Filter::Done)].into_iter().zip(numbers)
                {
                    choose(ui, &format!("{name} {n}"), Below::Files(Some(filter)));
                }
                ui.add_space(8.0);
                choose(ui, "Nhật ký", Below::Log);
                choose(ui, "Lệnh FTP", Below::Wire);
                if let Some(t) = &mut files {
                    ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                        t.buttons(ui);
                        if matches!(below, Below::Files(_)) {
                            t.picked_buttons(ui);
                        }
                    });
                }
            });
            if *below == Below::Closed {
                return;
            }
            ui.allocate_ui(Vec2::new(ui.available_width(), height), |ui| {
                ui.set_min_size(Vec2::new(ui.available_width(), height));
                match below {
                    Below::Closed => {}
                    Below::Files(filter) => match files {
                        Some(t) => t.table(ui, *filter, height),
                        None => kit::hint(ui, "Kết nối PS5 để xem hàng chờ của máy đó."),
                    },
                    Below::Log => work::log_card(ui, s, job.as_ref(), height),
                    Below::Wire => {
                        let ready = tab.server().is_some() && !tab.busy();
                        match tab.wire.ui(ui, ready, height) {
                            Ok(Some(command)) => tab.raw(ui.ctx(), command),
                            Ok(None) => {}
                            Err(why) => s.fail(why),
                        }
                    }
                }
            });
        });
    }
}

impl Page for Ftp {
    fn ui(&mut self, ui: &mut Ui, s: &mut Shared) {
        self.first_tab(s);
        self.keep(s);
        let done = self.transfers.tick(s);
        self.tabs.iter_mut().for_each(|t| t.finished(&done));
        self.strip(ui, s);
        self.tabs[self.at].receive(ui.ctx(), s, &mut self.transfers);
        // Cửa sổ thấp quá thì hai khung và bảng dưới không đứng cùng nhau được: mở bảng nào thấy bảng đó.
        let low = ui.available_height() < LOW;
        if std::mem::take(&mut self.transfers.news) && !low && !matches!(self.below, Below::Files(_)) {
            self.below = Below::Files(None);
        }
        let alone = low && self.below != Below::Closed;
        let height = if alone { ui.available_height() - 110.0 } else { (ui.available_height() - 490.0).clamp(84.0, 260.0) };
        let name = (self.below == Below::Closed, s.shown(false).is_some());
        Panel::bottom(("ftp_bottom", name)).resizable(false).show_separator_line(false).frame(Frame::new().inner_margin(Margin { left: 0, right: 0, top: 8, bottom: 0 })).show(
            ui,
            |ui| {
                self.bottom(ui, s, height);
            },
        );
        if !alone {
            let id = self.tabs[self.at].id;
            ui.push_id(id, |ui| self.tabs[self.at].ui(ui, s, &mut self.transfers));
        }
        self.keep(s);
    }

    fn dropped(&mut self, paths: Vec<PathBuf>, ctx: &Context, s: &mut Shared) {
        self.first_tab(s);
        self.tabs[self.at].dropped(paths, ctx, s, &mut self.transfers);
    }

    fn open_file(&mut self, path: PathBuf, ctx: &Context) {
        if self.tabs.is_empty() {
            self.add_tab(String::new());
        }
        self.tabs[self.at].look_inside(ctx, None, path.display().to_string());
    }

    fn fills(&self) -> bool {
        true
    }

    fn docks(&self) -> bool {
        false
    }

    fn unsaved(&self) -> bool {
        self.tabs.iter().any(Tab::unsaved)
    }
}
