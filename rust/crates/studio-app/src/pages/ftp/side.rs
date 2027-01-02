//! Một khung của trang FTP: thư mục đang mở, bảng tệp, và so sánh với khung bên kia.

use std::{
    collections::{BTreeSet, HashMap, HashSet},
    fmt::Write as _,
    fs,
    path::Path,
};

use eframe::egui::{Align, Color32, Key, Label, Layout, RichText, Sense, Ui};
use egui_extras::{Column, TableBuilder};
use studio_core::{
    job::CancelToken,
    net::ftp::{Entry, EntryKind},
    text::{format_size, group_digits},
};

use crate::{
    kit::{self, glyph},
    theme,
};

pub const MAX_FOUND: usize = 5000;
/// exFAT ghi giờ theo bước 2 giây.
const CLOCK_SLACK: i64 = 2;

#[derive(Clone)]
pub struct Row {
    pub name: String,
    pub path: String,
    pub dir: bool,
    pub size: u64,
    pub modified: Option<jiff::Timestamp>,
    /// Dạng rwxr-xr-x, chỉ có ở phía PS5.
    pub permissions: String,
}

pub type Listing = Result<Vec<Row>, String>;

/// Một mục khác gì với mục cùng tên ở khung bên kia.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Mark {
    Same,
    /// Bên kia không có.
    Only,
    Differs,
    Newer,
}

impl Mark {
    fn look(self) -> Option<(Color32, &'static str)> {
        match self {
            Self::Same => None,
            Self::Only => Some((theme::INFO, "Bên kia không có")),
            Self::Differs => Some((theme::WARN, "Khác cỡ với bên kia")),
            Self::Newer => Some((theme::OK, "Mới hơn bên kia")),
        }
    }

    fn of(row: &Row, other: Option<&Row>) -> Self {
        let Some(other) = other else { return Self::Only };
        match (row.modified, other.modified) {
            _ if row.dir && other.dir => Self::Same,
            _ if row.dir != other.dir || row.size != other.size => Self::Differs,
            (Some(mine), Some(theirs)) if mine.as_second() > theirs.as_second() + CLOCK_SLACK => Self::Newer,
            _ => Self::Same,
        }
    }
}

/// So hai khung theo tên, không phân biệt hoa thường như Windows.
pub fn compare(a: &mut Side, b: &mut Side) {
    let names = |side: &Side| side.rows.iter().enumerate().map(|(i, r)| (r.name.to_lowercase(), i)).collect::<HashMap<_, _>>();
    let (in_a, in_b) = (names(a), names(b));
    let marks = |rows: &[Row], others: &[Row], named: &HashMap<String, usize>| rows.iter().map(|r| Mark::of(r, named.get(&r.name.to_lowercase()).map(|i| &others[*i]))).collect();
    let marked = (marks(&a.rows, &b.rows, &in_b), marks(&b.rows, &a.rows, &in_a));
    (a.marks, b.marks) = marked;
}

/// Tệp mở ra xem bên trong được: ổ download0 và gói.
pub fn opens(name: &str) -> bool {
    Path::new(name).extension().is_some_and(|e| e.eq_ignore_ascii_case("dat") || e.eq_ignore_ascii_case("pkg"))
}

/// Một khung: thư mục đang mở và những mục đang chọn.
#[derive(Default)]
pub struct Side {
    pub path: String,
    /// Ô đường dẫn đang gõ, chưa chắc đã mở.
    pub typed: String,
    pub rows: Vec<Row>,
    pub error: Option<String>,
    pub filter: String,
    pub picked: BTreeSet<usize>,
    last: Option<usize>,
    /// So với khung bên kia; rỗng khi không so.
    pub marks: Vec<Mark>,
    /// Đang hiện kết quả tìm, không phải nội dung của thư mục.
    pub found: bool,
    /// Chỗ trống của ổ chứa thư mục này, khi máy báo được.
    pub free: Option<u64>,
}

pub enum Click {
    Open(String),
    /// Tìm tên đang gõ trong mọi thư mục con.
    Search,
    /// Xem bên trong một tệp.
    Inside(String),
    Up,
    Typed,
    Menu(Menu),
    /// Bắt đầu kéo những mục đang chọn.
    Drag,
}

/// Mục trong menu chuột phải, cũng là việc của các phím tắt.
#[derive(Clone, Copy)]
pub enum Menu {
    Send,
    Edit,
    Rename,
    MakeDir,
    Delete,
    Mode,
    MakeFile,
    Size,
    CopyPath,
    Reveal,
}

impl Side {
    pub fn show(&mut self, path: String, listing: Listing) {
        // Đọc lại đúng thư mục đang mở, ví dụ khi vừa chép xong một lượt: những mục đang chọn vẫn chọn.
        let kept: HashSet<String> = if path == self.path && !self.found { self.picked().into_iter().map(|r| r.path).collect() } else { HashSet::new() };
        self.picked.clear();
        self.last = None;
        self.marks.clear();
        self.found = false;
        match listing {
            Ok(mut rows) => {
                rows.sort_by_cached_key(|r| (!r.dir, r.name.to_lowercase()));
                self.picked = rows.iter().enumerate().filter(|(_, r)| kept.contains(&r.path)).map(|(i, _)| i).collect();
                (self.rows, self.error) = (rows, None);
                self.typed.clone_from(&path);
                self.path = path;
            }
            // Vẫn đứng ở thư mục cũ, chỉ báo lỗi.
            Err(e) => self.error = Some(e),
        }
    }

    pub fn picked(&self) -> Vec<Row> {
        self.picked.iter().filter_map(|i| self.rows.get(*i)).cloned().collect()
    }

    /// Mục duy nhất đang chọn, nếu xem bên trong được.
    pub fn inside(&self) -> Option<String> {
        let mut picked = self.picked.iter().filter_map(|i| self.rows.get(*i));
        picked.next().filter(|r| !r.dir && opens(&r.name)).map(|r| r.path.clone()).filter(|_| self.picked.len() == 1)
    }

    fn click(&mut self, at: usize, ctrl: bool, shift: bool) {
        match (self.last.filter(|_| shift), ctrl) {
            (Some(from), _) => self.picked = (from.min(at)..=from.max(at)).collect(),
            (None, true) => {
                if !self.picked.remove(&at) {
                    self.picked.insert(at);
                }
            }
            (None, false) => self.picked = [at].into(),
        }
        if !shift {
            self.last = Some(at);
        }
    }

    pub fn path_bar(&mut self, ui: &mut Ui, name: &str, busy: bool) -> Option<Click> {
        let mut click = None;
        ui.horizontal(|ui| {
            if kit::icon_button(ui, !busy, glyph::UP, &format!("{name}: lên thư mục cha")).clicked() {
                click = Some(Click::Up);
            }
            let width = ui.available_width() - 174.0;
            let response = kit::bare_field(ui, &format!("Đường dẫn {name}"), "", &mut self.typed, width);
            if response.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter)) {
                click = Some(Click::Typed);
            }
            let filter = kit::bare_field(ui, &format!("Lọc {name}"), "Lọc theo tên", &mut self.filter, 120.0).on_hover_text("Enter: tìm trong mọi thư mục con");
            if filter.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter)) && !self.filter.trim().is_empty() {
                click = Some(Click::Search);
            }
            if kit::icon_button(ui, !busy, glyph::REFRESH, &format!("{name}: đọc lại")).clicked() {
                self.typed.clone_from(&self.path);
                click = Some(Click::Typed);
            }
        });
        if let Some(e) = &self.error {
            kit::note(ui, glyph::WARN, theme::DANGER, e);
        }
        click
    }

    pub fn table(&mut self, ui: &mut Ui, id: &str) -> Option<Click> {
        let mut click = None;
        let needle = self.filter.trim().to_lowercase();
        let shown: Vec<usize> = (0..self.rows.len()).filter(|i| needle.is_empty() || self.rows[*i].name.to_lowercase().contains(&needle)).collect();
        let remote = id == "remote";
        let height = (ui.available_height() - 30.0).max(48.0);
        ui.push_id(id, |ui| {
            ui.spacing_mut().item_spacing.y = 0.0;
            TableBuilder::new(ui)
                .max_scroll_height(height - 26.0)
                .striped(true)
                .sense(Sense::click_and_drag())
                .cell_layout(Layout::left_to_right(Align::Center))
                .column(Column::exact(26.0))
                .column(Column::remainder().clip(true))
                .column(Column::exact(68.0))
                .column(Column::exact(110.0))
                .auto_shrink(false)
                .min_scrolled_height(20.0)
                .header(26.0, |mut row| {
                    for name in ["", "Tên", "Cỡ", "Ngày sửa"] {
                        row.col(|ui| {
                            ui.label(RichText::new(name.to_uppercase()).font(theme::semi(11.0)).color(theme::MUTED));
                        });
                    }
                })
                .body(|body| {
                    body.rows(26.0, shown.len(), |mut row| {
                        let at = shown[row.index()];
                        row.set_selected(self.picked.contains(&at));
                        let r = &self.rows[at];
                        let mark = self.marks.get(at).and_then(|m| m.look());
                        row.col(|ui| {
                            let (icon, color) = if r.dir { (glyph::FOLDER, theme::WARN) } else { (glyph::FILE, theme::MUTED) };
                            ui.label(RichText::new(icon).font(theme::icons(13.0)).color(color));
                        });
                        row.col(|ui| {
                            ui.add(Label::new(RichText::new(&r.name).color(mark.map_or(theme::INK, |m| m.0))).selectable(false).truncate());
                        });
                        row.col(|ui| {
                            if !r.dir {
                                ui.add(Label::new(RichText::new(format_size(r.size)).font(theme::text(12.0)).color(theme::MUTED)).selectable(false));
                            }
                        });
                        row.col(|ui| {
                            ui.add(Label::new(RichText::new(r.modified.map(stamp).unwrap_or_default()).font(theme::text(12.0)).color(theme::MUTED)).selectable(false));
                        });
                        let mut response = row.response();
                        let about = [mark.map_or("", |m| m.1), &self.rows[at].permissions].into_iter().filter(|t| !t.is_empty()).collect::<Vec<_>>().join("  ·  ");
                        if !about.is_empty() {
                            response = response.on_hover_text(format!("{}\n{about}", self.rows[at].name));
                        }
                        if response.drag_started_by(eframe::egui::PointerButton::Primary) {
                            if !self.picked.contains(&at) {
                                self.click(at, false, false);
                            }
                            click = Some(Click::Drag);
                        }
                        if response.secondary_clicked() && !self.picked.contains(&at) {
                            self.click(at, false, false);
                        }
                        response.context_menu(|ui| {
                            if let Some(item) = menu(ui, remote, self.picked.len()) {
                                click = Some(Click::Menu(item));
                                ui.close();
                            }
                        });
                        let r = &self.rows[at];
                        if response.double_clicked() && (r.dir || opens(&r.name)) {
                            click = Some(if r.dir { Click::Open(r.path.clone()) } else { Click::Inside(r.path.clone()) });
                        } else if response.clicked() {
                            let m = response.ctx.input(|i| i.modifiers);
                            self.click(at, m.command, m.shift);
                        }
                    });
                });
        });
        ui.add(Label::new(RichText::new(self.totals(&shown)).font(theme::text(11.5)).color(theme::MUTED)).truncate());
        click
    }

    /// "3 thư mục · 12 tệp · 4.2 GB", thêm phần đang chọn.
    fn totals(&self, shown: &[usize]) -> String {
        let bytes = |rows: &mut dyn Iterator<Item = &Row>| rows.filter(|r| !r.dir).map(|r| r.size).sum::<u64>();
        let rows = || shown.iter().map(|i| &self.rows[*i]);
        let dirs = rows().filter(|r| r.dir).count();
        let mut text = format!("{} thư mục · {} tệp · {}", group_digits(dirs as u64), group_digits((shown.len() - dirs) as u64), format_size(bytes(&mut rows())));
        if let Some(free) = self.free {
            let _ = write!(text, " · trống {}", format_size(free));
        }
        if !self.picked.is_empty() {
            let picked = bytes(&mut self.picked.iter().filter_map(|i| self.rows.get(*i)));
            let _ = write!(text, "   —   chọn {} mục, {}", group_digits(self.picked.len() as u64), format_size(picked));
        }
        text
    }
}

pub fn stamp(t: jiff::Timestamp) -> String {
    t.to_zoned(jiff::tz::TimeZone::system()).strftime("%d/%m/%Y %H:%M").to_string()
}

fn drives() -> Vec<Row> {
    ('A'..='Z')
        .map(|c| format!("{c}:\\"))
        .filter(|d| Path::new(d).is_dir())
        .map(|d| Row { name: d.clone(), path: d, dir: true, size: 0, modified: None, permissions: String::new() })
        .collect()
}

/// Mọi mục có tên chứa `needle` dưới `root`; tên hiện ra là đường dẫn tính từ `root`.
pub fn search(root: &str, needle: &str, cancel: &CancelToken, mut list: impl FnMut(&str) -> Listing) -> Listing {
    let (mut found, mut folders) = (Vec::new(), vec![root.to_owned()]);
    while let Some(folder) = folders.pop() {
        cancel.check().map_err(|e| e.to_string())?;
        let rows = match list(&folder) {
            Ok(rows) => rows,
            Err(e) if folder == root => return Err(e),
            // Thư mục con không cho đọc thì bỏ qua.
            Err(_) => continue,
        };
        for row in rows {
            if row.dir {
                folders.push(row.path.clone());
            }
            if row.name.to_lowercase().contains(needle) {
                let name = row.path.strip_prefix(root).unwrap_or(&row.path).trim_start_matches(['/', '\\']).to_owned();
                found.push(Row { name, ..row });
                if found.len() >= MAX_FOUND {
                    return Ok(found);
                }
            }
        }
    }
    Ok(found)
}

/// Đường dẫn rỗng là danh sách ổ đĩa.
pub fn read_local(path: &str) -> Listing {
    if path.is_empty() {
        return Ok(drives());
    }
    let entries = fs::read_dir(path).map_err(|e| format!("{path}: {e}"))?;
    let row = |e: fs::DirEntry| {
        let meta = e.metadata().ok()?;
        let modified = meta.modified().ok().and_then(|t| jiff::Timestamp::try_from(t).ok());
        Some(Row {
            name: e.file_name().to_string_lossy().into_owned(),
            path: e.path().display().to_string(),
            dir: meta.is_dir(),
            size: meta.len(),
            modified,
            permissions: String::new(),
        })
    };
    Ok(entries.flatten().filter_map(row).collect())
}

pub fn to_row(e: Entry) -> Row {
    Row { permissions: e.permissions, dir: e.kind == EntryKind::Directory, name: e.name, path: e.path, size: e.size, modified: e.modified }
}

fn menu(ui: &mut Ui, remote: bool, count: usize) -> Option<Menu> {
    let mut chosen = None;
    let mut item = |ui: &mut Ui, enabled: bool, text: &str, value: Menu| {
        if ui.add_enabled(enabled, eframe::egui::Button::new(text).frame(false)).clicked() {
            chosen = Some(value);
        }
    };
    ui.set_min_width(190.0);
    if remote {
        item(ui, true, "Tải về máy tính", Menu::Send);
        item(ui, count == 1, "Xem và sửa  (F4)", Menu::Edit);
        item(ui, count == 1, "Đổi tên  (F2)", Menu::Rename);
        item(ui, true, "Tạo thư mục", Menu::MakeDir);
        item(ui, true, "Tạo tệp rỗng", Menu::MakeFile);
        item(ui, true, "Tính dung lượng", Menu::Size);
        item(ui, true, "Phân quyền (chmod)…", Menu::Mode);
        item(ui, true, "Chép đường dẫn", Menu::CopyPath);
        ui.separator();
        item(ui, true, "Xoá  (Delete)", Menu::Delete);
    } else {
        item(ui, true, "Chép lên PS5", Menu::Send);
        item(ui, true, "Chép đường dẫn", Menu::CopyPath);
        item(ui, count == 1, "Mở trong Explorer", Menu::Reveal);
    }
    chosen
}

#[cfg(test)]
mod tests {
    use studio_core::net::ftp;

    use super::*;

    fn side(n: usize) -> Side {
        let mut side = Side::default();
        side.show(
            "/data".into(),
            Ok((0..n).map(|i| Row { name: format!("{i}"), path: format!("/data/{i}"), dir: false, size: 1, modified: None, permissions: String::new() }).collect()),
        );
        side
    }

    #[test]
    fn clicks_select_like_explorer() {
        let mut s = side(9);
        s.click(2, false, false);
        s.click(5, false, true);
        assert_eq!(s.picked.iter().copied().collect::<Vec<_>>(), [2, 3, 4, 5]);
        s.click(3, true, false);
        assert_eq!(s.picked.iter().copied().collect::<Vec<_>>(), [2, 4, 5]);
        s.click(7, false, false);
        assert_eq!(s.picked().len(), 1);
    }

    #[test]
    fn search_goes_into_subfolders() {
        let row = |path: &str, dir| Row { name: ftp::file_name(path).into(), path: path.into(), dir, size: 1, modified: None, permissions: String::new() };
        let list = |path: &str| match path {
            "/data" => Ok(vec![row("/data/a", true), row("/data/SAVE.bin", false), row("/data/cam", true)]),
            "/data/a" => Ok(vec![row("/data/a/save1", true), row("/data/a/khac", false)]),
            "/data/a/save1" => Ok(Vec::new()),
            _ => Err("cấm".to_owned()),
        };
        let mut found: Vec<_> = search("/data", "save", &CancelToken::new(), list).expect("tìm").into_iter().map(|r| r.name).collect();
        found.sort();
        assert_eq!(found, ["SAVE.bin", "a/save1"]);
        assert!(search("/khac", "x", &CancelToken::new(), list).is_err());
    }

    #[test]
    fn rereading_the_folder_keeps_what_is_picked() {
        let mut s = side(4);
        s.click(1, false, false);
        s.click(3, true, false);
        let left = s.rows.iter().filter(|r| r.name != "1" && r.name != "0").cloned().collect();
        s.show("/data".into(), Ok(left));
        assert_eq!(s.picked().iter().map(|r| r.name.as_str()).collect::<Vec<_>>(), ["3"]);
        let rows = s.rows.clone();
        s.show("/khac".into(), Ok(rows));
        assert!(s.picked.is_empty(), "sang thư mục khác thì bỏ chọn");
    }

    #[test]
    fn failed_listing_keeps_the_old_folder() {
        let mut s = side(3);
        s.show("/khong-co".into(), Err("hỏng".into()));
        assert_eq!((s.path.as_str(), s.rows.len(), s.error.as_deref()), ("/data", 3, Some("hỏng")));
    }

    #[test]
    fn comparing_colours_only_real_differences() {
        let at = |s: i64| jiff::Timestamp::from_second(s).ok();
        let row = |name: &str, dir, size, when: i64| Row { name: name.into(), path: name.into(), dir, size, modified: at(when), permissions: String::new() };
        let (mut a, mut b) = (Side::default(), Side::default());
        a.show(
            "D:\\g".into(),
            Ok(vec![row("bằng", false, 5, 100), row("cỡ", false, 5, 100), row("GIỜ", false, 5, 200), row("riêng", false, 1, 1), row("thư mục", true, 0, 9), row("x", true, 0, 0)]),
        );
        b.show(
            "/g".into(),
            Ok(vec![row("bằng", false, 5, 102), row("cỡ", false, 6, 100), row("giờ", false, 5, 150), row("thư mục", true, 0, 1), row("x", false, 0, 0), row("mới", true, 0, 0)]),
        );
        compare(&mut a, &mut b);
        let marks = |s: &Side| s.rows.iter().zip(&s.marks).filter(|(_, m)| **m != Mark::Same).map(|(r, m)| (r.name.clone(), *m)).collect::<Vec<_>>();
        assert_eq!(marks(&a), [("x".to_owned(), Mark::Differs), ("cỡ".into(), Mark::Differs), ("GIỜ".into(), Mark::Newer), ("riêng".into(), Mark::Only)]);
        assert_eq!(marks(&b), [("mới".to_owned(), Mark::Only), ("cỡ".into(), Mark::Differs), ("x".into(), Mark::Differs)]);
        a.show("D:\\khac".into(), Ok(Vec::new()));
        assert!(a.marks.is_empty(), "thư mục khác thì phải so lại");
    }
}
