//! Các trang. Mỗi trang giữ lựa chọn của mình, còn việc nặng giao cho hàng chờ.

mod batch;
mod download0;
mod ftp;
mod games;
mod install;
mod pack;
mod package;
mod preview;
mod ps4;
mod ps5;
mod queue;
mod save;
pub mod summary;
mod table;
mod view;
mod zstd;

use std::path::PathBuf;

use eframe::egui::{Context, Ui};

use crate::{cx::Shared, jobs::Group, nav::Route};

pub trait Page {
    fn ui(&mut self, ui: &mut Ui, s: &mut Shared);

    /// Người dùng thả tệp hay thư mục vào cửa sổ.
    fn dropped(&mut self, _paths: Vec<PathBuf>, _ctx: &Context, s: &mut Shared) {
        s.fail("Trang này không nhận tệp thả vào.");
    }

    /// Mở thẳng một tệp trên máy tính, nếu trang biết xem.
    fn open_file(&mut self, _path: PathBuf, _ctx: &Context) {}

    /// Trang tự chia hết chiều cao (bảng lớn), không cần cuộn cả trang.
    fn fills(&self) -> bool {
        false
    }

    /// Có thẻ tiến độ chung ở đáy trang. Trang tự vẽ tiến độ thì trả `false`.
    fn docks(&self) -> bool {
        true
    }

    /// Còn phần người dùng sửa mà chưa lưu.
    fn unsaved(&self) -> bool {
        false
    }
}

pub fn create(route: Route) -> Box<dyn Page> {
    use studio_core::ps4::build::Kind;

    match route {
        Route::Ps4Package | Route::Ps5Package => Box::<package::Package>::default(),
        Route::Ps4Game => Box::new(ps4::Build::new(Kind::Game)),
        Route::Ps4Update => Box::new(ps4::Build::new(Kind::Update)),
        Route::Ps4Dlc => Box::new(ps4::Build::new(Kind::Dlc)),
        Route::Ps4Merge => Box::new(ps4::Build::new(Kind::Merge)),
        Route::Ps5Build => Box::<ps5::Build>::default(),
        Route::ZstdPack => Box::new(zstd::Zstd::new(true)),
        Route::ZstdUnpack => Box::new(zstd::Zstd::new(false)),
        Route::Ps5Queue => Box::new(batch::Batch::new(Group::Ps5)),
        Route::ZstdQueue => Box::new(batch::Batch::new(Group::Zstd)),
        Route::Install => Box::<install::Install>::default(),
        Route::Ftp => Box::<ftp::Ftp>::default(),
        Route::Games => Box::<games::Games>::default(),
        Route::Save => Box::<save::Save>::default(),
        Route::Queue => Box::new(queue::Queue),
    }
}
