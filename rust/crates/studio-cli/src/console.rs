//! Phần chung của các lệnh về gói: tham số, dòng tiến độ, bảng kết quả.

use std::path::PathBuf;

use clap::Args;
use studio_core::{
    Error, Result,
    job::{CancelToken, JobCtx, Progress},
    package::{
        unpack::{PackageFile, Report},
        work::Built,
    },
    text::format_size,
};

const DEFAULT_PASSCODE: &str = "00000000000000000000000000000000";

#[derive(Args)]
pub struct List {
    pub package: PathBuf,
    #[arg(long, default_value = DEFAULT_PASSCODE)]
    pub passcode: String,
}

#[derive(Args)]
pub struct Extract {
    pub package: PathBuf,
    #[arg(short, long)]
    pub output: PathBuf,
    /// Chỉ lấy tệp có đường dẫn chứa một trong các chuỗi này
    #[arg(long, value_delimiter = ',')]
    pub only: Vec<String>,
    #[arg(short, long, default_value_t = 0)]
    pub threads: usize,
    #[arg(long, default_value = DEFAULT_PASSCODE)]
    pub passcode: String,
}

#[derive(Args)]
pub struct Verify {
    pub package: PathBuf,
    /// Đọc hết gói và giải nén thử mọi khối
    #[arg(long)]
    pub full: bool,
    #[arg(short, long, default_value_t = 0)]
    pub threads: usize,
    #[arg(long, default_value = DEFAULT_PASSCODE)]
    pub passcode: String,
}

impl Extract {
    pub fn wants(&self, path: &str) -> bool {
        self.only.is_empty() || self.only.iter().any(|o| path.to_lowercase().contains(&o.to_lowercase()))
    }
}

pub fn files(files: &[PackageFile]) {
    files.iter().for_each(|f| println!("{:>14}  {}", f.size, f.path));
}

pub fn extracted((files, bytes): (usize, u64)) {
    println!("Đã xả {files} tệp, {}.", format_size(bytes));
}

pub fn built(built: &Built) {
    println!("Xong sau {:.1} giây: {} ({}), {} phiên bản {}", built.elapsed.as_secs_f64(), built.package.display(), format_size(built.size), built.content_id, built.version);
}

pub fn report(report: &Report) -> Result<()> {
    report.passed.iter().for_each(|line| println!("ĐÚNG  {line}"));
    report.failed.iter().for_each(|line| println!("SAI   {line}"));
    if report.ok() { Ok(()) } else { Err(Error::corrupt("Gói không đạt kiểm tra.")) }
}

pub fn with<T>(cancel: &CancelToken, run: impl FnOnce(JobCtx) -> T) -> T {
    let last = std::sync::Mutex::new(-1i64);
    let on_progress = |p: Progress| {
        #[expect(clippy::cast_possible_truncation, reason = "0 đến 100")]
        let percent = p.percent as i64;
        if let Ok(mut last) = last.lock()
            && *last != percent
        {
            *last = percent;
            println!("{percent:3}%  {}", p.detail);
        }
    };
    run(JobCtx { cancel, on_progress: &on_progress, on_log: &|m| println!("  {m}") })
}
