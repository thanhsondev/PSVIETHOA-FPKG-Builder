//! Trang xem và giải nén gói, tự nhận PS4 hay PS5.

use std::path::PathBuf;

use eframe::egui::{Context, Ui};

use super::{Page, pack::Origin, view::View};
use crate::{
    cx::{PKG, Shared},
    kit,
};

#[derive(Default)]
pub struct Package {
    path: String,
    view: View,
}

impl Package {
    fn open(&mut self, ctx: &Context) {
        if self.path.is_empty() {
            self.view.close();
        } else {
            self.view.open(ctx, Origin::Local(PathBuf::from(&self.path)));
        }
    }
}

impl Page for Package {
    fn ui(&mut self, ui: &mut Ui, s: &mut Shared) {
        let mut changed = false;
        let path = &mut self.path;
        self.view.ui(ui, s, |ui, s| {
            changed = kit::path_field(ui, s, "Tệp gói .pkg", "Kéo thả tệp .pkg vào cửa sổ, hoặc bấm Tệp…", path, &[PKG]);
        });
        if changed {
            self.open(ui.ctx());
        }
    }

    fn dropped(&mut self, paths: Vec<PathBuf>, ctx: &Context, _: &mut Shared) {
        if let Some(path) = paths.into_iter().next() {
            self.path = path.display().to_string();
            self.open(ctx);
        }
    }

    fn fills(&self) -> bool {
        true
    }

    fn docks(&self) -> bool {
        false
    }
}
