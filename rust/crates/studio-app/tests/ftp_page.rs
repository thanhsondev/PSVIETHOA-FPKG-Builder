//! Trang FTP nối với máy chủ FTP giả: bấm thật, xem thật. Đặt `STUDIO_PICTURES` thì lưu thêm ảnh từng màn.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

#[path = "../../studio-core/tests/support/mod.rs"]
mod support;

use std::{
    fs,
    path::{Path, PathBuf},
    sync::atomic::Ordering::SeqCst,
    thread,
    time::{Duration, Instant},
};

use eframe::egui::{Key, Modifiers, Vec2};
use egui_kittest::{Harness, kittest::Queryable as _};
use studio_app::{App, Route};
use studio_core::{
    job::CancelToken,
    net::ftp::{Client, EntryKind, Server},
};
use support::{Ps5, noise};

struct Screen {
    window: Harness<'static, Option<App>>,
    pictures: Option<PathBuf>,
    /// Chờ một thứ hiện ra tối đa chừng này.
    patience: Duration,
}

impl Screen {
    fn new(app: Option<App>) -> Self {
        let size = |name: &str, or: f32| std::env::var(name).ok().and_then(|v| v.parse().ok()).unwrap_or(or);
        let pictures = std::env::var_os("STUDIO_PICTURES").map(PathBuf::from);
        let builder = Harness::builder().with_size(Vec2::new(size("STUDIO_WIDTH", 1366.0), size("STUDIO_HEIGHT", 768.0))).with_step_dt(1.0 / 60.0).allow_missing_glyphs();
        let builder = if pictures.is_some() { builder.wgpu() } else { builder };
        let window = builder.build_ui_state(|ui, app: &mut Option<App>| app.get_or_insert_with(|| App::for_test(ui.ctx())).show(ui), app);
        let mut screen = Self { window, pictures, patience: Duration::from_secs(10) };
        screen.window.run_steps(2);
        screen
    }

    fn open(ps5: &Ps5, dir: &Path) -> Self {
        let mut screen = Self::new(None);
        let app = screen.app();
        app.set_ftp("127.0.0.1", ps5.port, dir.join("pc").to_str().unwrap(), dir.join("store"));
        app.open(Route::Ftp);
        screen.see("Kết nối");
        screen
    }

    fn app(&mut self) -> &mut App {
        self.window.state_mut().as_mut().unwrap()
    }

    fn has(&self, label: &str) -> bool {
        self.window.query_all_by_label(label).next().is_some()
    }

    fn until(&mut self, what: &str, mut ready: impl FnMut(&mut Self) -> bool) {
        let since = Instant::now();
        loop {
            self.window.run_steps(1);
            if ready(self) {
                break;
            }
            if since.elapsed() > self.patience {
                self.picture(&format!("kẹt-{}", what.replace(['/', '\\', ' ', '›'], "_")));
                panic!("chờ mãi không thấy: {what}");
            }
            thread::sleep(Duration::from_millis(10));
        }
    }

    fn see(&mut self, label: &str) {
        self.until(label, |s| s.has(label));
    }

    fn part(&mut self, text: &str) {
        self.until(text, |s| s.window.query_all_by_label_contains(text).next().is_some());
    }

    fn click(&mut self, label: &str) {
        self.see(label);
        self.window.get_by_label(label).click();
        self.window.run_steps(2);
    }

    fn double(&mut self, label: &str) {
        self.see(label);
        self.window.run_steps(30); // xa lần bấm trước, không thì thành bấm ba
        for _ in 0..2 {
            self.window.query_all_by_label(label).next().unwrap().click();
        }
        self.window.run_steps(2);
    }

    fn press(&mut self, modifiers: Modifiers, key: Key) {
        self.window.key_press_modifiers(modifiers, key);
        self.window.run_steps(2);
    }

    fn picture(&mut self, name: &str) {
        if let Some(out) = &self.pictures {
            fs::create_dir_all(out).unwrap();
            self.window.run_steps(2);
            self.window.render().unwrap().save(out.join(format!("ftp-{name}.png"))).unwrap();
        }
    }
}

impl Screen {
    /// Kéo dòng `label` thả vào giữa vùng của `to`, như tay người: nhấn, đi vài bước, nhả.
    fn drag(&mut self, label: &str, to: &str, picture: &str) {
        self.see(label);
        let center = |s: &Self, name: &str| s.window.query_all_by_label(name).next().unwrap().rect().center();
        let (from, to) = (center(self, label), center(self, to));
        self.window.drag_at(from);
        self.window.run_steps(2);
        for i in 1..=5_u8 {
            self.window.hover_at(from + (to - from) * (f32::from(i) / 5.0));
            self.window.run_steps(1);
        }
        self.picture(picture);
        self.window.drop_at(to);
        self.window.run_steps(2);
    }
}

fn setup() -> (Ps5, tempfile::TempDir) {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    fs::create_dir_all(dir.path().join("pc")).unwrap();
    ps5.mkdir("/data/homebrew");
    (ps5, dir)
}

fn connect(screen: &mut Screen) {
    screen.click("Kết nối");
    screen.see("data");
    screen.click("/data");
    screen.see("homebrew");
}

#[test]
fn a_transfer_shows_every_file_and_failed_ones_can_be_retried() {
    let (ps5, dir) = setup();
    let game = dir.path().join("pc/Trò chơi");
    fs::create_dir_all(&game).unwrap();
    for i in 0..30 {
        fs::write(game.join(format!("{i:02}.bin")), noise(300_000)).unwrap();
    }
    ps5.cut("/data/Trò chơi/03.bin", &[1000, 1000, 1000]);
    ps5.disk.slow.store(8, SeqCst);
    let mut screen = Screen::open(&ps5, dir.path());
    connect(&mut screen);
    screen.click("Trò chơi");
    screen.click("Chép lên PS5");
    screen.see("Đang chạy 2");
    screen.part("% · ");
    screen.picture("dang-chep");
    ps5.disk.slow.store(0, SeqCst);
    screen.see("Lỗi 1");
    screen.see("Xong 30");
    screen.click("Lỗi 1");
    screen.see("/data/Trò chơi/03.bin");
    assert!(!screen.has("/data/Trò chơi/04.bin"), "đang lọc tệp lỗi");
    screen.picture("loi");
    screen.click("Thử lại 1 tệp lỗi");
    screen.see("Lỗi 0");
    screen.until("tệp lỗi chép lại xong", |s| ps5.get("/data/Trò chơi/03.bin").is_some_and(|d| d == noise(300_000)) && s.has("Đang chạy 0"));
}

#[test]
fn an_unfinished_queue_comes_back_after_a_restart_and_waits_for_the_user() {
    let (ps5, dir) = setup();
    let game = dir.path().join("pc/game");
    fs::create_dir_all(&game).unwrap();
    for i in 0..12 {
        fs::write(game.join(format!("{i:02}.bin")), noise(400_000)).unwrap();
    }
    ps5.disk.slow.store(20, SeqCst);
    let mut screen = Screen::open(&ps5, dir.path());
    connect(&mut screen);
    screen.click("game");
    screen.click("Chép lên PS5");
    screen.until("vài tệp xong", |s| (3..12).any(|n| s.has(&format!("Xong {n}"))));
    screen.click("Huỷ");
    screen.see("Đang chạy 0");
    // Bên cạnh có thể còn tệp tạm của lần ghi đang dở.
    let stores: Vec<_> = fs::read_dir(dir.path().join("store/ftp_queue")).unwrap().map(|e| e.unwrap().path()).filter(|p| p.extension().is_some_and(|e| e == "json")).collect();
    assert_eq!(stores.len(), 1);
    ps5.disk.slow.store(0, SeqCst);
    let sent = ps5.count("STOR");

    let ctx = screen.window.ctx.clone();
    let again = screen.app().reopened(&ctx);
    drop(screen);
    let mut screen = Screen::new(Some(again));
    screen.app().open(Route::Ftp);
    connect(&mut screen);
    screen.part("tệp chưa chép xong từ lần trước");
    screen.picture("khoi-phuc");
    assert_eq!(ps5.count("STOR"), sent, "không được tự chạy");
    screen.window.query_all_by_label_contains("Chạy ").next().unwrap().click();
    screen.see("Chờ 0");
    screen.see("Đang chạy 0");
    for i in 0..12 {
        assert!(ps5.get(&format!("/data/game/{i:02}.bin")).unwrap() == noise(400_000), "{i}");
    }
    screen.until("xoá tệp hàng chờ", |_| !stores[0].exists());
}

#[test]
fn files_can_be_dropped_from_the_queue() {
    let (ps5, dir) = setup();
    for i in 0..6 {
        fs::write(dir.path().join(format!("pc/{i}.bin")), noise(500_000)).unwrap();
    }
    ps5.disk.slow.store(30, SeqCst);
    let mut screen = Screen::open(&ps5, dir.path());
    connect(&mut screen);
    screen.click("0.bin");
    screen.window.query_all_by_label("5.bin").next().unwrap().click_modifiers(Modifiers::SHIFT);
    screen.click("Chép lên PS5");
    screen.see("Đang chạy 2");
    screen.click("Chờ 4");
    screen.click("/data/3.bin");
    screen.click("Bỏ 1 tệp khỏi hàng");
    ps5.disk.slow.store(0, SeqCst);
    screen.see("Xong 5");
    assert!(ps5.get("/data/3.bin").is_none() && ps5.get("/data/4.bin").is_some());
}

#[test]
fn free_space_comparison_and_paired_browsing() {
    let (ps5, dir) = setup();
    let pc = dir.path().join("pc");
    for d in ["chung", "chung/con"] {
        fs::create_dir_all(pc.join(d)).unwrap();
        ps5.mkdir(&format!("/data/{d}"));
    }
    fs::write(pc.join("giong.txt"), b"12345").unwrap();
    fs::write(pc.join("khac.txt"), b"1").unwrap();
    fs::write(pc.join("rieng.txt"), b"1").unwrap();
    ps5.put("/data/giong.txt", b"12345");
    ps5.put("/data/khac.txt", b"123");
    let mut screen = Screen::open(&ps5, dir.path());
    connect(&mut screen);
    screen.part("trống 114.98 GB");
    screen.click("So sánh");
    screen.picture("so-sanh");
    screen.click("Duyệt song song");
    screen.double("chung");
    screen.until("hai khung cùng vào", |s| s.window.query_all_by_label("con").count() == 2);
    screen.picture("song-song");
}

#[test]
fn a_text_file_is_edited_in_place() {
    let (ps5, dir) = setup();
    ps5.put("/data/cfg.ini", b"\xEF\xBB\xBF[mod]\r\nbat=0\r\n");
    ps5.put("/data/game.bin", &noise(5000));
    let mut screen = Screen::open(&ps5, dir.path());
    connect(&mut screen);
    screen.click("cfg.ini");
    screen.press(Modifiers::NONE, Key::F4);
    screen.part("UTF-8 có BOM  ·  CRLF");
    let field = "Nội dung /data/cfg.ini";
    screen.click(field);
    screen.press(Modifiers::COMMAND, Key::End);
    screen.window.get_by_label(field).type_text("moi=1\n");
    screen.window.run_steps(2);
    screen.part("chưa lưu");
    screen.picture("sua-tep");
    screen.press(Modifiers::COMMAND, Key::S);
    screen.part("Đã lưu lúc");
    assert_eq!(ps5.get("/data/cfg.ini").unwrap(), b"\xEF\xBB\xBF[mod]\r\nbat=0\r\nmoi=1\r\n");
    assert!(!ps5.paths().iter().any(|p| p.contains(".vh")));
    screen.click("Về FTP");
    screen.click("game.bin");
    screen.press(Modifiers::NONE, Key::F4);
    screen.part("Tệp nhị phân, chỉ xem");
    screen.part("00000010  ");
    screen.picture("hex");
}

#[test]
fn dragging_a_row_to_the_other_pane_copies_it() {
    let (ps5, dir) = setup();
    let data = noise(90_000);
    ps5.put("/data/tu-ps5.bin", &data);
    fs::write(dir.path().join("pc/tu-pc.bin"), &data).unwrap();
    let mut screen = Screen::open(&ps5, dir.path());
    connect(&mut screen);
    screen.drag("tu-ps5.bin", "tu-pc.bin", "keo-ve");
    let copied = dir.path().join("pc/tu-ps5.bin");
    screen.until("tệp về máy", |_| fs::read(&copied).is_ok_and(|d| d == data));
    screen.see("Xong 1");
    screen.drag("tu-pc.bin", "homebrew", "keo-len");
    screen.until("tệp lên PS5", |_| ps5.get("/data/tu-pc.bin").as_deref() == Some(&data));
}

#[test]
fn raw_commands_are_sent_and_logged() {
    let (ps5, dir) = setup();
    let mut screen = Screen::open(&ps5, dir.path());
    connect(&mut screen);
    screen.click("Lệnh FTP");
    let send = |screen: &mut Screen, command: &str| {
        let field = screen.window.get_by_role_and_label(eframe::egui::accesskit::Role::TextInput, "Lệnh FTP");
        field.focus();
        field.type_text(command);
        screen.window.run_steps(2);
        screen.click("Gửi");
    };
    send(&mut screen, "MKD /data/moi");
    screen.see("moi");
    screen.see("257 được");
    screen.part("› AVBL /data");
    screen.picture("lenh");
    send(&mut screen, "RETR /data/x");
    screen.part("RETR không gõ tay được");
    assert_eq!(ps5.count("RETR"), 0);
    assert!(!screen.window.query_all_by_label_contains("anonymous@").any(|_| true), "mật khẩu phải được che");
}

#[test]
fn tabs_keep_their_own_folders_until_the_app_closes() {
    let (ps5, dir) = setup();
    ps5.put("/data/homebrew/a.elf", b"x");
    let mut screen = Screen::open(&ps5, dir.path());
    connect(&mut screen);
    screen.press(Modifiers::COMMAND, Key::T);
    screen.until("tab thứ hai", |s| s.window.query_all_by_label("127.0.0.1 · data").count() == 2);
    screen.double("homebrew");
    screen.see("a.elf");
    screen.see("127.0.0.1 · homebrew");
    screen.picture("tab");
    screen.click("127.0.0.1 · data");
    screen.see("homebrew");
    assert!(!screen.has("a.elf"));
    screen.click("127.0.0.1 · homebrew");

    let ctx = screen.window.ctx.clone();
    let again = screen.app().reopened(&ctx);
    drop(screen);
    let mut screen = Screen::new(Some(again));
    screen.app().open(Route::Ftp);
    // Mở lại là về mặc định: một tab, PS5 ở /data.
    connect(&mut screen);
    assert_eq!(screen.window.query_all_by_label("Đóng tab (Ctrl+W)").count(), 1);
    assert!(!screen.has("a.elf"));
}

#[test]
fn connecting_always_starts_at_the_default_folder() {
    let (ps5, dir) = setup();
    ps5.put("/data/homebrew/a.elf", b"x");
    let mut screen = Screen::open(&ps5, dir.path());
    connect(&mut screen);
    screen.double("homebrew");
    screen.see("a.elf");
    screen.click("Kết nối");
    screen.see("data");
    assert!(!screen.has("a.elf") && !screen.has("homebrew"), "phải về gốc");

    // Bấm nơi máy không có: mở thư mục cha, không báo lỗi.
    ps5.mkdir("/mnt");
    ps5.mkdir("/mnt/ext0");
    screen.click("USB 0");
    screen.see("PS5 không có /mnt/usb0, mở /mnt thay.");
}

#[test]
fn a_place_can_be_opened_before_connecting() {
    let (ps5, dir) = setup();
    let mut screen = Screen::open(&ps5, dir.path());
    screen.click("/data");
    screen.see("homebrew");
}

/// Thư mục riêng của bài thử trên máy thật; tên đứng đầu danh sách để dòng của nó luôn hiện.
const REAL: &str = "/data/00_studio_thu_ui";

fn wipe(client: &mut Client, dir: &str) {
    for entry in client.list(dir).unwrap() {
        let path = format!("{dir}/{}", entry.name);
        if entry.kind == EntryKind::Directory { wipe(client, &path) } else { client.delete(&path).unwrap() }
    }
    if client.dir_exists(dir).unwrap() {
        client.remove_dir(dir).unwrap();
    }
}

fn fetch(client: &mut Client, path: &str) -> Vec<u8> {
    let mut data = std::io::Cursor::new(Vec::new());
    client.download(path, &mut data, 0, |_| ()).unwrap();
    data.into_inner()
}

/// `PS5_HOST=192.168.1.x cargo test -p studio-app --test ftp_page -- --ignored`. Chỉ ghi trong [`REAL`], xong thì xoá.
#[test]
#[ignore = "cần PS5 thật"]
fn the_page_works_on_a_real_console() {
    let host = std::env::var("PS5_HOST").expect("đặt PS5_HOST");
    let mut client = Client::connect(Server::anonymous(&host, 2121), &CancelToken::new(), None).unwrap();
    assert!(!client.dir_exists(REAL).unwrap(), "{REAL} đã có sẵn, không đụng vào");
    client.make_dir(REAL).unwrap();
    client.upload(&mut std::io::Cursor::new(b"\xEF\xBB\xBF[mod]\r\nbat=0\r\n"), &format!("{REAL}/cfg.ini"), 0, |_| ()).unwrap();
    client.chmod(&format!("{REAL}/cfg.ini"), 0o755).unwrap();

    let dir = tempfile::tempdir().unwrap();
    let game = dir.path().join("pc/Trò chơi");
    fs::create_dir_all(&game).unwrap();
    let big = noise(300 << 20);
    for i in 0..4 {
        fs::write(game.join(format!("to-{i}.bin")), &big).unwrap();
    }
    for i in 0..40 {
        fs::write(game.join(format!("nhỏ {i:02}.bin")), noise(20_000 + i)).unwrap();
    }

    let mut screen = Screen::new(None);
    screen.patience = Duration::from_secs(60);
    let app = screen.app();
    app.set_ftp(&host, 2121, dir.path().join("pc").to_str().unwrap(), dir.path().join("store"));
    app.open(Route::Ftp);
    screen.click("/data");
    screen.part("trống ");
    screen.picture("that-data");
    screen.double("00_studio_thu_ui");
    screen.see("cfg.ini");

    // Tắt giữa lượt chép rồi mở lại.
    screen.click("Trò chơi");
    screen.click("Chép lên PS5");
    screen.see("Đang chạy 2");
    screen.part("% · ");
    screen.picture("that-chep");
    screen.click("Huỷ");
    screen.see("Đang chạy 0");
    let ctx = screen.window.ctx.clone();
    let again = screen.app().reopened(&ctx);
    drop(screen);
    let mut screen = Screen::new(Some(again));
    screen.patience = Duration::from_secs(60);
    screen.app().open(Route::Ftp);
    screen.click("Kết nối");
    screen.part("tệp chưa chép xong từ lần trước");
    screen.picture("that-chay-tiep");
    screen.window.query_all_by_label_contains("Chạy ").next().unwrap().click();
    screen.see("Chờ 0");
    screen.see("Đang chạy 0");
    screen.see("Lỗi 0");
    let remote = format!("{REAL}/Trò chơi");
    for i in 0..4 {
        assert!(fetch(&mut client, &format!("{remote}/to-{i}.bin")) == big, "to-{i}");
    }
    for i in 0..40 {
        assert!(fetch(&mut client, &format!("{remote}/nhỏ {i:02}.bin")) == noise(20_000 + i), "nhỏ {i}");
    }

    screen.click("/data");
    screen.double("00_studio_thu_ui");
    screen.see("cfg.ini");

    // Sửa tệp chữ: giữ mã, xuống dòng và quyền.
    screen.click("cfg.ini");
    screen.press(Modifiers::NONE, Key::F4);
    let field = format!("Nội dung {REAL}/cfg.ini");
    screen.click(&field);
    screen.press(Modifiers::COMMAND, Key::End);
    screen.window.get_by_label(&field).type_text("moi=1\n");
    screen.window.run_steps(2);
    screen.press(Modifiers::COMMAND, Key::S);
    screen.part("Đã lưu lúc");
    screen.picture("that-sua");
    assert_eq!(fetch(&mut client, &format!("{REAL}/cfg.ini")), b"\xEF\xBB\xBF[mod]\r\nbat=0\r\nmoi=1\r\n");
    let entries = client.list(REAL).unwrap();
    assert_eq!(entries.len(), 2, "không để lại tệp tạm: {entries:?}");
    screen.click("Về FTP");

    // Kéo từ PS5 thả sang khung máy tính.
    screen.drag("cfg.ini", "Trò chơi", "that-keo");
    screen.until("tệp về máy", |_| fs::read(dir.path().join("pc/cfg.ini")).is_ok_and(|d| d.len() == 24) || fs::read(game.join("cfg.ini")).is_ok_and(|d| d.len() == 24));
    screen.click("So sánh");
    screen.picture("that-so-sanh");
    screen.click("Lệnh FTP");
    let input = screen.window.get_by_role_and_label(eframe::egui::accesskit::Role::TextInput, "Lệnh FTP");
    input.focus();
    input.type_text(&format!("SIZE {REAL}/cfg.ini"));
    // Nút khoá trong lúc máy còn trả lời lệnh trước.
    screen.until("lệnh được gửi", |s| {
        s.window.get_by_label("Gửi").click();
        s.window.query_all_by_label_contains("› SIZE").next().is_some()
    });
    screen.part("213 24");
    screen.picture("that-lenh");
    wipe(&mut client, REAL);

    // Thư mục xem lần trước đã bị xoá: mở lại vẫn kết nối được, ở gốc.
    let ctx = screen.window.ctx.clone();
    let again = screen.app().reopened(&ctx);
    drop(screen);
    let mut screen = Screen::new(Some(again));
    screen.patience = Duration::from_secs(60);
    screen.app().open(Route::Ftp);
    screen.click("Kết nối");
    screen.see("adm");
    screen.click("Game");
    screen.part("PPSA");
    screen.picture("that-mat-thu-muc");
}
