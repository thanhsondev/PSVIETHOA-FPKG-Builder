//! Các lệnh `dl0-*`: ổ `download0.dat`. Chỗ nào nhận file .dat cũng nhận `ps5:/user/download/…` để đọc thẳng trên máy.

use std::{
    fs,
    io::{Read, Seek},
    path::PathBuf,
};

use clap::{Args, Subcommand};
use studio_core::{
    Error, Result,
    job::{CancelToken, JobCtx, Progress},
    ps5::{
        dl0,
        ufs2::{
            Image, NodeKind,
            edit::{self, Edit, Options},
        },
    },
    text::format_size,
};

use crate::ftp::Link;

#[derive(Subcommand)]
pub enum Command {
    /// Liệt kê mọi thứ trong download0.dat
    #[command(name = "dl0-list")]
    List(Source),
    /// Kiểm ổ có nhất quán không (chỉ đọc)
    #[command(name = "dl0-check")]
    Check(Source),
    /// Rút file hoặc thư mục ra PC
    #[command(name = "dl0-extract")]
    Extract(Extract),
    /// Thêm, thay, xoá file rồi ghi ra một file .dat mới; file nguồn không bị sửa
    #[command(name = "dl0-write")]
    Write(Write),
    /// Tìm download0.dat trên PS5
    #[command(name = "dl0-ps5")]
    Scan(Link),
    /// Tải download0.dat từ PS5 về PC
    #[command(name = "dl0-pull")]
    Pull(Pull),
    /// Đẩy file .dat đè lên bản trên PS5 rồi đọc lại để kiểm. Tắt game trước
    #[command(name = "dl0-push")]
    Push(Push),
}

#[derive(Args)]
pub struct Source {
    dat: String,
    #[command(flatten)]
    link: Link,
}

#[derive(Args)]
pub struct Extract {
    #[command(flatten)]
    source: Source,
    /// Đường dẫn trong ổ; / = tất cả
    #[arg(default_value = "/")]
    path: String,
    #[arg(long, default_value = ".")]
    to: PathBuf,
}

/// Áp theo thứ tự: xoá, tạo thư mục, thêm cây, thêm file.
#[derive(Args)]
pub struct Write {
    source: PathBuf,
    output: PathBuf,
    #[arg(long, value_name = "ĐƯỜNG DẪN")]
    delete: Vec<String>,
    #[arg(long, value_name = "ĐƯỜNG DẪN")]
    mkdir: Vec<String>,
    /// Cả thư mục trên PC, ví dụ /mods/abc=D:\mod\abc
    #[arg(long, value_name = "ĐƯỜNG DẪN=NGUỒN", value_parser = pair)]
    folder: Vec<(String, PathBuf)>,
    #[arg(long, value_name = "ĐƯỜNG DẪN=NGUỒN", value_parser = pair)]
    file: Vec<(String, PathBuf)>,
    /// Giữ chữ hoa trong tên mới (game PS5 thường không mở được)
    #[arg(long)]
    keep_case: bool,
    /// Không ghi 0 lên chỗ của file bị xoá
    #[arg(long)]
    keep_old_data: bool,
    /// Ghi 0 lên toàn bộ chỗ trống, để nén nhỏ
    #[arg(long)]
    zero_all: bool,
    /// Chỉ tính chỗ, không ghi
    #[arg(long)]
    plan: bool,
}

#[derive(Args)]
pub struct Pull {
    /// Đường dẫn trên PS5
    remote: String,
    /// File trên PC
    #[arg(long)]
    to: PathBuf,
    #[command(flatten)]
    link: Link,
}

#[derive(Args)]
pub struct Push {
    dat: PathBuf,
    /// Đường dẫn trên PS5
    remote: String,
    /// Đồng ý ghi đè file trên PS5
    #[arg(long)]
    yes: bool,
    #[command(flatten)]
    link: Link,
}

fn pair(text: &str) -> std::result::Result<(String, PathBuf), String> {
    text.split_once('=').map(|(a, b)| (a.to_owned(), b.into())).ok_or_else(|| "cần dạng ĐƯỜNG DẪN=NGUỒN".to_owned())
}

trait Disk: Read + Seek {}
impl<T: Read + Seek> Disk for T {}

impl Source {
    fn open(&self, cancel: &CancelToken) -> Result<Image<Box<dyn Disk>>> {
        let (disk, length): (Box<dyn Disk>, u64) = match self.dat.strip_prefix("ps5:") {
            Some(path) => {
                let file = studio_core::net::remote_file::RemoteFile::open(self.link.server(), path, cancel)?;
                let length = file.length();
                (Box::new(file), length)
            }
            None => {
                let failed = |source| Error::Io { what: self.dat.clone(), source };
                let file = fs::File::open(&self.dat).map_err(failed)?;
                let length = file.metadata().map_err(failed)?.len();
                (Box::new(file), length)
            }
        };
        Image::new(disk, length, &self.dat)
    }
}

pub fn run(command: Command, cancel: &CancelToken) -> Result<()> {
    let last = std::sync::Mutex::new(-5.0);
    let on_progress = |p: Progress| {
        let mut last = last.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
        if p.percent >= *last + 5.0 {
            *last = p.percent;
            eprintln!("{:3.0}% {}", p.percent, p.detail);
        }
    };
    let ctx = JobCtx { cancel, on_progress: &on_progress, on_log: &|line| eprintln!("{line}") };
    match command {
        Command::List(a) => {
            a.open(cancel)?.tree()?.visit(&mut |n| {
                let kind = match n.kind {
                    NodeKind::Directory => "D",
                    NodeKind::File => "-",
                    NodeKind::Link => "L",
                };
                println!("{kind}\t{}\t{}\t{}", n.size, n.modified, n.path);
            });
            Ok(())
        }
        Command::Check(a) => {
            let mut image = a.open(cancel)?;
            let report = image.check(cancel)?;
            print!("{report}");
            if let Some(why) = image.write_blocker() {
                println!("Chỉ đọc: {why}.");
            }
            if report.is_ok() { Ok(()) } else { Err(Error::corrupt("Ổ có lỗi.")) }
        }
        Command::Extract(a) => {
            let done = a.source.open(cancel)?.extract(&a.path, &a.to, ctx)?;
            println!("ĐÃ RÚT {} file, {}", done.files, format_size(done.bytes));
            Ok(())
        }
        Command::Write(a) => write(a, ctx),
        Command::Scan(link) => {
            for f in dl0::scan(&link.server(), cancel)? {
                println!("{}\t{}\t{}\t{}", f.title_id, f.size, f.path, f.title);
            }
            Ok(())
        }
        Command::Pull(a) => {
            let size = dl0::download(&a.link.server(), &a.remote, &a.to, ctx)?;
            println!("ĐÃ TẢI {} → {}", format_size(size), a.to.display());
            Ok(())
        }
        Command::Push(a) => {
            if !a.yes {
                return Err(Error::invalid(format!("Lệnh này ghi đè {} trên PS5. Tắt game, sao lưu bằng dl0-pull rồi thêm --yes.", a.remote)));
            }
            let result = dl0::upload(&a.link.server(), &a.dat, &a.remote, &[], ctx)?;
            print!("{}", result.report);
            if result.is_ok() { Ok(()) } else { Err(Error::corrupt("Đọc lại trên PS5 không khớp: đẩy lại trước khi mở game.")) }
        }
    }
}

fn write(a: Write, ctx: JobCtx<'_>) -> Result<()> {
    let deletes = a.delete.into_iter().map(|path| Edit::Delete { path });
    let dirs = a.mkdir.into_iter().map(|path| Edit::MakeDir { path });
    let folders = a.folder.into_iter().map(|(path, source)| Edit::PutFolder { path, source });
    let files = a.file.into_iter().map(|(path, source)| Edit::PutFile { path, source });
    let edits: Vec<Edit> = deletes.chain(dirs).chain(folders).chain(files).collect();
    let options = Options { lower_case: !a.keep_case, zero_freed: !a.keep_old_data, zero_all_free: a.zero_all };
    let plan = edit::estimate(&mut Image::open(&a.source)?, &edits, options)?;
    println!("CẦN {} khối, trả {} khối, đang trống {} khối", plan.need_blocks, plan.freed_blocks, plan.free_blocks);
    if a.plan {
        plan.warnings.iter().chain(&plan.blocker).for_each(|w| println!("! {w}"));
        return Ok(());
    }
    let done = edit::write(&a.source, &a.output, &edits, options, ctx)?;
    done.warnings.iter().for_each(|w| println!("! {w}"));
    for f in &done.added {
        println!("{}\t{}\t{}", f.sha256, f.size, f.path);
    }
    print!("{}", done.report);
    println!(
        "XONG thêm {} file, xoá {} file, tạo {} thư mục · trống {} → {} · {:.1} giây",
        done.added.len(),
        done.deleted,
        done.directories,
        format_size(done.free_before),
        format_size(done.free_after),
        done.elapsed.as_secs_f64()
    );
    Ok(())
}
