//! `garlic-savemgr` trên PS5 (HTTP, cổng 8082): mở save mã hoá, mã hoá lại, chép vào máy.
//!
//! Save PS5 có phần PARAMS mang HMAC mà chỉ máy tạo được. Vì vậy luôn mượn `param.sfo` của một save thật cùng game do đúng
//! user đích tạo ra, chỉ đổi tên ô và dung lượng; không bao giờ tự bịa. Save thật trên máy chỉ được đọc bản sao.

use std::{collections::BTreeMap, fs, path::PathBuf, time::Duration};

use serde_json::{Value, json};
use sha2::{Digest as _, Sha256};

use super::{
    Options,
    files::{self, Files, geometry, is_ps5_image, is_ps5_title, param_of, same_name, set_param, slot_of, unzip},
    sfo::SaveSfo,
};
use crate::{
    Error, Result,
    bytes::{u32_at, u64_at},
    error::IoContext as _,
    job::{CancelToken, JobCtx, Progress},
    net::http::{Client, escape},
    text::{group_digits, hex_lower},
};

const BLOCK: u64 = 65536;
const KEYSTONE: &str = "sce_sys/keystone";
/// Bản garlic cũ ghi sai chủ của PS5PARAM.
const PARAM_VERSION: &str = "1";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct User {
    pub id: u32,
    pub name: String,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RemoteSave {
    pub user: String,
    pub title_id: String,
    /// `sdimg_…`
    pub name: String,
    /// `ps5` hoặc `ps4`.
    pub kind: String,
    pub backup: bool,
}

pub(super) struct Garlic<'a> {
    pub host: &'a str,
    pub port: u16,
    pub ctx: JobCtx<'a>,
}

struct Native {
    sfo: SaveSfo,
    image: Vec<u8>,
    keystone: Vec<u8>,
}

/// Tháo save đang mở khi xong việc, kể cả khi lỗi hoặc bị huỷ.
struct Session<'a>(&'a Garlic<'a>);

impl Drop for Session<'_> {
    fn drop(&mut self) {
        self.0.unmount();
    }
}

impl Garlic<'_> {
    fn http(&self) -> Client<'_> {
        Client { host: self.host, port: self.port, cancel: self.ctx.cancel }
    }

    fn raw(&self, target: &str, seconds: u64) -> Result<Vec<u8>> {
        self.http().get(target, Duration::from_secs(seconds))
    }

    fn get(&self, target: &str, seconds: u64) -> Result<Value> {
        parse(&self.raw(target, seconds)?)
    }

    fn post(&self, target: &str, body: &[u8], seconds: u64) -> Result<Value> {
        let total = body.len() as u64;
        let sent = |done: usize| {
            let done = done as u64;
            #[expect(clippy::cast_precision_loss, reason = "chỉ để hiện phần trăm")]
            let percent = done as f64 * 100.0 / total.max(1) as f64;
            (self.ctx.on_progress)(Progress { percent, bytes_per_second: 0.0, detail: "Đang gửi lên PS5".to_owned(), done, total, packed_in: 0, packed_out: 0 });
        };
        parse(&self.http().post(target, body, Duration::from_secs(seconds), &sent)?)
    }

    pub(super) fn ping(&self) -> bool {
        self.get("/api/status", 4).is_ok_and(|s| s.get("mounted").is_some())
    }

    /// Không báo lỗi: chỉ là dọn dẹp, và phải chạy được cả sau khi người dùng bấm huỷ.
    fn unmount(&self) {
        let cancel = CancelToken::new();
        let http = Client { cancel: &cancel, ..self.http() };
        let mounted = http.get("/api/status", Duration::from_secs(8)).and_then(|b| parse(&b)).is_ok_and(|s| truthy(s.get("mounted")));
        if mounted {
            let _ = http.get("/api/unmount", Duration::from_secs(30));
        }
    }

    fn mount(&self, image: &[u8]) -> Result<()> {
        self.unmount();
        let result = self.post("/api/decrypt_upload", image, 600)?;
        if truthy(result.get("ok")) { Ok(()) } else { Err(Error::invalid("PS5 không mở được bản sao của save.")) }
    }

    fn mounted_files(&self) -> Result<Files> {
        unzip(&self.raw("/api/download", 600)?)
    }

    fn rows(&self) -> Result<Vec<Value>> {
        Ok(self.get("/api/saves", 30)?.get("saves").and_then(Value::as_array).cloned().unwrap_or_default())
    }

    fn download(&self, index: usize) -> Result<Vec<u8>> {
        self.raw(&format!("/api/download_raw?idx={index}"), 300)
    }

    fn find(&self, user: u32, title: &str, name: &str) -> Result<Option<(usize, Value)>> {
        let is = |r: &Value| same_name(&text(r, "uid"), &format!("{user:08x}")) && text(r, "title_id") == title && text(r, "save_name") == name;
        Ok(self.rows()?.into_iter().enumerate().find(|(_, r)| is(r)))
    }

    pub(super) fn users(&self) -> Result<Vec<User>> {
        let node = self.get("/api/users", 8)?;
        let list = node.get("users").unwrap_or(&node).as_array().cloned().unwrap_or_default();
        let users: Vec<_> = list
            .iter()
            .filter_map(|u| {
                let id = ["id", "uid", "user_id"].iter().find_map(|k| u.get(k))?;
                let id = match id {
                    #[expect(clippy::cast_possible_truncation, clippy::cast_sign_loss, reason = "garlic có thể in USER ID dạng số âm 32 bit")]
                    Value::Number(n) => n.as_i64()? as u32,
                    other => super::parse_user(other.as_str()?)?,
                };
                let name = [text(u, "name"), text(u, "username")].into_iter().map(|n| n.trim().to_owned()).find(|n| !n.is_empty());
                Some(User { id, name: name.unwrap_or_else(|| "User".to_owned()) })
            })
            .collect();
        if users.is_empty() { Err(Error::invalid("Garlic không trả về user nào.")) } else { Ok(users) }
    }

    pub(super) fn saves(&self) -> Result<Vec<RemoteSave>> {
        let save =
            |r: &Value| RemoteSave { user: text(r, "uid"), title_id: text(r, "title_id"), name: text(r, "save_name"), kind: text(r, "type"), backup: truthy(r.get("backup")) };
        Ok(self.rows()?.iter().map(save).collect())
    }

    /// `param.sfo` và keystone thật của game, do đúng user đích tạo ra.
    fn native(&self, title: &str, slot: &str, o: &Options) -> Result<Native> {
        if o.user == 0 {
            return Err(Error::invalid("Nhập USER ID để lấy thông tin save của đúng user trên PS5."));
        }
        let wanted = format!("sdimg_{slot}");
        let usable =
            |r: &Value| same_name(&text(r, "uid"), &o.user_hex()) && text(r, "title_id") == title && !truthy(r.get("backup")) && !text(r, "save_name").starts_with("sdimg_sce_bu_");
        let mut candidates: Vec<_> = self.rows()?.into_iter().enumerate().filter(|(_, r)| usable(r)).collect();
        candidates.sort_by_key(|(_, r)| text(r, "save_name") != wanted);
        let mut first = None;
        for (index, _) in candidates {
            match self.read_native(index, title, o) {
                Err(e @ (Error::Invalid(_) | Error::Corrupt(_))) => first = first.or(Some(e)),
                other => return other,
            }
        }
        // Có save mà không dùng được thì lý do nằm ở lỗi đầu tiên, không phải ở chỗ thiếu save.
        Err(first.unwrap_or_else(|| Error::invalid(format!("Không có save nào của {title} do user {} tạo. Vào game lưu một lần rồi thử lại.", o.user_hex()))))
    }

    fn read_native(&self, index: usize, title: &str, o: &Options) -> Result<Native> {
        let image = self.download(index)?;
        if !is_ps5_image(&image) {
            return Err(Error::corrupt("Save trên máy không phải ảnh PS5."));
        }
        let _session = Session(self);
        self.mount(&image)?;
        let sfo = SaveSfo::parse(self.raw("/api/download_file?name=sce_sys%2Fparam.sfo", 60)?)?;
        check_native(&sfo, title, o)?;
        let keystone = self.raw("/api/download_file?name=sce_sys%2Fkeystone", 60)?;
        if keystone.len() != 96 {
            return Err(Error::corrupt("Save trên máy thiếu keystone."));
        }
        self.ctx.log(format!("    [OK] Lấy thông tin từ save thật {title}/{}", sfo.text("SAVEDATA_DIRECTORY").unwrap_or_default()));
        Ok(Native { sfo, image, keystone })
    }

    /// Giải mã một ảnh save PS5 và thay `param.sfo` cho user đích. `slot`, `title`: đoán từ đường dẫn.
    pub(super) fn decrypt(&self, image: &[u8], slot: &str, title: Option<String>, o: &Options) -> Result<Files> {
        let mut files = {
            let _session = Session(self);
            self.mount(image)?;
            self.mounted_files()?
        };
        let title = title.or_else(|| param_of(&files).ok()?.text("TITLE_ID")).ok_or_else(|| Error::invalid("Nhập TITLE ID (PPSAxxxxx) của game."))?;
        let native = self.native(&title, slot, o)?;
        same_keystone(&files, &native)?;
        let sfo = native_for_slot(&native, &title, slot, image_blocks(image, None)?, o)?;
        if !files.contains_key("sce_sys/param.sfo") {
            return Err(Error::corrupt("Save giải mã ra thiếu sce_sys/param.sfo."));
        }
        set_param(&mut files, &sfo);
        Ok(files)
    }

    /// Mã hoá lại thành ảnh PS5, mở ra so từng tệp. Chưa chép gì vào save của máy.
    fn rebuild(&self, mut files: Files, source: Option<&[u8]>, o: &Options) -> Result<(Files, Vec<u8>)> {
        if text(&self.get("/api/status", 30)?, "ps5param_version") != PARAM_VERSION {
            return Err(Error::invalid("Bản garlic đang chạy trên PS5 quá cũ. Bấm Nạp ELF rồi thử lại; chưa chép gì vào máy."));
        }
        let input = param_of(&files)?;
        let field = |key: &str| input.text(key).filter(|v| !v.is_empty()).ok_or_else(|| Error::invalid(format!("Save thiếu {key} trong param.sfo.")));
        let (title, slot) = (field("TITLE_ID")?, field("SAVEDATA_DIRECTORY")?);
        let native = self.native(&title, &slot, o)?;
        same_keystone(&files, &native)?;
        let image = source.unwrap_or(&native.image);
        if !is_ps5_image(image) {
            return Err(Error::corrupt("Ảnh nguồn không phải save PS5."));
        }
        let blocks = image_blocks(image, source.is_none().then_some(&native.sfo))?;
        set_param(&mut files, &native_for_slot(&native, &title, &slot, blocks, o)?);

        let _session = Session(self);
        self.mount(image)?;
        for extra in self.mounted_files()?.into_keys().filter(|k| !files.contains_key(k)) {
            self.get(&format!("/api/delete_file?name={}", escape(&extra)), 30)?;
        }
        for (rel, data) in &files {
            let result = self.post(&format!("/api/upload_file?name={}", escape(rel)), data, 300)?;
            if !truthy(result.get("ok")) || text(&result, "size") != data.len().to_string() {
                return Err(Error::corrupt(format!("PS5 nhận thiếu dữ liệu của {rel}.")));
            }
        }
        self.expect_mounted(&files)?;
        let rebuilt = self.raw(&format!("/api/download_new?name={}", escape(&slot)), 600)?;
        same_geometry(image, &rebuilt)?;
        self.mount(&rebuilt)?;
        self.expect_mounted(&files)?;
        self.check_owner()?;
        self.ctx.log(format!("    [OK] Đã mã hoá lại {title}/{slot} ({blocks} khối), mở ra so từng tệp đều đúng"));
        Ok((files, rebuilt))
    }

    fn expect_mounted(&self, files: &Files) -> Result<()> {
        if self.mounted_files()? == *files { Ok(()) } else { Err(Error::corrupt("Mở lại save thì nội dung không khớp bản đã chuẩn bị.")) }
    }

    fn check_owner(&self) -> Result<()> {
        if truthy(self.get("/api/ps5param_check", 30)?.get("ok")) { Ok(()) } else { Err(Error::corrupt("Save chưa đứng tên tài khoản đích.")) }
    }

    /// Chép save vào máy: mã hoá, sao lưu bản đang có về PC, ghi, rồi đọc lại so.
    pub(super) fn import(&self, files: Files, source: Option<&[u8]>, o: &Options) -> Result<()> {
        let (files, image) = self.rebuild(files, source, o)?;
        let sfo = param_of(&files)?;
        let (title, slot) = (sfo.text("TITLE_ID").unwrap_or_default(), sfo.text("SAVEDATA_DIRECTORY").unwrap_or_default());
        let name = format!("sdimg_{slot}");
        self.backup(&title, &name, o)?;
        let _session = Session(self);
        self.mount(&image)?;
        self.get(&format!("/api/import_check?uid={}", o.user_hex()), 30)?;
        let result = self.get(&format!("/api/import_finish?uid={}", o.user_hex()), 300)?;
        if !truthy(result.get("ok")) || !text(&result, "warning").is_empty() {
            return Err(Error::invalid(format!("PS5 chưa xác nhận đã ghi save: {result}")));
        }
        let (index, _) = self.find(o.user, &title, &name)?.ok_or_else(|| Error::invalid("PS5 báo đã ghi nhưng không thấy save ở user đích."))?;
        let installed = self.download(index)?;
        same_geometry(&image, &installed)?;
        self.mount(&installed)?;
        self.expect_mounted(&files)?;
        self.check_owner()?;
        self.ctx.log(format!("    [OK] Đã chép và đọc lại save {title}/{slot}. Vào game thử tải save."));
        Ok(())
    }

    fn backup(&self, title: &str, name: &str, o: &Options) -> Result<()> {
        let Some((index, row)) = self.find(o.user, title, name)? else { return Ok(()) };
        let image = self.download(index)?;
        if !is_ps5_image(&image) {
            return Err(Error::corrupt("Không tải được bản sao lưu của save đang có trên máy; chưa ghi đè gì."));
        }
        let stamp = jiff::Zoned::now().strftime("%Y%m%d_%H%M%S").to_string();
        let dir = files::free_path(|n| o.backups.join(o.user_hex()).join(title).join(format!("{stamp}{n}")));
        fs::create_dir_all(&dir).at(&dir)?;
        let path = dir.join(name);
        fs::write(&path, &image).at(&path)?;
        let about = json!({ "user_id": o.user_hex(), "title_id": title, "save_name": name, "sha256": hex_lower(&Sha256::digest(&image)), "save_entry": row });
        let about_path = dir.join("metadata.json");
        fs::write(&about_path, about.to_string()).at(&about_path)?;
        self.ctx.log(format!("    [OK] Đã sao lưu save đang có trên máy: {}", path.display()));
        Ok(())
    }

    /// Lấy save của user khác trên cùng máy, ký lại rồi chép cho user đích. Save nguồn không đổi.
    pub(super) fn transfer(&self, source: &RemoteSave, o: &Options) -> Result<()> {
        let user = super::parse_user(&source.user).ok_or_else(|| Error::invalid("USER ID của save nguồn không đúng."))?;
        let (index, _) = self
            .find(user, &source.title_id, &source.name)?
            .ok_or_else(|| Error::invalid(format!("Không còn thấy save {}/{} của user {}.", source.title_id, source.name, source.user)))?;
        self.ctx.log(format!("[*] Lấy save {}/{} từ user {}", source.title_id, source.name, source.user));
        // Mở bản sao chứ không mở save gốc: máy gắn save lên là ghi lại vài khối của nó. Ảnh nguồn cũng giữ đúng dung lượng
        // khi user đích chưa có ô này.
        let image = self.download(index)?;
        let files = {
            let _session = Session(self);
            self.mount(&image)?;
            self.mounted_files()?
        };
        self.import(files, Some(&image), o)?;
        self.ctx.log(format!("[OK] Đã chuyển {}/{}: {} → {}", source.title_id, source.name, source.user, o.user_hex()));
        Ok(())
    }

    /// Save PS4 còn mã hoá. Trả về tệp zip đã ghi, hoặc `None` khi chép thẳng vào máy.
    pub(super) fn ps4(&self, image: &std::path::Path, key: &std::path::Path, out: &std::path::Path, o: &Options) -> Result<Option<PathBuf>> {
        let _session = Session(self);
        self.unmount();
        let data = fs::read(image).at(image)?;
        self.post("/api/upload_key", &fs::read(key).at(key)?, 30)?;
        if o.install {
            if o.user == 0 {
                return Err(Error::invalid("Cần USER ID (8 ký tự hex) để chép save PS4 vào máy."));
            }
            let info = self.post(&format!("/api/import_encrypted?uid={}&ps4=1", o.user_hex()), &data, 300)?;
            self.ctx.log(format!("    [*] {} / {}: tài khoản {} → {}", text(&info, "title_id"), text(&info, "dir_name"), text(&info, "save_aid"), text(&info, "user_aid")));
            let done = self.get(&format!("/api/import_finish?uid={}", o.user_hex()), 180)?;
            self.ctx.log(format!("    [OK] Đã resign và chép vào máy: {} / {}", text(&done, "title_id"), text(&done, "dir_name")));
            return Ok(None);
        }
        self.post(&format!("/api/resign?aid={}&ps4=1", o.account_hex()), &data, 300)?;
        let stem = format!("{}_resigned", image.file_name().unwrap_or_default().to_string_lossy());
        let zip = self.raw(&format!("/api/resign_download?name={}&ps4=1", escape(&stem)), 180)?;
        let path = out.join(format!("{stem}.zip"));
        fs::write(&path, &zip).at(&path)?;
        self.ctx.log(format!("    [OK] {} ({} byte)", path.display(), group_digits(zip.len() as u64)));
        Ok(Some(path))
    }
}

/// Tên ô và mã game đoán từ đường dẫn của ảnh.
pub(super) fn hints(image: &std::path::Path, o: &Options) -> (String, Option<String>) {
    (slot_of(image), o.title.clone().filter(|t| is_ps5_title(t)).or_else(|| files::title_from_path(image)))
}

fn parse(body: &[u8]) -> Result<Value> {
    let Ok(node) = serde_json::from_slice::<Value>(body) else {
        return Ok(Value::String(String::from_utf8_lossy(body).into_owned()));
    };
    if truthy(node.get("error")) { Err(Error::invalid(format!("PS5 báo lỗi: {}", text(&node, "error")))) } else { Ok(node) }
}

fn truthy(node: Option<&Value>) -> bool {
    match node {
        None | Some(Value::Null) => false,
        Some(Value::Bool(b)) => *b,
        Some(Value::Number(n)) => n.as_f64() != Some(0.0),
        Some(Value::String(s)) => !s.is_empty(),
        Some(Value::Array(a)) => !a.is_empty(),
        Some(Value::Object(o)) => !o.is_empty(),
    }
}

fn text(node: &Value, key: &str) -> String {
    match node.get(key) {
        None | Some(Value::Null) => String::new(),
        Some(Value::String(s)) => s.clone(),
        Some(other) => other.to_string(),
    }
}

/// Chỉ dùng `param.sfo` có đúng cấu trúc mà garlic biết sửa, của đúng game và đúng user.
fn check_native(sfo: &SaveSfo, title: &str, o: &Options) -> Result<()> {
    let bad = |why: &str| Err(Error::corrupt(format!("param.sfo trên máy không dùng được: {why}.")));
    if !sfo.is_ps5() || sfo.text("FORMAT").as_deref() != Some("ppr") || sfo.text("TITLE_ID").as_deref() != Some(title) {
        return bad("không phải save PS5 của game này");
    }
    let Some(params) = sfo.data("PARAMS").filter(|p| p.len() >= 1024) else { return bad("thiếu PARAMS") };
    if sfo.offset("PARAMS") != Some(0x65C) || sfo.offset("ACCOUNT_ID") != Some(0x1B8) {
        return bad("bố cục lạ");
    }
    if params[8..40].iter().all(|b| *b == 0) {
        return bad("thiếu HMAC");
    }
    let name = |at: usize| String::from_utf8_lossy(params[at..at + 16].split(|b| *b == 0).next().unwrap_or_default()).into_owned();
    // Mã của bản game đã ghi save; bản khác vùng dùng chung kho save thì khác TITLE_ID (Stellar Blade: PPSA13197 / PPSA13198).
    if !is_ps5_title(&name(0x2C)) || !is_ps5_title(&name(0x3C)) {
        return bad("mã game trong PARAMS sai");
    }
    if o.user != 0 && u32_at(params, 4) != o.user {
        return bad("không phải của user đích");
    }
    if sfo.account() != Some(o.account) {
        let real = sfo.account().map(|a| format!(" (save trên máy ghi {a:016x})")).unwrap_or_default();
        return Err(Error::invalid(format!("ACCOUNT ID đã nhập không khớp tài khoản của user {} trên máy{real}.", o.user_hex())));
    }
    if sfo.data("SAVEDATA_REVISION").is_none_or(|r| r.len() < 16 || r[..16].iter().all(|b| *b == 0)) || sfo.data("SAVEDATA_BLOCKS").is_none_or(|b| b.len() < 8) {
        return bad("thiếu số phiên bản hoặc dung lượng");
    }
    Ok(())
}

fn native_for_slot(native: &Native, title: &str, slot: &str, blocks: u64, o: &Options) -> Result<SaveSfo> {
    if slot.trim().is_empty() || slot.contains(['/', '\\']) || matches!(slot, "." | "..") || blocks == 0 {
        return Err(Error::invalid("Tên hoặc dung lượng của save không hợp lệ."));
    }
    let mut sfo = native.sfo.clone();
    sfo.set_text("SAVEDATA_DIRECTORY", slot)?;
    sfo.set_u64("SAVEDATA_BLOCKS", blocks)?;
    check_native(&sfo, title, o)?;
    Ok(sfo)
}

fn same_keystone(files: &Files, native: &Native) -> Result<()> {
    match files.get(KEYSTONE) {
        Some(k) if *k == native.keystone => Ok(()),
        Some(_) => Err(Error::invalid("Save này không phải của game đang có trên máy (keystone khác nhau).")),
        None => Err(Error::invalid("Save nguồn thiếu sce_sys/keystone.")),
    }
}

/// Dung lượng save tính bằng khối 64 KiB. Ảnh nén thì cỡ tệp không nói lên gì, phải lấy từ `param.sfo`.
fn image_blocks(image: &[u8], sfo: Option<&SaveSfo>) -> Result<u64> {
    if let Some((flags, blocks)) = geometry(image)
        && flags & 0x18000 == 0x10000
        && blocks > 0
        && blocks.checked_mul(BLOCK) == Some(image.len() as u64)
    {
        return Ok(blocks);
    }
    let saved = sfo.and_then(|s| s.data("SAVEDATA_BLOCKS")).filter(|b| b.len() >= 8).map(|b| u64_at(b, 0));
    saved.ok_or_else(|| Error::invalid("Không xác định được dung lượng của save này."))
}

fn same_geometry(before: &[u8], after: &[u8]) -> Result<()> {
    let fixed = geometry(before).is_some_and(|(flags, _)| flags & 0x18000 == 0x10000);
    if is_ps5_image(after) && geometry(before) == geometry(after) && (!fixed || before.len() == after.len()) {
        Ok(())
    } else {
        Err(Error::corrupt("Ảnh save sau khi mã hoá lại có cấu trúc khác bản gốc."))
    }
}

/// Tên user theo USER ID, để hiện trong danh sách.
#[must_use]
pub fn names(users: &[User]) -> BTreeMap<String, String> {
    users.iter().map(|u| (format!("{:08x}", u.id), u.name.clone())).collect()
}
