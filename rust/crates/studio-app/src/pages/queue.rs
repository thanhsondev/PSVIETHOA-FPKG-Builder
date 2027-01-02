//! Mọi việc của mọi trang: đang chạy, đang chờ, đã xong.

use eframe::egui::Ui;

use super::Page;
use crate::{
    cx::Shared,
    jobs::State,
    kit::{self, Tone, glyph},
    work,
};

pub struct Queue;

pub fn parallel(ui: &mut Ui, s: &mut Shared, width: f32) {
    kit::drop_down(
        ui,
        "Số việc nén chạy cùng lúc",
        &mut s.settings.parallel,
        &[(1, "1 việc một lúc (nên dùng)"), (2, "2 việc cùng lúc"), (3, "3 việc cùng lúc"), (4, "4 việc cùng lúc")],
        width,
    );
}

impl Page for Queue {
    fn ui(&mut self, ui: &mut Ui, s: &mut Shared) {
        if s.jobs.list.is_empty() {
            return kit::empty(ui, glyph::LIST, "Chưa có việc nào", "Bấm chạy ở bất kỳ trang nào, việc sẽ hiện ở đây cùng tiến độ và nhật ký.");
        }
        ui.horizontal(|ui| {
            parallel(ui, s, 210.0);
            let finished = s.jobs.list.iter().any(|j| j.state().finished());
            if kit::button_if(ui, finished, Tone::Normal, glyph::TRASH, "Dọn việc đã xong").clicked() {
                s.jobs.list.retain(|j| !j.state().finished());
            }
            let left = s.jobs.list.iter().filter(|j| !j.state().finished()).count();
            if kit::button_if(ui, left > 0, Tone::Danger, glyph::STOP, "Dừng tất cả").clicked() {
                s.ask("Dừng tất cả?", format!("{left} việc chưa xong sẽ dừng, tệp dở được dọn."), "Dừng tất cả", true, |s| s.jobs.cancel_all());
            }
        });
        ui.add_space(4.0);
        let (mut retry, mut remove, mut shown) = (None, None, None);
        for job in s.jobs.list.iter().rev() {
            let state = job.state();
            let mut open = s.log_of == Some(job.id);
            work::status_strip(ui, Some(job), &mut open);
            s.log_of = if open { Some(job.id) } else { s.log_of.filter(|id| *id != job.id) };
            {
                if state.finished() {
                    ui.horizontal(|ui| {
                        if state != State::Done && kit::button(ui, Tone::Outline, glyph::REFRESH, "Chạy lại").clicked() {
                            retry = Some((job.id, job.group));
                        }
                        if kit::button(ui, Tone::Normal, glyph::CROSS, "Bỏ khỏi danh sách").clicked() {
                            remove = Some(job.id);
                        }
                    });
                }
            }
            if open {
                shown = Some(std::sync::Arc::clone(job));
            }
            kit::gap(ui);
        }
        if let Some(job) = shown {
            work::log_card(ui, s, Some(&job), 260.0);
        }
        if let Some((id, group)) = retry {
            s.jobs.retry(id);
            s.jobs.begin(group);
        }
        if let Some(id) = remove {
            s.jobs.remove(id);
        }
    }

    fn docks(&self) -> bool {
        false
    }
}
