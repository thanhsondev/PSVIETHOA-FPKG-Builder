//! `download0.dat` nằm trên PS5: tìm, tải về, đẩy lên rồi đọc lại để kiểm. Chỉ [`upload`] ghi lên máy.

use std::{
    fs::{self, File},
    io::{Read, Seek as _, SeekFrom},
    path::{Path, PathBuf},
};

use jiff::Timestamp;

use super::{
    installed,
    ufs2::{Image, Report, edit::Added},
};
use crate::{
    Error, Result,
    error::{IoContext as _, net},
    fsutil::{create_parent, open_read, require_space},
    job::{CancelToken, JobCtx, Meter},
    net::{
        ftp::{Client, EntryKind, Server},
        remote_file::RemoteFile,
    },
};

pub const ROOT: &str = "/user/download";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Found {
    pub title_id: String,
    /// Tên game; rỗng nếu máy không còn thông tin.
    pub title: String,
    pub path: String,
    pub size: u64,
    pub modified: Option<Timestamp>,
}

/// Mọi `/user/download/<ID>/download*.dat`. Game PS4 còn có `download0_info.dat` 8 byte, không phải ổ.
pub fn scan(server: &Server, cancel: &CancelToken) -> Result<Vec<Found>> {
    let mut client = Client::connect(server.clone(), cancel, None)?;
    let mut out = Vec::new();
    for dir in client.list(ROOT)?.into_iter().filter(|e| e.kind == EntryKind::Directory) {
        cancel.check()?;
        let mut files = match client.list(&dir.path) {
            Err(Error::Ftp { code: 500.., .. }) => continue,
            other => other?,
        };
        files.retain(|f| {
            let name = f.name.to_ascii_lowercase();
            f.kind != EntryKind::Directory && name.starts_with("download") && !name.ends_with("_info.dat") && Path::new(&name).extension().is_some_and(|e| e == "dat")
        });
        if files.is_empty() {
            continue;
        }
        files.sort_by(|a, b| a.name.cmp(&b.name));
        let title = installed::title(&mut client, &dir.name)?;
        out.extend(files.into_iter().map(|f| Found { title_id: dir.name.clone(), title: title.clone(), path: f.path, size: f.size, modified: f.modified }));
    }
    Ok(out)
}

/// Mở để xem ngay trên máy: chỉ tải những khối cần.
pub fn open(server: &Server, path: &str, cancel: &CancelToken) -> Result<Image<RemoteFile>> {
    let file = RemoteFile::open(server.clone(), path, cancel)?;
    let length = file.length();
    Image::new(file, length, &format!("{path} trên PS5"))
}

/// Tải nguyên file; đủ cỡ mới đặt tên thật.
pub fn download(server: &Server, remote: &str, local: &Path, ctx: JobCtx<'_>) -> Result<u64> {
    if local.exists() {
        return Err(Error::invalid(format!("File đích đã có: {}", local.display())));
    }
    create_parent(local)?;
    let mut client = Client::connect(server.clone(), ctx.cancel, None)?;
    let size = client.size(remote)?.ok_or_else(|| Error::invalid(format!("Trên PS5 không có {remote}")))?;
    if let Some(dir) = local.parent().filter(|d| !d.as_os_str().is_empty()) {
        require_space(dir, size)?;
    }
    let mut name = local.as_os_str().to_owned();
    name.push(".partial");
    let partial = PathBuf::from(name);
    let result = (|| {
        let mut file = File::create(&partial).at(&partial)?;
        let (meter, mut before) = (Meter::new(ctx, size), 0);
        let got = client.download(remote, &mut file, 0, |total| {
            meter.add(total - before, || remote.to_owned());
            before = total;
        })?;
        if got != size {
            return Err(Error::Ftp { code: 0, message: format!("Tải về mới được {got} / {size} byte.") });
        }
        meter.finish();
        drop(file);
        fs::rename(&partial, local).at(local)
    })();
    if result.is_err() {
        let _ = fs::remove_file(&partial);
    }
    result.map(|()| size)
}

#[derive(Debug)]
pub struct Verified {
    pub report: Report,
    /// Vùng quản lý của ổ (superblock, bảng inode, bảng tổng) trên máy giống hệt trên PC.
    pub metadata_matches: bool,
    /// File đã thêm nhưng đọc lại không khớp.
    pub wrong_files: Vec<String>,
}

impl Verified {
    #[must_use]
    pub fn is_ok(&self) -> bool {
        self.metadata_matches && self.report.is_ok() && self.wrong_files.is_empty()
    }
}

/// Đẩy file `local` đè lên `remote` rồi đọc lại ngay trên máy. Phải tắt game trước.
pub fn upload(server: &Server, local: &Path, remote: &str, added: &[Added], ctx: JobCtx<'_>) -> Result<Verified> {
    let mut image = Image::open(local)?;
    if let Some(why) = image.write_blocker() {
        return Err(Error::invalid(format!("File .dat này không đẩy lên được: {why}.")));
    }
    let report = image.check(ctx.cancel)?;
    if !report.is_ok() {
        return Err(Error::corrupt(format!("File .dat trên PC đang hỏng, không đẩy lên:\n{report}")));
    }
    let metadata = image.metadata_len();
    drop(image);

    let mut source = open_read(local)?;
    let size = source.metadata().at(local)?.len();
    let (meter, mut before) = (Meter::new(ctx, size), 0);
    let mut client = Client::connect(server.clone(), ctx.cancel, None)?;
    client.upload(&mut source, remote, 0, |total| {
        meter.add(total - before, || remote.to_owned());
        before = total;
    })?;
    drop(client);

    ctx.log("Đọc lại trên PS5…");
    let mut file = RemoteFile::open(server.clone(), remote, ctx.cancel)?;
    if file.length() != size {
        return Err(Error::corrupt(format!("Trên PS5 chỉ có {} / {size} byte: đẩy lại file này trước khi mở game.", file.length())));
    }
    source.seek(SeekFrom::Start(0)).at(local)?;
    let metadata_matches = same_start(&mut source, &mut file, metadata)?;
    file.seek(SeekFrom::Start(0)).map_err(net(remote))?;
    let mut image = Image::new(file, size, remote)?;
    let report = image.check(ctx.cancel)?;
    let mut wrong_files = Vec::new();
    for f in added {
        ctx.log(format!("SHA-256 trên PS5: {}", f.path));
        if !image.exists(&f.path)? || image.sha256(&f.path)? != f.sha256 {
            wrong_files.push(f.path.clone());
        }
    }
    meter.finish();
    Ok(Verified { report, metadata_matches, wrong_files })
}

fn same_start(a: &mut impl Read, b: &mut impl Read, length: u64) -> Result<bool> {
    let (mut left, mut x, mut y) = (length, vec![0; 1 << 20], vec![0; 1 << 20]);
    while left > 0 {
        let n = usize::try_from(left).unwrap_or(usize::MAX).min(x.len());
        a.read_exact(&mut x[..n]).map_err(net("Đọc file .dat trên PC"))?;
        b.read_exact(&mut y[..n]).map_err(net("Đọc file .dat trên PS5"))?;
        if x[..n] != y[..n] {
            return Ok(false);
        }
        left -= n as u64;
    }
    Ok(true)
}
