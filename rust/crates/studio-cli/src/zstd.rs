//! Các lệnh `zstd-*`.

use std::{
    path::{Path, PathBuf},
    sync::Mutex,
};

use clap::{Args, Subcommand};
use studio_core::{
    Result,
    job::{CancelToken, JobCtx, Progress},
    ps5::ampr::{self, EntryKind, Info, PackOptions, UnpackOptions},
    text::hex_upper,
};

#[derive(Subcommand)]
pub enum Command {
    /// Xem game PS5: đã đóng ZSTD chưa, runtime nào, ampr_emu.index có khớp không
    #[command(name = "zstd-info")]
    Info { game: PathBuf },
    /// Liệt kê mọi file của game (Z = trong gói, - = rời)
    #[command(name = "zstd-list")]
    List { game: PathBuf },
    /// Ghi lại ampr_emu.index theo file thật
    #[command(name = "zstd-reindex")]
    Reindex { game: PathBuf },
    /// Đóng thư mục game thành bản ZSTD ở thư mục mới
    #[command(name = "zstd-pack")]
    Pack(Pack),
    /// Giải bản ZSTD ra thư mục mới
    #[command(name = "zstd-unpack")]
    Unpack(Unpack),
}

#[derive(Args)]
pub struct Pack {
    game: PathBuf,
    #[arg(short, long)]
    output: PathBuf,
    #[arg(long, default_value_t = ampr::DEFAULT_LEVEL, value_parser = clap::value_parser!(u8).range(1..=22))]
    level: u8,
    /// 0 = theo máy
    #[arg(long, default_value_t = 0)]
    threads: usize,
    /// Giải lại toàn bộ và so SHA-256
    #[arg(long)]
    verify: bool,
    /// Mã gói 32 ký tự hex, để dựng lại y hệt
    #[arg(long, value_parser = parse_archive_id)]
    archive_id: Option<[u8; 16]>,
    /// Giờ Unix ghi trong ampr_emu.index
    #[arg(long)]
    mtime: Option<i64>,
}

#[derive(Args)]
pub struct Unpack {
    game: PathBuf,
    #[arg(short, long)]
    output: PathBuf,
    #[arg(long, default_value_t = 0)]
    threads: usize,
    /// Giữ ampr-emu-ng thay vì trả lại ampr_emu gốc
    #[arg(long)]
    keep_runtime: bool,
    /// Chỉ xả các file này, ngăn bằng |
    #[arg(long, value_delimiter = '|')]
    files: Vec<String>,
    #[arg(long)]
    mtime: Option<i64>,
}

fn parse_archive_id(s: &str) -> std::result::Result<[u8; 16], String> {
    let bad = || "cần đúng 32 ký tự hex".to_owned();
    if s.len() != 32 {
        return Err(bad());
    }
    u128::from_str_radix(s, 16).map(u128::to_be_bytes).map_err(|_| bad())
}

/// In tiến độ mỗi khi tăng ít nhất `step` phần trăm.
fn progress_printer(step: f64) -> impl Fn(Progress) + Sync {
    let last = Mutex::new(None::<f64>);
    move |p| {
        let Ok(mut last) = last.lock() else { return };
        if last.is_none_or(|l| p.percent >= l + step || (p.percent >= 100.0 && l < 100.0)) {
            println!("PROGRESS {:.1}% | {:.1} MB/s | {}", p.percent, p.bytes_per_second / f64::from(1 << 20), p.detail);
            *last = Some(p.percent);
        }
    }
}

fn log(message: &str) {
    println!("LOG {message}");
}

pub fn run(command: Command, cancel: &CancelToken) -> Result<()> {
    let on_progress = progress_printer(5.0);
    let ctx = JobCtx { cancel, on_progress: &on_progress, on_log: &log };
    match command {
        Command::Info { game } => show(&game).map(drop),
        Command::List { game } => {
            for e in show(&game)?.entries() {
                println!("{}\t{}\t{}", if e.kind == EntryKind::Packed { "Z" } else { "-" }, e.size, e.path);
            }
            Ok(())
        }
        Command::Reindex { game } => {
            if show(&game)?.emu.issues.is_empty() {
                println!("ampr_emu.index đã khớp, không cần ghi lại.");
                return Ok(());
            }
            ampr::repair_emu_index(&game, &log).map(drop)
        }
        Command::Pack(a) => {
            let options = PackOptions { level: a.level, threads: a.threads, verify: a.verify, archive_id: a.archive_id, mtime: a.mtime };
            let r = ampr::pack(&a.game, &a.output, &options, ctx)?;
            println!(
                "RESULT {} | {} file trong gói, {} rời | {} volume | {} khối ({} zstd) | {} -> {} bytes | {:.1}s",
                r.folder.display(),
                r.packed_files,
                r.loose_files,
                r.volumes,
                r.chunks,
                r.zstd_chunks,
                r.logical,
                r.stored,
                r.elapsed.as_secs_f64()
            );
            Ok(())
        }
        Command::Unpack(a) => {
            let only = (!a.files.is_empty()).then(|| a.files.into_iter().filter(|f| !f.is_empty()).collect());
            let options = UnpackOptions { keep_runtime: a.keep_runtime, threads: a.threads, only, mtime: a.mtime };
            let r = ampr::unpack(&show(&a.game)?, &a.output, &options, ctx)?;
            println!("RESULT {} | {} file | {} bytes | {:.1}s", r.folder.display(), r.files, r.bytes, r.elapsed.as_secs_f64());
            Ok(())
        }
    }
}

fn show(game: &Path) -> Result<Info> {
    let info = Info::read(game)?;
    let state = if info.packed() { "đã đóng zstd" } else { "chưa đóng zstd" };
    println!("GAME {} | {} | v{} | {state} | runtime: {}", info.title_id, info.title, info.content_version, info.runtime_note);
    if let Some(ix) = &info.index {
        println!(
            "PACK level {} | {} file | {} khối ({} zstd) | {} volume | {} -> {} bytes | archive {}",
            ix.level,
            ix.files.len(),
            ix.chunks.len(),
            ix.zstd_chunks(),
            ix.volume_sizes.len(),
            ix.logical(),
            ix.stored(),
            hex_upper(&ix.archive_id)
        );
    }
    let loose_bytes: u64 = info.loose_files().map(|e| e.size).sum();
    println!("LOOSE {} file | {loose_bytes} bytes | trên ổ {} bytes", info.loose_files().count(), info.disk_bytes());
    if let Some(problem) = &info.problem {
        println!("! {problem}");
    }
    if !info.emu.issues.is_empty() {
        println!("! {} — sửa: zstd-reindex", info.emu.summary);
        for issue in info.emu.issues.iter().take(30) {
            println!("  {issue}");
        }
    }
    Ok(info)
}
