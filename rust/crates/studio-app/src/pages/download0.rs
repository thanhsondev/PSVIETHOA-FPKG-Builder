//! Ổ `download0.dat`: xem, lấy tệp ra, thêm hoặc xoá tệp rồi ghi thành ổ mới. Ổ nguồn không bao giờ bị sửa.

use std::{
    collections::HashSet,
    path::{Path, PathBuf},
};

use eframe::egui::{Align, Context, Id, Label, Layout, RichText, Sense, Ui};
use egui_extras::{Column, TableBuilder};
use studio_core::{
    Error, Result,
    job::CancelToken,
    net::ftp::{self, Server},
    ps5::{
        dl0,
        ufs2::{
            Image, Node, NodeKind,
            edit::{self, Edit, Options},
        },
    },
    text::{format_size, group_digits},
};

use crate::{
    cx::{Pick, Shared, Watch},
    jobs::{Done, Lane},
    kit::{self, Tone, glyph},
    pending::Pending,
    place::{Place, downloads},
    theme,
};

const OUTPUT: &str = "download0";

#[derive(Clone)]
pub enum Origin {
    Local(PathBuf),
    Console(Server, String),
}

struct Disk {
    origin: Origin,
    tree: Node,
    free: u64,
    total: u64,
    blocker: Option<String>,
}

fn read(origin: Origin) -> Result<Disk> {
    fn facts<F: std::io::Read + std::io::Seek>(origin: Origin, mut image: Image<F>) -> Result<Disk> {
        let tree = image.tree()?;
        Ok(Disk { tree, free: image.free_bytes(), total: image.geometry.total_bytes(), blocker: image.write_blocker(), origin })
    }
    match &origin {
        Origin::Local(path) => {
            let image = Image::open(path)?;
            facts(origin, image)
        }
        Origin::Console(server, path) => {
            let image = dl0::open(server, path, &CancelToken::new())?;
            facts(origin, image)
        }
    }
}

/// Một dòng đang thấy trong cây.
struct Line {
    path: String,
    name: String,
    depth: usize,
    dir: bool,
    size: u64,
    files: usize,
}

fn flatten(node: &Node, depth: usize, open: &HashSet<String>, out: &mut Vec<Line>) {
    let mut children: Vec<&Node> = node.children.iter().collect();
    children.sort_by_cached_key(|n| (n.kind != NodeKind::Directory, n.name.to_lowercase()));
    for n in children {
        let dir = n.kind == NodeKind::Directory;
        out.push(Line { path: n.path.clone(), name: n.name.clone(), depth, dir, size: n.total_size(), files: n.file_count() });
        if dir && open.contains(&n.path) {
            flatten(n, depth + 1, open, out);
        }
    }
}

fn edit_text(edit: &Edit) -> (&'static str, String) {
    match edit {
        Edit::Delete { path } => (glyph::TRASH, format!("Xoá {path}")),
        Edit::MakeDir { path } => (glyph::ADD, format!("Tạo thư mục {path}")),
        Edit::PutFile { path, source } => (glyph::FILE, format!("Thêm {path} từ {}", source.display())),
        Edit::PutFolder { path, source } => (glyph::FOLDER, format!("Thêm thư mục {path} từ {}", source.display())),
    }
}

#[derive(Default)]
pub struct Download0 {
    reading: Pending<Result<Disk>>,
    disk: Option<std::result::Result<Disk, String>>,
    /// Chỗ của ổ này trên PS5, khi bản đang mở là bản tải về từ đó.
    home: Option<(Server, String)>,
    open: HashSet<String>,
    lines: Vec<Line>,
    selected: Option<String>,
    edits: Vec<Edit>,
    watch: Watch,
    /// Tệp sẽ mở khi việc đang theo dõi xong.
    next: Option<PathBuf>,
}

impl Download0 {
    pub fn open(&mut self, ctx: &Context, origin: Origin) {
        self.home = None;
        self.load(ctx, origin);
    }

    pub fn close(&mut self) {
        *self = Self::default();
    }

    pub fn is_open(&self) -> bool {
        self.reading.busy() || self.disk.is_some()
    }

    fn load(&mut self, ctx: &Context, origin: Origin) {
        self.disk = None;
        self.edits.clear();
        self.open.clear();
        self.selected = None;
        self.reading.start(ctx, move || read(origin));
    }

    fn receive(&mut self, ctx: &Context) {
        if let Some(disk) = self.reading.take() {
            self.disk = Some(disk.map_err(|e| e.to_string()));
            self.relist();
        }
        if self.watch.finished()
            && let Some(path) = self.next.take().filter(|p| p.is_file())
        {
            self.load(ctx, Origin::Local(path));
        }
    }

    fn relist(&mut self) {
        self.lines.clear();
        if let Some(Ok(disk)) = &self.disk {
            flatten(&disk.tree, 0, &self.open, &mut self.lines);
        }
    }

    /// Thư mục nhận tệp mới: mục đang chọn nếu là thư mục, không thì thư mục chứa nó.
    fn target(&self) -> String {
        let Some(selected) = &self.selected else { return "/".to_owned() };
        let dir = self.lines.iter().any(|l| l.path == *selected && l.dir);
        if dir { selected.clone() } else { ftp::parent(selected).to_owned() }
    }

    fn put(&mut self, sources: Vec<PathBuf>) {
        let target = self.target();
        for source in sources {
            let path = ftp::join(&target, &kit::file_name(&source));
            self.edits.push(if source.is_dir() { Edit::PutFolder { path, source } } else { Edit::PutFile { path, source } });
        }
    }

    fn place(&self) -> Place<'static> {
        let local = match &self.disk {
            Some(Ok(Disk { origin: Origin::Local(path), .. })) => path.parent().map(Path::to_owned),
            _ => None,
        };
        Place {
            page: OUTPUT,
            name: "Thư mục lưu tệp lấy ra, ổ tải về và ổ mới",
            near: if local.is_some() { "Cạnh tệp ổ" } else { "Thư mục Downloads" },
            beside: local.or_else(downloads),
            folder: None,
            need: 0,
        }
    }

    /// Tải về máy này rồi mở bản đó, vì sửa thẳng trên PS5 thì hỏng giữa chừng là mất ổ.
    fn pull(&mut self, s: &mut Shared, server: Server, remote: String) {
        let owner = ftp::file_name(ftp::parent(&remote)).to_owned();
        let name = format!("{owner}_{}.dat", jiff::Zoned::now().strftime("%Y%m%d_%H%M%S"));
        let local = Path::new(&self.place().output(s)).join(name);
        self.next = Some(local.clone());
        self.home = Some((server.clone(), remote.clone()));
        let job = s.start("Tải download0", owner, Lane::Console, move |ctx| {
            let size = dl0::download(&server, &remote, &local, ctx)?;
            Ok(Done::at(format!("Đã tải {}", format_size(size)), &local))
        });
        self.watch.on(job);
    }

    pub fn ui(&mut self, ui: &mut Ui, s: &mut Shared) {
        self.receive(ui.ctx());
        kit::card(ui, |ui| match &self.disk {
            None => {
                ui.horizontal(|ui| {
                    ui.spinner();
                    ui.label("Đang đọc ổ…");
                });
            }
            Some(Err(e)) => kit::note(ui, glyph::WARN, theme::DANGER, e),
            Some(Ok(disk)) => {
                let place = match &disk.origin {
                    Origin::Local(path) => kit::file_name(path),
                    Origin::Console(_, path) => format!("{path} trên PS5"),
                };
                ui.horizontal(|ui| {
                    kit::section(ui, &place);
                    ui.label(RichText::new(format!("trống {} / {}", format_size(disk.free), format_size(disk.total))).color(theme::MUTED));
                });
                if let Some(blocker) = &disk.blocker {
                    kit::note(ui, glyph::INFO, theme::WARN, &format!("Chỉ xem được: {blocker}."));
                }
                self.tree(ui);
                ui.add_space(6.0);
                self.place().ui(ui, s);
                ui.add_space(4.0);
                self.actions(ui, s);
                self.push(ui, s);
            }
        });
        ui.add_space(4.0);
        self.staged(ui, s);
    }

    /// Tệp thả vào khi đang mở ổ: chờ ghi vào thư mục đang chọn.
    pub fn dropped(&mut self, paths: Vec<PathBuf>, s: &mut Shared) {
        if matches!(&self.disk, Some(Ok(Disk { origin: Origin::Local(_), blocker: None, .. }))) {
            self.put(paths);
        } else {
            s.fail("Ổ này chỉ xem được. Ổ trên PS5 thì bấm Tải về để sửa trước.");
        }
    }

    fn tree(&mut self, ui: &mut Ui) {
        let mut toggle = None;
        ui.spacing_mut().item_spacing.y = 0.0;
        TableBuilder::new(ui)
            .id_salt("download0")
            .striped(true)
            .sense(Sense::click())
            .cell_layout(Layout::left_to_right(Align::Center))
            .column(Column::remainder().clip(true))
            .column(Column::exact(90.0))
            .column(Column::exact(100.0))
            .auto_shrink(false)
            .min_scrolled_height(160.0)
            .max_scroll_height(260.0)
            .header(26.0, |mut row| {
                for name in ["Tên", "Số tệp", "Dung lượng"] {
                    row.col(|ui| {
                        ui.label(RichText::new(name.to_uppercase()).font(theme::semi(11.0)).color(theme::MUTED));
                    });
                }
            })
            .body(|body| {
                body.rows(26.0, self.lines.len(), |mut row| {
                    let line = &self.lines[row.index()];
                    row.set_selected(self.selected.as_ref() == Some(&line.path));
                    row.col(|ui| {
                        #[expect(clippy::cast_precision_loss, reason = "độ sâu thư mục")]
                        ui.add_space(line.depth as f32 * 18.0);
                        let (icon, color) = match (line.dir, self.open.contains(&line.path)) {
                            (true, true) => (glyph::CHEVRON_DOWN, theme::WARN),
                            (true, false) => (glyph::CHEVRON_RIGHT, theme::WARN),
                            _ => (glyph::FILE, theme::MUTED),
                        };
                        ui.label(RichText::new(icon).font(theme::icons(12.0)).color(color));
                        ui.add(Label::new(&line.name).selectable(false).truncate());
                    });
                    row.col(|ui| {
                        if line.dir {
                            ui.label(RichText::new(group_digits(line.files as u64)).color(theme::MUTED));
                        }
                    });
                    row.col(|ui| {
                        ui.label(RichText::new(format_size(line.size)).color(theme::MUTED));
                    });
                    if row.response().clicked() {
                        // Bấm lại mục đang chọn thì chỉ mở hoặc gập nó.
                        self.selected = Some(line.path.clone());
                        toggle = line.dir.then(|| line.path.clone());
                    }
                });
            });
        if let Some(path) = toggle {
            if !self.open.remove(&path) {
                self.open.insert(path);
            }
            self.relist();
        }
    }

    fn actions(&mut self, ui: &mut Ui, s: &mut Shared) {
        let Some(Ok(disk)) = &self.disk else { return };
        let origin = disk.origin.clone();
        let editable = matches!(origin, Origin::Local(_)) && disk.blocker.is_none();
        let out = self.place().output(s);
        let ready = !out.trim().is_empty();
        let (files, folder) = (Id::unique("dl0_files"), Id::unique("dl0_folder"));
        ui.horizontal_wrapped(|ui| {
            let selected = self.selected.clone();
            let text = if selected.is_some() { "Lấy mục đang chọn ra" } else { "Lấy tất cả ra" };
            if kit::button_if(ui, ready, Tone::Outline, glyph::DOWNLOAD, text).clicked() {
                let to = Path::new(out.trim()).join("download0");
                start_extract(s, origin.clone(), selected.clone().unwrap_or_else(|| "/".to_owned()), to);
            }
            if let Origin::Console(server, remote) = &origin
                && kit::button_if(ui, ready && !self.watch.busy(), Tone::Outline, glyph::EDIT, "Tải về để sửa").clicked()
            {
                self.pull(s, server.clone(), remote.clone());
            }
            if editable {
                if kit::button(ui, Tone::Normal, glyph::FILE, "Thêm tệp…").clicked() {
                    s.picks.open_many(ui.ctx(), files, "Chọn tệp để thêm", Pick::File(&[]), "");
                }
                if kit::button(ui, Tone::Normal, glyph::FOLDER, "Thêm thư mục…").clicked() {
                    s.picks.open_many(ui.ctx(), folder, "Chọn thư mục để thêm", Pick::Folder, "");
                }
                if kit::button_if(ui, selected.is_some(), Tone::Danger, glyph::TRASH, "Xoá mục đang chọn").clicked()
                    && let Some(path) = selected
                {
                    self.edits.push(Edit::Delete { path });
                }
            }
        });
        let picked = [s.picks.take_many(files), s.picks.take_many(folder)].concat();
        if !picked.is_empty() {
            self.put(picked);
        }
        if editable {
            kit::hint(ui, &format!("Tệp mới sẽ vào thư mục {}", self.target()));
        }
    }

    fn staged(&mut self, ui: &mut Ui, s: &mut Shared) {
        let Some(Ok(Disk { origin: Origin::Local(source), .. })) = &self.disk else { return };
        if self.edits.is_empty() {
            return;
        }
        let source = source.clone();
        kit::card(ui, |ui| {
            kit::section(ui, &format!("{} thay đổi chờ ghi", self.edits.len()));
            let mut remove = None;
            for (i, edit) in self.edits.iter().enumerate() {
                let (icon, text) = edit_text(edit);
                ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                    if kit::icon_button(ui, true, glyph::CROSS, "Bỏ thay đổi này").clicked() {
                        remove = Some(i);
                    }
                    ui.with_layout(Layout::left_to_right(Align::Center), |ui| {
                        ui.label(RichText::new(icon).font(theme::icons(13.0)).color(theme::MUTED));
                        ui.add(Label::new(text).truncate());
                    });
                });
            }
            if let Some(i) = remove {
                self.edits.remove(i);
            }
            let out = self.place().output(s);
            let stem = source.file_stem().unwrap_or_default().to_string_lossy().into_owned();
            let target = Path::new(out.trim()).join(format!("{stem}_moi.dat"));
            let problem = if out.trim().is_empty() {
                Some("Chọn thư mục lưu trước.".to_owned())
            } else if target.exists() {
                Some(format!("Đã có {}: dời nó đi hoặc chọn thư mục khác.", target.display()))
            } else {
                None
            };
            if kit::run_button(ui, "Ghi thành ổ mới", problem.as_deref()) {
                let (edits, to) = (std::mem::take(&mut self.edits), target.clone());
                let job = s.start("Ghi ổ download0", kit::file_name(&target), Lane::Disk, move |ctx| {
                    let done = edit::write(&source, &to, &edits, Options::default(), ctx)?;
                    for w in &done.warnings {
                        ctx.log(format!("[!] {w}"));
                    }
                    Ok(Done::at(format!("Thêm {} tệp, xoá {} tệp, còn trống {}", done.added.len(), done.deleted, format_size(done.free_after)), &to))
                });
                self.next = Some(target);
                self.watch.on(job);
            }
        });
    }

    fn push(&mut self, ui: &mut Ui, s: &mut Shared) {
        let (Some(Ok(Disk { origin: Origin::Local(local), .. })), Some((server, remote))) = (&self.disk, &self.home) else { return };
        if !kit::button_if(ui, !self.watch.busy() && self.edits.is_empty(), Tone::Danger, glyph::SEND, "Đẩy đè lên PS5").clicked() {
            return;
        }
        let (server, remote, local) = (server.clone(), remote.clone(), local.clone());
        let body = format!("{remote} trên PS5 sẽ bị thay bằng {}.\n\nTắt game trước. Bản tải về lúc đầu còn trong thư mục lưu, giữ lại để quay về được.", local.display());
        s.ask("Đẩy ổ lên PS5?", body, "Đẩy đè", true, move |s| {
            s.start("Đẩy download0 lên PS5", kit::file_name(&local), Lane::Console, move |ctx| {
                let result = dl0::upload(&server, &local, &remote, &[], ctx)?;
                if result.is_ok() {
                    Ok(Done::new("Đã đẩy lên và đọc lại khớp"))
                } else {
                    Err(Error::corrupt("Đọc lại trên PS5 không khớp: đẩy lại trước khi mở game."))
                }
            });
        });
    }
}

fn start_extract(s: &mut Shared, origin: Origin, path: String, to: PathBuf) {
    let lane = if matches!(origin, Origin::Local(_)) { Lane::Disk } else { Lane::Console };
    s.start("Lấy tệp từ download0", path.clone(), lane, move |ctx| {
        let done = match &origin {
            Origin::Local(dat) => Image::open(dat)?.extract(&path, &to, ctx)?,
            Origin::Console(server, dat) => dl0::open(server, dat, ctx.cancel)?.extract(&path, &to, ctx)?,
        };
        Ok(Done::at(format!("Đã lấy {} tệp, {}", group_digits(done.files as u64), format_size(done.bytes)), &to))
    });
}
