//! Vẽ từng trang mà không mở cửa sổ. `pictures` lưu ảnh để soát bằng mắt.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

use std::{fs, path::PathBuf, thread, time::Duration};

use eframe::egui::Vec2;
use egui_kittest::{Harness, kittest::Queryable as _};
use studio_app::{App, Route};

type Window = Harness<'static, Option<App>>;

fn window(size: [f32; 2], picture: bool) -> Window {
    let builder = Harness::builder().with_size(Vec2::from(size)).allow_missing_glyphs();
    let builder = if picture { builder.wgpu() } else { builder };
    builder.build_ui_state(|ui, app: &mut Option<App>| app.get_or_insert_with(|| App::for_test(ui.ctx())).show(ui), None)
}

fn open(window: &mut Window, route: Route, drop: &[PathBuf]) {
    let ctx = window.ctx.clone();
    let app = window.state_mut().as_mut().unwrap();
    app.open(route);
    if !drop.is_empty() {
        app.drop_paths(&ctx, drop.to_vec());
    }
    settle(window);
}

/// Đợi việc đọc nguồn ở luồng khác tới nơi.
fn settle(window: &mut Window) {
    for _ in 0..12 {
        window.run_steps(1);
        thread::sleep(Duration::from_millis(25));
    }
}

#[test]
fn every_page_draws_and_says_what_to_do_first() {
    let mut w = window([1366.0, 768.0], false);
    w.run_steps(2);
    for route in Route::all() {
        open(&mut w, route, &[]);
        assert!(w.query_all_by_label(route.title()).next().is_some(), "{route:?} thiếu tiêu đề");
    }
    open(&mut w, Route::Ps5Build, &[]);
    w.get_by_label("Chọn thư mục game hoặc ảnh trước.");
}

#[test]
fn menu_switches_pages() {
    let mut w = window([1366.0, 768.0], false);
    w.run_steps(2);
    w.get_by_label("KẾT NỐI PS5 · SAVE · FTP PS5").click();
    settle(&mut w);
    assert!(w.query_all_by_label("Kết nối").next().is_some());
}

fn save(w: &mut Window, name: &str) {
    let out = PathBuf::from(std::env::var_os("STUDIO_PICTURES").unwrap());
    w.render().unwrap().save(out.join(name)).unwrap();
}

/// Bấm thật: xếp các game trong `STUDIO_MANY`, chạy hai game cùng lúc, đợi xong. Gói ra `STUDIO_OUT`.
#[test]
#[ignore = "đóng gói thật, cần game và SDK"]
fn queue_builds_real_games() {
    let games: Vec<PathBuf> = std::env::var("STUDIO_MANY").unwrap().split('|').map(PathBuf::from).collect();
    let mut w = window([1366.0, 768.0], true);
    w.run_steps(2);
    w.state_mut().as_mut().unwrap().set_output("ps5-queue", &std::env::var("STUDIO_OUT").unwrap(), 2);
    open(&mut w, Route::Ps5Queue, &games);
    w.get_by_label("Bắt đầu hàng chờ").click();
    for i in 0..1200 {
        w.run_steps(1);
        thread::sleep(Duration::from_millis(100));
        if i == 40 {
            save(&mut w, "queue-running.png");
        }
        if w.state().as_ref().unwrap().results().iter().all(|r| r.1) {
            break;
        }
    }
    w.run_steps(3);
    save(&mut w, "queue-done.png");
    println!("{:#?}", w.state().as_ref().unwrap().results());
}

/// Các màn chỉ hiện sau khi bấm.
#[test]
#[ignore = "chỉ chạy khi cần soát hình"]
fn deeper_pictures() {
    let mut w = window([1366.0, 768.0], true);
    w.run_steps(2);
    open(&mut w, Route::Ps4Game, &[PathBuf::from(std::env::var("STUDIO_PS4").unwrap())]);
    w.get_by_label("param.sfo").click();
    settle(&mut w);
    save(&mut w, "deep-sfo.png");
    open(&mut w, Route::Ps5Queue, &[]);
    w.get_by_label("Tuỳ chọn nâng cao").click();
    settle(&mut w);
    save(&mut w, "deep-advanced.png");
    open(&mut w, Route::Ps5Package, &[PathBuf::from(std::env::var("STUDIO_PKG").unwrap())]);
    save(&mut w, "deep-params.png");
    w.get_by_label("Hướng dẫn").click();
    settle(&mut w);
    save(&mut w, "deep-help.png");
    w.get_by_label("Đóng").click();
    settle(&mut w);
    let dat = PathBuf::from(std::env::var("STUDIO_DAT").unwrap());
    open(&mut w, Route::Ftp, &[]);
    let ctx = w.ctx.clone();
    w.state_mut().as_mut().unwrap().open_file(&ctx, dat);
    settle(&mut w);
    save(&mut w, "deep-dat.png");
}

/// Đặt `STUDIO_PICTURES` là thư mục lưu ảnh; `STUDIO_PS5`, `STUDIO_PS4`, `STUDIO_PKG` là nguồn thật để hiện thử; `STUDIO_WIDTH`, `STUDIO_HEIGHT` đổi cỡ cửa sổ.
#[test]
#[ignore = "chỉ chạy khi cần soát hình"]
fn pictures() {
    let out = PathBuf::from(std::env::var_os("STUDIO_PICTURES").unwrap());
    fs::create_dir_all(&out).unwrap();
    let source = |name: &str| std::env::var_os(name).map(PathBuf::from).into_iter().collect::<Vec<_>>();
    let width = std::env::var("STUDIO_WIDTH").ok().and_then(|w| w.parse().ok()).unwrap_or(1366.0);
    let height = std::env::var("STUDIO_HEIGHT").ok().and_then(|h| h.parse().ok()).unwrap_or(768.0);
    let mut w = window([width, height], true);
    w.run_steps(2);
    for route in Route::all() {
        let drop = match route {
            Route::Ps5Build | Route::ZstdPack => source("STUDIO_PS5"),
            Route::Ps5Queue => std::env::var("STUDIO_MANY").unwrap_or_default().split('|').filter(|p| !p.is_empty()).map(PathBuf::from).collect(),
            Route::Ps4Game | Route::Ps4Update => source("STUDIO_PS4"),
            Route::Ps4Package | Route::Install => source("STUDIO_PKG"),
            _ => Vec::new(),
        };
        open(&mut w, route, &drop);
        settle(&mut w);
        w.render().unwrap().save(out.join(format!("{route:?}.png"))).unwrap();
    }
}

/// Một trang duy nhất, phần nâng cao mở sẵn, cửa sổ cao để thấy hết. `STUDIO_ROUTE`: tên trang, `STUDIO_DROP`: nguồn.
#[test]
#[ignore = "chỉ chạy khi cần soát hình"]
fn one_page() {
    let route = std::env::var("STUDIO_ROUTE").unwrap();
    let size = |name: &str, or: f32| std::env::var(name).ok().and_then(|v| v.parse().ok()).unwrap_or(or);
    let mut w = window([size("STUDIO_WIDTH", 1366.0), size("STUDIO_HEIGHT", 768.0)], true);
    w.run_steps(2);
    let route = Route::all().find(|r| format!("{r:?}") == route).unwrap();
    let drop: Vec<PathBuf> = std::env::var_os("STUDIO_DROP").map(PathBuf::from).into_iter().collect();
    open(&mut w, route, &drop);
    thread::sleep(Duration::from_millis(1500));
    settle(&mut w);
    for label in std::env::var("STUDIO_CLICK").unwrap_or_default().split('|').filter(|l| !l.is_empty()) {
        // "2:chữ" bấm chỗ thứ hai có chữ đó.
        let (at, label) = label.split_once(':').and_then(|(n, l)| Some((n.parse::<usize>().ok()?, l))).unwrap_or((1, label));
        w.query_all_by_label_contains(label).nth(at - 1).unwrap_or_else(|| panic!("không thấy {label}")).click();
        settle(&mut w);
    }
    save(&mut w, &format!("mot-{}.png", std::env::var("STUDIO_NAME").unwrap_or_else(|_| format!("{route:?}"))));
}
