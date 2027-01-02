//! Đổi chủ save PS4 / PS5: tệp trên máy này, hoặc save của user khác ngay trên PS5.

use std::path::PathBuf;

use eframe::egui::{Align, Context, Id, Label, Layout, RichText, Ui};
use studio_core::{
    Error, Result,
    job::{CancelToken, JobCtx},
    save::{self, Kind, Options, RemoteSave, User},
};

use super::Page;
use studio_tools as tools;

use crate::{
    cx::{Pick, Shared, Watch},
    jobs::{Done, Lane},
    kit::{self, Tone, glyph},
    pending::Pending,
    theme,
};

struct Item {
    path: PathBuf,
    kind: &'static str,
    bad: bool,
    /// Còn mã hoá nên phải nhờ PS5 mở.
    console: bool,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Mode {
    Files,
    Transfer,
}

enum Answer {
    Alive(String),
    Users(Vec<User>),
    Saves(Vec<RemoteSave>),
}

pub struct Save {
    mode: Mode,
    items: Vec<Item>,
    title: String,
    install: bool,
    port: String,
    users: Vec<User>,
    saves: Vec<RemoteSave>,
    asking: Pending<Result<Answer>>,
    status: Option<std::result::Result<String, String>>,
    watch: Watch,
}

impl Default for Save {
    fn default() -> Self {
        Self {
            mode: Mode::Files,
            items: Vec::new(),
            title: String::new(),
            install: false,
            port: save::GARLIC_PORT.to_string(),
            users: Vec::new(),
            saves: Vec::new(),
            asking: Pending::default(),
            status: None,
            watch: Watch::default(),
        }
    }
}

fn describe(path: PathBuf) -> Item {
    let kind = save::classify(&path);
    let locked = kind == Kind::Ps4Image && save::key_of(&path).is_none();
    let text = match kind {
        Kind::Folder => "Thư mục",
        Kind::Zip => "ZIP",
        Kind::Ps5Image => "Save PS5 còn mã hoá",
        Kind::Ps4Image if locked => "Save PS4 còn mã hoá, thiếu tệp khoá .bin đi kèm",
        Kind::Ps4Image => "Save PS4 còn mã hoá",
        Kind::Ps4Key => "Đây là tệp khoá: hãy thêm tệp save cạnh nó",
        Kind::Param => "param.sfo",
        Kind::Other => "Không phải save",
    };
    Item { kind: text, bad: locked || matches!(kind, Kind::Ps4Key | Kind::Other), console: save::needs_console(&path, false), path }
}

fn quiet<T>(work: impl FnOnce(JobCtx) -> T) -> T {
    let cancel = CancelToken::new();
    work(JobCtx { cancel: &cancel, on_progress: &|_| {}, on_log: &|_| {} })
}

impl Save {
    fn add(&mut self, paths: Vec<PathBuf>) {
        for path in paths {
            if !self.items.iter().any(|i| i.path == path) {
                self.items.push(describe(path));
            }
        }
    }

    fn options(&self, s: &Shared) -> Options {
        let port = self.port.trim().parse().unwrap_or(save::GARLIC_PORT);
        Options {
            user: save::parse_user(&s.settings.save_user).unwrap_or(0),
            port,
            install: self.install,
            title: save::parse_title(&self.title),
            ..Options::new(save::parse_account(&s.settings.save_account).unwrap_or(0), s.settings.host.trim())
        }
    }

    fn ask_console(&mut self, ctx: &Context, s: &Shared, what: impl FnOnce(&Options, JobCtx) -> Result<Answer> + Send + 'static) {
        let options = self.options(s);
        self.status = None;
        self.asking.start(ctx, move || quiet(|ctx| what(&options, ctx)));
    }

    fn receive(&mut self) {
        let Some(answer) = self.asking.take() else { return };
        self.status = Some(answer.map_err(|e| e.to_string()).map(|a| match a {
            Answer::Alive(text) => text,
            Answer::Users(users) => {
                self.users = users;
                format!("Tìm thấy {} user, chọn bên dưới.", self.users.len())
            }
            Answer::Saves(saves) => {
                self.saves = saves;
                format!("Tìm thấy {} save trên máy.", self.saves.len())
            }
        }));
    }

    fn account_problem(&self, s: &Shared) -> Option<String> {
        if save::parse_account(&s.settings.save_account).is_none() {
            return Some("Nhập PSN Account ID: 16 ký tự hex.".into());
        }
        let user = s.settings.save_user.trim();
        if !user.is_empty() && save::parse_user(user).is_none() {
            return Some("USER ID phải có đúng 8 ký tự hex.".into());
        }
        if (self.install || self.mode == Mode::Transfer) && user.is_empty() {
            return Some("Chép vào máy cần USER ID: bấm Quét user.".into());
        }
        None
    }

    fn problem(&self, s: &Shared) -> Option<String> {
        if self.items.is_empty() {
            return Some("Thêm save cần đổi chủ.".into());
        }
        if self.items.iter().any(|i| i.bad) {
            return Some("Có mục không dùng được: bỏ nó khỏi danh sách.".into());
        }
        if !self.title.trim().is_empty() && save::parse_title(&self.title).is_none() {
            return Some("Mã game phải có dạng CUSA00000 hoặc PPSA00000.".into());
        }
        self.account_problem(s)
    }

    fn start(&self, s: &mut Shared) {
        let options = self.options(s);
        let paths: Vec<_> = self.items.iter().map(|i| (i.path.clone(), i.console || options.install)).collect();
        let run = move |s: &mut Shared| {
            for (path, console) in paths {
                let (options, name) = (options.clone(), kit::file_name(&path));
                s.start("Resign save", name, if console { Lane::Console } else { Lane::Disk }, move |ctx| {
                    let count = save::process(&path, &options, ctx)?;
                    let open = path.parent().unwrap_or(&path);
                    match (count.ok, count.failed) {
                        (0, 0) => Err(Error::invalid("Không thấy save nào trong mục này.")),
                        (ok, 0) => Ok(Done::at(format!("Đã đổi chủ {ok} save"), open)),
                        (ok, failed) => Err(Error::invalid(format!("{failed} save không làm được, {ok} save xong. Xem nhật ký."))),
                    }
                });
            }
        };
        if self.install {
            let body = format!(
                "Save trùng tên của user {} trên PS5 sẽ bị thay. Bản đang có được chép về máy tính này trước khi thay.\n\nTắt game trước khi tiếp tục.",
                s.settings.save_user.trim()
            );
            s.ask("Chép save vào PS5?", body, "Chép vào PS5", false, run);
        } else {
            run(s);
        }
    }

    fn files(&mut self, ui: &mut Ui, s: &mut Shared) {
        let (files, folder) = (Id::unique("save_files"), Id::unique("save_folder"));
        ui.horizontal(|ui| {
            if kit::button(ui, Tone::Outline, glyph::ADD, "Thêm tệp…").clicked() {
                s.picks.open_many(ui.ctx(), files, "Chọn save hoặc ZIP", Pick::File(&[]), "");
            }
            if kit::button(ui, Tone::Outline, glyph::FOLDER, "Thêm thư mục…").clicked() {
                s.picks.open_many(ui.ctx(), folder, "Chọn thư mục save", Pick::Folder, "");
            }
            if !self.items.is_empty() && kit::button(ui, Tone::Normal, glyph::CROSS, "Bỏ hết").clicked() {
                self.items.clear();
            }
        });
        let picked = [s.picks.take_many(files), s.picks.take_many(folder)].concat();
        self.add(picked);
        if self.items.is_empty() {
            return kit::empty(ui, glyph::SAVE, "Chưa có save nào", "Thêm hoặc thả vào đây: thư mục save, ZIP, param.sfo, hoặc save còn mã hoá chép từ máy (sdimg_…).");
        }
        let mut remove = None;
        for (i, item) in self.items.iter().enumerate() {
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                if kit::icon_button(ui, true, glyph::CROSS, &format!("Bỏ {} khỏi danh sách", kit::file_name(&item.path))).clicked() {
                    remove = Some(i);
                }
                if item.console {
                    kit::badge(ui, "Cần PS5", theme::INFO);
                }
                ui.with_layout(Layout::top_down(Align::Min), |ui| {
                    ui.spacing_mut().item_spacing.y = 1.0;
                    ui.add(Label::new(RichText::new(kit::file_name(&item.path)).font(theme::semi(13.0))).truncate());
                    let color = if item.bad { theme::DANGER } else { theme::MUTED };
                    ui.label(RichText::new(item.kind).font(theme::text(12.0)).color(color));
                });
            });
        }
        if let Some(i) = remove {
            self.items.remove(i);
        }
    }

    fn transfer(&mut self, ui: &mut Ui, s: &mut Shared) {
        kit::hint(ui, "Chép save của một user khác trên cùng PS5 sang USER ID đã nhập. Save gốc của user kia giữ nguyên.");
        if kit::button_if(ui, !self.asking.busy(), Tone::Outline, glyph::REFRESH, "Đọc save trên máy").clicked() {
            self.ask_console(ui.ctx(), s, |o, ctx| save::remote_saves(o, ctx).map(Answer::Saves));
        }
        let mine = save::parse_user(&s.settings.save_user);
        let others: Vec<&RemoteSave> = self.saves.iter().filter(|r| !r.backup && save::parse_user(&r.user) != mine).collect();
        if others.is_empty() {
            return kit::empty(ui, glyph::USER, "Chưa có save nào để chép", "Bấm Đọc save trên máy. Chỉ hiện save của những user khác với USER ID đã nhập.");
        }
        let problem = self.account_problem(s);
        if let Some(problem) = &problem {
            kit::note(ui, glyph::INFO, theme::WARN, problem);
        }
        let mut chosen = None;
        for r in others {
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                if kit::button_if(ui, problem.is_none(), Tone::Normal, glyph::COPY, "Chép sang user này").clicked() {
                    chosen = Some(r.clone());
                }
                ui.with_layout(Layout::top_down(Align::Min), |ui| {
                    ui.spacing_mut().item_spacing.y = 1.0;
                    let owner = self.users.iter().find(|u| Some(u.id) == save::parse_user(&r.user)).map_or(r.user.as_str(), |u| u.name.as_str());
                    ui.label(RichText::new(format!("{} · {}", r.title_id, r.kind.to_uppercase())).font(theme::semi(13.0)));
                    ui.add(Label::new(RichText::new(format!("{owner} · {}", r.name)).font(theme::text(12.0)).color(theme::MUTED)).truncate());
                });
            });
        }
        if let Some(remote) = chosen {
            let options = self.options(s);
            let body = format!(
                "{} của user {} sẽ được chép sang user {}. Save trùng tên của user nhận bị thay, bản cũ được chép về máy tính này trước.\n\nTắt game trước khi tiếp tục.",
                remote.title_id,
                remote.user,
                s.settings.save_user.trim()
            );
            s.ask("Chép save trên PS5?", body, "Chép", false, move |s| {
                s.start("Chép save giữa hai user", remote.title_id.clone(), Lane::Console, move |ctx| {
                    save::transfer(&remote, &options, ctx).map(|()| Done::new("Đã chép save sang user mới"))
                });
            });
        }
    }

    fn console_card(&mut self, ui: &mut Ui, s: &mut Shared) {
        kit::section(ui, "PS5");
        kit::hint(ui, "Chỉ cần khi save còn mã hoá, hoặc khi chép kết quả vào máy.");
        ui.columns(2, |c| {
            kit::host_field(&mut c[0], s);
            kit::field(&mut c[1], "Cổng garlic", "8082", &mut self.port);
        });
        ui.add_space(4.0);
        ui.horizontal_wrapped(|ui| {
            let idle = !self.asking.busy();
            if kit::button_if(ui, idle, Tone::Normal, glyph::PLUG, "Kiểm tra").clicked() {
                self.ask_console(ui.ctx(), s, |o, ctx| save::ping(o, ctx).map(Answer::Alive));
            }
            if kit::button_if(ui, idle, Tone::Normal, glyph::USER, "Quét user").clicked() {
                self.ask_console(ui.ctx(), s, |o, ctx| save::users(o, ctx).map(Answer::Users));
            }
            if kit::button_if(ui, !self.watch.busy(), Tone::Normal, glyph::SEND, "Nạp garlic").on_hover_text("Gửi garlic-savemgr vào PS5 qua elfldr, cổng 9021").clicked() {
                let options = self.options(s);
                let job = s.start("Nạp garlic-savemgr", options.host.clone(), Lane::Console, move |ctx| {
                    let up = save::send_elf(&options, save::ELF_LOADER_PORT, &tools::garlic()?, ctx)?;
                    if up {
                        Ok(Done::new("garlic-savemgr đã chạy trên PS5"))
                    } else {
                        Err(Error::invalid("Đã gửi, nhưng garlic-savemgr chưa trả lời. Đợi vài giây rồi bấm Kiểm tra."))
                    }
                });
                self.watch.on(job);
            }
        });
        if self.asking.busy() {
            ui.horizontal(|ui| {
                ui.spinner();
                ui.label("Đang hỏi máy…");
            });
        }
        match &self.status {
            Some(Ok(text)) => kit::note(ui, glyph::CHECK, theme::OK, text),
            Some(Err(e)) => kit::note(ui, glyph::WARN, theme::DANGER, e),
            None => {}
        }
        if !self.users.is_empty() {
            ui.horizontal_wrapped(|ui| {
                for user in &self.users {
                    let id = format!("{:08x}", user.id);
                    let on = save::parse_user(&s.settings.save_user) == Some(user.id);
                    if kit::button(ui, if on { Tone::Outline } else { Tone::Normal }, glyph::USER, &format!("{} · {id}", user.name)).clicked() {
                        s.settings.save_user = id;
                    }
                }
            });
        }
    }
}

impl Page for Save {
    fn ui(&mut self, ui: &mut Ui, s: &mut Shared) {
        self.receive();
        if self.watch.finished() {
            self.ask_console(ui.ctx(), s, |o, ctx| save::ping(o, ctx).map(Answer::Alive));
        }
        let (mut left, mut right) = kit::split_left(ui, 390.0);
        kit::card(&mut left, |ui| {
            kit::section(ui, "Tài khoản nhận save");
            kit::field(ui, "PSN Account ID · 16 ký tự hex", "0123456789abcdef", &mut s.settings.save_account);
            kit::field(ui, "USER ID · 8 ký tự hex", "Bấm Quét user để chọn từ PS5", &mut s.settings.save_user);
            if self.mode == Mode::Files {
                kit::field(ui, "Title ID mới · tuỳ chọn", "Để trống để giữ nguyên", &mut self.title);
                ui.add_space(2.0);
                kit::check(ui, &mut self.install, "Tự chép save vào máy sau khi resign");
            }
        });
        left.add_space(4.0);
        kit::card(&mut left, |ui| self.console_card(ui, s));

        kit::card(&mut right, |ui| {
            kit::choice(ui, &mut self.mode, &[(Mode::Files, "Hàng đợi save"), (Mode::Transfer, "Bốc save từ user khác")]);
            ui.add_space(4.0);
            match self.mode {
                Mode::Files => self.files(ui, s),
                Mode::Transfer => self.transfer(ui, s),
            }
        });
        if self.mode == Mode::Files {
            right.add_space(4.0);
            let problem = self.problem(s);
            if kit::run_button(&mut right, "Resign tất cả", problem.as_deref()) {
                self.start(s);
            }
        }
        kit::join(ui, &left, &right);
    }

    fn dropped(&mut self, paths: Vec<PathBuf>, _: &Context, _: &mut Shared) {
        self.mode = Mode::Files;
        self.add(paths);
    }
}
