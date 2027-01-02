//! Ô khôi phục sce_sys ở trang Tạo gói PS5: mặc định tắt, bật lên mới có ô địa chỉ. Đặt `STUDIO_PICTURES` thì lưu thêm ảnh.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

use std::{fs, path::PathBuf};

use eframe::egui::Vec2;
use egui_kittest::{
    Harness,
    kittest::{NodeT as _, Queryable as _},
};
use studio_app::{App, Route};

#[test]
fn restoring_metadata_is_off_until_asked_for() {
    let pictures = std::env::var_os("STUDIO_PICTURES").map(PathBuf::from);
    let builder = Harness::builder().with_size(Vec2::new(1366.0, 1500.0)).allow_missing_glyphs();
    let builder = if pictures.is_some() { builder.wgpu() } else { builder };
    let mut window = builder.build_ui_state(|ui, app: &mut Option<App>| app.get_or_insert_with(|| App::for_test(ui.ctx())).show(ui), None);
    window.run_steps(2);
    window.state_mut().as_mut().unwrap().open(Route::Ps5Build);
    window.run_steps(2);
    window.get_by_label("Tuỳ chọn nâng cao").click();
    window.run_steps(20);
    let locked = |window: &Harness<_>| window.query_all_by_label("Địa chỉ metadata").all(|n| n.accesskit_node().is_disabled());
    assert!(locked(&window), "mặc định không ra mạng");
    window.query_all_by_label_contains("Khôi phục metadata online").next().unwrap().scroll_to_me();
    window.run_steps(20);
    window.query_all_by_label_contains("Khôi phục metadata online").next().unwrap().click();
    window.run_steps(20);
    assert!(!locked(&window));
    if let Some(out) = pictures {
        fs::create_dir_all(&out).unwrap();
        window.render().unwrap().save(out.join("ps5-khoi-phuc.png")).unwrap();
    }
}
