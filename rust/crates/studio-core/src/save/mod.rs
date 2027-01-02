//! Đổi chủ (resign) save PS4 / PS5, và chép save vào máy.
//!
//! Save đã giải mã thì sửa `param.sfo` ngay trên PC, có bản `.bak`. Save còn mã hoá phải nhờ máy PS5 mở giúp.

mod daemon;
mod files;
mod garlic;
mod sfo;

use std::{
    env, fs,
    path::{Path, PathBuf},
    time::Duration,
};

use self::{
    files::{Files, discover, free_path, has_primary, is_param, read_folder, save_root, unpack_user_zip, write_folder, zip_files, zip_folder},
    garlic::Garlic,
};
pub use self::{
    files::{Kind, classify, key_of, needs_console},
    garlic::{RemoteSave, User, names},
    sfo::SaveSfo,
};
use crate::{Error, Result, error::IoContext as _, fsutil::write_atomic, job::JobCtx, net::Link, text::group_digits};

pub const GARLIC_PORT: u16 = 8082;
pub const ELF_LOADER_PORT: u16 = 9021;

#[derive(Debug, Clone)]
pub struct Options {
    /// PSN Account ID của người nhận save.
    pub account: u64,
    /// User trên máy; 0 khi chưa nhập.
    pub user: u32,
    pub host: String,
    /// Bằng `garlic_port` thì dùng garlic, khác thì là trình giải mã nhị phân đời cũ.
    pub port: u16,
    pub garlic_port: u16,
    /// Chép kết quả vào máy.
    pub install: bool,
    pub title: Option<String>,
    /// Nơi giữ bản sao lưu của save trên máy trước khi ghi đè.
    pub backups: PathBuf,
}

impl Options {
    #[must_use]
    pub fn new(account: u64, host: &str) -> Self {
        Self { account, user: 0, host: host.to_owned(), port: GARLIC_PORT, garlic_port: GARLIC_PORT, install: false, title: None, backups: backup_root() }
    }

    fn account_hex(&self) -> String {
        format!("{:016x}", self.account)
    }

    fn user_hex(&self) -> String {
        format!("{:08x}", self.user)
    }

    fn garlic<'a>(&'a self, ctx: JobCtx<'a>) -> Garlic<'a> {
        Garlic { host: &self.host, port: self.garlic_port, ctx }
    }
}

fn backup_root() -> PathBuf {
    let local = || env::var_os("LOCALAPPDATA").map_or_else(env::temp_dir, PathBuf::from).join(r"PSVIETHOA\PKGStudio\SaveBackups");
    env::var_os("PSVIETHOA_SAVE_BACKUP_ROOT").map_or_else(local, PathBuf::from)
}

fn parse_hex(value: &str, digits: usize) -> Option<u64> {
    let v = value.trim();
    let v = v.strip_prefix("0x").or_else(|| v.strip_prefix("0X")).unwrap_or(v);
    (v.len() == digits && v.bytes().all(|b| b.is_ascii_hexdigit())).then(|| u64::from_str_radix(v, 16).ok()).flatten()
}

/// PSN Account ID: đúng 16 ký tự hex.
#[must_use]
pub fn parse_account(value: &str) -> Option<u64> {
    parse_hex(value, 16)
}

/// USER ID trên máy: đúng 8 ký tự hex.
#[must_use]
pub fn parse_user(value: &str) -> Option<u32> {
    parse_hex(value, 8).and_then(|v| u32::try_from(v).ok())
}

/// `CUSAxxxxx` hoặc `PPSAxxxxx`, viết hoa.
#[must_use]
pub fn parse_title(value: &str) -> Option<String> {
    let v = value.trim().to_ascii_uppercase();
    let digits = v.strip_prefix("CUSA").or_else(|| v.strip_prefix("PPSA"))?;
    (digits.len() == 5 && digits.bytes().all(|b| b.is_ascii_digit())).then_some(v)
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct Count {
    pub ok: usize,
    pub failed: usize,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Backend {
    Garlic,
    Daemon,
}

struct Run<'a> {
    o: &'a Options,
    ctx: JobCtx<'a>,
    /// Đang làm trên bản giải nén tạm của một tệp zip: sửa thẳng, không cần `.bak`.
    unpacked: bool,
}

/// Đổi chủ một mục: ảnh mã hoá, thư mục, `param.sfo` hoặc zip. Một save lỗi không làm dừng các save khác.
///
/// # Errors
/// Chỉ khi người dùng huỷ; lỗi của từng save được ghi vào nhật ký và đếm vào `failed`.
pub fn process(path: &Path, options: &Options, ctx: JobCtx) -> Result<Count> {
    let run = Run { o: options, ctx, unpacked: false };
    let failed = |message: String| {
        ctx.log(format!("[!] {message}"));
        Ok(Count { ok: 0, failed: 1 })
    };
    if !path.exists() {
        return failed(format!("Không tồn tại: {}", path.display()));
    }
    match classify(path) {
        Kind::Ps4Key => {
            ctx.log(format!("    [*] Bỏ qua {}: khoá đi kèm ảnh PS4", path.display()));
            return Ok(Count::default());
        }
        Kind::Zip => match run.zip(path) {
            Err(Error::Cancelled) => return Err(Error::Cancelled),
            Err(e) => return failed(e.to_string()),
            Ok(count) => return Ok(count),
        },
        Kind::Other => return failed(format!("Không phải save PS4 / PS5: {}", path.display())),
        Kind::Folder | Kind::Ps5Image | Kind::Ps4Image | Kind::Param => {}
    }
    match discover(path) {
        Err(e) => failed(e.to_string()),
        Ok(jobs) if jobs.is_empty() => failed(format!("Không thấy save PS4 / PS5 nào trong: {}", path.display())),
        Ok(jobs) => run.jobs(&jobs, if path.is_dir() { path } else { path.parent().unwrap_or(path) }, path.is_dir()),
    }
}

impl Run<'_> {
    fn jobs(&self, jobs: &[(Kind, PathBuf)], out: &Path, scanned: bool) -> Result<Count> {
        let mut count = Count::default();
        // Xét trước khi làm: trong bản giải nén tạm, bản chính sẽ biến thành thư mục.
        let doubled: Vec<_> = jobs.iter().map(|(kind, path)| scanned && *kind == Kind::Ps5Image && has_primary(path)).collect();
        for ((kind, path), doubled) in jobs.iter().zip(doubled) {
            self.ctx.cancel.check()?;
            let result = match kind {
                Kind::Ps5Image if doubled => {
                    self.ctx.log(format!("    [*] Bỏ qua {}: đã có bản chính", path.display()));
                    if self.unpacked { fs::remove_file(path).at(path).map(|()| false) } else { Ok(false) }
                }
                Kind::Ps5Image => self.ps5_image(path).map(|()| true),
                Kind::Ps4Image => self.ps4_image(path, out).map(|()| true),
                _ => self.param(path).map(|()| true),
            };
            match result {
                Ok(done) => count.ok += usize::from(done),
                Err(Error::Cancelled) => return Err(Error::Cancelled),
                Err(e) => {
                    count.failed += 1;
                    self.ctx.log(format!("[!] {}: {e}", path.file_name().unwrap_or_default().to_string_lossy()));
                }
            }
        }
        Ok(count)
    }

    fn zip(&self, path: &Path) -> Result<Count> {
        let dir = path.parent().unwrap_or(path);
        // Cùng ổ với tệp zip, không dồn vào ổ C. Tên bắt đầu bằng dấu chấm nên không bị quét nhầm.
        let temp = tempfile::Builder::new().prefix(".psviethoa-").tempdir_in(dir).at(dir)?;
        self.ctx.log(format!("[*] Giải nén {}…", path.display()));
        for skipped in unpack_user_zip(path, temp.path())? {
            self.ctx.log(format!("[!] Bỏ mục có đường dẫn lạ trong zip: {skipped}"));
        }
        let jobs = discover(temp.path())?;
        if jobs.is_empty() {
            return Err(Error::invalid(format!("Không thấy save PS4 / PS5 nào trong: {}", path.display())));
        }
        let ps5 = jobs.iter().any(|(kind, p)| *kind == Kind::Ps5Image || self.o.install && *kind == Kind::Param && is_ps5_param(p));
        let rest = jobs.iter().any(|(kind, _)| *kind != Kind::Ps4Image);
        let count = Run { unpacked: true, ..*self }.jobs(&jobs, dir, true)?;
        if rest && count.ok > 0 {
            let stem = path.file_stem().unwrap_or_default().to_string_lossy();
            let out = dir.join(format!("{stem}{}_resigned.zip", if ps5 { "_dec" } else { "" }));
            let partial = temp.path().with_extension("zip");
            zip_folder(temp.path(), &partial).and_then(|()| fs::rename(&partial, &out).at(&out)).inspect_err(|_| drop(fs::remove_file(&partial)))?;
            self.ctx.log(format!("[OK] Đã ghi {}", out.display()));
        }
        Ok(count)
    }

    fn param(&self, path: &Path) -> Result<()> {
        let mut sfo = SaveSfo::parse(fs::read(path).at(path)?)?;
        let install = self.o.install && sfo.is_ps5();
        let old = sfo.account();
        sfo.set_account(self.o.account)?;
        // Save PS5 sắp chép vào máy thì mã game phải theo save thật trên máy.
        let title = self.o.title.as_ref().filter(|_| !install);
        if let Some(title) = title {
            sfo.set_text("TITLE_ID", title)?;
        }
        if !self.unpacked {
            let mut backup = path.as_os_str().to_owned();
            backup.push(".bak");
            let backup = PathBuf::from(backup);
            if !backup.exists() {
                fs::copy(path, &backup).at(&backup)?;
            }
        }
        write_atomic(path, sfo.bytes())?;
        let title = title.map(|t| format!(", TITLE_ID {t}")).unwrap_or_default();
        self.ctx.log(format!("    [OK] {}: ACCOUNT_ID {:016x} → {:016x}{title}", path.display(), old.unwrap_or_default(), self.o.account));
        if install { self.install(read_folder(save_root(path)?)?, None) } else { Ok(()) }
    }

    fn ps5_image(&self, path: &Path) -> Result<()> {
        let image = fs::read(path).at(path)?;
        let name = path.file_name().unwrap_or_default().to_string_lossy().into_owned();
        self.ctx.log(format!("    [*] {name} ({} byte): nhờ PS5 giải mã…", group_digits(image.len() as u64)));
        let files = match self.backend()? {
            Backend::Garlic => {
                let (slot, title) = garlic::hints(path, self.o);
                self.o.garlic(self.ctx).decrypt(&image, &slot, title, self.o)?
            }
            Backend::Daemon => daemon::decrypt(self.o, &image, self.ctx.cancel)?,
        };
        if self.unpacked {
            fs::remove_file(path).at(path)?;
            write_folder(path, &files)?;
        } else {
            let zip = path.with_file_name(format!("{name}_dec_resigned.zip"));
            write_atomic(&zip, &zip_files(&files, "save/", true)?)?;
            let folder = free_path(|n| path.with_file_name(format!("{name}{n}_dec"))).join(&name);
            write_folder(&folder, &files)?;
            self.ctx.log(format!("    [OK] Đã giải mã: {} và {}", folder.display(), zip.display()));
        }
        if self.o.install { self.install(files, Some(&image)) } else { Ok(()) }
    }

    fn ps4_image(&self, path: &Path, out: &Path) -> Result<()> {
        let key = key_of(path).ok_or_else(|| Error::invalid("Thiếu tệp khoá .bin đi kèm ảnh save PS4."))?;
        let garlic = self.o.garlic(self.ctx);
        if !garlic.ping() {
            return Err(no_garlic(self.o));
        }
        garlic.ps4(path, &key, out, self.o)?;
        if self.unpacked {
            [path, &key].into_iter().try_for_each(|p| fs::remove_file(p).at(p))?;
        }
        Ok(())
    }

    fn install(&self, files: Files, source: Option<&[u8]>) -> Result<()> {
        match self.backend()? {
            Backend::Garlic => self.o.garlic(self.ctx).import(files, source, self.o),
            Backend::Daemon => daemon::install(self.o, &files, self.ctx.cancel).map(|message| self.ctx.log(format!("    [OK] {message}"))),
        }
    }

    /// Cổng tự chọn luôn là trình giải mã đời cũ; không hỏi thăm trước vì mỗi lần hỏi tốn một lượt của nó.
    fn backend(&self) -> Result<Backend> {
        if self.o.port != self.o.garlic_port {
            return Ok(Backend::Daemon);
        }
        if self.o.garlic(self.ctx).ping() {
            return Ok(Backend::Garlic);
        }
        self.ctx.cancel.check()?;
        Err(no_garlic(self.o))
    }
}

fn no_garlic(o: &Options) -> Error {
    Error::invalid(format!("Không thấy garlic-savemgr ở {}:{}. Bấm Nạp ELF rồi thử lại.", o.host, o.garlic_port))
}

fn is_ps5_param(path: &Path) -> bool {
    is_param(path) && fs::read(path).ok().and_then(|raw| SaveSfo::parse(raw).ok()).is_some_and(|s| s.is_ps5())
}

/// Dịch vụ nào đang chạy trên máy, để hiện khi bấm Kiểm tra kết nối.
///
/// # Errors
/// Không có dịch vụ nào trả lời.
pub fn ping(options: &Options, ctx: JobCtx) -> Result<String> {
    if options.port == options.garlic_port {
        return if options.garlic(ctx).ping() { Ok("garlic-savemgr".to_owned()) } else { Err(no_garlic(options)) };
    }
    daemon::ping(options, ctx.cancel)
}

/// # Errors
/// Máy không trả lời, hoặc garlic chưa chạy.
pub fn users(options: &Options, ctx: JobCtx) -> Result<Vec<User>> {
    options.garlic(ctx).users()
}

/// # Errors
/// Máy không trả lời, hoặc garlic chưa chạy.
pub fn remote_saves(options: &Options, ctx: JobCtx) -> Result<Vec<RemoteSave>> {
    options.garlic(ctx).saves()
}

/// Lấy save của user khác trên cùng máy, ký lại rồi chép cho user đích.
///
/// # Errors
/// Máy không trả lời, save không hợp lệ, hoặc người dùng huỷ.
pub fn transfer(source: &RemoteSave, options: &Options, ctx: JobCtx) -> Result<()> {
    options.garlic(ctx).transfer(source, options)
}

/// Gửi payload tới elfldr rồi chờ garlic lên tiếng. `false`: đã gửi nhưng chưa thấy trả lời.
///
/// # Errors
/// Không nối được elfldr, hoặc người dùng huỷ.
pub fn send_elf(options: &Options, port: u16, elf: &[u8], ctx: JobCtx) -> Result<bool> {
    let mut link = Link::connect(&options.host, port, Duration::from_secs(10), ctx.cancel)?;
    for chunk in elf.chunks(1 << 20) {
        link.write_all(chunk, Duration::from_mins(1))?;
    }
    link.finish_sending()?;
    drop(link);
    ctx.log(format!("[OK] Đã gửi {} byte tới {}:{port}", group_digits(elf.len() as u64), options.host));
    for _ in 0..5 {
        ctx.cancel.sleep(Duration::from_secs(1))?;
        if options.garlic(ctx).ping() {
            return Ok(true);
        }
    }
    Ok(false)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ids_are_checked_strictly() {
        assert_eq!(parse_account(" 0x1ab6ffd98ef91465 "), Some(0x1ab6_ffd9_8ef9_1465));
        assert_eq!((parse_account("1ab6"), parse_account("+ab6ffd98ef91465")), (None, None));
        assert_eq!((parse_user("1A2B3C4D"), parse_user("1a2b3c4")), (Some(0x1a2b_3c4d), None));
        assert_eq!((parse_title("cusa00001").as_deref(), parse_title("CUSA1"), parse_title("NPUB00001")), (Some("CUSA00001"), None, None));
    }
}
