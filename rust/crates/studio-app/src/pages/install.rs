//! Cài FPKG lên PS5 qua mạng: PS5 tự kéo gói từ máy này, hoặc đẩy lên trước bằng FTP.

use std::path::PathBuf;

use eframe::egui::{Align, Context, Id, Label, Layout, RichText, Ui};
use studio_core::{
    Result,
    job::{CancelToken, JobCtx, Progress},
    ps5::install::{self, Ctx, DEFAULT_HTTP_PORT, Hello, Mode, Options, PackageInfo},
    text::format_size,
};

use super::{
    Page,
    pack::{Opened, Origin},
    summary::{Source, Summary},
};
use crate::{
    cx::{PKG, Shared, Watch},
    jobs::{Done, Lane},
    kit::{self, Tone, glyph},
    options,
    pending::Pending,
    theme,
};

struct Item {
    path: PathBuf,
    /// Phần đầu gói, đủ để cài.
    info: std::result::Result<PackageInfo, String>,
    /// Ảnh, tên game, phiên bản: phải mở cả gói nên đọc sau.
    card: Source<()>,
}

/// Ảnh và thông tin của một gói để người dùng nhận ra đúng game trước khi cài.
fn describe(path: PathBuf, size: u64) -> Result<(Summary, ())> {
    let (mut summary, opened, _) = Opened::read(Origin::Local(path), "0".repeat(32))?;
    // Cái cần biết trước khi cài là cỡ của gói, không phải số tệp bên trong.
    summary.facts.retain(|f| f.0 != "Bên trong" && !matches!(f.1.as_str(), "FIH debug" | "PLAINTEXT_NOAUTH" | "AES-XTS"));
    // Gói PS4 đã có nhãn "Game PS4", "Update PS4".
    if opened.ps5 {
        let at = summary.facts.len().min(1);
        summary.facts.insert(at, ("", "PS5".to_owned()));
    }
    summary.facts.push(("Dung lượng", format_size(size)));
    Ok((summary, ()))
}

impl Item {
    fn new(ctx: &Context, path: PathBuf) -> Self {
        let info = PackageInfo::read(&path).map_err(|e| e.to_string());
        let mut card = Source::default();
        if let Ok(info) = &info {
            let (path, size) = (path.clone(), info.size);
            card.load(ctx, move || describe(path, size));
        }
        Self { path, info, card }
    }

    /// Tên game; chưa đọc xong thì tên tệp.
    fn title(&self) -> String {
        self.card.get().map_or_else(|| kit::file_name(&self.path), |c| c.summary.title.clone())
    }

    /// `true` khi bấm bỏ khỏi danh sách.
    fn row(&self, ui: &mut Ui) -> bool {
        let name = kit::file_name(&self.path);
        let mut remove = false;
        kit::inset(ui, |ui| {
            ui.horizontal_top(|ui| {
                self.card.picture(ui, 72.0);
                ui.add_space(4.0);
                ui.with_layout(Layout::right_to_left(Align::Min), |ui| {
                    remove = kit::icon_button(ui, true, glyph::CROSS, &format!("Bỏ {name} khỏi danh sách")).clicked();
                    ui.with_layout(Layout::top_down(Align::Min), |ui| {
                        ui.spacing_mut().item_spacing.y = 4.0;
                        match (&self.info, self.card.get()) {
                            (Err(e), _) => {
                                ui.add(Label::new(RichText::new(&name).font(theme::semi(14.5))).truncate());
                                ui.add(Label::new(RichText::new(e).font(theme::text(12.5)).color(theme::DANGER)).wrap());
                                return;
                            }
                            (Ok(_), Some(card)) => card.details(ui),
                            (Ok(info), None) => {
                                ui.add(Label::new(RichText::new(&name).font(theme::semi(14.5))).truncate());
                                let platform = if info.kind == "FIH" { "PS5" } else { "PS4" };
                                kit::hint(ui, &format!("{platform} · {} · {}", info.title_id, format_size(info.size)));
                                if self.card.busy() {
                                    kit::hint(ui, "Đang đọc ảnh và thông tin gói…");
                                } else if let Some(e) = self.card.error() {
                                    kit::hint(ui, &format!("Không đọc được ảnh và tên game, vẫn cài được: {e}"));
                                }
                                return;
                            }
                        }
                        ui.add(Label::new(RichText::new(&name).font(theme::text(11.5)).color(theme::MUTED)).truncate()).on_hover_text(self.path.display().to_string());
                    });
                });
            });
        });
        remove
    }
}

/// Thả cả thư mục thì lấy các gói nằm ngay trong đó.
fn expand(path: PathBuf) -> Vec<PathBuf> {
    if !path.is_dir() {
        return vec![path];
    }
    let is_package = |p: &PathBuf| p.is_file() && p.extension().is_some_and(|e| e.eq_ignore_ascii_case("pkg"));
    let mut found: Vec<_> = std::fs::read_dir(&path).into_iter().flatten().flatten().map(|e| e.path()).filter(is_package).collect();
    found.sort();
    found
}

pub struct Install {
    items: Vec<Item>,
    mode: Mode,
    http_port: String,
    pc_ip: String,
    name: String,
    force: bool,
    reload: bool,
    asking: Pending<Result<Option<Hello>>>,
    daemon: Option<std::result::Result<Option<String>, String>>,
    watch: Watch,
}

impl Default for Install {
    fn default() -> Self {
        Self {
            items: Vec::new(),
            mode: Mode::Http,
            http_port: DEFAULT_HTTP_PORT.to_string(),
            pc_ip: String::new(),
            name: String::new(),
            force: false,
            reload: false,
            asking: Pending::default(),
            daemon: None,
            watch: Watch::default(),
        }
    }
}

/// Lõi cài gói báo tiến độ trên một luồng; hàng chờ nhận từ luồng nào cũng được.
fn with_ctx<T>(ctx: JobCtx, work: impl FnOnce(Ctx<'_>) -> T) -> T {
    let on_progress = |p: install::Progress| {
        (ctx.on_progress)(Progress {
            percent: p.percent(),
            bytes_per_second: p.bytes_per_second,
            detail: p.detail.clone(),
            done: p.done,
            total: p.total,
            packed_in: 0,
            packed_out: 0,
        });
    };
    work(Ctx { cancel: ctx.cancel, on_progress: &on_progress, on_log: &|line| ctx.log(line) })
}

impl Install {
    fn add(&mut self, ctx: &Context, paths: Vec<PathBuf>) {
        for path in paths.into_iter().flat_map(expand) {
            if !self.items.iter().any(|i| i.path == path) {
                self.items.push(Item::new(ctx, path));
            }
        }
    }

    fn options(&self, s: &Shared) -> Options {
        let text = |v: &str| Some(v.trim().to_owned()).filter(|v| !v.is_empty());
        Options {
            mode: self.mode,
            ftp_port: s.settings.ftp_port,
            http_port: self.http_port.trim().parse().unwrap_or(DEFAULT_HTTP_PORT),
            pc_ip: text(&self.pc_ip),
            name: text(&self.name).filter(|_| self.items.len() == 1),
            force: self.force,
            reload_daemon: self.reload,
            ..Options::new(s.settings.host.trim())
        }
    }

    fn check(&mut self, ctx: &Context, s: &Shared) {
        let options = self.options(s);
        self.daemon = None;
        self.asking.start(ctx, move || install::hello(&options, &CancelToken::new()));
    }

    fn problem(&self, s: &Shared) -> Option<String> {
        if self.items.is_empty() {
            return Some("Thêm ít nhất một gói .pkg.".into());
        }
        if self.items.iter().any(|i| i.info.is_err()) {
            return Some("Có gói không đọc được: bỏ nó khỏi danh sách.".into());
        }
        if s.settings.host.trim().is_empty() {
            return Some("Nhập IP của PS5.".into());
        }
        self.http_port.trim().parse::<u16>().is_err().then(|| "Cổng HTTP phải là số từ 1 đến 65535.".into())
    }

    fn confirm(&self, s: &mut Shared) {
        let options = self.options(s);
        let lines: Vec<String> = self.items.iter().map(|i| format!("• {}", i.title())).collect();
        let body = format!("Cài lên PS5 ở {}:\n\n{}\n\nNếu máy đã có game cùng mã, gói mới sẽ thay bản đang cài.", options.host, lines.join("\n"));
        let packages: Vec<PathBuf> = self.items.iter().map(|i| i.path.clone()).collect();
        s.ask("Cài lên PS5?", body, "Cài", false, move |s| {
            for package in packages {
                let (options, name) = (options.clone(), kit::file_name(&package));
                s.start("Cài lên PS5", name, Lane::Console, move |ctx| {
                    let outcome = with_ctx(ctx, |c| install::install(&package, &options, c))?;
                    let sure = outcome.installed_path.is_some();
                    let note = if sure { outcome.note } else { format!("Chưa xác nhận được, xem mục Tải xuống trên máy. {}", outcome.note) };
                    Ok(Done::new(format!("{note} · {}", kit::duration(outcome.elapsed))))
                });
            }
        });
    }

    fn list(&mut self, ui: &mut Ui, s: &mut Shared) {
        let id = Id::unique("install_add");
        ui.horizontal(|ui| {
            if kit::button_if(ui, !s.picks.busy(id), Tone::Outline, glyph::ADD, "Thêm gói…").clicked() {
                s.picks.open_many(ui.ctx(), id, "Chọn gói .pkg", PKG, "");
            }
            if !self.items.is_empty() && kit::button(ui, Tone::Normal, glyph::CROSS, "Bỏ hết").clicked() {
                self.items.clear();
            }
        });
        let picked = s.picks.take_many(id);
        self.add(ui.ctx(), picked);
        if self.items.is_empty() {
            return kit::empty(ui, glyph::SEND, "Chưa có gói nào", "Thêm hoặc thả các gói .pkg, hay cả thư mục chứa gói, vào cửa sổ. Nhiều gói thì cài lần lượt từng gói.");
        }
        let mut remove = None;
        for (i, item) in self.items.iter_mut().enumerate() {
            item.card.poll(ui.ctx());
            if item.row(ui) {
                remove = Some(i);
            }
        }
        if let Some(i) = remove {
            self.items.remove(i);
        }
    }

    fn daemon_card(&mut self, ui: &mut Ui, s: &mut Shared) {
        kit::section(ui, "Trình cài trên PS5");
        if self.asking.busy() || self.watch.busy() {
            ui.horizontal(|ui| {
                ui.spinner();
                ui.label("Đang hỏi máy…");
            });
        }
        match &self.daemon {
            None => kit::hint(ui, "Chương trình nhỏ chạy nền trên PS5, nhận lệnh cài. Chưa chạy thì được nạp tự động khi cài, cần elfldr (cổng 9021)."),
            Some(Ok(Some(version))) => kit::note(ui, glyph::CHECK, theme::OK, &format!("Đang chạy, bản {version}.")),
            Some(Ok(None)) => kit::note(ui, glyph::INFO, theme::INFO, "Chưa chạy. Bấm Nạp, hoặc cứ cài: chương trình tự nạp."),
            Some(Err(e)) => kit::note(ui, glyph::WARN, theme::DANGER, e),
        }
        ui.horizontal(|ui| {
            if kit::button_if(ui, !self.asking.busy(), Tone::Normal, glyph::PLUG, "Kiểm tra").clicked() {
                self.check(ui.ctx(), s);
            }
            if kit::button_if(ui, !self.watch.busy(), Tone::Normal, glyph::SEND, "Nạp").clicked() {
                let options = Options { reload_daemon: true, ..self.options(s) };
                let job = s.start("Nạp trình cài", options.host.clone(), Lane::Console, move |ctx| {
                    let hello = with_ctx(ctx, |c| install::load_daemon(&options, c))?;
                    Ok(Done::new(format!("Trình cài {} đang chạy", hello.version())))
                });
                self.watch.on(job);
            }
        });
    }
}

impl Page for Install {
    fn ui(&mut self, ui: &mut Ui, s: &mut Shared) {
        if let Some(answer) = self.asking.take() {
            self.daemon = Some(answer.map(|h| h.map(|h| h.version())).map_err(|e| e.to_string()));
        }
        if self.watch.finished() {
            self.check(ui.ctx(), s);
        }
        let (mut left, mut right) = kit::split(ui, 344.0);
        kit::card(&mut left, |ui| self.list(ui, s));
        left.add_space(4.0);
        kit::card(&mut left, |ui| {
            kit::section(ui, "Cách gửi");
            kit::choice(ui, &mut self.mode, &[(Mode::Http, "PS5 tự kéo (nhanh, không tốn thêm ổ)"), (Mode::Ftp, "Đẩy lên ổ bằng FTP rồi cài")]);
            options::expander(
                ui,
                "install_more",
                "Tuỳ chọn nâng cao",
                "Cổng HTTP, IP của máy này, tên hiện khi tải, nạp lại trình cài, mở cổng Windows.",
                |ui| {
                    ui.columns(2, |c| {
                        kit::field(&mut c[0], "Cổng HTTP trên máy này", "9095", &mut self.http_port);
                        kit::field(&mut c[1], "IP của máy này", "Tự tìm", &mut self.pc_ip);
                    });
                    if self.items.len() == 1 {
                        kit::field(ui, "Tên hiện trong mục Tải xuống", "Theo gói", &mut self.name);
                    }
                    kit::check(ui, &mut self.force, "Cài cả khi game đang được mount từ image");
                    kit::check(ui, &mut self.reload, "Nạp lại trình cài trước khi cài");
                    ui.add_space(4.0);
                    kit::hint(ui, "PS5 không kéo được gói thường do Windows chặn cổng. Chạy lệnh này một lần bằng PowerShell quyền quản trị:");
                    let command = install::firewall_command(self.http_port.trim().parse().unwrap_or(DEFAULT_HTTP_PORT));
                    ui.add(Label::new(RichText::new(&command).font(theme::mono(11.5))).wrap());
                    if kit::button(ui, Tone::Normal, glyph::COPY, "Chép lệnh").clicked() {
                        ui.ctx().copy_text(command);
                        s.say("Đã chép lệnh mở cổng.");
                    }
                },
            );
        });

        kit::card(&mut right, |ui| {
            kit::host_field(ui, s);
            ui.add_space(6.0);
            self.daemon_card(ui, s);
        });
        right.add_space(4.0);
        let problem = self.problem(s);
        let text = if self.items.len() > 1 { format!("Cài {} gói", self.items.len()) } else { "Cài lên PS5".to_owned() };
        if kit::run_button(&mut right, &text, problem.as_deref()) {
            self.confirm(s);
        }
        kit::join(ui, &left, &right);
    }

    fn dropped(&mut self, paths: Vec<PathBuf>, ctx: &Context, _: &mut Shared) {
        self.add(ctx, paths);
    }
}
