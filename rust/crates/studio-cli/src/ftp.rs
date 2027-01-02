//! Các lệnh `ftp-*`: xem, chép và xoá file trên PS5.

use std::{path::PathBuf, time::Instant};

use clap::{Args, Subcommand, ValueEnum};
use studio_core::{
    Error, Result,
    job::{CancelToken, with_ticks},
    net::{
        eta::EtaModel,
        ftp::{self, Client, Entry, EntryKind, Limits, Server},
        queue::{Hooks, Item, OnExists, Options, Queue, State},
        wipe::{self, Root, Wiper},
    },
    ps5::installed,
    text::{format_size, group_digits},
};

use crate::install::Target;

#[derive(Subcommand)]
pub enum Command {
    /// Liệt kê một thư mục trên PS5
    #[command(name = "ftp-list")]
    List(List),
    /// Tải file / thư mục từ PS5 về PC
    #[command(name = "ftp-get")]
    Get(Get),
    /// Đẩy file / thư mục từ PC lên PS5
    #[command(name = "ftp-put")]
    Put(Put),
    /// Đếm rồi xoá file / thư mục trên PS5; không có --yes thì chỉ đếm
    #[command(name = "ftp-delete")]
    Delete(Delete),
    /// Liệt kê FPKG PS5 đã cài
    #[command(name = "ps5-games")]
    Games(Link),
}

#[derive(Args)]
pub struct Link {
    #[command(flatten)]
    target: Target,
    #[arg(long, default_value_t = ftp::DEFAULT_PORT)]
    ftp_port: u16,
}

impl Link {
    pub fn server(&self) -> Server {
        Server::anonymous(&self.target.host, self.ftp_port)
    }
}

#[derive(Args)]
pub struct List {
    #[arg(default_value = "/")]
    path: String,
    #[command(flatten)]
    link: Link,
}

#[derive(Clone, Copy, ValueEnum)]
enum Exists {
    /// Chép tiếp phần còn thiếu, đủ cỡ thì bỏ qua
    Resume,
    Overwrite,
    Skip,
    Newer,
    Size,
}

#[derive(Args)]
struct Transfer {
    /// Số file chạy cùng lúc (1-10)
    #[arg(long, default_value_t = 2)]
    workers: usize,
    /// Khi file đích đã có
    #[arg(long, value_enum, default_value_t = Exists::Resume)]
    exists: Exists,
    /// Giới hạn tốc độ, MB/giây; 0 = không giới hạn
    #[arg(long, default_value_t = 0)]
    limit: u64,
    /// Chia file tải về từ 256 MB thành từng này đoạn (1-4)
    #[arg(long, default_value_t = 1)]
    segments: u64,
    #[command(flatten)]
    link: Link,
}

#[derive(Args)]
pub struct Get {
    #[arg(required = true)]
    remote: Vec<String>,
    /// Thư mục trên PC
    #[arg(long, default_value = ".")]
    to: PathBuf,
    #[command(flatten)]
    transfer: Transfer,
}

#[derive(Args)]
pub struct Put {
    #[arg(required = true)]
    local: Vec<PathBuf>,
    /// Thư mục trên PS5
    #[arg(long)]
    to: String,
    #[command(flatten)]
    transfer: Transfer,
}

#[derive(Args)]
pub struct Delete {
    #[arg(required = true)]
    remote: Vec<String>,
    /// Xoá thật, không lấy lại được
    #[arg(long)]
    yes: bool,
    #[arg(long, default_value_t = 4)]
    workers: usize,
    #[command(flatten)]
    link: Link,
}

pub fn run(command: Command, cancel: &CancelToken) -> Result<()> {
    match command {
        Command::List(a) => list(&a, cancel),
        Command::Get(a) => {
            let queue = a.transfer.queue();
            let mut client = Client::connect(a.transfer.link.server(), cancel, None)?;
            for path in &a.remote {
                let entry = stat(&mut client, path)?;
                queue.add_download(&mut client, &entry, &a.to, cancel)?;
            }
            drop(client);
            transfer(&queue, &a.transfer, cancel)
        }
        Command::Put(a) => {
            let queue = a.transfer.queue();
            for path in &a.local {
                queue.add_upload(path, &a.to)?;
            }
            transfer(&queue, &a.transfer, cancel)
        }
        Command::Delete(a) => delete(&a, cancel),
        Command::Games(link) => games(&link, cancel),
    }
}

fn stat(client: &mut Client, path: &str) -> Result<Entry> {
    client.stat(path)?.ok_or_else(|| Error::invalid(format!("Trên PS5 không có {path}")))
}

fn games(link: &Link, cancel: &CancelToken) -> Result<()> {
    let found = installed::scan(&link.server(), 4, cancel, &|line| eprintln!("{line}"))?;
    for g in &found {
        let kind = if g.is_fake { "FPKG" } else { "RETAIL" };
        println!("{}\t{}\t{kind}\t{}\t{}\t{}\t{}", g.title_id, g.version, g.package_size, g.location, g.display_title(), g.package);
    }
    println!("{} gói", found.len());
    Ok(())
}

fn list(a: &List, cancel: &CancelToken) -> Result<()> {
    let mut client = Client::connect(a.link.server(), cancel, None)?;
    let mut entries = client.list(&a.path)?;
    entries.sort_by(|a, b| (a.kind == EntryKind::File, &a.name).cmp(&(b.kind == EntryKind::File, &b.name)));
    for e in entries {
        let kind = match e.kind {
            EntryKind::Directory => "D",
            EntryKind::File => "-",
            EntryKind::Link => "L",
        };
        let modified = e.modified.map_or_else(|| "?".to_owned(), |t| t.to_string());
        println!("{kind}\t{}\t{modified}\t{}", e.size, e.path);
    }
    Ok(())
}

impl Transfer {
    fn queue(&self) -> Queue {
        let limits = Limits::default();
        limits.download.set(self.limit << 20);
        limits.upload.set(self.limit << 20);
        Queue::new(self.link.server(), self.workers, limits)
    }
}

#[expect(clippy::cast_precision_loss, reason = "chỉ để hiện")]
fn transfer(queue: &Queue, a: &Transfer, cancel: &CancelToken) -> Result<()> {
    let exists = match a.exists {
        Exists::Resume => OnExists::Resume,
        Exists::Overwrite => OnExists::Overwrite,
        Exists::Skip => OnExists::Skip,
        Exists::Newer => OnExists::IfNewer,
        Exists::Size => OnExists::IfSizeDiffers,
    };
    let options = Options { exists, segments: a.segments, ..Options::default() };
    let on_finished = |item: &Item| {
        let live = item.live();
        if live.state == State::Failed {
            println!("LỖI {}: {}", item.remote, live.error);
        }
    };
    let on_log = |line: &str| println!("LOG {line}");
    let hooks = Hooks { ask: &|_, _| OnExists::Resume, on_finished: &on_finished, on_log: &on_log };
    let started = Instant::now();
    let (mut model, mut files, mut moved) = (EtaModel::default(), 0, 0);
    with_ticks(
        || queue.run(&options, hooks, cancel),
        |seconds| {
            let (f, m) = (queue.finished_count(), queue.bytes_moved());
            model.add(seconds, f - files, m - moved, queue.active_workers() as f64);
            let speed = (m - moved) as f64 / seconds / 1_048_576.0;
            (files, moved) = (f, m);
            let t = queue.summary(&model).total;
            let eta = t.eta.map_or_else(String::new, |s| format!(" · còn ~{s:.0} giây"));
            println!("{}/{} file · {} / {} · {speed:.1} MB/s{eta}", t.done, t.files, format_size(t.bytes_done), format_size(t.bytes));
        },
    );
    cancel.check()?;
    let t = queue.summary(&model).total;
    let skipped = queue.items().iter().filter(|i| i.live().state == State::Skipped).count();
    println!(
        "XONG {} file ({skipped} có sẵn), {} lỗi · đã truyền {} trong {:.1} giây",
        group_digits(t.done as u64),
        t.failed,
        format_size(queue.bytes_moved()),
        started.elapsed().as_secs_f64()
    );
    if t.failed > 0 { Err(Error::invalid(format!("{} file không chép được.", t.failed))) } else { Ok(()) }
}

fn delete(a: &Delete, cancel: &CancelToken) -> Result<()> {
    let mut client = Client::connect(a.link.server(), cancel, None)?;
    let mut roots = Vec::new();
    for path in &a.remote {
        // Xem lý do cấm trước: hỏi PS5 về thư mục hệ thống là thừa.
        if let Some(reason) = wipe::protection(path) {
            return Err(Error::invalid(format!("Không xoá {path}: {reason}")));
        }
        let e = stat(&mut client, path)?;
        roots.push(Root { path: e.path, is_dir: e.kind == EntryKind::Directory, size: e.size });
    }
    drop(client);
    let log = |line: &str| println!("LOG {line}");
    let wiper = Wiper::new(a.link.server(), wipe::Options::new(a.workers), cancel.clone(), &log);
    let show = |_: f64| {
        let s = wiper.stats();
        println!("đếm {} file, {} thư mục · xoá {} · lỗi {}", s.files_found, s.dirs_found, s.files_deleted + s.dirs_deleted, s.failed);
    };
    with_ticks(|| wiper.count(&roots), show)?;
    let s = wiper.stats();
    println!("CÓ {} file, {} thư mục, {}", group_digits(s.files_found as u64), group_digits(s.dirs_found as u64), format_size(s.bytes_found));
    if !a.yes {
        println!("Chưa xoá gì. Thêm --yes để xoá.");
        return Ok(());
    }
    with_ticks(|| wiper.delete(), show)?;
    let s = wiper.stats();
    println!("ĐÃ XOÁ {} file, {} thư mục, {} · {} lỗi", s.files_deleted, s.dirs_deleted, format_size(s.bytes_deleted), s.failed);
    if s.failed > 0 { Err(Error::invalid(format!("{} mục không xoá được.", s.failed))) } else { Ok(()) }
}
