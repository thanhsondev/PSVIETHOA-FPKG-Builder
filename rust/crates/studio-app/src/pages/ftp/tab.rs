//! Một tab của trang FTP: một kết nối, khung máy tính và khung PS5.

use std::{
    cell::RefCell,
    path::{Path, PathBuf},
    rc::Rc,
    sync::Arc,
    time::{Duration, Instant},
};

use eframe::egui::{
    Align, Align2, Context, CornerRadius, Id, Key, Label, LayerId, Layout, Order, Rect, RichText, ScrollArea, Sense, Stroke, StrokeKind, TextWrapMode, Ui, UiBuilder, Vec2,
};
use studio_core::{
    Error, Result,
    job::{CancelToken, JobCtx, Progress, with_ticks},
    net::{
        ftp::{self, Client, Reply, Server},
        queue::OnExists,
        wipe::{self, Root, Stats, Wiper},
    },
    text::{format_size, group_digits},
};

use super::{
    super::{
        download0::{self, Download0},
        pack::Origin,
        view::View,
    },
    drag,
    editor::{After, Connect, Editor},
    side::{Click, Listing, MAX_FOUND, Menu, Row, Side, compare, read_local, search, to_row},
    transfer::{Transfers, key},
    wire::{self, Wire},
};
use crate::{
    badge,
    cx::{Shared, Watch, reveal},
    jobs::{Done, Lane},
    kit::{self, Tone, glyph},
    pending::Pending,
    theme,
};

const WIPE_WORKERS: usize = 4;
/// Kết nối để yên lâu hơn mức này thì hỏi thử trước khi gửi lệnh không lặp lại được.
const TRUST: Duration = Duration::from_secs(20);

/// Bấm Kết nối là luôn mở chỗ này, không nhớ vị trí lần trước.
const HOME: &str = "/";

/// Việc làm trên PS5 trước khi đọc lại thư mục.
enum Change {
    None,
    /// Vừa kết nối: máy không có thư mục muốn mở thì mở thư mục cha gần nhất có thật.
    Connect,
    Mode(Vec<String>, u32),
    MakeDir(String),
    MakeFile(String),
    Rename(String, String),
    /// Lệnh người dùng tự gõ.
    Raw(String),
}

struct Seen {
    rows: Vec<Row>,
    /// Chỗ trống của ổ chứa thư mục này.
    free: Option<u64>,
}

struct Answer {
    client: Option<Client>,
    server: Server,
    path: String,
    /// `None`: việc xong mà không cần đọc lại thư mục.
    seen: Option<std::result::Result<Seen, String>>,
    /// Trả lời của lệnh người dùng tự gõ.
    said: Option<Reply>,
    /// Thư mục định mở mà PS5 không còn; `path` là chỗ mở thay.
    missing: Option<String>,
    /// Đi theo khung bên kia, không phải do người dùng bấm ở khung này.
    followed: bool,
}

struct Prompt {
    title: &'static str,
    value: String,
    kind: Asking,
}

enum Asking {
    MakeDir,
    MakeFile,
    Rename(String),
    /// Đổi quyền các mục này.
    Mode(Vec<String>),
}

/// Những mục đang kéo bằng chuột.
struct Drag {
    /// Từ khung PS5, không thì từ khung máy tính.
    remote: bool,
    rows: Vec<Row>,
}

/// Đường dẫn hai khung lúc bật duyệt song song: thư mục con của bên này ứng với thư mục con cùng tên của bên kia.
struct Pair {
    local: String,
    remote: String,
}

pub struct Tab {
    pub id: u64,
    /// Máy và cổng của tab khi nó không đứng trước; tab đứng trước dùng ô nhập chung.
    pub host: String,
    pub port: u16,
    local: Side,
    remote: Side,
    /// Đường dẫn, nội dung, và có phải đi theo khung bên kia không.
    local_read: Pending<(String, Listing, bool)>,
    /// Máy mà khung PS5 đang hiện.
    server: Option<Server>,
    client: Option<(Client, Instant)>,
    remote_read: Pending<Answer>,
    /// Đếm xong thì hỏi xoá (`true`) hay chỉ báo dung lượng.
    counting: Pending<Result<(Vec<Root>, Stats, bool)>>,
    /// Kết quả tìm: có phải ở PS5 không, thư mục gốc, các mục.
    searching: Pending<(bool, String, Listing)>,
    stop_search: CancelToken,
    prompt: Option<Prompt>,
    /// Việc xoá đang chạy; câu hỏi xác nhận đặt vào đây khi người dùng đồng ý.
    watch: Rc<RefCell<Watch>>,
    comparing: bool,
    pair: Option<Pair>,
    /// Hai khung phải đọc lại ở lần hiện kế tiếp.
    stale: bool,
    pub wire: Wire,
    editor: Option<Editor>,
    drag: Option<Drag>,
    /// Kết quả của những lần kéo ra Explorer.
    report: drag::Report,
    disk: Download0,
    package: View,
}

fn visit(client: &mut Client, path: &str, change: &Change, said: &mut Option<Reply>) -> Result<Option<Seen>> {
    match change {
        Change::None | Change::Connect => {}
        Change::Raw(command) => {
            *said = Some(client.raw(command)?);
            if !wire::changes(command) {
                return Ok(None);
            }
        }
        Change::MakeDir(dir) => client.make_dir(dir)?,
        // Không ghi đè tệp đã có bằng tệp rỗng.
        Change::MakeFile(file) if client.stat(file)?.is_some() => return Err(Error::invalid(format!("Trên PS5 đã có {file}"))),
        Change::MakeFile(file) => {
            client.upload(&mut std::io::empty(), file, 0, |_| {})?;
        }
        Change::Mode(paths, mode) => {
            for path in paths {
                if !client.chmod(path, *mode)? {
                    return Err(Error::invalid(format!("PS5 không cho đổi quyền {path}")));
                }
            }
        }
        // ftpsrv đổi tên đè im lặng lên tệp trùng tên.
        Change::Rename(_, to) if client.stat(to)?.is_some() => return Err(Error::invalid(format!("Trên PS5 đã có {to}"))),
        Change::Rename(from, to) => client.rename(from, to)?,
    }
    let rows = client.list(path)?.into_iter().map(to_row).collect();
    Ok(Some(Seen { rows, free: client.free_space(path)? }))
}

/// Đường dẫn của `path` tính từ `base`: xuống các thư mục con, hoặc lên bao nhiêu cấp.
enum Step {
    Down(Vec<String>),
    Up(usize),
    Elsewhere,
}

fn step(base: &str, path: &str) -> Step {
    let parts = |p: &str| p.split(['/', '\\']).filter(|p| !p.is_empty()).map(str::to_owned).collect::<Vec<_>>();
    let (base, path) = (parts(base), parts(path));
    if let Some(rest) = path.strip_prefix(base.as_slice()) {
        Step::Down(rest.to_vec())
    } else if base.starts_with(&path) {
        Step::Up(base.len() - path.len())
    } else {
        Step::Elsewhere
    }
}

fn local_parent(path: &str) -> String {
    Path::new(path).parent().map(|p| p.display().to_string()).unwrap_or_default()
}

impl Pair {
    /// Khung `remote` hay khung máy tính vừa tới `path`; trả về nơi khung kia nên tới.
    fn follow(&mut self, remote: bool, path: &str) -> Option<String> {
        let (mine, other) = if remote { (&mut self.remote, &mut self.local) } else { (&mut self.local, &mut self.remote) };
        match step(mine, path) {
            Step::Elsewhere => None,
            Step::Down(rest) if remote => Some(rest.iter().fold(PathBuf::from(&*other), |p, name| p.join(name)).display().to_string()),
            Step::Down(rest) => Some(rest.iter().fold(other.clone(), |p, name| ftp::join(&p, name))),
            Step::Up(levels) => {
                for _ in 0..levels {
                    *other = if remote { local_parent(other) } else { ftp::parent(other).to_owned() };
                }
                path.clone_into(mine);
                Some(other.clone())
            }
        }
    }
}

impl Tab {
    pub fn new(id: u64, path: String) -> Self {
        let mut local = Side::default();
        local.path = path;
        Self {
            id,
            host: String::new(),
            port: 0,
            local,
            remote: Side::default(),
            local_read: Pending::default(),
            server: None,
            client: None,
            remote_read: Pending::default(),
            counting: Pending::default(),
            searching: Pending::default(),
            stop_search: CancelToken::new(),
            prompt: None,
            watch: Rc::default(),
            comparing: false,
            pair: None,
            stale: true,
            wire: Wire::default(),
            editor: None,
            drag: None,
            report: drag::Report::default(),
            disk: Download0::default(),
            package: View::default(),
        }
    }

    /// Những gì nhớ qua lần mở sau.
    /// Thư mục đang xem ở khung máy tính và khung PS5.
    pub fn places(&self) -> (String, String) {
        (self.local.path.clone(), self.remote.path.clone())
    }

    /// Máy của tab, và thư mục đang mở nếu đã kết nối.
    pub fn title(&self) -> String {
        match &self.server {
            Some(server) if self.remote.path != "/" => format!("{} · {}", server.host, ftp::file_name(&self.remote.path)),
            Some(server) => server.host.clone(),
            None if self.host.is_empty() => "Tab mới".to_owned(),
            None => self.host.clone(),
        }
    }

    pub fn server(&self) -> Option<&Server> {
        self.server.as_ref()
    }

    pub fn connected(&self) -> bool {
        self.server.is_some() && self.remote.error.is_none()
    }

    pub fn unsaved(&self) -> bool {
        self.editor.as_ref().is_some_and(Editor::dirty)
    }

    /// Một lượt chép với máy `key` vừa xong.
    pub fn finished(&mut self, done: &[String]) {
        self.stale |= self.server.as_ref().is_some_and(|s| done.contains(&key(s)));
    }

    pub fn raw(&mut self, ctx: &Context, command: String) {
        self.change(ctx, Change::Raw(command));
    }

    pub fn busy(&self) -> bool {
        self.remote_read.busy()
    }

    fn connect(&self, server: &Server) -> Connect {
        let (server, wire) = (server.clone(), self.wire.lines.clone());
        Arc::new(move || Client::connect(server.clone(), &CancelToken::new(), Some(wire.log())))
    }

    fn go_local(&mut self, ctx: &Context, path: String) {
        self.read_local(ctx, path, false);
    }

    fn read_local(&mut self, ctx: &Context, path: String, followed: bool) {
        self.local_read.start(ctx, move || {
            let listing = read_local(&path);
            (path, listing, followed)
        });
    }

    pub fn open(&mut self, ctx: &Context, server: Server, path: &str) {
        self.visit(ctx, server, path, Change::Connect, false);
    }

    fn go_remote(&mut self, ctx: &Context, path: &str) {
        if let Some(server) = self.server.clone() {
            self.visit(ctx, server, path, Change::None, false);
        }
    }

    fn change(&mut self, ctx: &Context, change: Change) {
        if let Some(server) = self.server.clone() {
            self.visit(ctx, server, &self.remote.path.clone(), change, false);
        }
    }

    fn visit(&mut self, ctx: &Context, server: Server, path: &str, change: Change, followed: bool) {
        let mut path = ftp::normalize_dir(path);
        let same = self.server.as_ref().is_some_and(|s| key(s) == key(&server));
        let (kept, idle) = self.client.take().filter(|_| same).map_or((None, Duration::ZERO), |(c, used)| (Some(c), used.elapsed()));
        let connect = self.connect(&server);
        self.remote_read.start(ctx, move || {
            let mut client = kept;
            let only_reads = matches!(change, Change::None | Change::Connect);
            let mut missing = None;
            // PS5 tự ngắt kết nối để lâu: hỏng thì nối lại một lần. Đổi tên và tạo thư mục không lặp lại được.
            let mut tries = if client.is_some() && only_reads { 2 } else { 1 };
            if !only_reads && idle > TRUST && client.as_mut().is_some_and(|c| c.working_dir().is_err()) {
                client = None;
            }
            let mut said = None;
            let seen = loop {
                tries -= 1;
                let mut open = match client.take().map_or_else(|| connect(), Ok) {
                    Ok(c) => c,
                    Err(e) => break Some(Err(e.to_string())),
                };
                match visit(&mut open, &path, &change, &mut said) {
                    Ok(seen) => {
                        client = Some(open);
                        break seen.map(Ok);
                    }
                    Err(Error::Io { .. } | Error::Ftp { code: 0, .. }) if tries > 0 => {}
                    Err(Error::Ftp { code: 550, .. }) if matches!(change, Change::Connect) && path != "/" => {
                        client = Some(open);
                        tries += 1;
                        let up = ftp::parent(&path).to_owned();
                        missing.get_or_insert(std::mem::replace(&mut path, up));
                    }
                    Err(e) => {
                        client = matches!(e, Error::Ftp { code: 1.., .. } | Error::Invalid(_)).then_some(open);
                        break Some(Err(e.to_string()));
                    }
                }
            };
            Answer { client, server, path, seen, said, missing, followed }
        });
    }

    /// Nhận kết quả từ các luồng khác. Gọi cả khi hai khung không được vẽ.
    pub fn receive(&mut self, ctx: &Context, s: &mut Shared, t: &mut Transfers) {
        let mut moved = false;
        if let Some((path, listing, followed)) = self.local_read.take() {
            moved = true;
            match &listing {
                Err(_) if followed => s.say(format!("Máy tính không có {path}")),
                _ => {
                    let new = listing.is_ok() && path != self.local.path;
                    if new
                        && !followed
                        && let Some(to) = self.pair.as_mut().and_then(|p| p.follow(false, &path))
                        && let Some(server) = self.server.clone()
                    {
                        self.visit(ctx, server, &to, Change::None, true);
                    }
                    self.local.show(path, listing);
                }
            }
        }
        if let Some(answer) = self.remote_read.take() {
            moved = true;
            self.client = answer.client.map(|c| (c, Instant::now()));
            match answer.said {
                Some(reply) if reply.code >= 400 => s.fail(reply.text),
                Some(reply) => s.say(reply.text),
                None => {}
            }
            match answer.seen {
                None => {}
                Some(Err(_)) if answer.followed => s.say(format!("PS5 không có {}", answer.path)),
                // Không nối được máy mới thì khung vẫn hiện máy cũ.
                Some(Err(e)) => self.remote.error = Some(e),
                Some(Ok(seen)) => {
                    if let Some(gone) = &answer.missing {
                        s.say(format!("PS5 không có {gone}, mở {} thay.", answer.path));
                    }
                    if !t.has(&answer.server) {
                        s.settings.remember_host();
                        let left = t.open(&answer.server, s);
                        if left > 0 {
                            s.say(format!("Còn {} tệp chưa chép xong từ lần trước. Bấm Chạy để chép tiếp.", group_digits(left as u64)));
                        }
                    }
                    if answer.path != self.remote.path
                        && !answer.followed
                        && let Some(to) = self.pair.as_mut().and_then(|p| p.follow(true, &answer.path))
                    {
                        self.read_local(ctx, to, true);
                    }
                    self.remote.free = seen.free;
                    self.server = Some(answer.server);
                    self.remote.show(answer.path, Ok(seen.rows));
                }
            }
        }
        if let Some(counted) = self.counting.take() {
            match counted {
                Ok((roots, stats, true)) => self.confirm_delete(s, roots, &stats),
                Ok((_, stats, false)) => {
                    s.say(format!("{} tệp, {} thư mục, {}", group_digits(stats.files_found as u64), group_digits(stats.dirs_found as u64), format_size(stats.bytes_found)))
                }
                Err(e) => s.fail(e.to_string()),
            }
        }
        if let Some((remote, root, listing)) = self.searching.take() {
            let side = if remote { &mut self.remote } else { &mut self.local };
            if side.path == root {
                if let Ok(rows) = &listing {
                    s.say(if rows.len() >= MAX_FOUND {
                        format!("Tìm thấy quá nhiều, chỉ hiện {MAX_FOUND} mục đầu.")
                    } else {
                        format!("Tìm thấy {} mục trong {root}", group_digits(rows.len() as u64))
                    });
                }
                side.show(root, listing);
                side.found = true;
                moved = true;
            }
        }
        for (text, bad) in self.report.take() {
            if bad { s.fail(text) } else { s.say(text) }
        }
        if self.watch.borrow_mut().finished() {
            self.stale = true;
        }
        if self.stale {
            self.stale = false;
            self.reload(ctx);
        }
        if moved {
            self.mark();
        }
    }

    fn reload(&mut self, ctx: &Context) {
        self.go_local(ctx, self.local.path.clone());
        self.go_remote(ctx, &self.remote.path.clone());
    }

    /// Tô lại phần khác nhau của hai khung, hoặc bỏ màu.
    fn mark(&mut self) {
        let both = [&self.local, &self.remote].iter().all(|s| !s.path.is_empty() && !s.found);
        if self.comparing && both {
            compare(&mut self.local, &mut self.remote);
        } else {
            self.local.marks.clear();
            self.remote.marks.clear();
        }
    }

    fn edit(&mut self, ctx: &Context, path: String) {
        if let Some(server) = &self.server {
            self.editor = Some(Editor::open(ctx, path, self.connect(server)));
        }
    }

    /// `server` rỗng: tệp trên máy tính này.
    pub fn look_inside(&mut self, ctx: &Context, server: Option<Server>, path: String) {
        let is_disk = path.to_ascii_lowercase().ends_with(".dat");
        match (is_disk, server) {
            (true, None) => self.disk.open(ctx, download0::Origin::Local(path.into())),
            (true, Some(server)) => self.disk.open(ctx, download0::Origin::Console(server, path)),
            (false, None) => self.package.open(ctx, Origin::Local(path.into())),
            (false, Some(server)) => self.package.open(ctx, Origin::Console(server, path)),
        }
    }

    /// Đang xem bên trong một tệp thì vẽ phần đó thay cho hai khung.
    fn inside(&mut self, ui: &mut Ui, s: &mut Shared) -> bool {
        if let Some(editor) = &mut self.editor {
            match editor.ui(ui, s) {
                After::Nothing => {}
                After::Saved => self.stale = true,
                After::Close => self.editor = None,
            }
            return true;
        }
        if !self.disk.is_open() && !self.package.is_open() {
            return false;
        }
        if kit::button(ui, Tone::Normal, glyph::UP, "Về FTP").clicked() {
            self.disk.close();
            self.package.close();
            return false;
        }
        if self.disk.is_open() {
            ScrollArea::vertical().id_salt("disk").auto_shrink(false).show(ui, |ui| self.disk.ui(ui, s));
        } else {
            self.package.ui(ui, s, |_, _| {});
        }
        true
    }

    pub fn upload(&self, ctx: &Context, t: &mut Transfers, s: &Shared, sources: Vec<PathBuf>) {
        let Some(server) = &self.server else { return };
        let to = self.remote.path.clone();
        let detail = describe(sources.iter().map(|p| kit::file_name(p)), &to);
        t.add(server, s, ctx, detail, move |queue, cancel| {
            let mut count = 0;
            for source in &sources {
                cancel.check()?;
                count += queue.add_upload(source, &to)?;
            }
            Ok(count)
        });
    }

    fn download(&self, ctx: &Context, t: &mut Transfers, s: &Shared, rows: Vec<Row>) {
        let Some(server) = &self.server else { return };
        let to = PathBuf::from(&self.local.path);
        let detail = describe(rows.iter().map(|r| r.name.clone()), &self.local.path);
        let from = server.clone();
        t.add(server, s, ctx, detail, move |queue, cancel| {
            let mut client = Client::connect(from, cancel, None)?;
            let mut count = 0;
            for row in &rows {
                let entry = client.stat(&row.path)?.ok_or_else(|| Error::invalid(format!("Trên PS5 không còn {}", row.path)))?;
                count += queue.add_download(&mut client, &entry, &to, cancel)?;
            }
            Ok(count)
        });
    }

    fn search(&mut self, ctx: &Context, remote: bool) {
        self.stop_search.cancel();
        self.stop_search = CancelToken::new();
        let cancel = self.stop_search.clone();
        let server = self.server.clone().filter(|_| remote);
        let side = if server.is_some() { &self.remote } else { &self.local };
        let (root, needle) = (side.path.clone(), side.filter.trim().to_lowercase());
        self.searching.start(ctx, move || {
            let listing = match &server {
                None => search(&root, &needle, &cancel, read_local),
                Some(server) => Client::connect(server.clone(), &cancel, None)
                    .map_err(|e| e.to_string())
                    .and_then(|mut client| search(&root, &needle, &cancel, |path| client.list(path).map(|rows| rows.into_iter().map(to_row).collect()).map_err(|e| e.to_string()))),
            };
            (server.is_some(), root, listing)
        });
    }

    /// Đếm trước khi hỏi, để người dùng thấy sẽ mất bao nhiêu.
    fn count(&mut self, ctx: &Context, s: &mut Shared, delete: bool) {
        let picked = self.remote.picked();
        if delete && let Some((row, reason)) = picked.iter().find_map(|r| Some((r, wipe::protection(&r.path)?))) {
            return s.fail(format!("Không xoá {}: {reason}", row.path));
        }
        let roots: Vec<Root> = picked.into_iter().map(|r| Root { path: r.path, is_dir: r.dir, size: r.size }).collect();
        let Some(server) = self.server.clone() else { return };
        self.counting.start(ctx, move || {
            let wiper = Wiper::new(server, wipe::Options::new(WIPE_WORKERS), CancelToken::new(), &|_| {});
            wiper.count(&roots)?;
            let stats = wiper.stats();
            Ok((roots, stats, delete))
        });
    }

    fn confirm_delete(&self, s: &mut Shared, roots: Vec<Root>, stats: &Stats) {
        let names: Vec<_> = roots.iter().take(8).map(|r| format!("• {}", r.path)).collect();
        let more = if roots.len() > 8 { format!("\n… và {} mục nữa", roots.len() - 8) } else { String::new() };
        let body = format!(
            "{}{more}\n\nTổng cộng {} tệp, {} thư mục, {}. Xoá trên PS5 là mất hẳn, không có Thùng rác.",
            names.join("\n"),
            group_digits(stats.files_found as u64),
            group_digits(stats.dirs_found as u64),
            format_size(stats.bytes_found)
        );
        let Some(server) = self.server.clone() else { return };
        let watch = Rc::clone(&self.watch);
        let detail = describe(roots.iter().map(|r| ftp::file_name(&r.path).to_owned()), &self.remote.path);
        s.ask("Xoá trên PS5?", body, "Xoá hẳn", true, move |s| {
            let job = s.start("Xoá trên PS5", detail, Lane::Console, move |ctx| delete(&server, &roots, ctx));
            watch.borrow_mut().on(job);
        });
    }

    fn ask_name(&mut self, ctx: &Context) {
        let Some(mut prompt) = self.prompt.take() else { return };
        let mut answer = None;
        let modal = kit::modal("ftp_name").show(ctx, |ui| {
            ui.set_width(400.0);
            ui.label(RichText::new(prompt.title).font(theme::semi(16.0)));
            let label = if matches!(prompt.kind, Asking::Mode(_)) { "Ba chữ số, ví dụ 777 hoặc 644" } else { "Tên" };
            let response = kit::field(ui, label, "", &mut prompt.value);
            if !response.has_focus() && !response.lost_focus() {
                response.request_focus();
            }
            let name = prompt.value.trim();
            let mode = matches!(prompt.kind, Asking::Mode(_));
            let good = if mode { parse_mode(name).is_some() } else { !name.is_empty() && !name.contains(['/', '\\']) && !matches!(name, "." | "..") };
            ui.add_space(8.0);
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                let enter = good && ui.input(|i| i.key_pressed(Key::Enter));
                if kit::button_if(ui, good, Tone::Primary, "", "Xong").clicked() || enter {
                    answer = Some(true);
                }
                if kit::button(ui, Tone::Normal, "", "Thôi").clicked() {
                    answer = Some(false);
                }
            });
        });
        match answer {
            Some(true) => {
                let value = prompt.value.trim();
                let change = match prompt.kind {
                    Asking::Rename(from) => Change::Rename(from, ftp::join(&self.remote.path, value)),
                    Asking::MakeDir => Change::MakeDir(ftp::join(&self.remote.path, value)),
                    Asking::MakeFile => Change::MakeFile(ftp::join(&self.remote.path, value)),
                    Asking::Mode(paths) => Change::Mode(paths, parse_mode(value).unwrap_or(0o777)),
                };
                self.change(ctx, change);
            }
            Some(false) => {}
            None if modal.should_close() => {}
            None => self.prompt = Some(prompt),
        }
    }

    fn local_menu(&mut self, ctx: &Context, s: &mut Shared, t: &mut Transfers, item: Menu) {
        let picked = self.local.picked();
        match item {
            Menu::Send if self.remote.path.is_empty() => s.fail("Kết nối PS5 và mở thư mục đích trước."),
            Menu::Send => self.upload(ctx, t, s, picked.into_iter().map(|r| PathBuf::from(r.path)).collect()),
            Menu::CopyPath => ctx.copy_text(picked.iter().map(|r| r.path.as_str()).collect::<Vec<_>>().join("\n")),
            Menu::Reveal => {
                if let Some(row) = picked.first() {
                    reveal(Path::new(&row.path));
                }
            }
            // Các việc này trên máy tính thì Explorer làm tốt hơn, và có Thùng rác.
            Menu::Edit | Menu::Rename | Menu::MakeDir | Menu::MakeFile | Menu::Size | Menu::Delete | Menu::Mode => {}
        }
    }

    fn remote_menu(&mut self, ctx: &Context, s: &mut Shared, t: &mut Transfers, item: Menu) {
        let picked = self.remote.picked();
        match item {
            Menu::Send if self.local.path.is_empty() => s.fail("Mở thư mục nhận ở khung máy tính trước."),
            Menu::Send => self.download(ctx, t, s, picked),
            Menu::Edit => match picked.as_slice() {
                [row] if !row.dir => self.edit(ctx, row.path.clone()),
                _ => s.fail("Chọn đúng một tệp để xem và sửa."),
            },
            Menu::Rename => {
                if let [row] = picked.as_slice() {
                    self.prompt = Some(Prompt { title: "Đổi tên", value: row.name.clone(), kind: Asking::Rename(row.path.clone()) });
                }
            }
            Menu::MakeDir => self.prompt = Some(Prompt { title: "Thư mục mới", value: String::new(), kind: Asking::MakeDir }),
            Menu::MakeFile => self.prompt = Some(Prompt { title: "Tệp rỗng mới", value: String::new(), kind: Asking::MakeFile }),
            Menu::Size if !self.counting.busy() => self.count(ctx, s, false),
            Menu::Mode => {
                let now = picked.first().and_then(|r| ftp::permissions_to_mode(&r.permissions)).unwrap_or(0o777);
                self.prompt = Some(Prompt { title: "Phân quyền (chmod)", value: format!("{now:03o}"), kind: Asking::Mode(picked.into_iter().map(|r| r.path).collect()) });
            }
            Menu::Delete if !picked.is_empty() => self.count(ctx, s, true),
            Menu::CopyPath => ctx.copy_text(picked.iter().map(|r| r.path.as_str()).collect::<Vec<_>>().join("\n")),
            Menu::Delete | Menu::Size | Menu::Reveal => {}
        }
    }

    /// Phím tắt cho khung PS5; đang gõ chữ thì nhường ô nhập.
    fn keys(&mut self, ctx: &Context, s: &mut Shared, t: &mut Transfers) {
        if ctx.egui_wants_keyboard_input() || self.prompt.is_some() || self.remote.path.is_empty() || s.ask.is_some() {
            return;
        }
        let pressed = |key: Key| ctx.input(|i| i.key_pressed(key));
        if pressed(Key::F4) {
            self.remote_menu(ctx, s, t, Menu::Edit);
        } else if self.remote_read.busy() {
            // Các việc dưới đây dùng chung kết nối với việc đang đọc thư mục.
        } else if pressed(Key::F5) {
            self.reload(ctx);
        } else if pressed(Key::Backspace) {
            let up = ftp::parent(&self.remote.path).to_owned();
            self.go_remote(ctx, &up);
        } else if pressed(Key::F2) {
            self.remote_menu(ctx, s, t, Menu::Rename);
        } else if pressed(Key::Delete) && !self.counting.busy() {
            self.remote_menu(ctx, s, t, Menu::Delete);
        }
    }

    /// Máy đang nói chuyện và cách chép.
    fn connection(&mut self, ui: &mut Ui, s: &mut Shared, exists: &mut OnExists) {
        ui.horizontal_wrapped(|ui| {
            let (rect, _) = ui.allocate_exact_size(Vec2::splat(14.0), Sense::hover());
            badge::dot(ui.painter(), rect.center(), if self.connected() { theme::ACCENT } else { theme::MUTED });
            small(ui, "IP PS5");
            let host = kit::bare_field(ui, "IP của PS5", "192.168.1.2", &mut s.settings.host, 130.0);
            kit::hosts(ui, s);
            small(ui, "CỔNG");
            let mut port = s.settings.ftp_port.to_string();
            if kit::bare_field(ui, "Cổng FTP", "2121", &mut port, 56.0).changed() {
                s.settings.ftp_port = port.trim().parse().unwrap_or(s.settings.ftp_port);
            }
            let enter = host.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter));
            if kit::button_if(ui, !self.remote_read.busy(), Tone::Primary, glyph::PLUG, "Kết nối").clicked() || enter {
                self.open(ui.ctx(), s.server(), HOME);
            }
            ui.add_space(6.0);
            let ready = self.server.is_some() && !self.local.path.is_empty();
            ui.add_enabled_ui(ready, |ui| {
                let hint = "Xanh dương: bên kia không có.\nVàng: khác cỡ.\nXanh lá: mới hơn bên kia.";
                if kit::check(ui, &mut self.comparing, "So sánh").on_hover_text(hint).changed() {
                    self.mark();
                }
                let mut paired = self.pair.is_some();
                if kit::check(ui, &mut paired, "Duyệt song song").on_hover_text("Mở thư mục ở một khung thì khung kia mở theo thư mục cùng tên.").changed() {
                    self.pair = paired.then(|| Pair { local: self.local.path.clone(), remote: self.remote.path.clone() });
                }
            });
        });
        ui.horizontal_wrapped(|ui| {
            small(ui, "ĐÃ CÓ TỆP");
            let options = [
                (OnExists::Resume, "Chép tiếp"),
                (OnExists::Overwrite, "Ghi đè"),
                (OnExists::Skip, "Bỏ qua"),
                (OnExists::IfNewer, "Ghi đè nếu mới hơn"),
                (OnExists::IfSizeDiffers, "Ghi đè nếu khác cỡ"),
            ];
            kit::drop_down(ui, "Khi tệp đã có", exists, &options, 132.0);
            small(ui, "SỐ LUỒNG");
            kit::drop_down(ui, "Số luồng", &mut s.settings.ftp_workers, &[(1, "1"), (2, "2"), (3, "3"), (4, "4"), (6, "6"), (8, "8"), (10, "10")], 56.0);
            small(ui, "GIỚI HẠN");
            kit::drop_down(
                ui,
                "Giới hạn tốc độ",
                &mut s.settings.ftp_limit,
                &[(0, "Không"), (5, "5 MB/s"), (10, "10 MB/s"), (20, "20 MB/s"), (40, "40 MB/s"), (80, "80 MB/s")],
                84.0,
            );
            small(ui, "CHIA TỆP LỚN");
            kit::drop_down(ui, "Số đoạn của tệp lớn", &mut s.settings.ftp_segments, &[(1, "1 đoạn"), (2, "2 đoạn"), (4, "4 đoạn"), (8, "8 đoạn")], 80.0);
        });
    }

    fn local_side(&mut self, ui: &mut Ui, s: &mut Shared, t: &mut Transfers) {
        ui.horizontal(|ui| {
            kit::section(ui, "Máy tính");
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                let ready = !self.local.picked.is_empty() && !self.remote.path.is_empty() && !self.local.path.is_empty();
                if kit::button_if(ui, ready, Tone::Primary, glyph::SEND, "Chép lên PS5").clicked() {
                    let sources = self.local.picked().into_iter().map(|r| PathBuf::from(r.path)).collect();
                    self.upload(ui.ctx(), t, s, sources);
                }
                if kit::icon_button(ui, !self.local.path.is_empty(), glyph::OPEN, "Mở trong Explorer").clicked() {
                    reveal(Path::new(&self.local.path));
                }
                let inside = self.local.inside();
                if kit::icon_button(ui, inside.is_some(), glyph::SEARCH, "Xem bên trong tệp trên máy tính").clicked()
                    && let Some(path) = inside
                {
                    self.look_inside(ui.ctx(), None, path);
                }
            });
        });
        let bar = self.local.path_bar(ui, "máy tính", self.local_read.busy());
        if let Some(path) = shortcuts(ui, &self.local.path, &local_places()) {
            return self.go_local(ui.ctx(), path);
        }
        let click = self.local.table(ui, "local").or(bar);
        match click {
            Some(Click::Menu(item)) => self.local_menu(ui.ctx(), s, t, item),
            Some(Click::Open(path)) => self.go_local(ui.ctx(), path),
            Some(Click::Inside(path)) => self.look_inside(ui.ctx(), None, path),
            Some(Click::Up) => {
                self.go_local(ui.ctx(), local_parent(&self.local.path));
            }
            Some(Click::Search) if !self.local.path.is_empty() => self.search(ui.ctx(), false),
            Some(Click::Search) => s.fail("Mở một ổ hoặc thư mục rồi hãy tìm."),
            Some(Click::Typed) => self.go_local(ui.ctx(), self.local.typed.trim().trim_matches('"').to_owned()),
            Some(Click::Drag) => self.drag = Some(Drag { remote: false, rows: self.local.picked() }),
            None => {}
        }
    }

    fn remote_side(&mut self, ui: &mut Ui, s: &mut Shared, t: &mut Transfers) {
        let busy = self.remote_read.busy() || self.counting.busy();
        ui.horizontal(|ui| {
            kit::section(ui, "PS5");
            if busy {
                ui.spinner();
            }
            if self.searching.busy() {
                ui.spinner();
                if ui.link("Dừng tìm").clicked() {
                    self.stop_search.cancel();
                }
            }
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                let (some, open) = (!self.remote.picked.is_empty(), !self.remote.path.is_empty());
                if kit::button_if(ui, some && !self.local.path.is_empty(), Tone::Primary, glyph::DOWNLOAD, "Tải về").clicked() {
                    let rows = self.remote.picked();
                    self.download(ui.ctx(), t, s, rows);
                }
                if kit::icon_button(ui, some && !busy, glyph::TRASH, "Xoá trên PS5").clicked() {
                    self.count(ui.ctx(), s, true);
                }
                if kit::icon_button(ui, self.remote.picked.len() == 1 && !busy, glyph::EDIT, "Đổi tên").clicked() {
                    self.remote_menu(ui.ctx(), s, t, Menu::Rename);
                }
                let inside = self.remote.inside();
                if kit::icon_button(ui, inside.is_some(), glyph::SEARCH, "Xem bên trong tệp trên PS5").clicked()
                    && let Some(path) = inside
                {
                    self.look_inside(ui.ctx(), self.server.clone(), path);
                }
                if kit::icon_button(ui, open && !busy, glyph::ADD, "Tạo thư mục mới").clicked() {
                    self.remote_menu(ui.ctx(), s, t, Menu::MakeDir);
                }
            });
        });
        let bar = self.remote.path_bar(ui, "PS5", busy);
        // Chưa kết nối mà bấm thì kết nối rồi mở thẳng chỗ đó; máy không có thì mở thư mục cha.
        if let Some(path) = shortcuts(ui, &self.remote.path, REMOTE_PLACES.map(|(name, path, about)| (name, path.to_owned(), about)).as_slice()) {
            let server = self.server.clone().unwrap_or_else(|| s.server());
            return self.open(ui.ctx(), server, &path);
        }
        if self.remote.path.is_empty() && !busy {
            return kit::empty(ui, glyph::PLUG, "Chưa kết nối", "Bật FTP trên PS5, nhập IP phía trên rồi bấm Kết nối, hoặc bấm một nơi ở hàng trên để mở thẳng.");
        }
        let click = self.remote.table(ui, "remote").or(bar);
        let to = match click {
            Some(Click::Open(path)) => path,
            Some(Click::Inside(path)) => return self.look_inside(ui.ctx(), self.server.clone(), path),
            Some(Click::Search) => return self.search(ui.ctx(), true),
            Some(Click::Menu(item)) => return self.remote_menu(ui.ctx(), s, t, item),
            Some(Click::Up) => ftp::parent(&self.remote.path).to_owned(),
            Some(Click::Typed) => self.remote.typed.trim().to_owned(),
            Some(Click::Drag) => {
                self.drag = Some(Drag { remote: true, rows: self.remote.picked() });
                return;
            }
            None => return,
        };
        self.go_remote(ui.ctx(), &to);
    }

    pub fn ui(&mut self, ui: &mut Ui, s: &mut Shared, t: &mut Transfers) {
        if self.inside(ui, s) {
            return;
        }
        kit::card(ui, |ui| self.connection(ui, s, &mut t.exists));
        ui.add_space(4.0);
        let all = ui.available_rect_before_wrap();
        let half = (all.width() - 12.0) / 2.0;
        let sides = [all.min.x, all.min.x + half + 12.0].map(|x| Rect::from_min_size(eframe::egui::pos2(x, all.min.y), Vec2::new(half, all.height())));
        for (i, rect) in sides.into_iter().enumerate() {
            let mut side = ui.new_child(UiBuilder::new().id_salt(i).max_rect(rect).layout(Layout::top_down(Align::Min)));
            side.shrink_clip_rect(rect);
            kit::card(&mut side, |ui| {
                ui.set_min_height(ui.available_height());
                if i == 0 { self.local_side(ui, s, t) } else { self.remote_side(ui, s, t) }
            });
        }
        self.drag(ui, s, t, sides);
        self.keys(ui.ctx(), s, t);
        self.ask_name(ui.ctx());
    }

    /// Kéo qua khung kia thì chép; kéo từ khung PS5 ra khỏi cửa sổ thì giao cho Windows để thả vào Explorer.
    fn drag(&mut self, ui: &Ui, s: &Shared, t: &mut Transfers, sides: [Rect; 2]) {
        let Some(Drag { remote, rows }) = self.drag.take() else { return };
        let (at, held, quit) = ui.input(|i| (i.pointer.latest_pos(), i.pointer.primary_down(), i.key_pressed(Key::Escape)));
        if quit {
            return;
        }
        let to = sides[usize::from(!remote)];
        let ready = if remote { !self.local.path.is_empty() } else { !self.remote.path.is_empty() && !self.local.path.is_empty() };
        let over = ready && at.is_some_and(|p| to.contains(p));
        if !held {
            match (over, remote) {
                (false, _) => {}
                (true, true) => self.download(ui.ctx(), t, s, rows),
                (true, false) => self.upload(ui.ctx(), t, s, rows.into_iter().map(|r| PathBuf::from(r.path)).collect()),
            }
            return;
        }
        let outside = at.is_some_and(|p| !ui.ctx().content_rect().contains(p)) || drag::covered();
        if remote
            && outside
            && let Some(server) = self.server.clone()
        {
            let paths = rows.into_iter().map(|r| r.path).collect();
            return drag::start(drag::Cargo { server, limits: t.limits.clone(), paths, report: self.report.clone(), ctx: ui.ctx().clone() });
        }
        if let Some(at) = at {
            let paint = ui.ctx().layer_painter(LayerId::new(Order::Tooltip, Id::unique("ftp_drag")));
            if over {
                paint.rect_stroke(to, CornerRadius::same(10), Stroke::new(1.5, theme::ACCENT), StrokeKind::Inside);
            }
            let text = match rows.as_slice() {
                [row] => row.name.clone(),
                _ => format!("{} mục", group_digits(rows.len() as u64)),
            };
            let words = paint.layout_no_wrap(text, theme::text(12.5), theme::INK);
            let place = Align2::LEFT_TOP.anchor_size(at + Vec2::new(16.0, 12.0), words.size());
            paint.rect(place.expand2(Vec2::new(8.0, 5.0)), CornerRadius::same(6), theme::PANEL, Stroke::new(1.0, theme::LINE), StrokeKind::Outside);
            paint.galley(place.min, words, theme::INK);
        }
        self.drag = Some(Drag { remote, rows });
    }

    pub fn dropped(&mut self, paths: Vec<PathBuf>, ctx: &Context, s: &mut Shared, t: &mut Transfers) {
        if self.disk.is_open() {
            self.disk.dropped(paths, s);
        } else if self.server.is_none() {
            s.fail("Kết nối PS5 và mở thư mục đích trước, rồi thả tệp vào.");
        } else {
            self.upload(ctx, t, s, paths);
        }
    }
}

/// Nơi hay tới trên PS5: nhãn, đường dẫn, là gì.
const REMOTE_PLACES: [(&str, &str, &str); 14] = [
    ("/", "/", "Gốc hệ thống"),
    ("/data", "/data", "Payload, homebrew, log, dữ liệu game port"),
    ("USB 0", "/mnt/usb0", "USB thứ nhất"),
    ("USB 1", "/mnt/usb1", "USB thứ hai"),
    ("ext0", "/mnt/ext0", "Ổ ngoài hoặc ổ M.2"),
    ("ext1", "/mnt/ext1", "Ổ ngoài hoặc ổ M.2 thứ hai"),
    ("Game", "/user/app", "Game đã cài ở ổ trong"),
    ("Game ext1", "/mnt/ext1/user/app", "Game đã cài ở ổ ext1"),
    ("Update", "/user/patch", "Bản cập nhật game"),
    ("DLC", "/user/addcont", "DLC đã cài"),
    ("Save", "/user/home", "Dữ liệu từng user, save"),
    ("Ảnh game", "/user/appmeta", "Icon và param.json của game đã cài"),
    ("Ảnh, video", "/user/av_contents", "Ảnh chụp và video quay màn hình"),
    ("Tải xuống", "/user/download", "Gói đang tải"),
];

fn local_places() -> Vec<(&'static str, String, &'static str)> {
    let home = std::env::var("USERPROFILE").unwrap_or_default();
    let mut places = vec![("Máy tính", String::new(), "Danh sách ổ đĩa")];
    if !home.is_empty() {
        places.extend([("Desktop", "Desktop"), ("Downloads", "Downloads"), ("Documents", "Documents")].map(|(name, folder)| (name, format!(r"{home}\{folder}"), "")));
    }
    places
}

/// Hàng nhãn bấm để đi nhanh tới thư mục hay dùng.
fn shortcuts(ui: &mut Ui, current: &str, places: &[(&'static str, String, &'static str)]) -> Option<String> {
    // Khung thấp thì nhường chỗ cho danh sách tệp.
    if ui.available_height() < 170.0 {
        return None;
    }
    let mut chosen = None;
    ui.horizontal_wrapped(|ui| {
        ui.spacing_mut().item_spacing = Vec2::splat(5.0);
        ui.style_mut().wrap_mode = Some(TextWrapMode::Extend);
        for (name, path, about) in places {
            let words = ui.painter().layout_no_wrap((*name).to_owned(), theme::semi(12.0), theme::INK).size().x;
            if ui.max_rect().right() - ui.cursor().left() < words + 24.0 {
                ui.end_row();
            }
            let mut chip = kit::mini(ui, name, current == path);
            if !about.is_empty() {
                chip = chip.on_hover_text(format!("{about}\n{path}"));
            }
            if chip.clicked() {
                chosen = Some(path.clone());
            }
        }
    });
    chosen
}

fn small(ui: &mut Ui, text: &str) {
    ui.add(Label::new(RichText::new(text).font(theme::semi(11.0)).color(theme::MUTED)).extend());
}

/// Quyền dạng ba chữ số bát phân.
fn parse_mode(text: &str) -> Option<u32> {
    (text.len() == 3).then(|| u32::from_str_radix(text, 8).ok()).flatten()
}

fn describe(mut names: impl ExactSizeIterator<Item = String>, to: &str) -> String {
    let count = names.len();
    let first = names.next().unwrap_or_default();
    if count > 1 { format!("{first} và {} mục nữa → {to}", count - 1) } else { format!("{first} → {to}") }
}

#[expect(clippy::cast_precision_loss, reason = "chỉ để hiện")]
fn delete(server: &Server, roots: &[Root], ctx: JobCtx) -> Result<Done> {
    let wiper = Wiper::new(server.clone(), wipe::Options::new(WIPE_WORKERS), ctx.cancel.clone(), ctx.on_log);
    wiper.count(roots)?;
    with_ticks(
        || wiper.delete(),
        |_| {
            let s = wiper.stats();
            let (gone, all) = (s.files_deleted + s.dirs_deleted, (s.files_found + s.dirs_found).max(1));
            let detail = format!("{} / {} mục", group_digits(gone as u64), group_digits(all as u64));
            (ctx.on_progress)(Progress {
                percent: gone as f64 / all as f64 * 100.0,
                bytes_per_second: 0.0,
                detail,
                done: gone as u64,
                total: all as u64,
                packed_in: 0,
                packed_out: 0,
            });
        },
    )?;
    let s = wiper.stats();
    for f in wiper.failures().iter().take(50) {
        ctx.log(format!("[!] {}: {}", f.path, f.error));
    }
    if s.failed > 0 {
        return Err(Error::invalid(format!("{} mục không xoá được, xem nhật ký.", s.failed)));
    }
    Ok(Done::new(format!("Đã xoá {} tệp, {} thư mục, {}", group_digits(s.files_deleted as u64), group_digits(s.dirs_deleted as u64), format_size(s.bytes_deleted))))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn paired_panes_walk_together_and_find_each_other_again() {
        let mut pair = Pair { local: r"D:\game\A".into(), remote: "/data/A".into() };
        assert_eq!(pair.follow(true, "/data/A/sce_sys/about").as_deref(), Some(r"D:\game\A\sce_sys\about"));
        assert_eq!(pair.follow(false, r"D:\game\A\x").as_deref(), Some("/data/A/x"));
        // Lên trên chỗ đã ghép: cả hai cùng lên, rồi xuống tiếp vẫn khớp.
        assert_eq!(pair.follow(false, r"D:\game").as_deref(), Some("/data"));
        assert_eq!(pair.follow(true, "/data/B").as_deref(), Some(r"D:\game\B"));
        assert_eq!(pair.follow(true, "/mnt/usb0"), None);
        assert_eq!(pair.follow(false, r"D:\gameX"), None);
    }
}
