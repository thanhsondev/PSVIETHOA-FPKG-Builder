//! Tìm các FPKG PS5 đã cài trên máy, qua FTP. Chỉ đọc.

use std::{
    collections::VecDeque,
    io::Cursor,
    sync::{
        Mutex, PoisonError,
        atomic::{AtomicUsize, Ordering},
    },
    thread,
};

use serde_json::Value;

use crate::{
    Error, Result,
    job::CancelToken,
    net::ftp::{Client, Entry, EntryKind, Server},
    text::fold_case,
};

const MIN_PACKAGE: u64 = 64 << 10;
const PS4_MAGIC: &[u8] = b"\x7FCNT";

#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct Game {
    pub title_id: String,
    pub title: String,
    pub version: String,
    pub content_id: String,
    /// "Bộ nhớ trong", "ext1", "usb0"…
    pub location: String,
    pub folder: String,
    pub package: String,
    pub package_size: u64,
    /// Tên file .pkg lúc cài.
    pub original_name: String,
    /// `false` = gói bán lẻ, có mã hoá: xem được thông tin, không trích được.
    pub is_fake: bool,
    pub icon: Option<String>,
}

impl Game {
    #[must_use]
    pub fn display_title(&self) -> &str {
        [&self.title, &self.original_name, &self.title_id].into_iter().find(|t| !t.is_empty()).map_or("", String::as_str)
    }
}

struct Candidate {
    folder: String,
    title_id: String,
    location: String,
}

/// Game cài ở hai nơi thì có hai mục. `log` nhận cả tiến độ lẫn những thư mục không đọc được.
pub fn scan(server: &Server, workers: usize, cancel: &CancelToken, log: &(dyn Fn(&str) + Sync)) -> Result<Vec<Game>> {
    let mut client = Client::connect(server.clone(), cancel, None)?;
    let candidates = candidates(&mut client, cancel)?;
    drop(client);
    let total = candidates.len();
    log(&format!("Kiểm {total} thư mục game…"));
    let (queue, found, checked) = (Mutex::new(VecDeque::from(candidates)), Mutex::new(Vec::new()), AtomicUsize::new(0));
    thread::scope(|scope| {
        for _ in 0..workers.clamp(1, 8).min(total) {
            scope.spawn(|| {
                let mut client = None;
                while !cancel.is_cancelled() {
                    let Some(c) = queue.lock().unwrap_or_else(PoisonError::into_inner).pop_front() else { break };
                    let result = probe_with(&mut client, server, &c, cancel);
                    let n = checked.fetch_add(1, Ordering::Relaxed) + 1;
                    match result {
                        Ok(Some(game)) => {
                            log(&format!("{n}/{total} {}", game.display_title()));
                            found.lock().unwrap_or_else(PoisonError::into_inner).push(game);
                        }
                        Ok(None) => {}
                        Err(e) => log(&format!("Không đọc được {}: {e}", c.folder)),
                    }
                }
            });
        }
    });
    cancel.check()?;
    let mut games = found.into_inner().unwrap_or_else(PoisonError::into_inner);
    games.sort_by_cached_key(|g| (fold_case(g.display_title()), g.folder.clone()));
    Ok(games)
}

fn candidates(client: &mut Client, cancel: &CancelToken) -> Result<Vec<Candidate>> {
    let mut roots = vec![("/user/app".to_owned(), "Bộ nhớ trong".to_owned())];
    let drives = refused_is_empty(client.list("/mnt"))?;
    for name in drives.into_iter().filter(|e| e.kind != EntryKind::File).map(|e| e.name) {
        let lower = name.to_ascii_lowercase();
        if lower.starts_with("ext") || lower.starts_with("usb") {
            roots.push((format!("/mnt/{name}/user/app"), name));
        }
    }
    let mut out = Vec::new();
    for (root, location) in roots {
        cancel.check()?;
        for e in refused_is_empty(client.list(&root))? {
            if e.kind != EntryKind::File && is_title_id(&e.name) {
                out.push(Candidate { title_id: e.name.to_ascii_uppercase(), folder: e.path, location: location.clone() });
            }
        }
    }
    Ok(out)
}

/// Thư mục không có hoặc không cho xem thì coi như rỗng; đứt mạng thì vẫn là lỗi.
fn refused_is_empty(list: Result<Vec<Entry>>) -> Result<Vec<Entry>> {
    match list {
        Err(Error::Ftp { code: 500.., .. }) => Ok(Vec::new()),
        other => other,
    }
}

/// PPSA01234 / CUSA01234; NPXS là ứng dụng hệ thống.
fn is_title_id(name: &str) -> bool {
    let b = name.as_bytes();
    b.len() == 9 && b[..4].iter().all(u8::is_ascii_alphabetic) && b[4..].iter().all(u8::is_ascii_digit) && !b[..4].eq_ignore_ascii_case(b"NPXS")
}

fn probe_with(client: &mut Option<Client>, server: &Server, c: &Candidate, cancel: &CancelToken) -> Result<Option<Game>> {
    let mut open = match client.take() {
        Some(open) => open,
        None => Client::connect(server.clone(), cancel, None)?,
    };
    let (game, reusable) = probe(&mut open, c)?;
    *client = reusable.then_some(open);
    Ok(game)
}

fn probe(client: &mut Client, c: &Candidate) -> Result<(Option<Game>, bool)> {
    let entries = client.list(&c.folder)?;
    let find = |name: &str| entries.iter().find(|e| e.name.eq_ignore_ascii_case(name));
    // Game chạy từ bản dump chỉ có sce_sys và icon, không có gói để đọc.
    let Some(package) = find("app.pkg").filter(|e| e.kind != EntryKind::Directory && e.size >= MIN_PACKAGE) else { return Ok((None, true)) };
    let mut game = Game {
        title_id: c.title_id.clone(),
        location: c.location.clone(),
        folder: c.folder.clone(),
        package: package.path.clone(),
        package_size: package.size,
        is_fake: true,
        ..Game::default()
    };
    if let Some(json) = find("app.json").and_then(|e| read_json(client, &e.path).transpose()).transpose()? {
        if let Some(url) = json.pointer("/pieces/0/url").and_then(Value::as_str) {
            url.rsplit(['/', '\\']).next().unwrap_or_default().clone_into(&mut game.original_name);
        }
        game.is_fake = json.get("fake").and_then(Value::as_bool).unwrap_or(true);
    }
    let meta = format!("/user/appmeta/{}", c.title_id);
    let mut param = read_json(client, &format!("{meta}/param.json"))?;
    if param.is_none() && find("sce_sys").is_some() {
        param = read_json(client, &format!("{}/sce_sys/param.json", c.folder))?;
    }
    if let Some(param) = param {
        apply_param(&param, &mut game);
    }
    let icon = format!("{meta}/icon0.png");
    game.icon = if client.size(&icon)?.is_some_and(|n| n > 0) { Some(icon) } else { find("icon0.png").map(|e| e.path.clone()) };
    // Để sau cùng: cắt ngang gói có thể làm hỏng kết nối.
    let mut magic = Vec::new();
    let reusable = client.download_range(&package.path, 0, PS4_MAGIC.len() as u64, |part| {
        magic.extend_from_slice(part);
        Ok(())
    })?;
    Ok(((magic != PS4_MAGIC).then_some(game), reusable))
}

/// Tên một game đã cài; rỗng nếu máy không còn thông tin.
pub(super) fn title(client: &mut Client, title_id: &str) -> Result<String> {
    let mut game = Game::default();
    if let Some(param) = read_json(client, &format!("/user/appmeta/{title_id}/param.json"))? {
        apply_param(&param, &mut game);
    }
    Ok(game.title)
}

/// `None` nếu không có file hoặc nội dung không phải JSON.
fn read_json(client: &mut Client, path: &str) -> Result<Option<Value>> {
    let mut data = Cursor::new(Vec::new());
    match client.download(path, &mut data, 0, |_| ()) {
        Ok(_) => Ok(serde_json::from_slice(data.get_ref().strip_prefix(b"\xEF\xBB\xBF").unwrap_or(data.get_ref())).ok()),
        Err(Error::Ftp { code: 500.., .. }) => Ok(None),
        Err(e) => Err(e),
    }
}

/// Tên tiếng Anh trước cho dễ đọc, không có thì theo ngôn ngữ mặc định. `01.103.000` → `01.103`.
fn apply_param(param: &Value, game: &mut Game) {
    let text = |v: Option<&Value>| v.and_then(Value::as_str).map(str::trim).filter(|s| !s.is_empty()).map(str::to_owned);
    if let Some(names) = param.get("localizedParameters") {
        let default = names.get("defaultLanguage").and_then(Value::as_str);
        let title = ["en-US", "en-GB"].into_iter().chain(default).find_map(|lang| text(names.get(lang).and_then(|l| l.get("titleName"))));
        game.title = title.unwrap_or_default();
    }
    if let Some(version) = text(param.get("contentVersion")) {
        game.version = version.split('.').take(2).collect::<Vec<_>>().join(".");
    }
    game.content_id = text(param.get("contentId")).unwrap_or_default();
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_games_look_like_games() {
        assert!(is_title_id("PPSA01234") && is_title_id("cusa01234"));
        for bad in ["NPXS40000", "PPSA0123", "PPSA012345", "PPSA0123x", "Việt1234"] {
            assert!(!is_title_id(bad), "{bad}");
        }
    }

    #[test]
    fn title_prefers_english_then_the_default_language() {
        let read = |json: &str| {
            let mut game = Game { title_id: "PPSA00001".to_owned(), ..Game::default() };
            apply_param(&serde_json::from_str(json).expect("json"), &mut game);
            game
        };
        let g = read(
            r#"{"contentVersion":"01.103.000","contentId":"EP1","localizedParameters":{"defaultLanguage":"ja-JP","ja-JP":{"titleName":"ゲーム"},"en-GB":{"titleName":" Game "}}}"#,
        );
        assert_eq!((g.title.as_str(), g.version.as_str(), g.content_id.as_str()), ("Game", "01.103", "EP1"));
        assert_eq!(read(r#"{"localizedParameters":{"defaultLanguage":"ja-JP","ja-JP":{"titleName":"ゲーム"}}}"#).title, "ゲーム");
        assert_eq!(read("{}").display_title(), "PPSA00001");
    }
}
